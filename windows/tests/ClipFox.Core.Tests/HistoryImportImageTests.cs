using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ClipFox.Core;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// History import of images stored as CF_DIB / CF_DIBV5 / image types (CF-D02). Synthetic pixels and headers only;
/// hostile headers must be refused before any pixel buffer is allocated.
public class HistoryImportImageTests : HistoryImportTestBase
{
    // 3 × 2 image, top row then bottom row, RGBA
    private static readonly byte[][] Pixels =
    [
        [255, 0, 0, 255], [0, 255, 0, 255], [0, 0, 255, 255],
        [10, 20, 30, 255], [200, 100, 50, 255], [255, 255, 255, 255],
    ];

    /// 24-bpp BI_RGB, 40-byte header, bottom-up rows padded to 4 bytes.
    internal static byte[] Dib24()
    {
        const int w = 3, h = 2, stride = 12;
        var b = new byte[40 + stride * h];
        Header(b, 40, w, h, 24, DibCodec.BI_RGB);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var p = Pixels[y * w + x];
                int o = 40 + (h - 1 - y) * stride + x * 3;
                b[o] = p[2]; b[o + 1] = p[1]; b[o + 2] = p[0];
            }
        return b;
    }

    /// 32-bpp with a real alpha channel: BI_ALPHABITFIELDS after a 40-byte header (CF_DIB) or BI_BITFIELDS in a V5 header (CF_DIBV5).
    internal static byte[] Dib32Alpha(bool v5, byte alpha = 128)
    {
        const int w = 3, h = 2;
        int head = v5 ? 124 : 40 + 16;
        var b = new byte[head + w * h * 4];
        Header(b, v5 ? 124u : 40u, w, h, 32, v5 ? DibCodec.BI_BITFIELDS : DibCodec.BI_ALPHABITFIELDS);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40), 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(44), 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(48), 0x000000FF);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(52), 0xFF000000);
        if (v5) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(56), 0x73524742);   // 'sRGB'
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var p = Pixels[y * w + x];
                int o = head + (h - 1 - y) * w * 4 + x * 4;
                b[o] = p[2]; b[o + 1] = p[1]; b[o + 2] = p[0]; b[o + 3] = alpha;
            }
        return b;
    }

    private static void Header(byte[] b, uint size, int w, int h, ushort bpp, uint compression, uint clrUsed = 0)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(b, size);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), w);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), h);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(14), bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), compression);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(32), clrUsed);
    }

    /// A 40-byte header claiming any size, followed by a tiny payload (decompression-bomb shape).
    internal static byte[] Claim(int w, int h, ushort bpp = 24, uint compression = DibCodec.BI_RGB, uint clrUsed = 0, uint size = 40, int payload = 64)
    {
        var b = new byte[40 + payload];
        Header(b, size, w, h, bpp, compression, clrUsed);
        return b;
    }

    internal static (int W, int H, byte[] Rgba) ReadPng(byte[] png)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        int pos = 8, w = 0, h = 0;
        using var idat = new MemoryStream();
        while (pos < png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = Encoding.ASCII.GetString(png, pos + 4, 4);
            if (type == "IHDR") { w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos + 8)); h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos + 12)); }
            if (type == "IDAT") idat.Write(png, pos + 8, len);
            pos += 12 + len;
        }
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var r = raw.ToArray();
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++) Buffer.BlockCopy(r, y * (w * 4 + 1) + 1, rgba, y * w * 4, w * 4);
        return (w, h, rgba);
    }

    private static void AssertSamePixels(byte[] png, byte? alpha = null)
    {
        var (w, h, rgba) = ReadPng(png);
        Assert.Equal((3, 2), (w, h));
        for (int i = 0; i < Pixels.Length; i++)
        {
            Assert.Equal(Pixels[i][..3], rgba[(i * 4)..(i * 4 + 3)]);
            Assert.Equal(alpha ?? Pixels[i][3], rgba[i * 4 + 3]);
        }
    }

    private (ImportSummary S, ClipStore Store) Run(Action<SourceFixture> build, ImportOptions? o = null)
    {
        using var f = new SourceFixture(Dir);
        build(f);
        f.Dispose();
        var store = ClipStore.InMemory();
        return (HistoryImport.ImportDetailed(f.Path, store, o ?? new ImportOptions()), store);
    }

    private static Clip Only(ClipStore store) => store.Clips(new ClipFilter { Limit = 0 }).Single();

    // ---- mapping rows

    [Fact]
    public void Dib24_BecomesPng_WithTheSamePixels()
    {
        var (s, store) = Run(f => { var id = f.Row(""); f.Data(id, "CF_DIB", Dib24()); });
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            var c = Only(store);
            Assert.Equal([ClipTypes.Png], store.Formats(c.Id).Select(x => x.Type));
            AssertSamePixels(store.Data(c.Id, ClipTypes.Png)!);
            Assert.Equal("Image (3 × 2)", c.Text);
            Assert.Equal(HistoryImport.ImportedSourceApp, c.SourceApp);
        }
    }

    [Fact]
    public void Dib32WithAlpha_KeepsAlpha()
    {
        var (s, store) = Run(f => { var id = f.Row("SYNTHETIC-ALPHA"); f.Data(id, "CF_DIB", Dib32Alpha(v5: false)); });
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            AssertSamePixels(store.Data(Only(store).Id, ClipTypes.Png)!, alpha: 128);
        }
    }

    [Fact]
    public void DibV5_BecomesPng_AndIsPreferredOverDib()
    {
        var (s, store) = Run(f =>
        {
            var id = f.Row("SYNTHETIC-V5");
            f.Data(id, "CF_DIB", Dib24());
            f.Data(id, "CF_DIBV5", Dib32Alpha(v5: true, alpha: 77));
        });
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            var c = Only(store);
            Assert.Equal([ClipTypes.Png], store.Formats(c.Id).Select(x => x.Type));
            AssertSamePixels(store.Data(c.Id, ClipTypes.Png)!, alpha: 77);
            Assert.Equal(1, s.FormatsSkippedByReason[ImportSkipReasons.Redundant]);
        }
    }

    [Fact]
    public void DibAndPngInOneRow_StoreOnlyThePng()
    {
        var png = DibCodec.ToPng(Dib24())!;
        var (s, store) = Run(f =>
        {
            var id = f.Row("SYNTHETIC-BOTH");
            f.Data(id, "PNG", png);
            f.Data(id, "CF_DIB", Dib32Alpha(v5: false));
        });
        using (store)
        {
            var c = Only(store);
            Assert.Equal([ClipTypes.Png], store.Formats(c.Id).Select(x => x.Type));
            Assert.Equal(png, store.Data(c.Id, ClipTypes.Png));
            Assert.Equal(1, s.FormatsSkippedByReason[ImportSkipReasons.Redundant]);
        }
    }

    [Fact]
    public void TextAndDib_KeepsBoth()
    {
        var (_, store) = Run(f =>
        {
            var id = f.Row("SYNTHETIC-TEXT-AND-IMAGE");
            f.Data(id, "CF_UNICODETEXT", Utf16("SYNTHETIC-TEXT-AND-IMAGE"));
            f.Data(id, "CF_DIB", Dib24());
        });
        using (store) Assert.Equal([ClipTypes.PlainText, ClipTypes.Png], store.Formats(Only(store).Id).Select(x => x.Type));
    }

    [Fact]
    public void EmbeddedPngAndJpegDibs_AreUnwrapped()
    {
        var png = DibCodec.ToPng(Dib24())!;
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, .. Encoding.ASCII.GetBytes("SYNTHETIC-JPEG"), 0xFF, 0xD9];
        byte[] Wrap(uint compression, byte[] payload)
        {
            var b = new byte[40 + payload.Length];
            Header(b, 40, 3, 2, 0, compression);
            payload.CopyTo(b, 40);
            return b;
        }
        var (s, store) = Run(f =>
        {
            var a = f.Row("SYNTHETIC-BI-PNG"); f.Data(a, "CF_DIB", Wrap(DibCodec.BI_PNG, png));
            var b = f.Row("SYNTHETIC-BI-JPEG"); f.Data(b, "CF_DIB", Wrap(DibCodec.BI_JPEG, jpeg));
        });
        using (store)
        {
            Assert.Equal(2, s.ClipsImported);
            var all = store.Clips(new ClipFilter { Limit = 0 });
            Assert.Equal(png, store.Data(all.Single(c => c.Text == "SYNTHETIC-BI-PNG").Id, ClipTypes.Png));
            Assert.Equal(jpeg, store.Data(all.Single(c => c.Text == "SYNTHETIC-BI-JPEG").Id, ClipTypes.Jpeg));
        }
    }

    [Fact]
    public void ImageTypeNames_AreKeptOnlyWithTheRightSignature()
    {
        var png = DibCodec.ToPng(Dib24())!;
        byte[] gif = [.. Encoding.ASCII.GetBytes("GIF89a"), 1, 0, 1, 0, 0, 0, 0, 0x3B];
        byte[] tiff = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 0, 0];
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xDB, 0, 0, 0xFF, 0xD9];
        var (s, store) = Run(f =>
        {
            var a = f.Row("SYNTHETIC-MIME-PNG"); f.Data(a, "image/png", png);
            var b = f.Row("SYNTHETIC-GIF"); f.Data(b, "GIF", gif);
            var c = f.Row("SYNTHETIC-TIFF"); f.Data(c, "CF_TIFF", tiff);
            var d = f.Row("SYNTHETIC-JFIF"); f.Data(d, "JFIF", jpeg);
            var e = f.Row("SYNTHETIC-BAD-TIFF"); f.Data(e, "CF_TIFF", Encoding.ASCII.GetBytes("SYNTHETIC not a tiff"));
            var g = f.Row("SYNTHETIC-BAD-PNG"); f.Data(g, "image/png", Encoding.ASCII.GetBytes("SYNTHETIC not a png"));
        });
        using (store)
        {
            Assert.Equal(4, s.ClipsImported);
            Assert.Equal(2, s.SkippedByReason[ImportSkipReasons.UndecodableImage]);
            var all = store.Clips(new ClipFilter { Limit = 0 });
            Assert.Equal(png, store.Data(all.Single(x => x.Text == "SYNTHETIC-MIME-PNG").Id, ClipTypes.Png));
            Assert.Equal(gif, store.Data(all.Single(x => x.Text == "SYNTHETIC-GIF").Id, ClipTypes.Gif));
            Assert.Equal(tiff, store.Data(all.Single(x => x.Text == "SYNTHETIC-TIFF").Id, ClipTypes.Tiff));
            Assert.Equal(jpeg, store.Data(all.Single(x => x.Text == "SYNTHETIC-JFIF").Id, ClipTypes.Jpeg));
        }
    }

    [Fact]
    public void ConvertWindowsFormats_WithOptions_ConvertsDib_LegacyOverloadDoesNot()
    {
        List<ClipFormat> formats = [new("CF_DIB", Dib24())];
        Assert.Empty(HistoryImport.ConvertWindowsFormats(formats));
        var tally = new ImportSummary();
        var output = HistoryImport.ConvertWindowsFormats(formats, new ImportOptions(), tally);
        Assert.Equal([ClipTypes.Png], output.Select(x => x.Type));
        AssertSamePixels(output[0].Data);
        Assert.Empty(HistoryImport.ConvertWindowsFormats([new("CF_DIB", [1, 2, 3])], new ImportOptions(), tally));
        Assert.Equal(1, tally.FormatsSkippedByReason[ImportSkipReasons.UndecodableImage]);
    }

    // ---- hostile headers

    public static TheoryData<string, string> Bombs => new()
    {
        { "30000x30000", ImportSkipReasons.ImageTooLarge },
        { "65535x65535", ImportSkipReasons.ImageTooLarge },
        { "negative-30000", ImportSkipReasons.ImageTooLarge },
        { "20000x20000", ImportSkipReasons.ImageTooLarge },
        { "int-min-height", ImportSkipReasons.UndecodableImage },
        { "absurd-bisize", ImportSkipReasons.UndecodableImage },
        { "huge-clrused", ImportSkipReasons.UndecodableImage },
        { "truncated", ImportSkipReasons.UndecodableImage },
        { "zero-width", ImportSkipReasons.UndecodableImage },
        { "tiny", ImportSkipReasons.UndecodableImage },
    };

    private static byte[] Bomb(string kind) => kind switch
    {
        "30000x30000" => Claim(30_000, 30_000),
        "65535x65535" => Claim(65_535, 65_535),
        "negative-30000" => Claim(30_000, -30_000, bpp: 32),
        "20000x20000" => Claim(20_000, 20_000, bpp: 1),
        "int-min-height" => Claim(100, int.MinValue),
        "absurd-bisize" => Claim(10, 10, size: 0x7FFFFFFF),
        "huge-clrused" => Claim(16, 16, bpp: 8, clrUsed: 0xFFFFFFFF),
        "truncated" => Claim(100, 100, payload: 50),
        "zero-width" => Claim(0, 10),
        _ => [40, 0, 0],
    };

    [Theory]
    [MemberData(nameof(Bombs))]
    public void HostileDibHeaders_AreSkipped_WithoutLargeAllocations(string kind, string reason)
    {
        var dib = Bomb(kind);
        using var f = new SourceFixture(Dir);
        var id = f.Row("SYNTHETIC-" + kind);
        f.Data(id, "CF_DIB", dib);
        f.Data(id, "CF_DIBV5", dib);
        f.Dispose();
        using var store = ClipStore.InMemory();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(0, s.ClipsImported);
        Assert.Equal(1, s.SkippedByReason[reason]);
        Assert.Equal(2, s.FormatsSkippedByReason[reason]);
        Assert.True(allocated < 16L * 1024 * 1024, $"{kind}: {allocated} bytes allocated");
        HistoryImportHardeningTests.AssertContentFree(s.ToUserMessage());
    }

    [Fact]
    public void ImagePixelCap_IsConfigurable()
    {
        var (s, store) = Run(f => { var id = f.Row("SYNTHETIC-CAP"); f.Data(id, "CF_DIB", Dib24()); }, new ImportOptions { MaxImagePixels = 5 });
        using (store)
        {
            Assert.Equal(0, s.ClipsImported);
            Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.ImageTooLarge]);
        }
    }

    [Fact]
    public void UndecodableDibNextToText_KeepsTheText_CountsTheImage()
    {
        var (s, store) = Run(f =>
        {
            var id = f.Row("SYNTHETIC-TEXT");
            f.Data(id, "CF_UNICODETEXT", Utf16("SYNTHETIC-TEXT"));
            f.Data(id, "CF_DIB", Claim(100, 100, payload: 10));
        });
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            Assert.Equal([ClipTypes.PlainText], store.Formats(Only(store).Id).Select(x => x.Type));
            Assert.Equal(1, s.FormatsSkippedByReason[ImportSkipReasons.UndecodableImage]);
            Assert.DoesNotContain(store.Formats(Only(store).Id), x => x.Type == ClipTypes.RawDib);
        }
    }

    // ---- idempotency

    [Fact]
    public void SecondImport_AddsNoImageClips_AtTopLevelOrInGroups()
    {
        using var f = new SourceFixture(Dir);
        var g = f.Group("SYNTHETIC-IMAGES");
        var a = f.Row("SYNTHETIC-TOP"); f.Data(a, "CF_DIB", Dib24());
        var b = f.Row("SYNTHETIC-IN-GROUP", parent: g); f.Data(b, "CF_DIBV5", Dib32Alpha(v5: true));
        var c = f.Row("", parent: g); f.Data(c, "CF_DIB", Dib24());
        f.Dispose();
        using var store = ClipStore.InMemory();
        var first = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        Assert.Equal(3, first.ClipsImported);
        var second = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        Assert.Equal(0, second.ClipsImported);
        Assert.Equal(3, second.Duplicates);
        Assert.Equal(3, store.Count(new ClipFilter { Limit = 0 }));
    }
}
