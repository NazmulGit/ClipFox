// Cheap, allocation-free checks on encoded image bytes taken from the clipboard (PNG / JPEG), so the capture path can
// tell a valid PNG from a truncated or padded one before storing it.
using System.Buffers.Binary;

namespace ClipFox.Core;

public static class ImageSniff
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsPng(ReadOnlySpan<byte> data) => data.Length > 24 && data[..8].SequenceEqual(PngSignature);

    public static bool IsJpeg(ReadOnlySpan<byte> data) => data.Length > 4 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    /// "GIF87a" / "GIF89a" signature.
    public static bool IsGif(ReadOnlySpan<byte> data) =>
        data.Length > 13 && data[..4].SequenceEqual("GIF8"u8) && data[4] is (byte)'7' or (byte)'9' && data[5] == (byte)'a';

    /// Little-endian "II*\0" or big-endian "MM\0*" TIFF header.
    public static bool IsTiff(ReadOnlySpan<byte> data) =>
        data.Length > 8 && (data[..4].SequenceEqual("II*\0"u8) || data[..4].SequenceEqual("MM\0*"u8));

    /// Width/height from the IHDR chunk, or null when the header is not a plausible PNG (or exceeds the DIB caps).
    public static (int W, int H)? PngSize(ReadOnlySpan<byte> data)
    {
        if (!IsPng(data)) return null;
        if (!data.Slice(12, 4).SequenceEqual("IHDR"u8)) return null;
        int w = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
        if (w <= 0 || h <= 0 || w > DibCodec.MaxDimension || h > DibCodec.MaxDimension || (long)w * h > DibCodec.MaxPixels) return null;
        return (w, h);
    }

    /// <summary>
    /// Walks the PNG chunk list and returns the bytes up to and including IEND: clipboard memory (GlobalSize) and
    /// IStream-backed copies are often padded with zeros after the image. Returns the input itself when nothing follows
    /// IEND, and null when the chunk structure is broken (truncated data, no IDAT, no IEND).
    /// </summary>
    public static byte[]? TrimPng(byte[] data)
    {
        if (data is null || PngSize(data) is null) return null;
        long pos = 8;
        bool idat = false;
        for (int guard = 0; guard < 1_000_000; guard++)
        {
            if (pos + 12 > data.Length) return null;
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)pos));
            if (len > int.MaxValue || pos + 12 + len > data.Length) return null;
            var type = data.AsSpan((int)pos + 4, 4);
            pos += 12 + len;
            if (type.SequenceEqual("IDAT"u8)) idat = true;
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!idat) return null;
                return pos == data.Length ? data : data[..(int)pos];
            }
        }
        return null;
    }
}
