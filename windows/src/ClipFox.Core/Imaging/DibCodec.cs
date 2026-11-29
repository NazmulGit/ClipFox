// Packed-DIB (CF_DIB / CF_DIBV5 contents) → PNG, in managed code only, so clipboard images convert identically on any
// thread and are unit-testable without WIC or GDI+. Handles BITMAPINFOHEADER / V4 / V5 headers, bottom-up and top-down
// rows, BI_RGB at 1/4/8/16/24/32 bpp (with colour tables), BI_BITFIELDS and BI_ALPHABITFIELDS at 16/32 bpp (masks after a
// 40-byte header, as Qt/Lightshot write them, or inside a V4/V5 header), biSizeImage = 0, padded or short last rows,
// V5 colour profiles placed before or after the pixels, and BI_PNG. RLE, JPEG-in-DIB and OS/2 headers return null from
// Decode (the caller falls back to the system decoders, which can use Probe's layout). Every size and offset is
// validated before it is used.
using System.Buffers.Binary;
using System.IO.Compression;

namespace ClipFox.Core;

public static class DibCodec
{
    public const int MaxDimension = 30_000;
    public const long MaxPixels = 120_000_000;

    public const uint BI_RGB = 0, BI_RLE8 = 1, BI_RLE4 = 2, BI_BITFIELDS = 3, BI_JPEG = 4, BI_PNG = 5, BI_ALPHABITFIELDS = 6;
    private const uint ProfileEmbedded = 0x4D424544;  // 'MBED'
    private const uint ProfileLinked = 0x4C494E4B;    // 'LINK'
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// Decoded image: straight (non-premultiplied) RGBA, top-down rows.
    public sealed record Image(int Width, int Height, byte[] Rgba);

    /// <summary>
    /// Layout of a packed DIB. <see cref="BitsOffset"/> is where the pixels start (after header, masks, colour table and
    /// a profile placed before the bits); <see cref="ManagedDecodable"/> is true when <see cref="Decode"/> can decode it.
    /// </summary>
    public sealed record DibInfo(int Width, int Height, bool TopDown, uint HeaderSize, int BitCount, uint Compression,
        long BitsOffset, long Stride, long PaletteOffset, long PaletteEntries, uint RMask, uint GMask, uint BMask, uint AMask,
        bool ManagedDecodable)
    {
        public string CompressionName => Compression switch
        {
            BI_RGB => "BI_RGB", BI_RLE8 => "BI_RLE8", BI_RLE4 => "BI_RLE4", BI_BITFIELDS => "BI_BITFIELDS", BI_JPEG => "BI_JPEG",
            BI_PNG => "BI_PNG", BI_ALPHABITFIELDS => "BI_ALPHABITFIELDS", _ => $"compression {Compression}",
        };

        /// Short layout summary for diagnostics (never pixel data).
        public string Summary => $"{Width}×{Height} {BitCount}-bpp {CompressionName}, {HeaderSize}-byte header{(TopDown ? ", top-down" : "")}";
    }

    /// DIB → PNG bytes, or null when the DIB is malformed, too large or uses an unsupported compression.
    public static byte[]? ToPng(byte[] dib)
    {
        if (EmbeddedPng(dib) is { } png) return png;
        return Decode(dib) is { } img ? EncodePng(img.Width, img.Height, img.Rgba) : null;
    }

