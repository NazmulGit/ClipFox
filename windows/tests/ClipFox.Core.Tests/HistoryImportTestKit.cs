using System.Security.Cryptography;
using System.Text;
using ClipFox.Core;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core.Tests;

/// Test root of the history-import tests: D:/tmp/clipfox-d02-tests/&lt;guid&gt; on the dev PC, the system temp folder
/// elsewhere (CI). Tests delete only the directories they created.
internal static class HistoryImportKit
{
    public static readonly string Root = Directory.Exists("D:/tmp")
        ? Path.GetFullPath("D:/tmp/clipfox-d02-tests")
        : Path.Combine(Path.GetTempPath(), "clipfox-d02-tests");

    public static string NewDir()
    {
        var d = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    /// Deletes a directory this kit created (only below Root).
    public static void Remove(string dir)
    {
        SqliteConnection.ClearAllPools();
        var full = Path.GetFullPath(dir);
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        try { Directory.Delete(full, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static string Synthetic(int n) => $"SYNTHETIC-CLIP-{n:D6}";

    public static byte[] Utf16(string s) => [.. Encoding.Unicode.GetBytes(s), 0, 0];

    /// SHA-256, size, last-write time and the directory listing: the source and its folder must be unchanged.
    public static string Fingerprint(string file)
    {
        var info = new FileInfo(file);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        var listing = string.Join("|", Directory.GetFiles(info.DirectoryName!).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        return $"{hash};{info.Length};{info.LastWriteTimeUtc.Ticks};{listing}";
    }
}

/// Builds a synthetic source database with the table / column names the importer reads (Main, Data). Fake content only.
internal sealed class SourceFixture : IDisposable
{
    public readonly string Path;
    private readonly SqliteConnection _c;
    private SqliteTransaction? _tx;
    private long _nextId = 1;

    public SourceFixture(string dir, string name = "history.db", bool modern = true, bool wal = false)
    {
        Path = System.IO.Path.Combine(dir, name);
        _c = new SqliteConnection($"Data Source={Path};Pooling=False");
        _c.Open();
        if (wal) Exec("PRAGMA journal_mode=WAL");
        Exec(modern
            ? """
              CREATE TABLE Main(lID INTEGER PRIMARY KEY AUTOINCREMENT, lDate INTEGER, mText TEXT, lShortCut INTEGER,
                lDontAutoDelete INTEGER, CRC INTEGER, bIsGroup INTEGER, lParentID INTEGER, QuickPasteText TEXT,
                clipOrder REAL, clipGroupOrder REAL, globalShortCut INTEGER, lastPasteDate INTEGER, stickyClipOrder REAL,
                stickyClipGroupOrder REAL, MoveToGroupShortCut INTEGER, GlobalMoveToGroupShortCut INTEGER);
              CREATE TABLE Data(lID INTEGER PRIMARY KEY AUTOINCREMENT, lParentID INTEGER, strClipBoardFormat TEXT, ooData BLOB);
              CREATE TABLE Types(lID INTEGER PRIMARY KEY AUTOINCREMENT, TypeText TEXT);
              """
            : """
              CREATE TABLE Main(lID INTEGER PRIMARY KEY AUTOINCREMENT, lDate INTEGER, mText TEXT, lShortCut INTEGER,
                lDontAutoDelete INTEGER, CRC INTEGER, bIsGroup INTEGER, lParentID INTEGER, QuickPasteText TEXT);
              CREATE TABLE Data(lID INTEGER PRIMARY KEY AUTOINCREMENT, lParentID INTEGER, strClipBoardFormat TEXT, ooData BLOB);
              """);
        Modern = modern;
    }

    public bool Modern { get; }

    public void Exec(string sql, params (string, object?)[] p)
    {
        using var cmd = _c.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void Begin() => _tx = _c.BeginTransaction();
    public void Commit() { _tx?.Commit(); _tx?.Dispose(); _tx = null; }

    /// Adds a Main row; returns its lID.
    public long Row(string text, long parent = -1, bool group = false, long? date = null, long lastPaste = 0,
        bool dontDelete = false, string quickPaste = "")
    {
        var id = _nextId++;
        var d = date ?? 1_600_000_000 + id;
        if (Modern)
            Exec("INSERT INTO Main(lID, lDate, mText, lShortCut, lDontAutoDelete, CRC, bIsGroup, lParentID, QuickPasteText, clipOrder, lastPasteDate) " +
                 "VALUES($i,$d,$t,0,$k,0,$g,$p,$q,$o,$lp)",
                ("$i", id), ("$d", d), ("$t", text), ("$k", dontDelete ? 1 : 0), ("$g", group ? 1 : 0), ("$p", parent), ("$q", quickPaste),
                ("$o", (double)id), ("$lp", lastPaste));
        else
            Exec("INSERT INTO Main(lID, lDate, mText, lShortCut, lDontAutoDelete, CRC, bIsGroup, lParentID, QuickPasteText) VALUES($i,$d,$t,0,$k,0,$g,$p,$q)",
                ("$i", id), ("$d", d), ("$t", text), ("$k", dontDelete ? 1 : 0), ("$g", group ? 1 : 0), ("$p", parent), ("$q", quickPaste));
        return id;
    }

    public long Group(string name, long parent = -1) => Row(name, parent, group: true);

    /// Adds a Data row. `data` may be byte[] (BLOB), string (TEXT), long (INTEGER) or null (NULL).
    public void Data(long parent, string? format, object? data) =>
        Exec("INSERT INTO Data(lParentID, strClipBoardFormat, ooData) VALUES($p,$f,$d)", ("$p", parent), ("$f", format), ("$d", data));

    /// A text clip (CF_UNICODETEXT).
    public long Text(string text, long parent = -1)
    {
        var id = Row(text, parent);
        Data(id, "CF_UNICODETEXT", HistoryImportKit.Utf16(text));
        return id;
    }

    public void Dispose()
    {
        Commit();
        _c.Dispose();
        SqliteConnection.ClearAllPools();
    }
}

/// Privacy guard: the importer records every path it opens (ImportPathAudit); none may be under another app's real
/// data folder (%APPDATA%\Ditto), and every one must be under a test root. Pure string checks, no file-system access.
internal static class HistoryImportGuard
{
    public static string ForbiddenRoot =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ditto");

    /// Test roots: this kit's root and the temp prefix of the older HistoryImportTests (TestUtil.TempDir).
    public static IReadOnlyList<string> AllowedRoots =>
        [HistoryImportKit.Root, System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clipfox-tests-")];

    public static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
        string full, r;
        try
        {
            full = System.IO.Path.GetFullPath(SourceDatabase.PlainPath(path));   // \\?\ forms compare as plain paths
            r = System.IO.Path.GetFullPath(SourceDatabase.PlainPath(root));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        full = full.Replace('/', '\\');
        r = r.Replace('/', '\\');
        if (r.EndsWith('\\')) return full.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        // a root without a trailing separator matches itself, its children, or (for a prefix such as "clipfox-tests-") names starting with it
        return full.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    public static List<string> Violations(IEnumerable<string> recorded, string forbiddenRoot, IReadOnlyList<string> allowedRoots)
    {
        var bad = new List<string>();
        foreach (var p in recorded)
        {
            if (IsUnder(p, forbiddenRoot + "\\") || string.Equals(System.IO.Path.GetFullPath(SourceDatabase.PlainPath(p)).TrimEnd('\\'), forbiddenRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                bad.Add("forbidden: " + p);
            else if (!allowedRoots.Any(r => IsUnder(p, r)))
                bad.Add("outside the test roots: " + p);
        }
        return bad;
    }

    public static void AssertClean()
    {
        var v = Violations(ImportPathAudit.Snapshot(), ForbiddenRoot, AllowedRoots);
        Assert.True(v.Count == 0, "history import touched a path outside the test roots: " + string.Join("; ", v));
    }
}

/// Base of the history-import tests: own directory below the test root, guard checked after every test.
public abstract class HistoryImportTestBase : IDisposable
{
    internal readonly string Dir = HistoryImportKit.NewDir();

    public void Dispose()
    {
        HistoryImportKit.Remove(Dir);
        HistoryImportGuard.AssertClean();
        GC.SuppressFinalize(this);
    }
}
