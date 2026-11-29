using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core;

/// Thin wrapper over a SqliteConnection: `?` placeholders (rewritten to `$pN`), bound values only, optional
/// active transaction. Not thread-safe by itself (ClipStore serialises access with its lock).
internal sealed class SqliteDb : IDisposable
{
    public SqliteConnection Connection { get; }
    private SqliteTransaction? _tx;
    private int _txDepth;
    private static readonly ConcurrentDictionary<string, (string Sql, int Count)> RewriteCache = new();

    public SqliteDb(string connectionString)
    {
        Connection = new SqliteConnection(connectionString);
        Connection.Open();
    }

    // Commands behind open readers. Disposing a reader does not dispose its command, and an undisposed command keeps
    // its prepared statement alive — SQLite then defers closing the file (on Windows the file stays locked) and
    // statement handles pile up in a long-running app. Commands are disposed as soon as their reader is closed.
    private readonly List<(SqliteCommand Command, SqliteDataReader Reader)> _openReaders = new();

    private void DisposeClosedReaders()
    {
        for (var i = _openReaders.Count - 1; i >= 0; i--)
        {
            if (!_openReaders[i].Reader.IsClosed) continue;
            _openReaders[i].Command.Dispose();
            _openReaders.RemoveAt(i);
        }
    }

    public void Dispose()
    {
        foreach (var (command, reader) in _openReaders)
        {
            try { reader.Dispose(); } catch { }
            try { command.Dispose(); } catch { }
        }
        _openReaders.Clear();
        _tx?.Dispose();
        Connection.Dispose();
    }

    /// Rewrites `?` placeholders (outside quoted literals) to `$p1`, `$p2`, …
    internal static (string Sql, int Count) Rewrite(string sql) => RewriteCache.GetOrAdd(sql, static s =>
    {
        var sb = new StringBuilder(s.Length + 16);
        var n = 0;
        char quote = '\0';
        foreach (var c in s)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                sb.Append(c);
                continue;
            }
            if (c is '\'' or '"') { quote = c; sb.Append(c); continue; }
            if (c == '?') { n++; sb.Append("$p").Append(n); continue; }
            sb.Append(c);
        }
        return (sb.ToString(), n);
    });

    public SqliteCommand Command(string sql, IReadOnlyList<object?>? args = null)
    {
        var (text, count) = Rewrite(sql);
        var cmd = Connection.CreateCommand();
        cmd.CommandText = text;
        cmd.Transaction = _tx;
        var a = args ?? [];
        if (a.Count != count) throw new ArgumentException($"SQL expects {count} parameters, got {a.Count}");
        for (var i = 0; i < count; i++)
        {
            var v = a[i];
            var p = cmd.CreateParameter();
            p.ParameterName = "$p" + (i + 1);
            switch (v)
            {
                case null: p.Value = DBNull.Value; break;
                case bool b: p.Value = b ? 1L : 0L; break;
                case int x: p.Value = (long)x; break;
                case byte[] bytes: p.Value = bytes; p.SqliteType = SqliteType.Blob; break;
                default: p.Value = v; break;
            }
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    public int Run(string sql, params object?[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteNonQuery();
    }

    /// Executes constant SQL (DDL, PRAGMA). Never pass user data here.
    public void Exec(string sql)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _tx;
        cmd.ExecuteNonQuery();
    }

    public long? ScalarLong(string sql, params object?[] args)
    {
        using var cmd = Command(sql, args);
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? null : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
    }

    public double? ScalarDouble(string sql, params object?[] args)
    {
        using var cmd = Command(sql, args);
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? null : Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
    }

    public SqliteDataReader Query(string sql, params object?[] args)
    {
        DisposeClosedReaders();
        var cmd = Command(sql, args);
        try
        {
            var reader = cmd.ExecuteReader(System.Data.CommandBehavior.Default);
            _openReaders.Add((cmd, reader));
            return reader;
        }
        catch
        {
            cmd.Dispose();
            throw;
        }
    }

    /// Number of readers whose commands are still tracked (tests).
    internal int TrackedReaderCount { get { DisposeClosedReaders(); return _openReaders.Count; } }

    /// Nested-safe transaction: only the outermost call begins / commits; any exception rolls everything back.
    public T Transaction<T>(Func<T> body)
    {
        if (_txDepth > 0)
        {
            _txDepth++;
            try { return body(); } finally { _txDepth--; }
        }
        _tx = Connection.BeginTransaction();
        _txDepth = 1;
        try
        {
            var r = body();
            _tx.Commit();
            return r;
        }
        catch
        {
            try { _tx.Rollback(); } catch { /* already rolled back */ }
            throw;
        }
        finally
        {
            _tx.Dispose();
            _tx = null;
            _txDepth = 0;
        }
    }

    public void Transaction(Action body) => Transaction(() => { body(); return 0; });

    // MARK: REGEXP

    /// Registers `regexp(pattern, value)` so that `value REGEXP pattern` works. Patterns are compiled (cached, bounded),
    /// matched with a timeout; input is capped at 100k characters; an invalid pattern or a timeout evaluates to false.
    public void RegisterRegexp(RegexCache cache)
    {
        Connection.CreateFunction<string?, string?, bool>("regexp",
            (pattern, value) => pattern is not null && value is not null && cache.Matches(pattern, value),
            isDeterministic: true);
    }

    public static string Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetValue(i) switch
    {
        string s => s,
        byte[] b => Encoding.UTF8.GetString(b),
        var o => Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    public static byte[] Blob(SqliteDataReader r, int i) => r.IsDBNull(i) ? [] : r.GetValue(i) switch
    {
        byte[] b => b,
        string s => Encoding.UTF8.GetBytes(s),
        _ => [],
    };

    public static long Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetValue(i) switch
    {
        long l => l,
        double d => double.IsFinite(d) ? (long)d : 0,
        string s => long.TryParse(s, out var v) ? v : 0,
        _ => 0,
    };

    public static double Double(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetValue(i) switch
    {
        double d => d,
        long l => l,
        string s => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0,
        _ => 0,
    };
}

/// Small bounded cache of compiled regular expressions. Thread-safe.
internal sealed class RegexCache
{
    public const int MaxInputChars = 100_000;
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);
    private const int MaxEntries = 32;
    private readonly object _lock = new();
    private readonly Dictionary<string, Regex?> _compiled = new();

    public Regex? Get(string pattern)
    {
        lock (_lock)
        {
            if (_compiled.TryGetValue(pattern, out var hit)) return hit;
            if (_compiled.Count >= MaxEntries) _compiled.Clear();
            Regex? re;
            try { re = new Regex(pattern, RegexOptions.CultureInvariant, Timeout); }
            catch (ArgumentException) { re = null; }
            _compiled[pattern] = re;
            return re;
        }
    }

    public bool Matches(string pattern, string value)
    {
        var re = Get(pattern);
        if (re is null) return false;
        var input = value.Length > MaxInputChars ? value[..MaxInputChars] : value;
        try { return re.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
