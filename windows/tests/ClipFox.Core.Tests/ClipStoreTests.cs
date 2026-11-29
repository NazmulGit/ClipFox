using System.Text;
using System.Text.RegularExpressions;
using ClipFox.Core;
using Microsoft.Data.Sqlite;
using static ClipFox.Core.Tests.TestUtil;

namespace ClipFox.Core.Tests;

public class ClipStoreTests
{
    [Fact]
    public void NoteMarkersFromBeforeTheRenameAreUpgradedOnOpen()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "notes.db");
        try
        {
            long id;
            using (var s = new ClipStore(path))
            {
                id = s.AddClip([Text("a note")], "a note", LegacyNames.NoteSourceApp).Id;
                s.AddClip([Text("other")], "other", "notepad.exe");
            }
            using (var s = new ClipStore(path))
            {
                Assert.Equal(StickyNoteMarker.SourceApp, s.Clip(id)!.SourceApp);
                Assert.Equal(0, s.UpgradeLegacyNoteMarkers());
                Assert.Contains(s.Clips(new ClipFilter { Limit = 0 }), c => c.SourceApp == "notepad.exe");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // MARK: dedupe

    [Fact]
    public void DedupeBumpsExistingTopLevelClip()
    {
        using var s = ClipStore.InMemory();
        var r = s.AddClip([Text("a")], "a", "");
        Assert.Equal(AddResultKind.Inserted, r.Kind);
        Add(s, "b");
        var r2 = s.AddClip([Text("a")], "a", "");
        Assert.Equal(new AddResult(AddResultKind.DuplicateBumped, r.Id), r2);
        Assert.Equal(["a", "b"], Texts(s));
        Assert.Equal(2, s.Count(new ClipFilter()));
    }

    [Fact]
    public void EmptyFormatsRejected()
    {
        using var s = ClipStore.InMemory();
        Assert.Equal(AddResultKind.Rejected, s.AddClip([], "x", "").Kind);
    }

    [Fact]
    public void BackToBackModeComparesOnlyLastInserted()
    {
        using var s = ClipStore.InMemory();
        var o = new AddOptions { AllowDuplicates = true };
        var a = Add(s, "a", options: o);
        Assert.Equal(new AddResult(AddResultKind.DuplicateBumped, a), s.AddClip([Text("a")], "a", "", -1, o));
        Add(s, "b", options: o);
        Assert.Equal(AddResultKind.Inserted, s.AddClip([Text("a")], "a", "", -1, o).Kind);
        Assert.Equal(["a", "b", "a"], Texts(s));
        o.AllowBackToBackDuplicates = true;
        Assert.Equal(AddResultKind.Inserted, s.AddClip([Text("a")], "a", "", -1, o).Kind);
        Assert.Equal(4, s.Count(new ClipFilter()));
    }

    [Fact]
    public void ClipsCapturedIntoGroupAreNotDeduped()
    {
        using var s = ClipStore.InMemory();
        var g = s.CreateGroup("G");
        Add(s, "x", g);
        Add(s, "x", g);
        Assert.Equal(2, s.Children(g).Count);
    }

    [Fact]
    public void CrcMatchesZlibAndCoversTypeAndData()
    {
        Assert.Equal(0xCBF43926u, Crc32.Checksum("123456789"u8));
        Assert.Equal(0xCBF43926u, Crc32.Checksum("6789"u8, Crc32.Checksum("12345"u8)));
        var a = Crc32.ClipCrc([new ClipFormat("t1", "x"u8.ToArray())]);
        var b = Crc32.ClipCrc([new ClipFormat("t2", "x"u8.ToArray())]);
        Assert.NotEqual(a, b);
        // clipCRC = running CRC over type bytes then data bytes, stored signed (same as macOS).
        var expected = unchecked((int)Crc32.Checksum(Encoding.UTF8.GetBytes(ClipTypes.PlainText + "hello")));
        Assert.Equal(expected, Crc32.ClipCrc([Text("hello")]));
    }

    [Fact]
    public void AddStoresMetadata()
    {
        using var s = ClipStore.InMemory();
        var id = Add(s, "hello");
        var c = s.Clip(id)!;
        Assert.Equal("hello", c.Text);
        Assert.Equal("test", c.SourceApp);
        Assert.Equal(ClipConstants.TopLevelParent, c.ParentId);
        Assert.False(c.IsSticky);
        Assert.False(c.WasPasted);
        Assert.Equal(c.ClipOrder, c.ClipGroupOrder);
        Assert.Equal(Crc32.ClipCrc([Text("hello")]), c.Crc);
        Assert.Equal("hello"u8.ToArray(), s.Data(id, ClipTypes.PlainText));
        Assert.Equal([(ClipTypes.PlainText, 5)], s.FormatTypes(id));
    }

    // MARK: ordering & stickies

    [Fact]
    public void OrderingMoveTopBottomUpDown()
    {
        using var s = ClipStore.InMemory();
        var a = Add(s, "a"); var b = Add(s, "b"); var c = Add(s, "c");
        Assert.Equal(["c", "b", "a"], Texts(s));
        s.MoveToBottom(c);
        Assert.Equal(["b", "a", "c"], Texts(s));
        s.MoveUp(c, null);
        Assert.Equal(["b", "c", "a"], Texts(s));
        s.MoveDown(b, null);
        Assert.Equal(["c", "b", "a"], Texts(s));
        s.MoveToTop(a);
        Assert.Equal(["a", "c", "b"], Texts(s));
        s.MoveUp(a, null);   // already top: no-op
        Assert.Equal(["a", "c", "b"], Texts(s));
        s.MarkPasted(b, moveToTop: true);
        Assert.Equal(["b", "a", "c"], Texts(s));
    }

    [Fact]
    public void RenormalisesWhenGapTooSmall()
    {
        using var s = ClipStore.InMemory();
        var ids = new[] { "a", "b", "c", "d" }.Select(x => Add(s, x)).ToList();
        for (var i = 0; i < ids.Count; i++)
        {
            var c = s.Clip(ids[i])!;
            c.ClipOrder = 1.0 + i * 1e-9;
            s.Update(c);
        }
        Assert.Equal(["d", "c", "b", "a"], Texts(s));
        s.MoveUp(ids[0], null);
        Assert.Equal(["d", "c", "a", "b"], Texts(s));
        var orders = s.Clips(new ClipFilter()).Select(c => c.ClipOrder).ToList();
        for (var i = 1; i < orders.Count; i++) Assert.True(orders[i - 1] - orders[i] >= 1e-6);
    }

    [Fact]
    public void StickyOrdering()
    {
        using var s = ClipStore.InMemory();
        var a = Add(s, "a"); var b = Add(s, "b"); Add(s, "c");
        s.MakeTopSticky(a, false);
        Assert.Equal(["a", "c", "b"], Texts(s));
        s.MakeLastSticky(b, false);
        Assert.Equal(["a", "b", "c"], Texts(s));
        Assert.True(s.Clip(b)!.IsSticky);
        s.MakeTopSticky(b, false);
        Assert.Equal(["b", "a", "c"], Texts(s));
        s.RemoveSticky(b);
        Assert.Equal(ClipConstants.StickySentinel, s.Clip(b)!.StickyClipOrder);
        Assert.Equal(["a", "c", "b"], Texts(s));
        Add(s, "d", options: new AddOptions { ReplaceTopSticky = true });
        Assert.False(s.Clip(a)!.IsSticky);
        Assert.Equal("d", Texts(s)[0]);
    }

    [Fact]
    public void StickyValuesStartAtOneAndSentinelMeansNotSticky()
    {
        using var s = ClipStore.InMemory();
        var a = Add(s, "a"); var b = Add(s, "b");
        Assert.Equal(-2147483647, s.Clip(a)!.StickyClipOrder);
        s.MakeTopSticky(a, false);
        Assert.Equal(1, s.Clip(a)!.StickyClipOrder);
        s.MakeLastSticky(b, false);
        Assert.Equal(0, s.Clip(b)!.StickyClipOrder);
    }

    [Fact]
    public void ReplaceTopStickyOnExistingClip()
    {
        using var s = ClipStore.InMemory();
        var a = Add(s, "a"); var b = Add(s, "b"); var c = Add(s, "c");
        s.MakeTopSticky(a, false);
        s.MakeLastSticky(b, false);
        s.ReplaceTopSticky(c, false);
        Assert.False(s.Clip(a)!.IsSticky);
        Assert.True(s.Clip(b)!.IsSticky);
        Assert.True(s.Clip(c)!.IsSticky);
        Assert.Equal("c", Texts(s)[0]);
        var g = s.CreateGroup("G");
        var x = Add(s, "x", g); var y = Add(s, "y", g);
        s.MakeTopSticky(x, true);
        s.ReplaceTopSticky(y, true);
        Assert.Equal(ClipConstants.StickySentinel, s.Clip(x)!.StickyClipGroupOrder);
        Assert.NotEqual(ClipConstants.StickySentinel, s.Clip(y)!.StickyClipGroupOrder);
    }

    [Fact]
    public void GroupOrderingAndListModes()
    {
        using var s = ClipStore.InMemory();
        var g = s.CreateGroup("Group");
        var sub = s.CreateGroup("Sub", g);
        Add(s, "top");
        var x = Add(s, "inGroup1", g);
        Add(s, "inGroup2", g);
        Assert.Equal(["inGroup2", "inGroup1", "Sub"], Texts(s, new ClipFilter { ParentId = g }));
        s.MakeTopSticky(x, true);
        Assert.Equal(["inGroup1", "inGroup2", "Sub"], Texts(s, new ClipFilter { ParentId = g }));
        Assert.Equal(["inGroup2", "inGroup1", "top"], Texts(s));
        Assert.Equal(["top"], Texts(s, new ClipFilter { ShowAllClipsInMainList = false }));
        Assert.Equal(["top", "Group"], Texts(s, new ClipFilter { ShowAllClipsInMainList = false, ShowGroupsInMainList = true }));
        Assert.Equal(["Group", "Sub"], s.Groups().Select(c => c.Text));
        s.Move([g], sub);   // cycle guard
        Assert.Equal(-1, s.Clip(g)!.ParentId);
    }

    [Fact]
    public void LimitOffsetAndCount()
    {
        using var s = ClipStore.InMemory();
        for (var i = 0; i < 10; i++) Add(s, "c" + i);
        Assert.Equal(["c9", "c8", "c7"], Texts(s, new ClipFilter { Limit = 3 }));
        Assert.Equal(["c6", "c5"], Texts(s, new ClipFilter { Limit = 2, Offset = 3 }));
        Assert.Equal(10, s.Clips(new ClipFilter { Limit = 0 }).Count);
        Assert.Equal(10, s.Count(new ClipFilter { Limit = 3 }));
    }

    // MARK: deletion

    [Fact]
    public void DeletingGroupReparentsChildrenAndCascadesData()
    {
        using var s = ClipStore.InMemory();
        var g = s.CreateGroup("G");
        var child = Add(s, "child", g);
        var other = Add(s, "other");
        Assert.Equal(1, s.Delete([g]));
        Assert.Null(s.Clip(g));
        Assert.Equal(-1, s.Clip(child)!.ParentId);
        Assert.Equal(2, s.Stats().Formats);
        s.Delete([other]);
        Assert.Empty(s.Formats(other));
        Assert.Equal(1, s.Stats().Formats);
    }

    [Fact]
    public void MoveAndCopyToGroup()
    {
        using var s = ClipStore.InMemory();
        var g = s.CreateGroup("G");
        var a = Add(s, "a");
        s.Move([a], g);
        Assert.Equal(g, s.Clip(a)!.ParentId);
        var copies = s.CopyClips([a], -1);
        Assert.Single(copies);
        Assert.Equal("a"u8.ToArray(), s.Formats(copies[0])[0].Data);
        s.Move([a], -1);
        Assert.Empty(s.Children(g));
    }

    [Fact]
    public void ReplaceFormatsAndDeleteFormatRecomputeCrc()
    {
        using var s = ClipStore.InMemory();
        var id = Add(s, "a");
        s.ReplaceFormats(id, [Text("b"), new ClipFormat(ClipTypes.Html, "<b>b</b>"u8.ToArray())], "B");
        var c = s.Clip(id)!;
        Assert.Equal("B", c.Text);
        Assert.Equal(Crc32.ClipCrc(s.Formats(id)), c.Crc);
        s.DeleteFormat(s.Formats(id)[1].Id);
        Assert.Equal(Crc32.ClipCrc([Text("b")]), s.Clip(id)!.Crc);
    }

    // MARK: retention

    [Fact]
    public void RetentionRespectsProtectionRules()
    {
        using var s = ClipStore.InMemory();
        var old1 = Add(s, "old1");
        var keep = Add(s, "dontAutoDelete");
        var sticky = Add(s, "sticky");
        var shortcut = Add(s, "shortcut");
        var g = s.CreateGroup("G");
        var grouped = Add(s, "grouped", g);
        var old2 = Add(s, "old2");
        var newest = Add(s, "newest");
        var c = s.Clip(keep)!; c.DontAutoDelete = true; s.Update(c);
        s.MakeTopSticky(sticky, false);
        c = s.Clip(shortcut)!; c.Shortcut = 123; s.Update(c);

        Assert.Equal(2, s.ApplyRetention(1, null));
        Assert.Null(s.Clip(old1));
        Assert.Null(s.Clip(old2));
        foreach (var id in new[] { keep, sticky, shortcut, grouped, newest, g }) Assert.NotNull(s.Clip(id));

        Assert.Equal(1, s.ApplyRetention(null, 5, DateTimeOffset.UtcNow.AddDays(10)));
        Assert.Null(s.Clip(newest));
        Assert.Equal(0, s.ApplyRetention(0, 0));
    }

    [Fact]
    public void DeleteNonUsedAndDeleteAll()
    {
        using var s = ClipStore.InMemory();
        Add(s, "plain");
        var keep = Add(s, "keep");
        var c = s.Clip(keep)!; c.DontAutoDelete = true; s.Update(c);
        var g = s.CreateGroup("G");
        Add(s, "inGroup", g);
        Assert.Equal(1, s.DeleteNonUsedClips());
        Assert.Equal(3, s.Count(new ClipFilter { ShowGroupsInMainList = true }));
        Assert.Equal(3, s.DeleteAll());
        Assert.Equal((0, 0, 0), (s.Stats().Clips, s.Stats().Groups, s.Stats().Formats));
    }

    [Fact]
    public void DeleteDataRemovesTypesAndEmptyClips()
    {
        using var s = ClipStore.InMemory();
        var id = s.AddClip([Text("t"), new ClipFormat(ClipTypes.Png, [1, 2, 3])], "t", "").Id;
        s.DeleteData([id], [ClipTypes.Png]);
        Assert.Equal([ClipTypes.PlainText], s.Formats(id).Select(f => f.Type));
        Assert.Equal(Crc32.ClipCrc([Text("t")]), s.Clip(id)!.Crc);
        s.DeleteData([id], [ClipTypes.PlainText]);
        Assert.Null(s.Clip(id));
    }

    [Fact]
    public void ChangedEventFires()
    {
        using var s = ClipStore.InMemory();
        var n = 0;
        s.Changed += (_, _) => Interlocked.Increment(ref n);
        var id = Add(s, "a");
        s.MoveToTop(id);
        s.Delete([id]);
        Assert.True(n >= 3);
    }

    // MARK: security

    [Fact]
    public void SqlInjectionStoredVerbatim()
    {
        using var s = ClipStore.InMemory();
        var evil = "'); DROP TABLE Main; -- \" OR 1=1 %_\\";
        var id = Add(s, evil);
        Add(s, "harmless");
        Assert.Equal(evil, s.Clip(id)!.Text);
        Assert.Equal(Encoding.UTF8.GetBytes(evil), s.Data(id, ClipTypes.PlainText));
        Assert.Equal([id], s.Clips(new ClipFilter { Search = new SearchQuery("\"DROP TABLE Main; --\"") }).Select(c => c.Id));
        Assert.Equal([id], s.Clips(new ClipFilter { Search = new SearchQuery(evil, SearchQuery.Mode.Contains) }).Select(c => c.Id));
        Assert.Empty(s.Clips(new ClipFilter { Search = new SearchQuery("x' OR '1'='1") }));
        Assert.Empty(s.Clips(new ClipFilter { Search = new SearchQuery("'; DELETE FROM Main; --", SearchQuery.Mode.Regex) }));
        Assert.Equal(2, s.Count(new ClipFilter()));
    }

    [Fact]
    public void SourcesUseBoundParametersOnly()
    {
        var dir = Path.Combine(TestUtil.FixturesDir, "..", "..", "..", "src", "ClipFox.Core");
        var files = new[] { "Store/ClipStore.cs", "Store/SearchQuery.cs", "Store/SqliteDb.cs", "Import/HistoryImport.cs" };
        var keywords = new[] { "SELECT", "INSERT", "UPDATE", "DELETE", "WHERE", "LIKE", "REGEXP", "GLOB", "ORDER BY" };
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(Path.Combine(dir, file));
            for (var n = 0; n < lines.Length; n++)
            {
                var line = lines[n];
                if (!keywords.Any(line.Contains)) continue;
                // No interpolated strings carrying SQL (except the whitelisted constant column list in the importer).
                if (line.Contains("$\"") && !line.Contains("substr({c.Name}")) Assert.Fail($"interpolated SQL at {file}:{n + 1}: {line.Trim()}");
            }
        }
    }

    [Fact]
    public void RegexSearchWorksAndBadPatternsMatchNothing()
    {
        using var s = ClipStore.InMemory();
        var a = Add(s, "order 12345");
        Add(s, "no digits");
        Assert.Equal([a], s.Clips(new ClipFilter { Search = new SearchQuery(@"\d{5}", SearchQuery.Mode.Regex) }).Select(c => c.Id));
        Assert.Equal([a], s.Clips(new ClipFilter { Search = new SearchQuery("ORDER", SearchQuery.Mode.Regex) }).Select(c => c.Id));
        Assert.Empty(s.Clips(new ClipFilter { Search = new SearchQuery("([", SearchQuery.Mode.Regex) }));
        // catastrophic pattern on a long input: bounded by the match timeout / input cap, never hangs
        Add(s, new string('a', 50_000) + "!");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        s.Clips(new ClipFilter { Search = new SearchQuery("^(a+)+$", SearchQuery.Mode.Regex) });
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void SearchScopes()
    {
        using var s = ClipStore.InMemory();
        var aid = s.AddClip([Text("the needle inside")], "first", "").Id;
        var bid = s.AddClip([Text("second apple")], "second apple", "").Id;
        var b = s.Clip(bid)!; b.QuickPasteText = "qp-key"; s.Update(b);
        Assert.Empty(s.Clips(new ClipFilter { Search = new SearchQuery("needle") }));
        Assert.Equal([aid], s.Clips(new ClipFilter { Search = new SearchQuery("needle") { SearchFullText = true } }).Select(c => c.Id));
        Assert.Equal([aid], s.Clips(new ClipFilter { Search = new SearchQuery("/f needle") }).Select(c => c.Id));
        Assert.Equal([bid], s.Clips(new ClipFilter { Search = new SearchQuery("/q qp-key") }).Select(c => c.Id));
        Assert.Equal([aid], s.Clips(new ClipFilter { Search = new SearchQuery("NOT apple") }).Select(c => c.Id));
        Assert.Equal(2, s.Clips(new ClipFilter { Search = new SearchQuery("first OR apple") }).Count);
        Assert.Equal([bid], s.Clips(new ClipFilter { Search = new SearchQuery("sec*ple") }).Select(c => c.Id));
        Assert.Equal([bid], s.Clips(new ClipFilter { Search = new SearchQuery("SECOND") }).Select(c => c.Id));
        Assert.Empty(s.Clips(new ClipFilter { Search = new SearchQuery("SECOND") { CaseInsensitive = false } }));
        Assert.Equal(2, s.Clips(new ClipFilter { Search = new SearchQuery("   ") }).Count);
    }

    // MARK: file database

    [Fact]
    public void FileDatabaseSchemaV2PermissionsAndReopen()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "sub", "clipfox.db");
        try
        {
            using (var s = new ClipStore(path))
            {
                Add(s, "hello");
                Assert.True(s.Stats().DatabaseBytes > 0);
                var backup = Path.Combine(dir, "backup.db");
                s.Backup(backup);
                using var restored = new ClipStore(backup);
                Assert.Equal(["hello"], Texts(restored));
            }
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(path)!));
            }
            using (var reopened = new ClipStore(path))
            {
                Assert.Equal(["hello"], Texts(reopened));
                reopened.Vacuum();
            }
            using var raw = new SqliteConnection($"Data Source={path};Pooling=False");
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            Assert.Equal(2L, cmd.ExecuteScalar());
            cmd.CommandText = "SELECT group_concat(name) FROM pragma_table_info('Main')";
            var cols = (string)cmd.ExecuteScalar()!;
            foreach (var col in new[] { "lID", "lDate", "mText", "lShortCut", "lDontAutoDelete", "CRC", "bIsGroup", "lParentID", "QuickPasteText",
                         "clipOrder", "clipGroupOrder", "globalShortCut", "lastPasteDate", "stickyClipOrder", "stickyClipGroupOrder",
                         "MoveToGroupShortCut", "GlobalMoveToGroupShortCut", "sourceApp", "isLocked", "lockedText" })
                Assert.Contains(col, cols.Split(','));
            cmd.CommandText = "SELECT group_concat(name) FROM pragma_table_info('Data')";
            Assert.Equal("lID,lParentID,strClipBoardFormat,ooData,encrypted", cmd.ExecuteScalar());
            cmd.CommandText = "SELECT group_concat(name) FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%'";
            var idx = ((string)cmd.ExecuteScalar()!).Split(',');
            foreach (var i in new[] { "Main_TopLevel", "Main_InGroup2", "Main_CRC", "Main_ParentId", "Main_ClipOrder", "Data_ParentId_Format" })
                Assert.Contains(i, idx);
            cmd.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", cmd.ExecuteScalar());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void MigratesV1DatabaseToV2()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "v1.db");
        try
        {
            using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE Main(lID INTEGER PRIMARY KEY AUTOINCREMENT, lDate INTEGER NOT NULL, mText TEXT NOT NULL DEFAULT '',
                      lShortCut INTEGER NOT NULL DEFAULT 0, lDontAutoDelete INTEGER NOT NULL DEFAULT 0, CRC INTEGER NOT NULL DEFAULT 0,
                      bIsGroup INTEGER NOT NULL DEFAULT 0, lParentID INTEGER NOT NULL DEFAULT -1, QuickPasteText TEXT NOT NULL DEFAULT '',
                      clipOrder REAL NOT NULL DEFAULT 0, clipGroupOrder REAL NOT NULL DEFAULT 0, globalShortCut INTEGER NOT NULL DEFAULT 0,
                      lastPasteDate INTEGER NOT NULL DEFAULT 0, stickyClipOrder REAL NOT NULL DEFAULT -2147483647,
                      stickyClipGroupOrder REAL NOT NULL DEFAULT -2147483647, MoveToGroupShortCut INTEGER NOT NULL DEFAULT 0,
                      GlobalMoveToGroupShortCut INTEGER NOT NULL DEFAULT 0, sourceApp TEXT NOT NULL DEFAULT '');
                    CREATE TABLE Data(lID INTEGER PRIMARY KEY AUTOINCREMENT, lParentID INTEGER NOT NULL REFERENCES Main(lID) ON DELETE CASCADE,
                      strClipBoardFormat TEXT NOT NULL, ooData BLOB NOT NULL);
                    CREATE TABLE CopyBuffers(lID INTEGER PRIMARY KEY AUTOINCREMENT, lClipID INTEGER, lCopyBuffer INTEGER);
                    INSERT INTO Main(lDate, mText, clipOrder) VALUES(1700000000, 'old', 1);
                    INSERT INTO Data(lParentID, strClipBoardFormat, ooData) VALUES(1, 'public.utf8-plain-text', X'6F6C64');
                    PRAGMA user_version = 1;
                    """;
                cmd.ExecuteNonQuery();
            }
            using var s = new ClipStore(path);
            Assert.Equal(["old"], Texts(s));
            Assert.False(s.Clip(1)!.IsLocked);
            Assert.Equal(2L, s.RawScalar("PRAGMA user_version"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ConcurrentWritersAreSerialised()
    {
        using var s = ClipStore.InMemory();
        Parallel.For(0, 8, t =>
        {
            for (var i = 0; i < 25; i++)
            {
                var id = Add(s, $"t{t}-{i}");
                s.MoveToTop(id);
                s.Clips(new ClipFilter { Limit = 5 });
            }
        });
        Assert.Equal(200, s.Count(new ClipFilter()));
    }

    [Fact]
    public void RewriteSkipsQuotedLiterals()
    {
        var (sql, n) = SqliteDb.Rewrite("SELECT '?' FROM t WHERE a = ? AND b LIKE ? ESCAPE '\\'");
        Assert.Equal(2, n);
        Assert.Equal("SELECT '?' FROM t WHERE a = $p1 AND b LIKE $p2 ESCAPE '\\'", sql);
        Assert.Matches(new Regex(@"\$p1"), sql);
    }
}
