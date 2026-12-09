using ClipFox.Core;
using Microsoft.Data.Sqlite;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// CF-D02B goal 3, mutants M12 / M12b: the source database is opened read-only BY THE OPEN ITSELF, not only by
/// PRAGMA query_only. Pinned through the SourceDatabase seam (BuildConnectionString, the open Connection) and by
/// behaviour that a read-write open would change: a write attempt with query_only switched off, and a hot rollback
/// journal that a read-write open would roll back into the source file. Synthetic fixtures below the test root.
public class HistoryImportOpenModeTests : HistoryImportTestBase
{
    private string Source(bool wal = false, string name = "history.db")
    {
        using var f = new SourceFixture(Dir, name, wal: wal);
        f.Text(Synthetic(1));
        f.Text(Synthetic(2));
        return f.Path;
    }

    // ---- (i) / (ii) the connection string

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectionString_OpensReadOnly_ThroughBothTheFlagsAndTheUri(bool wal)
    {
        var path = Path.Combine(Dir, "SYNTHETIC folder %#?", "history.db");
        var b = new SqliteConnectionStringBuilder(SourceDatabase.BuildConnectionString(path, wal, new ImportOptions()));
        Assert.Equal(SqliteOpenMode.ReadOnly, b.Mode);
        Assert.False(b.Pooling);
        Assert.StartsWith("file:///", b.DataSource, StringComparison.Ordinal);
        var query = b.DataSource[(b.DataSource.IndexOf('?', StringComparison.Ordinal) + 1)..].Split('&');
        Assert.Contains("mode=ro", query);
        Assert.Equal(wal, query.Contains("immutable=1"));   // immutable only for WAL files (rollback files keep locking)
        Assert.Single(b.DataSource, c => c == '?');            // the path's own '?' is percent-encoded
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenedConnection_UsesThatConnectionString(bool wal)
    {
        var path = Source(wal);
        using var src = SourceDatabase.Open(path, new ImportOptions());
        var b = new SqliteConnectionStringBuilder(src.Connection.ConnectionString);
        Assert.Equal(SqliteOpenMode.ReadOnly, b.Mode);
        Assert.Contains("mode=ro", b.DataSource, StringComparison.Ordinal);
        Assert.Equal(SourceDatabase.BuildConnectionString(path, wal, new ImportOptions()), src.Connection.ConnectionString);
    }

    // ---- query-time proof: writes fail even with query_only switched off

    [Theory]
    [InlineData(false, "CREATE TABLE SyntheticWrite(a)")]
    [InlineData(false, "INSERT INTO Main(lID, mText, bIsGroup, lParentID) VALUES(9999, 'SYNTHETIC-WRITE', 0, -1)")]
    [InlineData(true, "CREATE TABLE SyntheticWrite(a)")]
    [InlineData(true, "INSERT INTO Main(lID, mText, bIsGroup, lParentID) VALUES(9999, 'SYNTHETIC-WRITE', 0, -1)")]
    public void Writes_FailOnTheImportersConnection_EvenWithQueryOnlyOff(bool wal, string write)
    {
        var path = Source(wal);
        var before = Fingerprint(path);
        using (var src = SourceDatabase.Open(path, new ImportOptions()))
        {
            using (var off = src.Connection.CreateCommand())
            {
                off.CommandText = "PRAGMA query_only = OFF";
                off.ExecuteNonQuery();
            }
            using (var check = src.Connection.CreateCommand())
            {
                check.CommandText = "PRAGMA query_only";
                Assert.Equal(0L, check.ExecuteScalar());   // the pragma layer really is off now
            }
            using var cmd = src.Connection.CreateCommand();
            cmd.CommandText = write;
            var e = Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
            Assert.Equal(8, e.SqliteErrorCode);   // SQLITE_READONLY: refused by the open mode
        }
        Assert.Equal(before, Fingerprint(path));
    }

    // ---- (iii) OS-level read-only source

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadOnlySourceFile_IsImported_WithoutChangingItsAttributesHashOrTime(bool wal)
    {
        var path = Source(wal);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        try
        {
            var attributes = File.GetAttributes(path);
            var before = Fingerprint(path);
            using var store = ClipStore.InMemory();
            var s = HistoryImport.ImportDetailed(path, store, new ImportOptions());
            Assert.Equal(2, s.ClipsImported);
            Assert.Equal(attributes, File.GetAttributes(path));
            Assert.Equal(before, Fingerprint(path));   // hash, size, mtime and the folder listing (no side files)
        }
        finally
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);   // so the test can remove its folder
        }
    }

    // ---- (iv) a source that a read-write open would have to write to: hot rollback journal

    /// Copies db + "-journal" while a writer holds an uncommitted transaction whose pages already spilled into the file:
    /// the copy is a database with a HOT journal (an interrupted write). Byte-range locks of SQLite on Windows sit far
    /// beyond these small files, so a share-everything read of both files is possible.
    private string HotJournalSource()
    {
        var live = Path.Combine(Dir, "live");
        Directory.CreateDirectory(live);
        var livePath = Path.Combine(live, "history.db");
        using (var f = new SourceFixture(live))
        {
            for (int i = 0; i < 20; i++) f.Text(Synthetic(i));
        }
        var copy = Path.Combine(Dir, "copy");
        Directory.CreateDirectory(copy);
        var copyPath = Path.Combine(copy, "history.db");
        using (var w = new SqliteConnection($"Data Source={livePath};Pooling=False"))
        {
            w.Open();
            using (var cmd = w.CreateCommand())
            {
                cmd.CommandText = "PRAGMA cache_size = 2; PRAGMA journal_mode = DELETE;";
                cmd.ExecuteNonQuery();
            }
            using var tx = w.BeginTransaction();
            using (var cmd = w.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE Main SET mText = 'SYNTHETIC-UNCOMMITTED-' || lID; " +
                                  "INSERT INTO Data(lParentID, strClipBoardFormat, ooData) SELECT lID, 'SYNTHETIC Pad', zeroblob(4000) FROM Main;";
                cmd.ExecuteNonQuery();
            }
            Assert.True(File.Exists(livePath + "-journal"));
            CopyShared(livePath, copyPath);
            CopyShared(livePath + "-journal", copyPath + "-journal");
            tx.Rollback();
        }
        Assert.True(new FileInfo(copyPath + "-journal").Length > 512);
        return copyPath;
    }

    private static void CopyShared(string from, string to)
    {
        using var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    [Fact]
    public void HotJournalSource_IsRejected_WithoutRollingItBack()
    {
        var path = HotJournalSource();
        var before = Fingerprint(path);   // includes the -journal file in the folder listing
        var journal = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path + "-journal")));
        using var store = ClipStore.InMemory();
        var e = Assert.Throws<ImportRejectedException>(() => HistoryImport.ImportDetailed(path, store, new ImportOptions()));
        Assert.Equal(ImportRejectReason.NeedsRecovery, e.Reason);
        Assert.Equal(0, store.Count(new ClipFilter { Limit = 0 }));
        Assert.Equal(before, Fingerprint(path));   // a read-write open would have rolled the journal back into the file
        Assert.True(File.Exists(path + "-journal"));
        Assert.Equal(journal, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path + "-journal"))));
    }
}
