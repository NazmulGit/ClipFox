using System.Text;
using System.Text.Json;
using ClipFox.Core;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core.Tests;

/// <summary>
/// Upgrade / rollback safety of the CF-I0 changes. Synthetic databases with the schema of ClipFox 2.0.0, 2.0.1 and 2.0.2
/// for Windows (all PRAGMA user_version 2; the CREATE / ALTER statements of ClipStore.Migrate are identical in the three
/// tags) are written with raw SQL, then opened by the current store. The new Windows-only types are ordinary Data rows:
/// no schema change, no version bump, so 2.0.x can still open a database written by this build (rollback).
/// Integrated with account sync (preview), the store also adds three additive Main columns on open (user_version stays
/// 2); the tests pin the schema to exactly the 2.0.2 schema plus those columns.
/// </summary>
public sealed class UpgradeTests : IDisposable
{
    private readonly string _dir = FakeClipboard.NewTestDir();
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Main / Data / CopyBuffers + indexes as created by ClipStore.Migrate in v2.0.0, v2.0.1 and v2.0.2.</summary>
    private const string Ddl202 = """
        CREATE TABLE Main(
          lID INTEGER PRIMARY KEY AUTOINCREMENT, lDate INTEGER NOT NULL, mText TEXT NOT NULL DEFAULT '',
          lShortCut INTEGER NOT NULL DEFAULT 0, lDontAutoDelete INTEGER NOT NULL DEFAULT 0, CRC INTEGER NOT NULL DEFAULT 0,
          bIsGroup INTEGER NOT NULL DEFAULT 0, lParentID INTEGER NOT NULL DEFAULT -1, QuickPasteText TEXT NOT NULL DEFAULT '',
          clipOrder REAL NOT NULL DEFAULT 0, clipGroupOrder REAL NOT NULL DEFAULT 0, globalShortCut INTEGER NOT NULL DEFAULT 0,
          lastPasteDate INTEGER NOT NULL DEFAULT 0, stickyClipOrder REAL NOT NULL DEFAULT -2147483647,
          stickyClipGroupOrder REAL NOT NULL DEFAULT -2147483647, MoveToGroupShortCut INTEGER NOT NULL DEFAULT 0,
          GlobalMoveToGroupShortCut INTEGER NOT NULL DEFAULT 0, sourceApp TEXT NOT NULL DEFAULT '');
        CREATE TABLE Data(
          lID INTEGER PRIMARY KEY AUTOINCREMENT, lParentID INTEGER NOT NULL REFERENCES Main(lID) ON DELETE CASCADE,
          strClipBoardFormat TEXT NOT NULL, ooData BLOB NOT NULL);
        CREATE TABLE CopyBuffers(lID INTEGER PRIMARY KEY AUTOINCREMENT, lClipID INTEGER, lCopyBuffer INTEGER);
        CREATE INDEX Main_TopLevel ON Main(stickyClipOrder DESC, bIsGroup, clipOrder DESC);
        CREATE INDEX Main_InGroup2 ON Main(lParentID, stickyClipGroupOrder DESC, bIsGroup, clipGroupOrder DESC);
        CREATE INDEX Main_CRC ON Main(CRC);
        CREATE INDEX Main_ParentId ON Main(lParentID);
        CREATE INDEX Main_ClipOrder ON Main(clipOrder DESC);
        CREATE INDEX Data_ParentId_Format ON Data(lParentID, strClipBoardFormat);
        ALTER TABLE Main ADD COLUMN isLocked INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE Main ADD COLUMN lockedText BLOB;
        ALTER TABLE Data ADD COLUMN encrypted INTEGER NOT NULL DEFAULT 0;
        PRAGMA user_version = 2;
        """;

    private static readonly (string Desc, (string Type, byte[] Data)[] Formats)[] History =
    [
        ("plain 😀 مرحبا e\u0301", [(ClipTypes.PlainText, Encoding.UTF8.GetBytes("plain 😀 مرحبا e\u0301"))]),
        ("rich", [(ClipTypes.PlainText, "rich"u8.ToArray()), (ClipTypes.Rtf, @"{\rtf1\ansi rich}"u8.ToArray()), (ClipTypes.Html, "<b>rich</b>"u8.ToArray())]),
        ("Copied File(s) - a.txt", [(ClipTypes.FileUrl, "file:///C:/x/a.txt"u8.ToArray())]),
        ("Image (1 × 1)", [(ClipTypes.Png, DibCodec.EncodePng(1, 1, [1, 2, 3, 255]))]),
    ];

