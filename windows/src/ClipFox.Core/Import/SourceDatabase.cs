// Opens a history database chosen by the user, strictly read-only, without creating or changing any file beside it.
// SQLite file header: https://www.sqlite.org/fileformat2.html#the_database_header (bytes 18/19 = 2: WAL mode).
// A plain read-only open of a WAL database creates the -shm / -wal files next to it (https://www.sqlite.org/wal.html#readonly),
// so a WAL file is opened with the "immutable" URI parameter (https://www.sqlite.org/uri.html#uriimmutable) when no
// write-ahead log exists, and refused while one exists (the other app is running or did not checkpoint).
using System.Text;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core;

internal sealed class SourceDatabase : IDisposable
{
    private static readonly byte[] SqliteMagic = Encoding.ASCII.GetBytes("SQLite format 3\0");

    public SqliteConnection Connection { get; }
    public HashSet<string> MainColumns { get; }
    public HashSet<string> DataColumns { get; }

    private SourceDatabase(SqliteConnection c, HashSet<string> main, HashSet<string> data)
    {
        Connection = c;
        MainColumns = main;
        DataColumns = data;
    }

    public void Dispose() => Connection.Dispose();

    public static SourceDatabase Open(string path, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(path);
        ImportPathAudit.Record(path);
        if (!File.Exists(path)) throw new FileNotFoundException("Database to import not found.", path);

        var head = ReadHeader(path);
        if (head.Length >= 19 && Encoding.ASCII.GetString(head, 4, 15) is "Standard Jet DB" or "Standard ACE DB")
            throw new ImportRejectedException(ImportRejectReason.AccessDatabase);
        if (head.Length < 100 || !head.AsSpan(0, 16).SequenceEqual(SqliteMagic))
            throw new ImportRejectedException(ImportRejectReason.NotSqlite);
        bool wal = head[18] == 2 || head[19] == 2;
        if (wal && (File.Exists(path + "-wal") || File.Exists(path + "-shm")))
            throw new ImportRejectedException(ImportRejectReason.InUse);

        var c = new SqliteConnection(BuildConnectionString(path, wal, options));
        try
        {
            Guard(() =>
            {
                c.Open();
                foreach (var pragma in new[] { "PRAGMA trusted_schema = OFF", "PRAGMA query_only = ON", "PRAGMA cell_size_check = ON", "PRAGMA mmap_size = 0" })
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = pragma;
                    cmd.ExecuteNonQuery();
                }
                return 0;
            });
            HashSet<string>? main = null, data = null;
            Guard(() =>
            {
                foreach (var t in new[] { "Main", "Data" })
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT type FROM sqlite_master WHERE name = $n COLLATE NOCASE LIMIT 1";
                    cmd.Parameters.AddWithValue("$n", t);
                    var type = cmd.ExecuteScalar() as string;
                    if (type is null) throw new ImportRejectedException(ImportRejectReason.NotClipboardHistory);
                    if (!type.Equals("table", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("source " + t + " is not a table");
                }
                main = TableColumns(c, mainTable: true);
                data = TableColumns(c, mainTable: false);
                return 0;
            });
            if (!main!.Contains("lID") || !data!.Contains("lParentID") || !data.Contains("strClipBoardFormat") || !data.Contains("ooData"))
                throw new ImportRejectedException(ImportRejectReason.NotClipboardHistory);
            // Both tables must be ordinary rowid tables (rows are read back by rowid).
            Guard(() =>
            {
                foreach (var probe in new[] { "SELECT rowid FROM Main LIMIT 1", "SELECT rowid FROM Data LIMIT 1" })
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = probe;
                    cmd.ExecuteScalar();
                }
                return 0;
            }, onOtherError: ImportRejectReason.NotClipboardHistory);
            return new SourceDatabase(c, main!, data!);
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    /// Connection string of the source (seam for tests). Two independent read-only layers: the open flags
    /// (Mode = ReadOnly) and the file: URI's mode=ro; a WAL file also gets immutable=1 (no locks, no -shm / -wal).
    /// PRAGMA query_only (set after the open) is a third layer, not the only one.
    internal static string BuildConnectionString(string path, bool wal, ImportOptions options) => new SqliteConnectionStringBuilder
    {
        DataSource = wal ? ImmutableUri(path) : ReadOnlyUri(path),
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false,
        DefaultTimeout = options.BusyTimeoutSeconds,
    }.ToString();

    /// Runs a source query; SQLite errors become content-free rejections (no SQLite message, no inner exception).
    public static T Guard<T>(Func<T> body, ImportRejectReason onOtherError = ImportRejectReason.Corrupt)
    {
        try { return body(); }
        catch (SqliteException e) { throw new ImportRejectedException(Classify(e, onOtherError), e.SqliteErrorCode); }
    }

    public static ImportRejectReason Classify(SqliteException e, ImportRejectReason other) => e.SqliteErrorCode switch
    {
        5 or 6 => ImportRejectReason.Busy,               // SQLITE_BUSY, SQLITE_LOCKED
        11 or 26 => ImportRejectReason.Corrupt,          // SQLITE_CORRUPT, SQLITE_NOTADB
        8 => ImportRejectReason.NeedsRecovery,           // SQLITE_READONLY (e.g. a hot journal that a read-only open can't roll back)
        14 => ImportRejectReason.InUse,                  // SQLITE_CANTOPEN
        _ => other,
    };

    public static bool IsBusy(SqliteException e) => e.SqliteErrorCode is 5 or 6;

    private static HashSet<string> TableColumns(SqliteConnection db, bool mainTable)
    {
        var cols = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.CommandText = mainTable ? "PRAGMA table_info(Main)" : "PRAGMA table_info(Data)";
        using var r = cmd.ExecuteReader();
        while (r.Read()) cols.Add(SqliteDb.Text(r, 1));
        return cols;
    }

    /// First 100 bytes (the SQLite header), read-only and sharing everything with the program that owns the file.
    private static byte[] ReadHeader(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            var buf = new byte[100];
            int n = 0, k;
            while (n < buf.Length && (k = fs.Read(buf, n, buf.Length - n)) > 0) n += k;
            return n == buf.Length ? buf : buf[..n];
        }
        catch (IOException) when (File.Exists(path)) { throw new ImportRejectedException(ImportRejectReason.Busy); }
        catch (UnauthorizedAccessException) { throw new ImportRejectedException(ImportRejectReason.InUse); }
    }