    /// <summary>Width and height from any DIB header (BITMAPCOREHEADER included), leniently: for descriptions of
    /// images that no decoder could read. Null when the header is not even plausible.</summary>
    public static (int W, int H)? HeaderSize(byte[] dib)
    {
        if (dib is null || dib.Length < 12) return null;
        uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        int w, h;
        if (biSize == 12)
        {
            w = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(4));
            h = BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(6));
        }
        else if (biSize >= 40 && biSize <= 1024 && dib.Length >= 16)
        {
            w = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4));
            h = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8));
            if (h == int.MinValue) return null;
        }
        else return null;
        h = Math.Abs(h);
        if (w <= 0 || h <= 0 || w > MaxDimension || h > MaxDimension) return null;
        return (w, h);
    }

    /// <summary>Validates the header and computes the layout. Null when the header is invalid or the image too large.
    /// For BI_RGB / BI_BITFIELDS the pixel rows must fit in the buffer (the last row may lack its padding).</summary>
    public static DibInfo? Probe(byte[] dib)
    {
        try { return ProbeCore(dib); }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    private static DibInfo? ProbeCore(byte[] dib)
    {
        if (dib is null || dib.Length < 12) return null;
        var s = dib.AsSpan();
        uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(s);

        if (biSize == 12)
        {
            // OS/2 BITMAPCOREHEADER: 16-bit sizes, RGBTRIPLE colour table. Left to the system decoders.
            int cw = BinaryPrimitives.ReadUInt16LittleEndian(s[4..]);
            int ch = BinaryPrimitives.ReadInt16LittleEndian(s[6..]);
            ushort cbpp = BinaryPrimitives.ReadUInt16LittleEndian(s[10..]);
            int cah = Math.Abs(ch);
            if (cw <= 0 || cah <= 0 || cbpp is not (1 or 4 or 8 or 24)) return null;
            long cpal = cbpp <= 8 ? 1L << cbpp : 0;
            long cstride = ((long)cw * cbpp + 31) / 32 * 4;
            return new DibInfo(cw, cah, ch < 0, 12, cbpp, BI_RGB, 12 + cpal * 3, cstride, 12, cpal, 0, 0, 0, 0, ManagedDecodable: false);
        }

        if (biSize is not (40 or 52 or 56 or 64 or 108 or 124) || biSize > dib.Length) return null;
        int width = BinaryPrimitives.ReadInt32LittleEndian(s[4..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
        ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(s[12..]);
        ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(s[14..]);
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
        uint clrUsed = BinaryPrimitives.ReadUInt32LittleEndian(s[32..]);
        if (height == int.MinValue) return null;
        bool topDown = height < 0;
        int h = Math.Abs(height);
        if (planes != 1 || width <= 0 || h <= 0 || width > MaxDimension || h > MaxDimension || (long)width * h > MaxPixels) return null;
        if (bpp is not (0 or 1 or 4 or 8 or 16 or 24 or 32)) return null;
        bool bitfields = compression is BI_BITFIELDS or BI_ALPHABITFIELDS;
        bool os2v2 = biSize == 64;   // OS/2 BITMAPINFOHEADER2: its compression codes differ; system decoders only

        // Colour masks: inside a V2+ header, or right after a 40-byte header (3 DWORDs; 4 for BI_ALPHABITFIELDS).
        uint rMask = 0, gMask = 0, bMask = 0, aMask = 0;
        long offset = biSize;
        if (bitfields && !os2v2)
        {
            if (biSize >= 52)
            {
                rMask = BinaryPrimitives.ReadUInt32LittleEndian(s[40..]);
                gMask = BinaryPrimitives.ReadUInt32LittleEndian(s[44..]);
                bMask = BinaryPrimitives.ReadUInt32LittleEndian(s[48..]);
                if (biSize >= 56) aMask = BinaryPrimitives.ReadUInt32LittleEndian(s[52..]);
            }
            else
            {
                int n = compression == BI_ALPHABITFIELDS ? 4 : 3;
                if (dib.Length < 40 + n * 4) return null;
                rMask = BinaryPrimitives.ReadUInt32LittleEndian(s[40..]);
                gMask = BinaryPrimitives.ReadUInt32LittleEndian(s[44..]);
                bMask = BinaryPrimitives.ReadUInt32LittleEndian(s[48..]);
                if (n == 4) aMask = BinaryPrimitives.ReadUInt32LittleEndian(s[52..]);
                offset += n * 4;
            }
        }
        if (!bitfields || (rMask | gMask | bMask) == 0)
        {
            // BI_RGB defaults (also used when a writer declares BI_BITFIELDS but leaves every colour mask 0).
            if (bpp == 16) { rMask = 0x7C00; gMask = 0x03E0; bMask = 0x001F; }
            else { rMask = 0x00FF0000; gMask = 0x0000FF00; bMask = 0x000000FF; }
            // A V4/V5 header can declare an alpha channel for 32-bpp BI_RGB data.
            if (!bitfields && bpp == 32 && biSize >= 56 && !os2v2) aMask = BinaryPrimitives.ReadUInt32LittleEndian(s[52..]);
        }

        // Colour table: required for <= 8 bpp, optional for higher depths (it still sits before the bits).
        long paletteEntries = clrUsed != 0 ? clrUsed : bpp is > 0 and <= 8 ? 1L << bpp : 0;
        if (paletteEntries > 65_536) return null;
        long paletteOffset = offset;
        offset += paletteEntries * 4;

        // A V5 profile placed between the colour table and the bits (the spec allows it; most writers put it last).
        if (biSize >= 124)
        {
            uint csType = BinaryPrimitives.ReadUInt32LittleEndian(s[56..]);
            uint profileData = BinaryPrimitives.ReadUInt32LittleEndian(s[112..]);
            uint profileSize = BinaryPrimitives.ReadUInt32LittleEndian(s[116..]);
            if (csType is ProfileEmbedded or ProfileLinked && profileSize > 0 && profileData == offset && offset + profileSize <= dib.Length)
                offset += profileSize;
        }

        long stride = ((long)width * bpp + 31) / 32 * 4;
        bool managedCompression = !os2v2 && bpp != 0 && (compression == BI_RGB || (bitfields && bpp is 16 or 32));
        if (!managedCompression)
            return new DibInfo(width, h, topDown, biSize, bpp, compression, offset, stride, paletteOffset, paletteEntries,
                rMask, gMask, bMask, aMask, ManagedDecodable: false);

        long rowBytes = ((long)width * bpp + 7) / 8;
        long Needed(long start) => start + stride * (h - 1) + rowBytes;
        if (Needed(offset) > dib.Length && bpp > 8 && paletteEntries > 0)
        {
            // An optional colour table that isn't really there (biClrUsed set by mistake).
            offset -= paletteEntries * 4;
            paletteEntries = 0;
        }
        if (bitfields && biSize >= 52 && offset + 12 + stride * h <= dib.Length
            && BinaryPrimitives.ReadUInt32LittleEndian(s[(int)offset..]) == rMask
            && BinaryPrimitives.ReadUInt32LittleEndian(s[(int)(offset + 4)..]) == gMask
            && BinaryPrimitives.ReadUInt32LittleEndian(s[(int)(offset + 8)..]) == bMask)
        {
            // Some writers repeat the masks after a V4/V5 header, as if it were a 40-byte one.
            offset += 12;
            if (compression == BI_ALPHABITFIELDS && offset + 4 + stride * h <= dib.Length
                && BinaryPrimitives.ReadUInt32LittleEndian(s[(int)offset..]) == aMask) offset += 4;
        }
        if (offset > dib.Length || Needed(offset) > dib.Length) return null;
        return new DibInfo(width, h, topDown, biSize, bpp, compression, offset, stride, paletteOffset, paletteEntries,
            rMask, gMask, bMask, aMask, ManagedDecodable: true);
    }

    /// The PNG stream of a BI_PNG DIB, else null.
    private static byte[]? EmbeddedPng(byte[] dib)
    {
        if (dib is null || dib.Length < 40) return null;
        uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (biSize is not (40 or 52 or 56 or 108 or 124) || BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16)) != BI_PNG) return null;
        if (dib.Length <= biSize + 8) return null;
        var rest = dib.AsSpan((int)biSize);
        return rest[..8].SequenceEqual(PngSignature) ? ImageSniff.TrimPng(rest.ToArray()) ?? rest.ToArray() : null;
    }

    /// <summary>The DIB as a .bmp file (BITMAPFILEHEADER + DIB), for the system decoders (GDI+, WIC). Null when the
    /// header can't be parsed.</summary>
    public static byte[]? WithFileHeader(byte[] dib)
    {
        var info = Probe(dib);
        if (info is null || dib.Length > int.MaxValue - 14) return null;
        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2), (uint)bmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10), (uint)(14 + info.BitsOffset));
        Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
        return bmp;
    }

    public static Image? Decode(byte[] dib)
    {
        try { return DecodeCore(dib); }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    private static Image? DecodeCore(byte[] dib)
    {
        var info = ProbeCore(dib);
        if (info is not { ManagedDecodable: true }) return null;
        var s = dib.AsSpan();
        int width = info.Width, h = info.Height, bpp = info.BitCount;
        long offset = info.BitsOffset, stride = info.Stride, paletteOffset = info.PaletteOffset, paletteEntries = info.PaletteEntries;
        uint rMask = info.RMask, gMask = info.GMask, bMask = info.BMask, aMask = info.AMask;

        var rgba = new byte[(long)width * h * 4];
        var (rs, rb) = MaskShift(rMask);
        var (gs, gb) = MaskShift(gMask);
        var (bs, bb) = MaskShift(bMask);
        var (as_, ab) = MaskShift(aMask);
        bool anyAlpha = false;
        for (int y = 0; y < h; y++)
        {
            int srcRow = info.TopDown ? y : h - 1 - y;
            long start = offset + srcRow * stride;
            var row = s.Slice((int)start, (int)Math.Min(stride, dib.Length - start));   // the last row may lack padding
            int o = y * width * 4;
            for (int x = 0; x < width; x++, o += 4)
            {
                switch (bpp)
                {
                    case 32 or 16:
                    {
                        uint px = bpp == 32 ? BinaryPrimitives.ReadUInt32LittleEndian(row[(x * 4)..]) : BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 2)..]);
                        rgba[o] = Channel(px, rMask, rs, rb);
                        rgba[o + 1] = Channel(px, gMask, gs, gb);
                        rgba[o + 2] = Channel(px, bMask, bs, bb);
                        if (aMask != 0)
                        {
                            rgba[o + 3] = Channel(px, aMask, as_, ab);
                            anyAlpha |= rgba[o + 3] != 0;
                        }
                        else rgba[o + 3] = 255;
                        break;
                    }
                    case 24:
                        rgba[o] = row[x * 3 + 2];
                        rgba[o + 1] = row[x * 3 + 1];
                        rgba[o + 2] = row[x * 3];
                        rgba[o + 3] = 255;
                        break;
                    default:
                    {
                        int bitIndex = x * bpp;
                        int index = (row[bitIndex >> 3] >> (8 - bpp - (bitIndex & 7))) & ((1 << bpp) - 1);
                        if (index >= paletteEntries) index = 0;
                        if (paletteEntries == 0) { rgba[o] = rgba[o + 1] = rgba[o + 2] = 0; rgba[o + 3] = 255; break; }
                        var p = s.Slice((int)(paletteOffset + index * 4L), 4);
                        rgba[o] = p[2];
                        rgba[o + 1] = p[1];
                        rgba[o + 2] = p[0];
                        rgba[o + 3] = 255;
                        break;
                    }
                }
            }
        }
        // Many apps declare an alpha mask but leave every alpha byte 0: that is an opaque image, not an invisible one.
        if (aMask != 0 && !anyAlpha)
            for (long i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        return new Image(width, h, rgba);
    }

    private static (int Shift, int Bits) MaskShift(uint mask)
    {
        if (mask == 0) return (0, 0);
        int shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        int bits = System.Numerics.BitOperations.PopCount(mask >> shift);
        return (shift, bits);
    }

    private static byte Channel(uint px, uint mask, int shift, int bits)
    {
        if (mask == 0 || bits == 0) return 0;
        uint v = (px & mask) >> shift;
        if (bits == 8) return (byte)v;
        if (bits > 8) return (byte)(v >> (bits - 8));
        uint max = (1u << bits) - 1;
        return (byte)((v * 255 + max / 2) / max);
    }

    // MARK: minimal PNG encoder (8-bit RGBA, filter 0 per row, zlib)

    public static byte[] EncodePng(int width, int height, byte[] rgba)
    {
        if (width <= 0 || height <= 0 || rgba.LongLength != (long)width * height * 4) throw new ArgumentException("bad image size");
        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
        {
            int stride = width * 4;
            for (int y = 0; y < height; y++)
            {
                z.WriteByte(0);
                z.Write(rgba, y * stride, stride);
            }
        }
        using var png = new MemoryStream();
        png.Write(PngSignature);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;   // bit depth
        ihdr[9] = 6;   // colour type RGBA
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", idat.GetBuffer().AsSpan(0, (int)idat.Length));
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(head, data.Length);
        for (int i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
        s.Write(head);
        s.Write(data);
        uint crc = Crc32.Checksum(head[4..]);
        crc = Crc32.Checksum(data, crc);
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        s.Write(tail);
    }
}
