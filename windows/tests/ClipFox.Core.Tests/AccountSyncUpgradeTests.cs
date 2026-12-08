using System.Text;
using System.Text.Json;
using ClipFox.Core;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core.Tests;

/// T-U1 (design §14.2): 2.0.0 / 2.0.1 / 2.0.2-shaped databases migrate additively; the old column set still reads; the
/// folder sync (.dmsync, "ClipFox Sync") keeps writing and reading DMSYNC1 exactly as before.
///
/// The three release tags carry the same schema code: `git show v2.0.0|v2.0.1|v2.0.2:windows/src/ClipFox.Core/Store/ClipStore.cs`
/// has a byte-identical Migrate() block (checked with md5sum on 2026-12-07), so the three fixtures share the DDL below,
/// copied from that block. They differ in the synthetic rows (2.0.1 adds a locked clip, 2.0.2 adds a no-history marker
/// row and a legacy sticky-note marker). All data is synthetic (CF-SYNTH-TEXT-nnnn).
public class AccountSyncUpgradeTests
{
    /// Schema v2 DDL as shipped in 2.0.0–2.0.2 (CREATE from the v1 block + the v2 ALTERs).
    private const string V2Ddl = """
        CREATE TABLE Main(
          lID INTEGER PRIMARY KEY AUTOINCREMENT, lDate INTEGER NOT NULL, mText TEXT NOT NULL DEFAULT '',
          lShortCut INTEGER NOT NULL DEFAULT 0, lDontAutoDelete INTEGER NOT NULL DEFAULT 0, CRC INTEGER NOT NULL DEFAULT 0,
          bIsGroup INTEGER NOT NULL DEFAULT 0, lParentID INTEGER NOT NULL DEFAULT -1, QuickPasteText TEXT NOT NULL DEFAULT '',
          clipOrder REAL NOT NULL DEFAULT 0, clipGroupOrder REAL NOT NULL DEFAULT 0, globalShortCut INTEGER NOT NULL DEFAULT 0,
          lastPasteDate INTEGER NOT NULL DEFAULT 0, stickyClipOrder REAL NOT NULL DEFAULT -2147483647,
          stickyClipGroupOrder REAL NOT NULL DEFAULT -2147483647, MoveToGroupShortCut INTEGER NOT NULL DEFAULT 0,
          GlobalMoveToGroupShortCut INTEGER NOT NULL DEFAULT 0, sourceApp TEXT NOT NULL DEFAULT '');
        CREATE TABLE Data(lID INTEGER PRIMARY KEY AUTOINCREMENT, lParentID INTEGER NOT NULL REFERENCES Main(lID) ON DELETE CASCADE,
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

    /// The column list the 2.0.0–2.0.2 reader selects (ClipStore.MainColumns at those tags).
    private const string OldMainColumns =
        "Main.lID, Main.lDate, Main.mText, Main.lShortCut, Main.lDontAutoDelete, Main.CRC, Main.bIsGroup, " +
        "Main.lParentID, Main.QuickPasteText, Main.clipOrder, Main.clipGroupOrder, Main.globalShortCut, " +
        "Main.lastPasteDate, Main.stickyClipOrder, Main.stickyClipGroupOrder, Main.MoveToGroupShortCut, " +
        "Main.GlobalMoveToGroupShortCut, Main.sourceApp, Main.isLocked, Main.lockedText";

    /// The INSERT a 2.0.x build issues (no new columns).
    private const string OldInsert =
        "INSERT INTO Main(lDate, mText, lShortCut, lDontAutoDelete, CRC, bIsGroup, lParentID, QuickPasteText, clipOrder, clipGroupOrder, " +
        "globalShortCut, lastPasteDate, stickyClipOrder, stickyClipGroupOrder, MoveToGroupShortCut, GlobalMoveToGroupShortCut, sourceApp) " +
        "VALUES($d, $t, 0, 0, 0, 0, -1, '', $o, $o, 0, $d, -2147483647, -2147483647, 0, 0, 'old-build.exe')";

    private sealed record Row(long Date, string Text, long Parent = -1, bool Group = false, bool Locked = false, string Source = "test.exe");

    private static List<Row> RowsFor(string version)
    {
        var rows = new List<Row>
        {
            new(1_764_000_000, "Projects", Group: true),
            new(1_764_000_100, "CF-SYNTH-TEXT-0001"),
            new(1_764_000_200, "CF-SYNTH-TEXT-0002 https://example.com/cf/0001"),
            new(1_764_000_300, "CF-SYNTH-TEXT-0003 in a group", Parent: 1),
        };
        if (version is "2.0.1" or "2.0.2") rows.Add(new(1_764_000_400, "CF-SYNTH-TEXT-0004 locked", Locked: true));
        if (version == "2.0.2")
        {
            rows.Add(new(1_764_000_500, "CF-SYNTH-TEXT-0005 no-history copy"));
            rows.Add(new(1_764_000_600, "CF-SYNTH-TEXT-0006 note", Source: LegacyNames.NoteSourceApp));
        }
        return rows;
    }

    private static void CreateOldDatabase(string path, string version)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using (var ddl = c.CreateCommand()) { ddl.CommandText = V2Ddl; ddl.ExecuteNonQuery(); }
        var order = 1.0;
        foreach (var r in RowsFor(version))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO Main(lDate, mText, bIsGroup, lParentID, clipOrder, clipGroupOrder, lastPasteDate, sourceApp, isLocked, lockedText, CRC) " +
                              "VALUES($d, $t, $g, $p, $o, $o, $d, $s, $l, $lt, $crc)";
            var data = Encoding.UTF8.GetBytes(r.Text);
            cmd.Parameters.AddWithValue("$d", r.Date);
            cmd.Parameters.AddWithValue("$t", r.Locked ? ClipStore.LockedPlaceholder : r.Text);
            cmd.Parameters.AddWithValue("$g", r.Group ? 1 : 0);
            cmd.Parameters.AddWithValue("$p", r.Parent);
            cmd.Parameters.AddWithValue("$o", order++);
            cmd.Parameters.AddWithValue("$s", r.Source);
            cmd.Parameters.AddWithValue("$l", r.Locked ? 1 : 0);
            cmd.Parameters.AddWithValue("$lt", r.Locked ? new byte[] { 1, 2, 3 } : DBNull.Value);
            cmd.Parameters.AddWithValue("$crc", r.Group ? 0 : Crc32.ClipCrc([new ClipFormat(ClipTypes.PlainText, data)]));
            cmd.ExecuteNonQuery();
            if (r.Group) continue;
            using var d = c.CreateCommand();
            d.CommandText = "INSERT INTO Data(lParentID, strClipBoardFormat, ooData, encrypted) VALUES(last_insert_rowid(), $f, $b, $e)";
            d.Parameters.AddWithValue("$f", ClipTypes.PlainText);
            d.Parameters.AddWithValue("$b", r.Locked ? new byte[] { 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9 } : data);
            d.Parameters.AddWithValue("$e", r.Locked ? 1 : 0);
            d.ExecuteNonQuery();
        }
    }

    private static List<string> Columns(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info('Main') ORDER BY cid";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static string SnapshotJson(SyncSnapshot s) => JsonSerializer.Serialize(s, SyncCodec.Json);

    /// What the 2.0.x folder-sync writer produces from these rows, built independently of the store (newest first,
    /// unlocked clips only, groups as "g<id>").
    private static SyncSnapshot ExpectedSnapshot(string version, string deviceId, double createdAt)
    {
        var rows = RowsFor(version);
        var snap = new SyncSnapshot { DeviceId = deviceId, DeviceName = "Upgrade PC", CreatedAt = createdAt };
        snap.Groups.Add(new SyncGroup("g1", "Projects"));
        var clips = rows.Select((r, i) => (Row: r, Id: i + 1L)).Where(x => !x.Row.Group && !x.Row.Locked).OrderByDescending(x => x.Row.Date);
        foreach (var (r, id) in clips)
        {
            var formats = new List<SyncFormat> { new(ClipTypes.PlainText, Encoding.UTF8.GetBytes(r.Text)) };
            snap.Clips.Add(new SyncClip
            {
                ContentHash = SyncHash.ContentHash(formats.Select(f => (f.Type, f.Data))),
                Date = r.Date, LastPasteDate = r.Date, Description = r.Text, QuickPasteText = "",
                NeverAutoDelete = false, StickyTop = false, StickyLast = false,
                GroupUid = r.Parent == 1 ? "g1" : null, Formats = formats,
            });
        }
        return snap;
    }

    [Theory]
    [InlineData("2.0.0")]
    [InlineData("2.0.1")]
    [InlineData("2.0.2")]
    public void T_U1_OldDatabaseMigratesAdditively_OldReaderStillWorks_FolderSyncUnchanged(string version)
    {
        var dir = TestUtil.TempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"clipfox-{version}.db");
        try
        {
            CreateOldDatabase(path, version);
            List<string> before;
            using (var c = new SqliteConnection($"Data Source={path};Pooling=False")) { c.Open(); before = Columns(c); }
            Assert.DoesNotContain("NoCloud", before);

            // 1. migrate (automatic on open), twice: idempotent
            var deviceId = "0F0E0D0C-0B0A-4908-8706-050403020100";
            const double createdAt = 1_764_100_000.5;
            SyncSnapshot snapshot;
            using (var store = new ClipStore(path))
            {
                Assert.Equal(RowsFor(version).Count(r => !r.Group), store.Count(new ClipFilter { Limit = 0 }));
                foreach (var id in store.ClipIdsAfter(0)) Assert.Equal(new ClipSyncMeta(false, ClipSyncState.Local, null), store.SyncMeta(id));
                var engine = new SyncEngine(store, new SyncOptions { DeviceId = deviceId, DeviceName = "Upgrade PC", Iterations = 100_000 });
                snapshot = engine.MakeSnapshot(DateTimeOffset.FromUnixTimeMilliseconds((long)(createdAt * 1000)));
            }
            using (var again = new ClipStore(path)) Assert.Equal(2L, again.RawScalar("PRAGMA user_version"));

            using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                c.Open();
                var after = Columns(c);
                // additive: every old column keeps its position; the three new ones are appended
                Assert.Equal(before, after.Take(before.Count));
                Assert.Equal(["NoCloud", "SyncState", "SyncItemId"], after.Skip(before.Count));
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA user_version";
                Assert.Equal(2L, cmd.ExecuteScalar());

                // 2. the 2.0.x reader (explicit old column list) still reads every row unchanged
                cmd.CommandText = "SELECT " + OldMainColumns + " FROM Main ORDER BY lID";
                using (var r = cmd.ExecuteReader())
                {
                    var n = 0;
                    var rows = RowsFor(version);
                    while (r.Read())
                    {
                        Assert.Equal(20, r.FieldCount);
                        var want = rows[n];
                        Assert.Equal(want.Locked ? ClipStore.LockedPlaceholder : want.Text, r.GetString(2));
                        Assert.Equal(want.Date, r.GetInt64(1));
                        n++;
                    }
                    Assert.Equal(rows.Count, n);
                }
                // 3. a 2.0.x build writing after the migration (rollback) still works; defaults fill the new columns
                cmd.CommandText = OldInsert;
                cmd.Parameters.AddWithValue("$d", 1_764_000_900L);
                cmd.Parameters.AddWithValue("$t", "CF-SYNTH-TEXT-0099 written by old build");
                cmd.Parameters.AddWithValue("$o", 99.0);
                Assert.Equal(1, cmd.ExecuteNonQuery());
                cmd.Parameters.Clear();
                cmd.CommandText = "INSERT INTO Data(lParentID, strClipBoardFormat, ooData, encrypted) VALUES(last_insert_rowid(), 'public.utf8-plain-text', $b, 0)";
                cmd.Parameters.AddWithValue("$b", Encoding.UTF8.GetBytes("CF-SYNTH-TEXT-0099 written by old build"));
                Assert.Equal(1, cmd.ExecuteNonQuery());
                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT NoCloud, SyncState, SyncItemId IS NULL FROM Main WHERE mText = 'CF-SYNTH-TEXT-0099 written by old build'";
                using var r2 = cmd.ExecuteReader();
                Assert.True(r2.Read());
                Assert.Equal(0L, r2.GetInt64(0));
                Assert.Equal(0L, r2.GetInt64(1));
                Assert.Equal(1L, r2.GetInt64(2));
            }

            // 4. folder sync: the snapshot from the migrated database is byte-identical (JSON plaintext) to what the 2.0.x
            //    writer produces from the same rows; the container is still DMSYNC1 and round-trips.
            var expected = ExpectedSnapshot(version, deviceId, createdAt);
            Assert.Equal(SnapshotJson(expected), SnapshotJson(snapshot));
            var blob = SyncCodec.Seal(snapshot, SyncCompatTests.FixturePassphrase, 100_000);
            Assert.Equal("DMSYNC1"u8.ToArray(), blob[..7]);
            Assert.Equal(1, blob[7]);
            Assert.Equal(SnapshotJson(snapshot), SnapshotJson(SyncCodec.Open(blob, SyncCompatTests.FixturePassphrase)));

            // 5. a real "ClipFox Sync" folder: the migrated store pushes, a fresh 2.0.x-shaped peer reads it, and the
            //    existing cross-platform fixtures still decode and merge into the migrated store.
            var cloud = Path.Combine(dir, "cloud");
            Directory.CreateDirectory(cloud);
            using (var store = new ClipStore(path))
            {
                var engine = new SyncEngine(store, new SyncOptions { DeviceId = deviceId, DeviceName = "Upgrade PC", Iterations = 100_000 });
                var mac = SyncCodec.Open(File.ReadAllBytes(Path.Combine(TestUtil.FixturesDir, "mac-snapshot.dmsync")), SyncCompatTests.FixturePassphrase);
                Assert.Equal(4, engine.Merge(mac).Imported);
                var win = SyncCodec.Open(File.ReadAllBytes(Path.Combine(TestUtil.FixturesDir, "win-snapshot.dmsync")), SyncCompatTests.FixturePassphrase);
                Assert.Equal(4, engine.Merge(win).Imported);
                var res = engine.SyncNow(cloud, SyncCompatTests.FixturePassphrase);
                Assert.True(res.Ok, res.HardError);
                Assert.True(res.Pushed);
                Assert.True(File.Exists(Path.Combine(cloud, SyncFolder.DirectoryName, SyncFolder.DeviceFileName(deviceId))));
            }
            var peerPath = Path.Combine(dir, "peer.db");
            CreateOldDatabase(peerPath, "2.0.0");
            using (var peer = new ClipStore(peerPath))
            {
                var peerEngine = new SyncEngine(peer, new SyncOptions { DeviceName = "Peer", Iterations = 100_000, Push = false });
                var res = peerEngine.SyncNow(cloud, SyncCompatTests.FixturePassphrase);
                Assert.True(res.Ok, res.HardError);
                // the peer already has 2.0.0's three clips: it imports the version's extra unlocked clips, the row the
                // "old build" wrote after the migration, and the 4 + 4 fixture clips
                var extras = RowsFor(version).Count(r => !r.Group && !r.Locked) - 3;
                Assert.Equal(extras + 1 + 8, res.Merge.Imported);
                Assert.Contains(peer.Clips(new ClipFilter { Limit = 0 }), c => c.Text.StartsWith("Hello from macOS", StringComparison.Ordinal));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void NoCloudFlagIsStoredAndDoesNotChangeFolderSync()
    {
        using var store = ClipStore.InMemory();
        var id = TestUtil.Add(store, "CF-SYNTH-TEXT-0010 no-cloud marker");
        store.SetNoCloud(id, true);
        Assert.Equal(new ClipSyncMeta(true, ClipSyncState.Local, null), store.SyncMeta(id));
        // folder sync keeps its 2.0.x behaviour (it does not read NoCloud)
        var engine = new SyncEngine(store, new SyncOptions());
        Assert.Single(engine.MakeSnapshot().Clips);
        store.SetSyncState(id, ClipSyncState.Sent, "7d1c7f5e-1111-4222-8333-944455556666");
        Assert.Equal(id, store.ClipIdForSyncItem("7d1c7f5e-1111-4222-8333-944455556666"));
        Assert.Null(store.SyncMeta(99_999));
    }
}