    private string CreateLegacy(string version)
    {
        var path = Path.Combine(_dir, $"ClipFox-{version}.db");
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using (var cmd = c.CreateCommand()) { cmd.CommandText = Ddl202; cmd.ExecuteNonQuery(); }
        long order = 1;
        foreach (var (desc, formats) in History)
        {
            using var main = c.CreateCommand();
            main.CommandText = "INSERT INTO Main(lDate, mText, CRC, clipOrder, sourceApp) VALUES ($d, $t, $crc, $o, 'legacy.exe'); SELECT last_insert_rowid();";
            main.Parameters.AddWithValue("$d", 1_700_000_000L + order);
            main.Parameters.AddWithValue("$t", desc);
            main.Parameters.AddWithValue("$crc", (long)desc.GetHashCode(StringComparison.Ordinal));
            main.Parameters.AddWithValue("$o", (double)order++);
            long id = (long)main.ExecuteScalar()!;
            foreach (var (type, data) in formats)
            {
                using var d = c.CreateCommand();
                d.CommandText = "INSERT INTO Data(lParentID, strClipBoardFormat, ooData) VALUES ($p, $f, $b)";
                d.Parameters.AddWithValue("$p", id);
                d.Parameters.AddWithValue("$f", type);
                d.Parameters.AddWithValue("$b", data);
                d.ExecuteNonQuery();
            }
        }
        return path;
    }

    /// <summary>
    /// The only schema change of the release candidate: account sync (preview, P1) adds three columns to Main, additive
    /// and with user_version still 2 (docs/kb/account-sync.md, "Schema change and rollback"). The clipboard-parity types
    /// (P0) add none. Same ALTER statements as ClipStore.Migrate, so SQLite stores the same table SQL.
    /// </summary>
    private const string AccountSyncColumns = """
        ALTER TABLE Main ADD COLUMN NoCloud INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE Main ADD COLUMN SyncState INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE Main ADD COLUMN SyncItemId TEXT NULL;
        """;

