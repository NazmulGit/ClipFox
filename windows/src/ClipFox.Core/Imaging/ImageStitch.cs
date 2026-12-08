// "Stitch images": the selected image clips side by side or top to bottom, as one PNG. Same layout as the Mac app
// (selection order; first image left / on top; images aligned to the top / left; uncovered area transparent; at most
// 16384 pixels per side), plus a total pixel limit so a stitch cannot take more than 256 MB of memory.
namespace ClipFox.Core;

public enum StitchDirection { Horizontal, Vertical }

/// <summary>Outcome of a stitch: PNG (null on error), its size, how many clips were used, why others were skipped.</summary>
public sealed record StitchResult(byte[]? Png, int Width, int Height, int Used, IReadOnlyList<string> Skipped, string? Error);

public static class ImageStitch
{
    public const int MaxSide = 16384;
    public const long MaxPixels = 64L * 1024 * 1024;

    /// <summary>Pixel size from the header (PNG, GIF, DIB, BMP) without decoding; null for other formats.</summary>
    public static (int W, int H)? PixelSize(byte[] data)
    {
        if (ImageSniff.IsPng(data))
            return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)));
        if (ImageSniff.IsGif(data) && data.Length >= 10) return (BitConverter.ToUInt16(data, 6), BitConverter.ToUInt16(data, 8));
        if (data.Length > 14 + 40 && data[0] == 'B' && data[1] == 'M' && DibCodec.Probe(data[14..]) is { } bmp) return (bmp.Width, bmp.Height);
        if (DibCodec.Probe(data) is { } dib) return (dib.Width, dib.Height);
        return null;
    }

    /// <summary>Lays the images out; null with a user-facing <paramref name="error"/> when the result would be too large.</summary>
    public static DibCodec.Image? Compose(IReadOnlyList<DibCodec.Image> images, StitchDirection dir, out string? error,
        int maxSide = MaxSide, long maxPixels = MaxPixels)
    {
        error = null;
        if (images.Count == 0) { error = "There are no images to stitch."; return null; }
        bool vertical = dir == StitchDirection.Vertical;
        long w = vertical ? images.Max(i => (long)i.Width) : images.Sum(i => (long)i.Width);
        long h = vertical ? images.Sum(i => (long)i.Height) : images.Max(i => (long)i.Height);
        if (w <= 0 || h <= 0) { error = "There are no images to stitch."; return null; }
        if (w > maxSide || h > maxSide)
        {
            error = $"The stitched image would be {w} × {h} pixels. Images can be at most {maxSide} pixels wide and high; select fewer or smaller images.";
            return null;
        }
        if (w * h > maxPixels)
        {
            error = $"The stitched image would be {w * h / 1_000_000.0:0.#} megapixels; the limit is {maxPixels / 1_000_000.0:0.#} megapixels. Select fewer or smaller images.";
            return null;
        }
        var rgba = new byte[w * h * 4];
        long offset = 0;
        foreach (var img in images)
        {
            long x0 = vertical ? 0 : offset, y0 = vertical ? offset : 0;
            int row = img.Width * 4;
            for (int y = 0; y < img.Height; y++)
                Buffer.BlockCopy(img.Rgba, y * row, rgba, (int)(((y0 + y) * w + x0) * 4), row);
            offset += vertical ? img.Height : img.Width;
        }
        return new DibCodec.Image((int)w, (int)h, rgba);
    }

    /// <summary>
    /// Stitches the image clips of a selection (PNG / JPEG / … through <paramref name="decode"/>, raw DIBs through
    /// <see cref="DibCodec"/>). Non-image clips, images over the per-side limit (checked from the header, before
    /// decoding) and unreadable images are skipped and listed.
    /// </summary>
    public static StitchResult Stitch(IReadOnlyList<PasteClip> clips, StitchDirection dir, Func<byte[], DibCodec.Image?> decode,
        int maxSide = MaxSide, long maxPixels = MaxPixels)
    {
        var images = new List<DibCodec.Image>();
        var skipped = new List<string>();
        for (int n = 0; n < clips.Count; n++)
        {
            var c = clips[n];
            var data = c.Image ?? c.RawDib;
            if (data is null) { skipped.Add($"item {n + 1}: not an image"); continue; }
            if (PixelSize(data) is { } sz && (sz.W > maxSide || sz.H > maxSide || sz.W <= 0 || sz.H <= 0))
            {
                skipped.Add($"item {n + 1}: {sz.W} × {sz.H} pixels, over the {maxSide}-pixel limit");
                continue;
            }
            DibCodec.Image? img;
            try { img = c.Image is not null ? decode(data) : DibCodec.Decode(data); }
            catch (Exception) { img = null; }
            if (img is null) { skipped.Add($"item {n + 1}: the image could not be read"); continue; }
            if (img.Width > maxSide || img.Height > maxSide)
            {
                skipped.Add($"item {n + 1}: {img.Width} × {img.Height} pixels, over the {maxSide}-pixel limit");
                continue;
            }
            images.Add(img);
        }
        if (images.Count == 0)
            return new(null, 0, 0, 0, skipped, "No images to stitch. Select one or more image clips.");
        var composed = Compose(images, dir, out var error, maxSide, maxPixels);
        if (composed is null) return new(null, 0, 0, images.Count, skipped, error);
        return new(DibCodec.EncodePng(composed.Width, composed.Height, composed.Rgba), composed.Width, composed.Height, images.Count, skipped, null);
    }
}
