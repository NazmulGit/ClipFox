using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClipFox.App.Services;

/// <summary>
/// Image helpers with hard caps: every decode is preceded by a header check so a hostile or corrupt clipboard
/// image can't make us allocate gigabytes. All methods return null instead of throwing.
/// </summary>
internal static class ImageConvert
{
    public const int MaxDimension = 30_000;
    public const long MaxPixels = 120_000_000;   // ~480 MB as BGRA; anything bigger is skipped
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static bool IsPng(ReadOnlySpan<byte> data) => data.Length > 24 && data[..8].SequenceEqual(PngSignature);

    /// <summary>Width/height from the IHDR chunk, or null when the header is not a plausible PNG.</summary>
    public static (int W, int H)? PngSize(ReadOnlySpan<byte> data)
    {
        if (!IsPng(data)) return null;
        int w = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
        if (w <= 0 || h <= 0 || w > MaxDimension || h > MaxDimension || (long)w * h > MaxPixels) return null;
        return (w, h);
    }

    /// <summary>Size of any WIC-decodable image without decoding pixels (JPEG/GIF/PNG/BMP), or null.</summary>
    public static (int W, int H)? ProbeSize(byte[] data)
    {
        var png = PngSize(data);
        if (png is not null) return png;
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (dec.Frames.Count == 0) return null;
            var f = dec.Frames[0];
            int w = f.PixelWidth, h = f.PixelHeight;
            if (w <= 0 || h <= 0 || w > MaxDimension || h > MaxDimension || (long)w * h > MaxPixels) return null;
            return (w, h);
        }
        catch { return null; }
    }

    /// <summary>Decodes a small, frozen thumbnail (for list rows / previews). Never decodes at full size.</summary>
    public static BitmapSource? Thumbnail(byte[] data, int maxPixelWidth)
    {
        if (ProbeSize(data) is not { } size) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (size.W >= size.H) bmp.DecodePixelWidth = Math.Min(maxPixelWidth, size.W);
            else bmp.DecodePixelHeight = Math.Min(maxPixelWidth, size.H);
            bmp.StreamSource = new MemoryStream(data, writable: false);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    /// <summary>Full decode (capped) to straight-alpha RGBA pixels, for the Core image stitcher.</summary>
    public static ClipFox.Core.DibCodec.Image? DecodeRgba(byte[] data)
    {
        try
        {
            var src = Decode(data);
            if (src is null) return null;
            var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            if (w <= 0 || h <= 0 || (long)w * h > ClipFox.Core.ImageStitch.MaxPixels) return null;
            var px = new byte[(long)w * h * 4];
            bgra.CopyPixels(px, w * 4, 0);
            for (long i = 0; i < px.LongLength; i += 4) (px[i], px[i + 2]) = (px[i + 2], px[i]);
            return new ClipFox.Core.DibCodec.Image(w, h, px);
        }
        catch { return null; }
    }

    /// <summary>Full decode (capped) as a frozen BitmapSource, for the preview window and drag-out.</summary>
    public static BitmapSource? Decode(byte[] data)
    {
        if (ProbeSize(data) is null) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(data, writable: false);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    public static byte[]? EncodePng(BitmapSource src)
    {
        try
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }

    /// <summary>Any decodable image (JPEG, GIF, BMP…) → PNG; PNG input is returned unchanged.</summary>
    public static byte[]? ToPng(byte[] data)
    {
        if (IsPng(data)) return data;
        var bmp = Decode(data);
        return bmp is null ? null : EncodePng(bmp);
    }

    // ------------------------------------------------------------------ DIB → PNG

    /// <summary>
    /// Converts a packed DIB (CF_DIB / CF_DIBV5 contents: BITMAPINFOHEADER-family header + optional masks/palette +
    /// bits) to PNG: the managed decoder (ClipFox.Core.DibCodec) first, then GDI+ and WIC behind a BITMAPFILEHEADER.
    /// </summary>
    public static byte[]? DibToPng(byte[] dib) => DibToPng(dib, out _);

    /// <summary>As <see cref="DibToPng(byte[])"/>, reporting which decoder succeeded ("managed DIB decoder", "GDI+", "WIC").</summary>
    public static byte[]? DibToPng(byte[] dib, out string? decoder)
    {
        decoder = null;
        if (ClipFox.Core.DibCodec.ToPng(dib) is { } managed) { decoder = "managed DIB decoder"; return managed; }
        if (GdiPlusDibToPng(dib) is { } gdi) { decoder = "GDI+"; return gdi; }
        if (WicDibToPng(dib) is { } wic) { decoder = "WIC"; return wic; }
        return null;
    }

    /// <summary>
    /// GDI+ fallback (System.Drawing, available because the app uses WinForms): BITMAPFILEHEADER + DIB → Bitmap → PNG.
    /// Handles what GDI+ handles (RLE, OS/2 headers, odd layouts). An all-zero alpha channel is made opaque.
    /// </summary>
    public static byte[]? GdiPlusDibToPng(byte[] dib)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var file = ClipFox.Core.DibCodec.WithFileHeader(dib);
        if (file is null) return null;
        try
        {
            using var ms = new MemoryStream(file, writable: false);
            using var bmp = new System.Drawing.Bitmap(ms);
            if (bmp.Width <= 0 || bmp.Height <= 0 || (long)bmp.Width * bmp.Height > MaxPixels) return null;
            if (bmp.PixelFormat == System.Drawing.Imaging.PixelFormat.Format32bppArgb) FixAllZeroAlpha(bmp);
            using var outMs = new MemoryStream();
            bmp.Save(outMs, System.Drawing.Imaging.ImageFormat.Png);
            return outMs.ToArray();
        }
        catch { return null; }
    }

    private static void FixAllZeroAlpha(System.Drawing.Bitmap bmp)
    {
        if (!OperatingSystem.IsWindows()) return;
        var rect = new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            var row = new byte[stride];
            for (int y = 0; y < bmp.Height; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, stride);
                for (int x = 0; x < bmp.Width; x++) if (row[x * 4 + 3] != 0) return;
            }
            for (int y = 0; y < bmp.Height; y++)
            {
                var p = data.Scan0 + y * data.Stride;
                System.Runtime.InteropServices.Marshal.Copy(p, row, 0, stride);
                for (int x = 0; x < bmp.Width; x++) row[x * 4 + 3] = 255;
                System.Runtime.InteropServices.Marshal.Copy(row, 0, p, stride);
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>WIC fallback: BITMAPFILEHEADER + DIB → BmpBitmapDecoder → PNG.</summary>
    public static byte[]? WicDibToPng(byte[] dib)
    {
        var file = ClipFox.Core.DibCodec.WithFileHeader(dib);
        if (file is null) return null;
        try
        {
            using var ms = new MemoryStream(file, writable: false);
            var dec = new BmpBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            if (dec.Frames.Count == 0) return null;
            BitmapSource frame = dec.Frames[0];
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 || (long)frame.PixelWidth * frame.PixelHeight > MaxPixels) return null;
            // 32-bpp BI_RGB DIBs have an undefined 4th byte; WIC reports such bitmaps as Bgr32 (alpha ignored).
            return EncodePng(frame);
        }
        catch { return null; }
    }

    /// <summary>Any WIC- or GDI+-decodable image (JPEG, GIF, BMP, TIFF…) → PNG, reporting the decoder.</summary>
    public static byte[]? EncodedToPng(byte[] data, out string? decoder)
    {
        decoder = null;
        // Full decode (not just a header check), so damaged data falls through to GDI+ instead of being stored as is.
        if (Decode(data) is { } bmp && EncodePng(bmp) is { } wic) { decoder = "WIC"; return wic; }
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            using var img = System.Drawing.Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
            if (img.Width <= 0 || img.Height <= 0 || (long)img.Width * img.Height > MaxPixels) return null;
            using var outMs = new MemoryStream();
            img.Save(outMs, System.Drawing.Imaging.ImageFormat.Png);
            decoder = "GDI+";
            return outMs.ToArray();
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ PNG → DIB (clipboard write)

    /// <summary>
    /// Builds CF_DIB (24-bpp BI_RGB, composited on white, bottom-up) and CF_DIBV5 (32-bpp BI_BITFIELDS with alpha,
    /// bottom-up, sRGB) from image bytes. Returns nulls when the image can't be decoded or is too large.
    /// </summary>
    public static (byte[]? Dib, byte[]? DibV5) ToDibs(byte[] image)
    {
        try
        {
            var src = Decode(image);
            if (src is null) return (null, null);
            var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            if ((long)w * h > 50_000_000) return (null, null);
            int srcStride = w * 4;
            var px = new byte[(long)srcStride * h];
            bgra.CopyPixels(px, srcStride, 0);

            // CF_DIBV5
            const int v5Size = 124;
            var v5 = new byte[v5Size + px.Length];
            var s = v5.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(s[0..], v5Size);
            BinaryPrimitives.WriteInt32LittleEndian(s[4..], w);
            BinaryPrimitives.WriteInt32LittleEndian(s[8..], h);        // positive = bottom-up
            BinaryPrimitives.WriteUInt16LittleEndian(s[12..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(s[14..], 32);
            BinaryPrimitives.WriteUInt32LittleEndian(s[16..], 3);      // BI_BITFIELDS
            BinaryPrimitives.WriteUInt32LittleEndian(s[20..], (uint)px.Length);
            BinaryPrimitives.WriteInt32LittleEndian(s[24..], 3780);    // 96 dpi in pixels/metre
            BinaryPrimitives.WriteInt32LittleEndian(s[28..], 3780);
            BinaryPrimitives.WriteUInt32LittleEndian(s[40..], 0x00FF0000); // R
            BinaryPrimitives.WriteUInt32LittleEndian(s[44..], 0x0000FF00); // G
            BinaryPrimitives.WriteUInt32LittleEndian(s[48..], 0x000000FF); // B
            BinaryPrimitives.WriteUInt32LittleEndian(s[52..], 0xFF000000); // A
            BinaryPrimitives.WriteUInt32LittleEndian(s[56..], 0x73524742); // LCS_sRGB
            BinaryPrimitives.WriteUInt32LittleEndian(s[108..], 4);         // LCS_GM_IMAGES
            for (int y = 0; y < h; y++)
                Buffer.BlockCopy(px, (h - 1 - y) * srcStride, v5, v5Size + y * srcStride, srcStride);

            // CF_DIB (24-bpp, over white)
            int dstStride = (w * 3 + 3) & ~3;
            var dib = new byte[40 + (long)dstStride * h];
            var d = dib.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(d[0..], 40);
            BinaryPrimitives.WriteInt32LittleEndian(d[4..], w);
            BinaryPrimitives.WriteInt32LittleEndian(d[8..], h);
            BinaryPrimitives.WriteUInt16LittleEndian(d[12..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(d[14..], 24);
            BinaryPrimitives.WriteUInt32LittleEndian(d[20..], (uint)(dstStride * h));
            BinaryPrimitives.WriteInt32LittleEndian(d[24..], 3780);
            BinaryPrimitives.WriteInt32LittleEndian(d[28..], 3780);
            for (int y = 0; y < h; y++)
            {
                int srow = (h - 1 - y) * srcStride, drow = 40 + y * dstStride;
                for (int x = 0; x < w; x++)
                {
                    int si = srow + x * 4, di = drow + x * 3;
                    int a = px[si + 3];
                    dib[di] = (byte)((px[si] * a + 255 * (255 - a)) / 255);
                    dib[di + 1] = (byte)((px[si + 1] * a + 255 * (255 - a)) / 255);
                    dib[di + 2] = (byte)((px[si + 2] * a + 255 * (255 - a)) / 255);
                }
            }
            return (dib, v5);
        }
        catch { return (null, null); }
    }

    /// <summary>Rough hex colour detection for row swatches ("#RGB", "#RRGGBB", "#RRGGBBAA").</summary>
    public static Color? ParseHexColor(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var t = text.Trim();
        if (t.Length is not (4 or 7 or 9) || t[0] != '#') return null;
        for (int i = 1; i < t.Length; i++) if (!Uri.IsHexDigit(t[i])) return null;
        try
        {
            byte P(string h) => Convert.ToByte(h, 16);
            if (t.Length == 4) return Color.FromRgb(P(new string(t[1], 2)), P(new string(t[2], 2)), P(new string(t[3], 2)));
            var c = Color.FromRgb(P(t.Substring(1, 2)), P(t.Substring(3, 2)), P(t.Substring(5, 2)));
            if (t.Length == 9) c.A = P(t.Substring(7, 2));
            return c;
        }
        catch { return null; }
    }
}
