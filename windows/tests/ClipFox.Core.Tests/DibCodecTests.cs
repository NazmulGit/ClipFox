using System.Buffers.Binary;
using System.IO.Compression;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

public class DibCodecTests
{
    /// Builds a packed DIB. `pixels` are top-down BGRA; rows are written in the requested order and depth.
    private static byte[] Dib(int w, int h, byte[] bgra, int bpp = 32, bool topDown = false, int headerSize = 40,
        uint compression = 0, uint[]? masks = null)
    {
        int stride = (w * bpp + 31) / 32 * 4;
        int maskBytes = headerSize == 40 && masks is not null ? masks.Length * 4 : 0;
        var dib = new byte[headerSize + maskBytes + stride * h];
        var s = dib.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], w);
        BinaryPrimitives.WriteInt32LittleEndian(s[8..], topDown ? -h : h);
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..], (ushort)bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], compression);
        if (masks is not null)
            for (int i = 0; i < masks.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(s[(40 + i * 4)..], masks[i]);
        int bits = headerSize + maskBytes;
        for (int y = 0; y < h; y++)
        {
            int dst = bits + (topDown ? y : h - 1 - y) * stride;
            for (int x = 0; x < w; x++)
            {
                int si = (y * w + x) * 4;
                if (bpp == 32) Buffer.BlockCopy(bgra, si, dib, dst + x * 4, 4);
                else if (bpp == 24) Buffer.BlockCopy(bgra, si, dib, dst + x * 3, 3);
                else if (bpp == 16)
                {
                    // RGB 565
                    ushort v = (ushort)(((bgra[si + 2] >> 3) << 11) | ((bgra[si + 1] >> 2) << 5) | (bgra[si] >> 3));
                    BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(dst + x * 2), v);
                }
            }
        }
        return dib;
    }

    /// Minimal decoder for the PNGs DibCodec writes (8-bit RGBA, filter 0).
    private static (int W, int H, byte[] Rgba) ReadPng(byte[] png)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        int pos = 8, w = 0, h = 0;
        using var idat = new MemoryStream();
        while (pos < png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, len);
            uint crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + len));
            Assert.Equal(Crc32.Checksum(data, Crc32.Checksum(png.AsSpan(pos + 4, 4))), crc);
            if (type == "IHDR") { w = BinaryPrimitives.ReadInt32BigEndian(data); h = BinaryPrimitives.ReadInt32BigEndian(data[4..]); Assert.Equal(8, data[8]); Assert.Equal(6, data[9]); }
            if (type == "IDAT") idat.Write(data);
            pos += 12 + len;
        }
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var r = raw.ToArray();
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            Assert.Equal(0, r[y * (w * 4 + 1)]);
            Buffer.BlockCopy(r, y * (w * 4 + 1) + 1, rgba, y * w * 4, w * 4);
        }
        return (w, h, rgba);
    }

    // 2 × 2, top-down BGRA: red, green / blue, half-transparent white
    private static readonly byte[] Sample = [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 255, 255, 255, 128];
    private static readonly byte[] SampleRgba = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 128];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decodes24BitBottomUpAndTopDown(bool topDown)
    {
        var (w, h, rgba) = ReadPng(DibCodec.ToPng(Dib(2, 2, Sample, bpp: 24, topDown: topDown))!);
        Assert.Equal((2, 2), (w, h));
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255 }, rgba);
    }

    [Fact]
    public void Bi_Rgb32IsOpaque()
    {
        var img = DibCodec.Decode(Dib(2, 2, Sample))!;
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal(255, img.Rgba[i * 4 + 3]));
    }

    [Fact]
    public void V5BitfieldsKeepsAlphaTopDown()
    {
        // BITMAPV5HEADER, BI_BITFIELDS with an alpha mask, top-down: what screenshot tools put in CF_DIBV5.
        var dib = Dib(2, 2, Sample, topDown: true, headerSize: 124, compression: 3);
        var s = dib.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..], 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(s[44..], 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(s[48..], 0x000000FF);
        BinaryPrimitives.WriteUInt32LittleEndian(s[52..], 0xFF000000);
        var (_, _, rgba) = ReadPng(DibCodec.ToPng(dib)!);
        Assert.Equal(SampleRgba, rgba);
    }

    [Fact]
    public void AllZeroAlphaMeansOpaque()
    {
        var zeroAlpha = Sample.ToArray();
        for (int i = 3; i < zeroAlpha.Length; i += 4) zeroAlpha[i] = 0;
        var dib = Dib(2, 2, zeroAlpha, compression: 6, masks: [0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000]);
        var img = DibCodec.Decode(dib)!;
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal(255, img.Rgba[i * 4 + 3]));
        Assert.Equal(255, img.Rgba[0]);
    }

    [Fact]
    public void Bitfields565AfterInfoHeader()
    {
        var img = DibCodec.Decode(Dib(2, 2, Sample, bpp: 16, compression: 3, masks: [0xF800, 0x07E0, 0x001F]))!;
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, img.Rgba[..4]);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, img.Rgba[4..8]);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, img.Rgba[8..12]);
    }

    [Fact]
    public void PalettedOneBit()
    {
        // 3 × 1, 1 bpp, palette black / white, pixels 1 0 1.
        var dib = new byte[40 + 8 + 4];
        var s = dib.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, 40);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], 3);
        BinaryPrimitives.WriteInt32LittleEndian(s[8..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..], 1);
        dib[44] = dib[45] = dib[46] = 255;            // palette[1] = white
        dib[48] = 0b1010_0000;
        var img = DibCodec.Decode(dib)!;
        Assert.Equal(new byte[] { 255, 255, 255, 255, 0, 0, 0, 255, 255, 255, 255, 255 }, img.Rgba);
    }

    [Fact]
    public void EmbeddedPngIsReturnedAsIs()
    {
        var png = DibCodec.EncodePng(1, 1, [1, 2, 3, 4]);
        var dib = new byte[40 + png.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), 5);
        png.CopyTo(dib, 40);
        Assert.Equal(png, DibCodec.ToPng(dib));
    }

    [Fact]
    public void RejectsMalformedAndOversized()
    {
        Assert.Null(DibCodec.ToPng(new byte[60]));
        Assert.Null(DibCodec.ToPng(Dib(2, 2, Sample)[..50]));                       // truncated bits
        var huge = Dib(2, 2, Sample);
        BinaryPrimitives.WriteInt32LittleEndian(huge.AsSpan(4), 40_000);             // width over the cap
        Assert.Null(DibCodec.ToPng(huge));
        var rle = Dib(2, 2, Sample, bpp: 24, compression: 1);
        Assert.Null(DibCodec.ToPng(rle));                                            // RLE: left to the system decoder
        var minHeight = Dib(2, 2, Sample);
        BinaryPrimitives.WriteInt32LittleEndian(minHeight.AsSpan(8), int.MinValue);
        Assert.Null(DibCodec.ToPng(minHeight));
    }
}
