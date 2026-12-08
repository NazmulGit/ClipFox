using System.Diagnostics;
using System.Text;
using ClipFox.Core;
using Microsoft.Data.Sqlite;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// History import hardening (CF-D02): read-only source, rejections, locks, caps, malformed rows, cancellation,
/// provenance, content-free summary, privacy guard. Synthetic fixtures only, built below the test root.
public class HistoryImportHardeningTests : HistoryImportTestBase
{
    private string SmallSource(int clips = 3, string name = "history.db", bool wal = false)
    {
        using var f = new SourceFixture(Dir, name, wal: wal);
        var g = f.Group("SYNTHETIC-GROUP");
        for (var i = 0; i < clips; i++) f.Text(Synthetic(i), i == 0 ? g : -1);
        return f.Path;
    }

    // ---- 1. read-only, nothing created or changed beside the source

    [Fact]
    public void SourceFileAndFolder_AreUnchanged()
    {
        var path = SmallSource();
        var before = Fingerprint(path);
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(path, store, new ImportOptions());
        Assert.Equal(3, s.ClipsImported);
        HistoryImport.ImportDetailed(path, store, new ImportOptions());   // twice
        Assert.Equal(before, Fingerprint(path));
    }

    [Fact]
    public void WalModeSource_IsReadWithoutCreatingSideFiles()
    {
        var path = SmallSource(wal: true);
        Assert.Equal(new byte[] { 2, 2 }, File.ReadAllBytes(path)[18..20]);   // the fixture really is a WAL database
        Assert.False(File.Exists(path + "-wal"));
        var before = Fingerprint(path);
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(path, store, new ImportOptions());
        Assert.Equal(3, s.ClipsImported);
        Assert.Equal(before, Fingerprint(path));
        Assert.False(File.Exists(path + "-shm"));
        Assert.False(File.Exists(path + "-wal"));
    }

    [Fact]
    public void WalModeSourceInUse_IsRejected_WithoutWriting()
    {
        var path = Path.Combine(Dir, "busy-wal.db");
        using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
        writer.Open();
        using (var cmd = writer.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE Main(lID INTEGER PRIMARY KEY, mText TEXT, bIsGroup INTEGER, lParentID INTEGER);" +
                              "CREATE TABLE Data(lID INTEGER PRIMARY KEY, lParentID INTEGER, strClipBoardFormat TEXT, ooData BLOB);" +
                              "INSERT INTO Main VALUES(1, 'SYNTHETIC-WAL', 0, -1);";
            cmd.ExecuteNonQuery();
        }
        Assert.True(File.Exists(path + "-wal"));
        var listing = Directory.GetFiles(Dir).Order().ToArray();
        using var store = ClipStore.InMemory();
        var e = Assert.Throws<ImportRejectedException>(() => HistoryImport.ImportDetailed(path, store, new ImportOptions()));
        Assert.Equal(ImportRejectReason.InUse, e.Reason);
        Assert.Equal(listing, Directory.GetFiles(Dir).Order().ToArray());
        AssertContentFree(e.Message);
    }

    // ---- 2. schema / file sanity

    public static TheoryData<string> BadFiles => ["empty", "text", "garbage", "truncated-header", "garbage-after-header", "unrelated-tables", "no-data-table", "access-mdb", "without-rowid"];

