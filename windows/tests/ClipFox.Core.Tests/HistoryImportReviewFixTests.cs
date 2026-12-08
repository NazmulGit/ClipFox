using System.Buffers.Binary;
using System.Text;
using ClipFox.Core;
using Microsoft.Data.Sqlite;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// Findings of the CF-D02 code review, each pinned by a test (synthetic data only).
public class HistoryImportReviewFixTests : HistoryImportTestBase
{
    // ---- immutable URI for WAL-mode sources (UNC and extended-length paths)

    [Theory]
    [InlineData(@"C:\SYNTHETIC dir\h.db", "file:///C:/SYNTHETIC%20dir/h.db?mode=ro&immutable=1")]
    [InlineData(@"C:\a%41#b?c\h.db", "file:///C:/a%2541%23b%3Fc/h.db?mode=ro&immutable=1")]
    [InlineData("C:\\caf\u00e9\\h.db", "file:///C:/caf%C3%A9/h.db?mode=ro&immutable=1")]
    [InlineData(@"\\server\share\h.db", "file:////server/share/h.db?mode=ro&immutable=1")]
    [InlineData(@"\\?\C:\x\h.db", "file:///C:/x/h.db?mode=ro&immutable=1")]
    [InlineData(@"\\?\UNC\server\share\h.db", "file:////server/share/h.db?mode=ro&immutable=1")]
    public void ImmutableUri_KeepsTheWholePathInTheUriPath(string path, string expected) =>
        Assert.Equal(expected, SourceDatabase.ImmutableUri(path));

    [Fact]
    public void WalSource_OpensThroughAnExtendedLengthPath()
    {
        using (var f = new SourceFixture(Dir, wal: true)) f.Text(Synthetic(1));
        var path = Path.Combine(Dir, "history.db");
        var before = Fingerprint(path);
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(@"\\?\" + Path.GetFullPath(path), store, new ImportOptions());
        Assert.Equal(1, s.ClipsImported);
        Assert.Equal(before, Fingerprint(path));
    }

    // ---- file lists: bounded size before URLs are built

    [Fact]
    public void HugeFileList_IsSkippedBeforeUrlsAreBuilt()
    {
        var huge = DropFiles.Build([@"C:\" + new string('\u4E00', (int)(WindowsFormatMapping.MaxFileListBytes / 2))]);
        var longPath = DropFiles.Build([@"C:\" + new string('a', 40_000) + ".txt"]);
        using var f = new SourceFixture(Dir);
        var a = f.Row("SYNTHETIC-HUGE-LIST"); f.Data(a, "CF_HDROP", huge);
        var b = f.Row("SYNTHETIC-LONG-PATH"); f.Data(b, "CF_HDROP", longPath);
        var c = f.Row(""); f.Data(c, "CF_HDROP", DropFiles.Build(Enumerable.Range(0, 2_000).Select(i => $@"C:\SYNTHETIC\f{i}.txt").ToList()));
        f.Dispose();
        using var store = ClipStore.InMemory();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(1, s.ClipsImported);
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.BlobTooLarge]);
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.MalformedFileList]);
        var clip = store.Clips(new ClipFilter { Limit = 0 }).Single();
        Assert.StartsWith("Copied File(s) - f0.txt, f1.txt", clip.Text);
        Assert.True(clip.Text.Length <= 500);
        Assert.True(allocated < 96L * 1024 * 1024, $"{allocated} bytes allocated");
    }

    // ---- PNG streams: the size in IHDR is checked too

    private static byte[] PngClaiming(int w, int h)
    {
        var png = DibCodec.EncodePng(1, 1, [1, 2, 3, 255]);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), w);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), h);
        return png;
    }

    [Fact]
    public void PngStreamsClaimingHugeSizes_AreSkipped()
    {
        var bomb = PngClaiming(60_000, 60_000);
        var dib = new byte[40 + bomb.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), DibCodec.BI_PNG);
        bomb.CopyTo(dib, 40);
        using var f = new SourceFixture(Dir);
        var a = f.Row("SYNTHETIC-MIME-BOMB"); f.Data(a, "image/png", bomb);
        var b = f.Row("SYNTHETIC-BI-PNG-BOMB"); f.Data(b, "CF_DIB", dib);
        var c = f.Row("SYNTHETIC-OK"); f.Data(c, "image/png", PngClaiming(2, 2));
        f.Dispose();
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        Assert.Equal(1, s.ClipsImported);
        Assert.Equal(2, s.SkippedByReason[ImportSkipReasons.ImageTooLarge]);
    }

    // ---- oversized TEXT values are never loaded

    [Fact]
    public void HugeTextValues_AreNotLoaded()
    {
        var huge = new string('x', 20_000_000);
        using var f = new SourceFixture(Dir);
        var a = f.Row(huge);   // a 20-million-character description
        f.Data(a, "CF_UNICODETEXT", Utf16(Synthetic(1)));
        var b = f.Row("SYNTHETIC-TEXT-DATA");
        f.Data(b, "CF_UNICODETEXT", huge);   // TEXT instead of BLOB
        f.Data(b, huge[..5_000], Utf16("SYNTHETIC"));   // over-long format name
        f.Dispose();
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        Assert.Equal(1, s.ClipsImported);
        Assert.Equal(Synthetic(1), store.Clips(new ClipFilter { Limit = 0 }).Single().Text);   // derived from the clip's text
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.Malformed]);
        Assert.True(s.BytesRead < 1_000_000, $"{s.BytesRead} bytes read");
    }

    // ---- many extra format rows are counted in one step

    [Fact]
    public void ManyExtraFormatRows_AreCountedWithoutPerRowWork()
    {
        using var f = new SourceFixture(Dir);
        var id = f.Row("SYNTHETIC-MANY-ROWS");
        f.Begin();
        f.Data(id, "CF_UNICODETEXT", Utf16("SYNTHETIC-MANY-ROWS"));
        for (var i = 0; i < 50_000; i++) f.Data(id, "SYNTHETIC Extra", new byte[] { 1 });
        f.Commit();
        f.Dispose();
        using var store = ClipStore.InMemory();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions { MaxFormatsPerClip = 4 });
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(1, s.ClipsImported);
        Assert.Equal(50_000 - 3, s.FormatsSkippedByReason[ImportSkipReasons.TooManyFormats]);
        Assert.True(allocated < 32L * 1024 * 1024, $"{allocated} bytes allocated");
    }
}
