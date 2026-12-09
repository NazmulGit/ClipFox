using System.Buffers.Binary;
using ClipFox.Core;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// CF-D02B goal 3, mutant M9b: each DIB size guard of WindowsFormatMapping.ConvertDib is pinned on its own, by the
/// skip REASON (not just "skipped"):
///  - guard 1 (header pre-check, before DibCodec.Probe) is the only one on the BI_JPEG path;
///  - guard 2 (after Probe) is the only one for a 12-byte BITMAPCOREHEADER: guard 1 does not parse that header, and
///    DibCodec.Probe does not apply MaxDimension / MaxPixels to it, so without guard 2 such a header falls through to
///    "undecodable-image" instead of "image-too-large";
///  - the ImportOptions pixel cap (below DibCodec's own hard limit) is enforced by ConvertDib itself, before DibCodec
///    allocates pixels (a later PNG-size check inside ConvertDib is a third layer, so the test also bounds allocations).
/// Synthetic headers only.
public class HistoryImportGuardLayerTests : HistoryImportTestBase
{
    /// OS/2 BITMAPCOREHEADER: biSize 12, 16-bit width / height, planes 1, 24 bpp; 16 bytes in total.
    private static byte[] CoreHeader(ushort width, short height)
    {
        var b = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 12);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), width);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(6), height);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), 24);
        return b;
    }

    /// Valid 24-bpp BI_RGB DIB of w × h (40-byte header), grey pixels: DibCodec decodes it.
    private static byte[] ValidDib(int w, int h)
    {
        int stride = (w * 3 + 3) / 4 * 4;
        var b = new byte[40 + stride * h];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 40);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), w);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), h);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(14), 24);
        for (int i = 40; i < b.Length; i++) b[i] = 0x80;
        return b;
    }

    /// BI_JPEG DIB: 40-byte header claiming w × h, then a JPEG SOI.
    private static byte[] JpegDib(int w, int h)
    {
        var b = new byte[40 + 8];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 40);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), w);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), h);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), DibCodec.BI_JPEG);
        b[40] = 0xFF; b[41] = 0xD8; b[42] = 0xFF; b[43] = 0xE0;
        return b;
    }

    private ImportSummary ImportOne(byte[] dib, ImportOptions o, out ClipStore store, string format = "CF_DIB")
    {
        using var f = new SourceFixture(Dir);
        var id = f.Row("SYNTHETIC-GUARD-LAYER");
        f.Data(id, format, dib);
        f.Dispose();
        store = ClipStore.InMemory();
        return HistoryImport.ImportDetailed(f.Path, store, o);
    }

    private static void AssertNoImage(ClipStore store)
    {
        Assert.Equal(0, store.Count(new ClipFilter { Limit = 0 }));
        Assert.Empty(store.TypesWithPrefix("public.png"));
        Assert.Empty(store.TypesWithPrefix("public.jpeg"));
    }

    // ---- guard 2 alone: BITMAPCOREHEADER sizes that Probe accepts but the import limits refuse

    [Theory]
    [InlineData(40_000, 1)]        // wider than DibCodec.MaxDimension (30 000); Probe has no dimension check for core headers
    [InlineData(20_000, 20_000)]   // 400 M pixels: above the import's default 50 M pixel cap and DibCodec.MaxPixels
    public void CoreHeader_TooLarge_IsRefusedByTheSecondGuard(int w, int h)
    {
        var dib = CoreHeader((ushort)w, (short)h);
        var probe = DibCodec.Probe(dib);
        Assert.NotNull(probe);                       // Probe accepts it: only ConvertDib's second guard can refuse it
        Assert.Equal(w, probe!.Width);
        Assert.False(probe.ManagedDecodable);        // without the guard DibCodec.ToPng returns null -> "undecodable-image"
        Assert.Equal(ImportSkipReasons.ImageTooLarge, WindowsFormatMapping.ConvertDib(dib, new ImportOptions()).Reason);

        var s = ImportOne(dib, new ImportOptions(), out var store);
        using (store)
        {
            Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.ImageTooLarge]);
            Assert.False(s.SkippedByReason.ContainsKey(ImportSkipReasons.UndecodableImage));
            AssertNoImage(store);
        }
    }

    [Fact]
    public void CoreHeader_WithinTheLimits_IsNotTooLarge()
    {
        // Control: a small core header is not refused for size (it is left to the system decoders at capture time and
        // is "undecodable-image" in an import, which has no system decoders).
        Assert.Equal(ImportSkipReasons.UndecodableImage, WindowsFormatMapping.ConvertDib(CoreHeader(10, 10), new ImportOptions()).Reason);
    }

    // ---- the option cap is enforced by ConvertDib, not by DibCodec downstream

    [Fact]
    public void OptionPixelCap_BelowDibCodecsLimit_IsEnforcedByConvertDib()
    {
        var dib = ValidDib(20, 20);   // 400 pixels
        Assert.NotNull(DibCodec.ToPng(dib));                                          // DibCodec alone would decode it
        Assert.NotNull(WindowsFormatMapping.ConvertDib(dib, new ImportOptions()).Format);   // and the default cap accepts it
        var capped = new ImportOptions { MaxImagePixels = 100 };
        Assert.True(capped.EffectiveImagePixels < DibCodec.MaxPixels);
        Assert.Equal(ImportSkipReasons.ImageTooLarge, WindowsFormatMapping.ConvertDib(dib, capped).Reason);

        // Refused BEFORE DibCodec decodes: a 1500 × 1000 DIB under a 1000-pixel cap allocates no pixel buffer (decoding
        // it would allocate 6 MB of RGBA). ConvertDib's post-decode PNG check alone would refuse it too, but only after that.
        var big = ValidDib(1500, 1000);
        var tight = new ImportOptions { MaxImagePixels = 1000 };
        WindowsFormatMapping.ConvertDib(ValidDib(2, 2), tight);   // warm up (JIT) outside the measurement
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var refused = WindowsFormatMapping.ConvertDib(big, tight);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(ImportSkipReasons.ImageTooLarge, refused.Reason);
        Assert.True(allocated < 256 * 1024, $"{allocated} bytes allocated before the refusal");

        var s = ImportOne(dib, capped, out var store, "CF_DIBV5");
        using (store)
        {
            Assert.Equal(0, s.ClipsImported);
            Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.ImageTooLarge]);
            AssertNoImage(store);
        }
    }

    // ---- guard 1 alone: the BI_JPEG path returns before Probe

    [Fact]
    public void JpegInDib_ClaimingTooManyPixels_IsRefusedByTheFirstGuard()
    {
        var dib = JpegDib(20_000, 20_000);
        Assert.Equal(ImportSkipReasons.ImageTooLarge, WindowsFormatMapping.ConvertDib(dib, new ImportOptions()).Reason);
        var small = WindowsFormatMapping.ConvertDib(JpegDib(20, 20), new ImportOptions());
        Assert.Equal(ClipTypes.Jpeg, small.Format?.Type);   // control: the same layout within the limits is kept

        var s = ImportOne(dib, new ImportOptions(), out var store);
        using (store)
        {
            Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.ImageTooLarge]);
            AssertNoImage(store);
        }
    }
}