    [Theory]
    [MemberData(nameof(BadFiles))]
    public void NonHistoryFiles_AreRejected_WithAClearContentFreeMessage(string kind)
    {
        var path = Path.Combine(Dir, "SYNTHETIC-" + kind + ".db");
        ImportRejectReason expected;
        switch (kind)
        {
            case "empty": File.WriteAllBytes(path, []); expected = ImportRejectReason.NotSqlite; break;
            case "text": File.WriteAllText(path, "SYNTHETIC text file, not a database\n"); expected = ImportRejectReason.NotSqlite; break;
            case "garbage": File.WriteAllBytes(path, Bytes(4096, 1)); expected = ImportRejectReason.NotSqlite; break;
            case "truncated-header": File.WriteAllBytes(path, File.ReadAllBytes(SmallSource(1, "valid1.db"))[..50]); expected = ImportRejectReason.NotSqlite; break;
            case "garbage-after-header":
            {
                var valid = File.ReadAllBytes(SmallSource(1, "valid2.db"));
                var bad = Bytes(valid.Length, 2);
                Buffer.BlockCopy(valid, 0, bad, 0, 100);
                File.WriteAllBytes(path, bad);
                expected = ImportRejectReason.Corrupt;
                break;
            }
            case "unrelated-tables": Sql(path, "CREATE TABLE Notes(id INTEGER PRIMARY KEY, body TEXT); INSERT INTO Notes VALUES(1, 'SYNTHETIC-NOTE');"); expected = ImportRejectReason.NotClipboardHistory; break;
            case "no-data-table": Sql(path, "CREATE TABLE Main(lID INTEGER PRIMARY KEY, mText TEXT); INSERT INTO Main VALUES(1, 'SYNTHETIC-ONLY-MAIN');"); expected = ImportRejectReason.NotClipboardHistory; break;
            case "without-rowid":
                Sql(path, "CREATE TABLE Main(lID INTEGER PRIMARY KEY, mText TEXT, bIsGroup INTEGER, lParentID INTEGER) WITHOUT ROWID;" +
                          "CREATE TABLE Data(lID INTEGER PRIMARY KEY, lParentID INTEGER, strClipBoardFormat TEXT, ooData BLOB) WITHOUT ROWID;" +
                          "INSERT INTO Main VALUES(1, 'SYNTHETIC-NOROWID', 0, -1);");
                expected = ImportRejectReason.NotClipboardHistory;
                break;
            default:
            {
                // Access / Jet header: 4 bytes, then "Standard Jet DB"
                var mdb = new byte[2048];
                Encoding.ASCII.GetBytes("Standard Jet DB").CopyTo(mdb, 4);
                File.WriteAllBytes(path, mdb);
                expected = ImportRejectReason.AccessDatabase;
                break;
            }
        }
        var before = Fingerprint(path);
        using var store = ClipStore.InMemory();
        var e = Assert.Throws<ImportRejectedException>(() => HistoryImport.ImportDetailed(path, store, new ImportOptions()));
        Assert.Equal(expected, e.Reason);
        Assert.Null(e.InnerException);
        AssertContentFree(e.Message);
        Assert.Equal(before, Fingerprint(path));
        Assert.Equal(0, store.Count(new ClipFilter { Limit = 0 }));
        // the old contract entry point rejects the same way
        Assert.Equal(expected, Assert.Throws<ImportRejectedException>(() => HistoryImport.ImportDetailed(path, store)).Reason);
    }

    [Fact]
    public void DataTableAsView_IsRejected()
    {
        var path = Path.Combine(Dir, "view.db");
        Sql(path, "CREATE TABLE Main(lID INTEGER PRIMARY KEY, mText TEXT); CREATE TABLE RealData(a, b, c);" +
                  "CREATE VIEW Data AS SELECT a AS lParentID, b AS strClipBoardFormat, c AS ooData FROM RealData;");
        using var store = ClipStore.InMemory();
        var e = Assert.ThrowsAny<InvalidDataException>(() => HistoryImport.ImportDetailed(path, store, new ImportOptions()));
        AssertContentFree(e.Message);
    }

    [Fact]
    public void LockedSource_GivesClearBusyMessage_WithinBoundedTime()
    {
        var path = SmallSource();
        using var other = new SqliteConnection($"Data Source={path};Pooling=False");
        other.Open();
        using (var cmd = other.CreateCommand())
        {
            cmd.CommandText = "BEGIN EXCLUSIVE; INSERT INTO Main(lID, mText, bIsGroup, lParentID) VALUES(9999, 'SYNTHETIC-LOCKER', 0, -1);";
            cmd.ExecuteNonQuery();
        }
        using var store = ClipStore.InMemory();
        var sw = Stopwatch.StartNew();
        var e = Assert.Throws<ImportRejectedException>(() =>
            HistoryImport.ImportDetailed(path, store, new ImportOptions { BusyTimeout = TimeSpan.FromSeconds(1) }));
        sw.Stop();
        Assert.Equal(ImportRejectReason.Busy, e.Reason);
        Assert.Contains("close the other clipboard manager", e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"busy rejection took {sw.Elapsed}");
        AssertContentFree(e.Message);
        using (var cmd = other.CreateCommand()) { cmd.CommandText = "ROLLBACK"; cmd.ExecuteNonQuery(); }
    }

    // ---- 3. caps