    /// The path without a Win32 device prefix: \\?\UNC\server\share -> \\server\share; \\?\C:\x and \\.\C:\x -> C:\x
    /// (an SQLite URI path can't carry the prefix).
    internal static string PlainPath(string path)
    {
        var p = path.Replace('/', '\\');
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + p[8..];
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal)) return p[4..];
        return path;
    }

    /// file: URI with mode=ro and immutable=1 (no locks, no -shm / -wal files). Every byte outside the unreserved set is
    /// percent-encoded, so '%', '?' and '#' in a path can't change the URI.
    internal static string ImmutableUri(string path) => FileUri(path) + "?mode=ro&immutable=1";

    /// file: URI with mode=ro only (rollback-journal files: normal locking, so a concurrent writer is still respected).
    internal static string ReadOnlyUri(string path) => FileUri(path) + "?mode=ro";

    private static string FileUri(string path)
    {
        var full = Path.GetFullPath(PlainPath(path)).Replace('\\', '/');
        // UNC "//server/share/..." -> file:////server/share/... ; drive "C:/..." -> file:///C:/...
        full = full.StartsWith("//", StringComparison.Ordinal) ? "//" + full : "///" + full.TrimStart('/');
        var sb = new StringBuilder("file:", full.Length + 32);
        foreach (var b in Encoding.UTF8.GetBytes(full))
        {
            char ch = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' or '_' or '~' or '/' or ':')) sb.Append(ch);
            else sb.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
