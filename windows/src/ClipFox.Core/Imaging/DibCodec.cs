// Packed-DIB (CF_DIB / CF_DIBV5 contents) → PNG, in managed code only, so clipboard images convert identically on any
// thread and are unit-testable without WIC. Handles BITMAPINFOHEADER / V4 / V5 headers, bottom-up and top-down rows,
// BI_RGB, BI_BITFIELDS and BI_ALPHABITFIELDS at 16/24/32 bpp, paletted 1/4/8 bpp and BI_PNG. RLE and JPEG-in-DIB return
// null (the caller may fall back to the system decoder). Every size and offset is validated before it is used.
using System.Buffers.Binary;
using System.IO.Compression;

namespace ClipFox.Core;

public static class DibCodec
{
    public const int MaxDimension = 30_000;
    public const long MaxPixels = 120_000_000;

    private const uint BI_RGB = 0, BI_BITFIELDS = 3, BI_PNG = 5, BI_ALPHABITFIELDS = 6;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// Decoded image: straight (non-premultiplied) RGBA, top-down rows.
    public sealed record Image(int Width, int Height, byte[] Rgba);

    /// DIB → PNG bytes, or null when the DIB is malformed, too large or uses an unsupported compression.
    public static byte[]? ToPng(byte[] dib)
    {
        if (EmbeddedPng(dib) is { } png) return png;
        return Decode(dib) is { } img ? EncodePng(img.Width, img.Height, img.Rgba) : null;
    }

    /// The PNG stream of a BI_PNG DIB, else null.
    private static byte[]? EmbeddedPng(byte[] dib)
    {
        if (dib.Length < 40) return null;
        uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (biSize is not (40 or 52 or 56 or 108 or 124) || BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16)) != BI_PNG) return null;
        if (dib.Length <= biSize + 8) return null;
        var rest = dib.AsSpan((int)biSize);
        return rest[..8].SequenceEqual(PngSignature) ? rest.ToArray() : null;
    }

    public static Image? Decode(byte[] dib)
    {
        try { return DecodeCore(dib); }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    private static Image? DecodeCore(byte[] dib)
    {
        if (dib.Length < 40) return null;
        var s = dib.AsSpan();
        uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(s);
        if (biSize is not (40 or 52 or 56 or 108 or 124) || biSize > dib.Length) return null;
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
        if (bpp is not (1 or 4 or 8 or 16 or 24 or 32)) return null;
        bool bitfields = compression is BI_BITFIELDS or BI_ALPHABITFIELDS;
        if (compression != BI_RGB && !bitfields) return null;           // RLE, JPEG, PNG handled elsewhere
        if (bitfields && bpp is not (16 or 32)) return null;

        // Colour masks: in the header for V2+ headers, else right after a 40-byte header for BI_BITFIELDS.
        uint rMask, gMask, bMask, aMask = 0;
        long offset = biSize;
        if (bitfields)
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
        else if (bpp == 16) { rMask = 0x7C00; gMask = 0x03E0; bMask = 0x001F; }
        else
        {
            rMask = 0x00FF0000; gMask = 0x0000FF00; bMask = 0x000000FF;
            // A V4/V5 header can declare an alpha channel for 32-bpp BI_RGB data.
            if (bpp == 32 && biSize >= 56) aMask = BinaryPrimitives.ReadUInt32LittleEndian(s[52..]);
        }

        // Colour table: required for <= 8 bpp, optional (and skipped) for higher depths.
        long paletteEntries = clrUsed != 0 ? clrUsed : bpp <= 8 ? 1L << bpp : 0;
        if (paletteEntries > (bpp <= 8 ? 1L << bpp : 256)) return null;
        long paletteOffset = offset;
        offset += paletteEntries * 4;
        long stride = ((long)width * bpp + 31) / 32 * 4;
        if (offset > dib.Length || offset + stride * h > dib.Length) return null;

        var rgba = new byte[(long)width * h * 4];
        var (rs, rb) = MaskShift(rMask);
        var (gs, gb) = MaskShift(gMask);
        var (bs, bb) = MaskShift(bMask);
        var (as_, ab) = MaskShift(aMask);
        bool anyAlpha = false;
        for (int y = 0; y < h; y++)
        {
            int srcRow = topDown ? y : h - 1 - y;
            var row = s.Slice((int)(offset + srcRow * stride), (int)stride);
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