    /// <summary>Schema a legacy 2.0.x database must have after this build opened it: the 2.0.2 schema + <see cref="AccountSyncColumns"/>.</summary>
    private (long Version, string Schema) ExpectedAfterOpen(string name)
    {
        var path = CreateLegacy(name);
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = AccountSyncColumns;
            cmd.ExecuteNonQuery();
        }
        return SchemaOf(path);
    }

    private static (long Version, string Schema) SchemaOf(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        c.Open();
        using var v = c.CreateCommand();
        v.CommandText = "PRAGMA user_version";
        long version = (long)v.ExecuteScalar()!;
        using var s = c.CreateCommand();
        s.CommandText = "SELECT group_concat(type || ':' || name || ':' || ifnull(sql, ''), '\n') FROM (SELECT * FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name)";
        return (version, (string)s.ExecuteScalar()!);
    }

    [Theory]
    [InlineData("2.0.0")]
    [InlineData("2.0.1")]
    [InlineData("2.0.2")]
    public void Upgrade_2_0_x_Database_OpensWithHistoryIntact_AndSchemaUnchanged(string version)
    {
        var path = CreateLegacy(version);
        var schemaBefore = SchemaOf(path);
        using (var store = new ClipStore(path))
        {
            var clips = store.Clips(new ClipFilter()).OrderBy(c => c.ClipOrder).ToList();
            Assert.Equal(History.Select(h => h.Desc), clips.Select(c => c.Text));
            for (int i = 0; i < History.Length; i++)
            {
                var stored = store.Formats(clips[i].Id).Select(f => (f.Type, Convert.ToHexString(f.Data))).ToList();
                Assert.Equal(History[i].Formats.Select(f => (f.Type, Convert.ToHexString(f.Data))), stored);
            }
            Assert.Empty(store.TypesWithPrefix(ClipTypes.VirtualFileCachePrefix));
        }
        var schemaAfter = SchemaOf(path);
        Assert.Equal(2, schemaAfter.Version);
        Assert.Equal(SchemaOf(CreateLegacy(version + "-fresh")), schemaBefore);
        Assert.Equal(ExpectedAfterOpen(version + "-expected").Schema, schemaAfter.Schema);   // only the additive account-sync columns
    }

    [Fact]
    public void Upgrade_NewWindowsTypes_InAnOldStore_AreAdditiveRows_AndSurviveReopen()
    {
        var path = CreateLegacy("2.0.2");
        var extras = new List<ClipFormat>
        {
            new(ClipTypes.FileUrl, "file:///D:/c/mail"u8.ToArray()),
            new(WinFormats.TypeFor("Designer Object")!, [1, 2, 3]),
            new(ClipTypes.HtmlContext, new CfHtmlContext("https://x.test/", "<p>", "</p>").Serialize()),
            new(ClipTypes.Emf, ParityShellMetafileTests.SyntheticEmf(0, 0, 1, 1)),
            new(ClipTypes.DropEffect, BitConverter.GetBytes(2u)),
            new(ClipTypes.VirtualFileCachePrefix + "f00d", "f00d"u8.ToArray()),
        };
        using (var store = new ClipStore(path)) store.AddClip(extras, "Copied File(s) - mail", "test");
        using (var store = new ClipStore(path))
        {
            var top = store.Clips(new ClipFilter()).OrderByDescending(c => c.ClipOrder).First();
            Assert.Equal(extras.Select(f => (f.Type, Convert.ToHexString(f.Data))), store.Formats(top.Id).Select(f => (f.Type, Convert.ToHexString(f.Data))));
            Assert.Equal([ClipTypes.VirtualFileCachePrefix + "f00d"], store.TypesWithPrefix(ClipTypes.VirtualFileCachePrefix));
            Assert.Equal(History.Length + 1, store.Clips(new ClipFilter()).Count);
        }
        Assert.Equal(ExpectedAfterOpen("2.0.2-expected"), SchemaOf(path));           // the new types add no table / column / version
    }

    [Fact]
    public void Rollback_DatabaseWithNewTypes_KeepsThe202SchemaAndVersion_AndDeletingAClipRemovesItsRows()
    {
        var path = CreateLegacy("2.0.2");
        long id;
        using (var store = new ClipStore(path))
        {
            id = store.AddClip([TestUtil.Text("with extras"), new ClipFormat(WinFormats.TypeFor("Designer Object")!, [9])], "with extras", "test").Id;
        }
        // What 2.0.2 checks on open: user_version 2 means "nothing to migrate"; the tables are the ones it created.
        var (version, schema) = SchemaOf(path);
        Assert.Equal(2, version);
        Assert.Equal(ExpectedAfterOpen("2.0.2-expected").Schema, schema);
        // 2.0.2 reads Data rows by type and ignores unknown types; they stay until their clip is deleted (ON DELETE CASCADE).
        using (var store = new ClipStore(path))
        {
            store.Delete([id]);
            Assert.Empty(store.TypesWithPrefix(ClipTypes.WinFormatPrefix));
        }
    }

    [Fact]
    public void Upgrade_SyncSnapshotOfALegacyDatabase_IsUnchangedByNewLocalOnlyClips()
    {
        var path = CreateLegacy("2.0.2");
        var opts = new SyncOptions { DeviceId = "0F0E0D0C-0B0A-0908-0706-050403020100", DeviceName = "Test", Iterations = 1000 };
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        using var store = new ClipStore(path);
        var before = new SyncEngine(store, opts).MakeSnapshot(now);
        Assert.Equal(History.Length - 1, before.Clips.Count);                         // file references never sync (2.0.2 rule)
        Assert.All(before.Clips, c => Assert.DoesNotContain(c.Formats, f => ClipTypes.IsLocalOnly(f.Type)));
        store.AddClip([new ClipFormat(WinFormats.TypeFor("Designer Object")!, [1])], "custom only", "test");
        store.AddClip([new ClipFormat(ClipTypes.VirtualFileCachePrefix + "abc", [1])], "marker only", "test");
        var after = new SyncEngine(store, opts).MakeSnapshot(now);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
    }

    [Fact]
    public void Rollback_NoteInTheKnowledgeBase_DescribesTheSafeDowngrade()
    {
        var dir = new DirectoryInfo(TestUtil.FixturesDir);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "kb", "rich-formats.md"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var kb = Path.Combine(dir!.FullName, "docs", "kb", "rich-formats.md");
        var text = File.ReadAllText(kb);
        Assert.Contains("Rollback", text);
        Assert.Contains("com.clipfox.win.", text);
        Assert.Contains("user_version", text);
        Assert.Contains("VirtualFiles", text);
    }

    [Fact]
    public void Upgrade_OldSettingsJson_LoadsWithEveryNewOptionOff()
    {
        var old = JsonSerializer.Deserialize<AppSettings>("""{"MaxClipSizeBytes":0,"MultiPasteSeparator":"[LF]"}""")!;
        Assert.False(old.KeepAllFormats);
        Assert.False(old.CaptureVirtualFiles);
        Assert.False(old.CopyFileContents);
        Assert.Equal("", old.ExcludedFormats);
    }
}
