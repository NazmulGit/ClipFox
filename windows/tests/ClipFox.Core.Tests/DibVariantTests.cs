using System.Buffers.Binary;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// Every CF_DIB / CF_DIBV5 layout real Windows apps put on the clipboard, in particular Qt (Lightshot): a 40-byte
/// BITMAPINFOHEADER with BI_BITFIELDS whose three colour masks FOLLOW the header and precede the pixels.
/// </summary>
public class DibVariantTests
{
    private const uint MBED = 0x4D424544, sRGB = 0x73524742;

    /// <summary>Builds a packed DIB. <paramref name="pixel"/>(x, y) gives the raw pixel value (top-down coordinates):
    /// a DWORD for 32 bpp, 0x00RRGGBB for 24 bpp, a WORD for 16 bpp, a palette index for 1/4/8 bpp.</summary>
    private static byte[] Build(int w, int h, int bpp, Func<int, int, uint> pixel, bool topDown = false, int headerSize = 40,
        uint compression = 0, uint[]? masksAfterHeader = null, uint[]? headerMasks = null, uint[]? palette = null,
        uint clrUsed = 0, byte[]? profile = null, bool profileBeforeBits = false, bool shortLastRow = false,
        uint sizeImage = 0, uint csType = 0, uint[]? repeatMasksAfterHeader = null)
    {
        int stride = (w * bpp + 31) / 32 * 4;
        int rowBytes = (w * bpp + 7) / 8;
        int maskBytes = (masksAfterHeader?.Length ?? 0) * 4 + (repeatMasksAfterHeader?.Length ?? 0) * 4;
        int paletteBytes = (palette?.Length ?? 0) * 4;
        int bitsOffset = headerSize + maskBytes + paletteBytes + (profileBeforeBits ? profile!.Length : 0);
        int pixelBytes = stride * h - (shortLastRow ? stride - rowBytes : 0);
        int profileAfter = profile is not null && !profileBeforeBits ? profile.Length : 0;
        var dib = new byte[bitsOffset + pixelBytes + profileAfter];
        var s = dib.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], w);
        BinaryPrimitives.WriteInt32LittleEndian(s[8..], topDown ? -h : h);
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..], (ushort)bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], compression);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..], sizeImage);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..], 3780);
        BinaryPrimitives.WriteInt32LittleEndian(s[28..], 3780);
        BinaryPrimitives.WriteUInt32LittleEndian(s[32..], clrUsed);
        if (headerMasks is not null)
            for (int i = 0; i < headerMasks.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(s[(40 + i * 4)..], headerMasks[i]);
        if (headerSize >= 108) BinaryPrimitives.WriteUInt32LittleEndian(s[56..], csType);
        int pos = headerSize;
        foreach (var m in (masksAfterHeader ?? []).Concat(repeatMasksAfterHeader ?? []))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[pos..], m);
            pos += 4;
        }
        foreach (var c in palette ?? [])
        {
            dib[pos] = (byte)c; dib[pos + 1] = (byte)(c >> 8); dib[pos + 2] = (byte)(c >> 16);
            pos += 4;
        }
        if (profile is not null)
        {
            int at = profileBeforeBits ? pos : bitsOffset + pixelBytes;
            profile.CopyTo(dib, at);
            if (headerSize >= 124)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(s[112..], (uint)at);
                BinaryPrimitives.WriteUInt32LittleEndian(s[116..], (uint)profile.Length);
            }
        }
        for (int y = 0; y < h; y++)
        {
            int row = bitsOffset + (topDown ? y : h - 1 - y) * stride;
            for (int x = 0; x < w; x++)
            {
                uint v = pixel(x, y);
                switch (bpp)
                {
                    case 32: BinaryPrimitives.WriteUInt32LittleEndian(s[(row + x * 4)..], v); break;
                    case 24: dib[row + x * 3] = (byte)v; dib[row + x * 3 + 1] = (byte)(v >> 8); dib[row + x * 3 + 2] = (byte)(v >> 16); break;
                    case 16: BinaryPrimitives.WriteUInt16LittleEndian(s[(row + x * 2)..], (ushort)v); break;
                    default:
                    {
                        int bit = x * bpp;
                        dib[row + (bit >> 3)] |= (byte)(v << (8 - bpp - (bit & 7)));
                        break;
                    }
                }
            }
        }
        return dib;
    }

    private static void AssertPixel(DibCodec.Image img, int x, int y, byte r, byte g, byte b, byte a = 255)
    {
        int o = (y * img.Width + x) * 4;
        Assert.Equal(new[] { r, g, b, a }, img.Rgba[o..(o + 4)]);
    }

    // 3 × 2 test image, top-down: row 0 = red, green, blue; row 1 = white, black, orange (0xFF8000).
    private static readonly uint[,] Rgb = { { 0xFF0000, 0x00FF00, 0x0000FF }, { 0xFFFFFF, 0x000000, 0xFF8000 } };

    private static void AssertRgbImage(DibCodec.Image? img, byte alpha = 255)
    {
        Assert.NotNull(img);
        Assert.Equal((3, 2), (img!.Width, img.Height));
        AssertPixel(img, 0, 0, 255, 0, 0, alpha);
        AssertPixel(img, 1, 0, 0, 255, 0, alpha);
        AssertPixel(img, 2, 0, 0, 0, 255, alpha);
        AssertPixel(img, 0, 1, 255, 255, 255, alpha);
        AssertPixel(img, 1, 1, 0, 0, 0, alpha);
        AssertPixel(img, 2, 1, 255, 128, 0, alpha);
    }

    private static readonly uint[] Masks888 = [0x00FF0000, 0x0000FF00, 0x000000FF];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QtBitfieldsMasksFollowA40ByteHeader(bool topDown)
    {
        // Lightshot / Qt: biSize = 40, BI_BITFIELDS, three DWORD masks after the header, biSizeImage = 0, alpha byte 0.
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x], topDown: topDown, compression: DibCodec.BI_BITFIELDS, masksAfterHeader: Masks888);
        var info = DibCodec.Probe(dib)!;
        Assert.True(info.ManagedDecodable);
        Assert.Equal(52, info.BitsOffset);
        AssertRgbImage(DibCodec.Decode(dib));
        Assert.NotNull(DibCodec.ToPng(dib));
    }

    [Fact]
    public void QtBitfieldsWithNonStandardMaskOrder()
    {
        // Masks in RGBA byte order (R lowest): the decoder must honour the masks, not assume BGRA.
        var dib = Build(3, 2, 32, (x, y) =>
        {
            uint c = Rgb[y, x];
            return ((c >> 16) & 0xFF) | (c & 0xFF00) | ((c & 0xFF) << 16);
        }, compression: DibCodec.BI_BITFIELDS, masksAfterHeader: [0x000000FF, 0x0000FF00, 0x00FF0000]);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void AlphaBitfieldsFourMasksAfterHeaderKeepAlpha()
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x] | 0x80000000, compression: DibCodec.BI_ALPHABITFIELDS,
            masksAfterHeader: [.. Masks888, 0xFF000000]);
        Assert.Equal(56, DibCodec.Probe(dib)!.BitsOffset);
        AssertRgbImage(DibCodec.Decode(dib), alpha: 128);
    }

    [Fact]
    public void V5WithProfileDataAfterThePixels()
    {
        var profile = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x] | 0xFF000000, headerSize: 124, compression: DibCodec.BI_BITFIELDS,
            headerMasks: [.. Masks888, 0xFF000000], profile: profile, csType: MBED);
        Assert.Equal(124, DibCodec.Probe(dib)!.BitsOffset);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void V5WithProfileDataBeforeThePixels()
    {
        var profile = Enumerable.Repeat((byte)0xAB, 128).ToArray();
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x] | 0xFF000000, headerSize: 124, compression: DibCodec.BI_BITFIELDS,
            headerMasks: [.. Masks888, 0xFF000000], profile: profile, profileBeforeBits: true, csType: MBED);
        Assert.Equal(124 + 128, DibCodec.Probe(dib)!.BitsOffset);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void V5WithMasksRepeatedAfterTheHeader()
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x], headerSize: 124, compression: DibCodec.BI_BITFIELDS,
            headerMasks: Masks888, repeatMasksAfterHeader: Masks888, csType: sRGB);
        Assert.Equal(136, DibCodec.Probe(dib)!.BitsOffset);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void V5AllZeroAlphaIsOpaque(bool topDown)
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x], topDown: topDown, headerSize: 124, compression: DibCodec.BI_BITFIELDS,
            headerMasks: [.. Masks888, 0xFF000000], csType: sRGB);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void V5Bi_Rgb32KeepsDeclaredAlpha()
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x] | 0x40000000, headerSize: 124, compression: DibCodec.BI_RGB,
            headerMasks: [0, 0, 0, 0xFF000000], csType: sRGB);
        AssertRgbImage(DibCodec.Decode(dib), alpha: 0x40);
    }

    [Fact]
    public void V4HeaderBitfields()
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x], headerSize: 108, compression: DibCodec.BI_BITFIELDS,
            headerMasks: [.. Masks888, 0], csType: sRGB);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bi_Rgb32AlphaByteIgnored(bool topDown)
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x] | 0x12000000, topDown: topDown);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bi_Rgb24WithPaddedRows(bool topDown)
    {
        // Width 3 × 3 bytes = 9, padded to a 12-byte stride.
        var dib = Build(3, 2, 24, (x, y) => Rgb[y, x], topDown: topDown);
        Assert.Equal(12, DibCodec.Probe(dib)!.Stride);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void LastRowWithoutPaddingIsAccepted()
    {
        var dib = Build(3, 2, 24, (x, y) => Rgb[y, x], topDown: true, shortLastRow: true);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void SizeImageIsIgnored()
    {
        Assert.NotNull(DibCodec.Decode(Build(3, 2, 24, (x, y) => Rgb[y, x], sizeImage: 0)));
        AssertRgbImage(DibCodec.Decode(Build(3, 2, 24, (x, y) => Rgb[y, x], sizeImage: 999_999)));
    }

    private static readonly uint[] Palette = [0xFF0000, 0x00FF00, 0x0000FF, 0xFFFFFF, 0x000000, 0xFF8000];
    private static readonly uint[,] Indexes = { { 0, 1, 2 }, { 3, 4, 5 } };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EightBitPalette(bool topDown)
    {
        var pal = Palette.Concat(Enumerable.Repeat(0x123456u, 250)).ToArray();
        var dib = Build(3, 2, 8, (x, y) => Indexes[y, x], topDown: topDown, palette: pal);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void EightBitPaletteWithClrUsed()
    {
        var dib = Build(3, 2, 8, (x, y) => Indexes[y, x], palette: Palette, clrUsed: (uint)Palette.Length);
        Assert.Equal(40 + 6 * 4, DibCodec.Probe(dib)!.BitsOffset);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void FourBitPalette()
    {
        var pal = Palette.Concat(Enumerable.Repeat(0u, 10)).ToArray();
        AssertRgbImage(DibCodec.Decode(Build(3, 2, 4, (x, y) => Indexes[y, x], palette: pal)));
    }

    [Fact]
    public void OneBitPaletteTopDown()
    {
        var dib = Build(3, 1, 1, (x, _) => (uint)(x % 2), topDown: true, palette: [0x000000, 0xFFFFFF]);
        var img = DibCodec.Decode(dib)!;
        AssertPixel(img, 0, 0, 0, 0, 0);
        AssertPixel(img, 1, 0, 255, 255, 255);
        AssertPixel(img, 2, 0, 0, 0, 0);
    }

    private static uint To565(uint c) => (((c >> 16) & 0xFF) >> 3 << 11) | (((c >> 8) & 0xFF) >> 2 << 5) | ((c & 0xFF) >> 3);
    private static uint To555(uint c) => (((c >> 16) & 0xFF) >> 3 << 10) | (((c >> 8) & 0xFF) >> 3 << 5) | ((c & 0xFF) >> 3);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SixteenBit565Bitfields(bool topDown)
    {
        var dib = Build(3, 2, 16, (x, y) => To565(Rgb[y, x]), topDown: topDown, compression: DibCodec.BI_BITFIELDS,
            masksAfterHeader: [0xF800, 0x07E0, 0x001F]);
        var img = DibCodec.Decode(dib)!;
        AssertPixel(img, 0, 0, 255, 0, 0);
        AssertPixel(img, 1, 0, 0, 255, 0);
        AssertPixel(img, 2, 0, 0, 0, 255);
        AssertPixel(img, 0, 1, 255, 255, 255);
        AssertPixel(img, 2, 1, 255, 130, 0);   // 0x80 → 6 bits (32) → 130
    }

    [Fact]
    public void SixteenBit555DefaultForBi_Rgb()
    {
        var img = DibCodec.Decode(Build(3, 2, 16, (x, y) => To555(Rgb[y, x])))!;
        AssertPixel(img, 0, 0, 255, 0, 0);
        AssertPixel(img, 1, 0, 0, 255, 0);
        AssertPixel(img, 0, 1, 255, 255, 255);
    }

    [Fact]
    public void BitfieldsWithAllZeroMasksFallBackToDefaults()
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x], compression: DibCodec.BI_BITFIELDS, masksAfterHeader: [0, 0, 0]);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void ClrUsedWithoutAColourTableAt32Bpp()
    {
        // biClrUsed set by mistake on a 32-bpp image that has no colour table.
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x], clrUsed: 16);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void OptionalColourTableAt24BppIsSkipped()
    {
        var dib = Build(3, 2, 24, (x, y) => Rgb[y, x], palette: [1, 2, 3, 4], clrUsed: 4);
        Assert.Equal(56, DibCodec.Probe(dib)!.BitsOffset);
        AssertRgbImage(DibCodec.Decode(dib));
    }

    [Fact]
    public void RleIsLeftToTheSystemDecoderWithTheRightLayout()
    {
        var pal = Palette.Concat(Enumerable.Repeat(0u, 250)).ToArray();
        var dib = Build(3, 2, 8, (x, y) => Indexes[y, x], palette: pal, compression: DibCodec.BI_RLE8);
        var info = DibCodec.Probe(dib)!;
        Assert.False(info.ManagedDecodable);
        Assert.Equal(40 + 256 * 4, info.BitsOffset);
        Assert.Null(DibCodec.Decode(dib));
        var bmp = DibCodec.WithFileHeader(dib)!;
        Assert.Equal((byte)'B', bmp[0]);
        Assert.Equal((byte)'M', bmp[1]);
        Assert.Equal((uint)bmp.Length, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(2)));
        Assert.Equal(14u + 40 + 1024, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(10)));
    }

    [Fact]
    public void FileHeaderOffsetCountsMasksAfterA40ByteHeader()
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x], compression: DibCodec.BI_BITFIELDS, masksAfterHeader: Masks888);
        Assert.Equal(14u + 52, BinaryPrimitives.ReadUInt32LittleEndian(DibCodec.WithFileHeader(dib)!.AsSpan(10)));
    }

    [Fact]
    public void HeaderSizeIsLenient()
    {
        var dib = Build(7, 5, 32, (_, _) => 0, topDown: true);
        Assert.Equal((7, 5), DibCodec.HeaderSize(dib));
        Assert.Equal((7, 5), DibCodec.HeaderSize(dib[..40]));          // pixels missing: size still known
        var core = new byte[12 + 6 * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(core, 12);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(4), 2);
        BinaryPrimitives.WriteInt16LittleEndian(core.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(10), 24);
        Assert.Equal((2, 1), DibCodec.HeaderSize(core));
        Assert.False(DibCodec.Probe(core)!.ManagedDecodable);
        Assert.Null(DibCodec.HeaderSize(new byte[8]));
        Assert.Null(DibCodec.HeaderSize(new byte[60]));
    }

    [Fact]
    public void TruncatedBitfieldsAreRejectedNotMisread()
    {
        var dib = Build(3, 2, 32, (x, y) => Rgb[y, x], compression: DibCodec.BI_BITFIELDS, masksAfterHeader: Masks888);
        Assert.Null(DibCodec.Decode(dib[..^5]));
        Assert.Null(DibCodec.Decode(dib[..46]));   // masks cut off
    }

    // ------------------------------------------------------------------ ImageSniff

    [Fact]
    public void TrimPngRemovesPaddingAndRejectsTruncation()
    {
        var png = DibCodec.EncodePng(2, 2, new byte[16]);
        Assert.Same(png, ImageSniff.TrimPng(png));
        var padded = png.Concat(new byte[4096]).ToArray();          // GlobalSize / IStream padding
        Assert.Equal(png, ImageSniff.TrimPng(padded));
        Assert.Null(ImageSniff.TrimPng(png[..^4]));                  // IEND CRC cut off
        Assert.Null(ImageSniff.TrimPng(png[..40]));
        Assert.Null(ImageSniff.TrimPng(new byte[100]));
        Assert.Equal((2, 2), ImageSniff.PngSize(png));
    }

    [Fact]
    public void JpegSniff()
    {
        Assert.True(ImageSniff.IsJpeg(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10 }));
        Assert.False(ImageSniff.IsJpeg(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0 }));
    }

    [Fact]
    public void EmbeddedPngIsTrimmed()
    {
        var png = DibCodec.EncodePng(1, 1, [1, 2, 3, 4]);
        var dib = new byte[40 + png.Length + 64];
        BinaryPrimitives.WriteUInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), DibCodec.BI_PNG);
        png.CopyTo(dib, 40);
        Assert.Equal(png, DibCodec.ToPng(dib));
    }
}