    [Fact]
    public void RowCap_StopsAtTheLimit_AndCountsTheRest()
    {
        var path = SmallSource(5);
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(path, store, new ImportOptions { MaxRows = 3 });
        Assert.Equal(3, s.ClipsImported);
        Assert.Equal(2, s.SkippedByReason[ImportSkipReasons.RowCap]);
        Assert.Equal(2, s.Skipped);
    }

    [Fact]
    public void ByteCap_StopsTheRun_AndCountsTheRest()
    {
        using var f = new SourceFixture(Dir);
        for (var i = 0; i < 10; i++)
        {
            var id = f.Row("");
            f.Data(id, "CF_UNICODETEXT", Utf16(Synthetic(i) + new string('x', 400)));
        }
        f.Dispose();
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions { MaxTotalBytes = 3_000 });
        Assert.InRange(s.ClipsImported, 1, 9);
        Assert.Equal(10, s.ClipsImported + s.SkippedByReason[ImportSkipReasons.ByteCap]);
        Assert.True(s.BytesRead <= 3_000);
    }

    [Fact]
    public void OversizeBlob_IsSkipped_WithReason_AndTooManyFormatsAreCounted()
    {
        using var f = new SourceFixture(Dir);
        var big = f.Row("SYNTHETIC-BIG");
        f.Data(big, "CF_UNICODETEXT", Utf16(new string('b', 2_000)));
        var many = f.Row("SYNTHETIC-MANY");
        f.Data(many, "CF_UNICODETEXT", Utf16("SYNTHETIC-MANY"));
        f.Data(many, "Rich Text Format", Encoding.ASCII.GetBytes("{\\rtf1 SYNTHETIC}"));
        f.Data(many, "HTML Format", CfHtml.WrapBytes("<b>SYNTHETIC</b>"));
        f.Dispose();
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions { MaxFormatBytes = 1_024, MaxFormatsPerClip = 2 });
        Assert.Equal(1, s.ClipsImported);
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.BlobTooLarge]);
        Assert.Equal(1, s.FormatsSkippedByReason[ImportSkipReasons.TooManyFormats]);
        var clip = store.Clips(new ClipFilter { Limit = 0 }).Single();
        Assert.Equal([ClipTypes.PlainText, ClipTypes.Rtf], store.Formats(clip.Id).Select(x => x.Type));
    }

    // ---- 4. malformed rows are skipped, never fatal

    [Fact]
    public void MalformedRows_AreSkipped_AndTheGoodRowsImported()
    {
        using var f = new SourceFixture(Dir);
        f.Text(Synthetic(1));
        var nullData = f.Row("SYNTHETIC-NULL-DATA"); f.Data(nullData, "CF_UNICODETEXT", null);
        var textData = f.Row("SYNTHETIC-TEXT-DATA"); f.Data(textData, "CF_UNICODETEXT", "SYNTHETIC stored as TEXT");
        var intData = f.Row("SYNTHETIC-INT-DATA"); f.Data(intData, "CF_UNICODETEXT", 12345L);
        var nullName = f.Row("SYNTHETIC-NULL-NAME"); f.Data(nullName, null, Utf16("SYNTHETIC"));
        var longName = f.Row("SYNTHETIC-LONG-NAME"); f.Data(longName, new string('N', 5_000), Utf16("SYNTHETIC"));
        f.Row("SYNTHETIC-NO-DATA");
        f.Text(Synthetic(2));
        f.Dispose();

        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        Assert.Equal(2, s.ClipsImported);
        Assert.Equal(6, s.Skipped);
        Assert.Equal(5, s.SkippedByReason[ImportSkipReasons.Malformed]);
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.NoUsableFormat]);
        Assert.Equal([Synthetic(1), Synthetic(2)], store.Clips(new ClipFilter { Limit = 0 }).Select(c => c.Text).Order());
        AssertContentFree(s.ToUserMessage());
    }

    // ---- 5. cancellation

    [Fact]
    public void CancelledBeforeStart_ImportsNothing()
    {
        var path = SmallSource(4);
        using var store = ClipStore.InMemory();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var s = HistoryImport.ImportDetailed(path, store, new ImportOptions { CancellationToken = cts.Token });
        Assert.True(s.Cancelled);
        Assert.Equal(0, s.ClipsImported);
        Assert.Equal(0, store.Count(new ClipFilter { Limit = 0 }));
        Assert.Contains("cancelled", s.ToUserMessage(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CancelledMidImport_KeepsWhatWasImported_NoPartialClip()
    {
        using var f = new SourceFixture(Dir);
        for (var i = 0; i < 10; i++)
        {
            var id = f.Row(Synthetic(i));
            f.Data(id, "CF_UNICODETEXT", Utf16(Synthetic(i)));
            f.Data(id, "Rich Text Format", Encoding.ASCII.GetBytes("{\\rtf1 " + Synthetic(i) + "}"));
        }
        f.Dispose();
        using var store = ClipStore.InMemory();
        using var cts = new CancellationTokenSource();
        var inserted = 0;
        store.Changed += (_, _) => { if (store.Count(new ClipFilter { Limit = 0 }) >= 3 && ++inserted == 1) cts.Cancel(); };
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions { CancellationToken = cts.Token });
        Assert.True(s.Cancelled);
        Assert.Equal(3, s.ClipsImported);
        Assert.Equal(7, s.SkippedByReason[ImportSkipReasons.Cancelled]);
        var clips = store.Clips(new ClipFilter { Limit = 0 });
        Assert.Equal(3, clips.Count);
        foreach (var c in clips)
        {
            Assert.Equal([ClipTypes.PlainText, ClipTypes.Rtf], store.Formats(c.Id).Select(x => x.Type));
            Assert.Equal(HistoryImport.ImportedSourceApp, c.SourceApp);
            Assert.True(c.Date.ToUnixTimeSeconds() > 1_600_000_000);
        }
    }

    // ---- provenance, dates, content-free summary

    [Fact]
    public void ImportedClips_CarryTheMarker_AndTheOriginalDates()
    {
        using var f = new SourceFixture(Dir);
        var g = f.Group("SYNTHETIC-GROUP");
        var a = f.Row(Synthetic(1), date: 1_650_000_000, lastPaste: 1_660_000_000, dontDelete: true, quickPaste: "SYNTHETIC-QP");
        f.Data(a, "CF_UNICODETEXT", Utf16(Synthetic(1)));
        var b = f.Row(Synthetic(2), parent: g, date: 1_640_000_000);
        f.Data(b, "CF_TEXT", Encoding.ASCII.GetBytes(Synthetic(2) + "\0"));
        f.Dispose();
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        Assert.Equal(2, s.ClipsImported);
        var all = store.Clips(new ClipFilter { Limit = 0 });
        Assert.All(all, c => Assert.Equal(HistoryImport.ImportedSourceApp, c.SourceApp));
        var ca = all.Single(c => c.Text == Synthetic(1));
        Assert.Equal(1_650_000_000, ca.Date.ToUnixTimeSeconds());
        Assert.Equal(1_660_000_000, ca.LastPasteDate.ToUnixTimeSeconds());
        Assert.True(ca.DontAutoDelete);
        Assert.Equal("SYNTHETIC-QP", ca.QuickPasteText);
        var cb = all.Single(c => c.Text == Synthetic(2));
        Assert.Equal(1_640_000_000, cb.Date.ToUnixTimeSeconds());
        Assert.Equal(store.FindGroup("SYNTHETIC-GROUP", -1), cb.ParentId);
        Assert.Equal("Ditto (imported)", HistoryImport.ImportedSourceApp);   // stable, documented value
    }

    [Fact]
    public void SummaryMessage_HasCountsAndReasonNamesOnly()
    {
        using var f = new SourceFixture(Dir);
        f.Text(Synthetic(1));
        var odd = f.Row("SYNTHETIC-ODD");
        f.Data(odd, "SYNTHETIC-App-Format-Name", Encoding.UTF8.GetBytes("SYNTHETIC-PAYLOAD"));
        f.Data(odd, "CF_ENHMETAFILE", Encoding.UTF8.GetBytes("SYNTHETIC-EMF"));
        f.Dispose();
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        var msg = s.ToUserMessage();
        Assert.StartsWith("Imported 1 clip", msg);
        Assert.Contains("1 skipped", msg);
        Assert.Contains(ImportSkipReasons.CustomFormatDisabled, msg);
        Assert.Contains(ImportSkipReasons.UnsupportedFormat, msg);
        AssertContentFree(msg);
        Assert.DoesNotContain("App-Format", msg);
        Assert.Equal(s.Skipped, s.SkippedByReason.Values.Sum());
        Assert.Equal(s.ClipsImported, s.Imported);
    }

    // ---- scale: many rows, bounded time and memory

    /// 100 000 source rows with 1 000-character descriptions (~200 MB as .NET strings if they were all loaded). The
    /// store's per-clip insert cost (~2 ms here) makes importing all of them too slow for the suite, so the row cap is
    /// lowered to 2 000: phase 1 still sorts and scans all 100 000 rows; allocations prove rows are not materialised.
    [Fact]
    public void HundredThousandRows_ImportUnderTheRowCap_InBoundedTimeAndMemory()
    {
        const int rows = 100_000, cap = 2_000;
        using var f = new SourceFixture(Dir);
        var pad = new string('p', 1_000 - 17);
        f.Begin();
        for (var i = 0; i < rows; i++)
        {
            var id = f.Row("SYNTHETIC-" + i.ToString("D6") + "|" + pad);
            f.Data(id, "CF_UNICODETEXT", Utf16("SYNTHETIC-" + i.ToString("D6")));
        }
        f.Commit();
        f.Dispose();
        using var store = ClipStore.InMemory();
        var before = GC.GetTotalMemory(true);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions { MaxRows = cap });
        sw.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        var retained = GC.GetTotalMemory(true) - before;
        Assert.Equal(cap, s.ClipsImported);
        Assert.Equal(rows - cap, s.SkippedByReason[ImportSkipReasons.RowCap]);
        Assert.Equal(cap, store.Count(new ClipFilter { Limit = 0 }));
        Assert.True(sw.Elapsed < TimeSpan.FromMinutes(2), $"import took {sw.Elapsed}");
        Assert.True(allocated < 128L * 1024 * 1024, $"import allocated {allocated} bytes on its thread");
        Assert.True(retained < 64L * 1024 * 1024, $"managed heap grew by {retained} bytes");
        Console.WriteLine($"[measure] source {rows} rows (1000-char descriptions), row cap {cap}: {s.ClipsImported} imported in " +
                          $"{sw.Elapsed.TotalSeconds:F1} s ({sw.Elapsed.TotalMilliseconds / cap:F2} ms/clip); thread allocations " +
                          $"{allocated / (1024 * 1024)} MiB; retained managed heap {retained / 1024} KiB");
    }

    // ---- privacy guard

    [Fact]
    public void Guard_FlagsPathsUnderTheOtherAppsDataFolder_WithoutTouchingTheFileSystem()
    {
        var forbidden = @"C:\Users\SYNTHETIC-USER\AppData\Roaming\Ditto";
        string[] allowed = [@"D:\tmp\clipfox-d02-tests"];
        Assert.Equal(2, HistoryImportGuard.Violations(
            [forbidden + @"\Ditto.db", forbidden + @"\SYNTHETIC-guard-probe\x.db"], forbidden, allowed).Count(v => v.StartsWith("forbidden", StringComparison.Ordinal)));
        Assert.Single(HistoryImportGuard.Violations([@"E:\elsewhere\x.db"], forbidden, allowed));
        Assert.Empty(HistoryImportGuard.Violations([@"D:\tmp\clipfox-d02-tests\abc\history.db"], forbidden, allowed));
        // a sibling folder whose name only starts with "Ditto" is not the forbidden folder, but is still outside the roots
        Assert.DoesNotContain(HistoryImportGuard.Violations([@"C:\Users\SYNTHETIC-USER\AppData\Roaming\DittoX\a.db"], forbidden, allowed), v => v.StartsWith("forbidden", StringComparison.Ordinal));
        Assert.EndsWith(@"\Ditto", HistoryImportGuard.ForbiddenRoot);
    }

    [Fact]
    public void Importer_RecordsThePathItOpens()
    {
        var path = SmallSource(1);
        using var store = ClipStore.InMemory();
        HistoryImport.ImportDetailed(path, store, new ImportOptions());
        Assert.Contains(path, ImportPathAudit.Snapshot());
        var missing = Path.Combine(Dir, "SYNTHETIC-missing.db");
        Assert.Throws<FileNotFoundException>(() => HistoryImport.ImportDetailed(missing, store, new ImportOptions()));
        Assert.Contains(missing, ImportPathAudit.Snapshot());
    }

    // ---- helpers

    internal static void AssertContentFree(string message)
    {
        Assert.DoesNotContain("SYNTHETIC", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(HistoryImportKit.Root, message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("clipfox-d02-tests", message, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] Bytes(int n, ulong seed)
    {
        var rng = new SplitMix64(seed);
        var b = new byte[n];
        for (var i = 0; i < n; i++) b[i] = (byte)rng.Next();
        return b;
    }

    private static void Sql(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
