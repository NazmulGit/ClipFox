// History import from another clipboard manager's SQLite database (Main / Data tables, Windows clipboard format names;
// see LegacyNames for its default location). Same rules as the macOS importer.
// The source is attacker-controlled: opened read-only and hardened, only real tables are read, fixed SELECTs only,
// sizes capped. Text (CF_UNICODETEXT, else CF_TEXT), "Rich Text Format", "HTML Format" and "PNG" are converted to the
// shared format types; everything else is skipped. Groups are recreated (reused when one with the same name exists).
using System.Text;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core;

public sealed class ImportSummary
{
    public int ClipsImported, GroupsCreated;
    /// Already present at top level (bumped instead of inserted).
    public int Duplicates;
    /// No importable formats (or locked rows of a ClipFox database).
    public int Skipped;
}

public static class HistoryImport
{
    /// Formats larger than this are skipped (bounded memory per clip).
    public const int MaxImportFormatBytes = 64 * 1024 * 1024;
    internal const int MaxImportTextChars = 100_000;

    /// Where the importable database lives by default (LegacyNames.ImportDatabaseDefaultPath).
    public static string DefaultPath => LegacyNames.ImportDatabaseDefaultPath;

    /// Contract API: (clips imported, clips not imported — no usable formats or already present).
    public static (int Imported, int Skipped) Import(string sourceDbPath, ClipStore into)
    {
        var s = ImportDetailed(sourceDbPath, into);
        return (s.ClipsImported, s.Skipped + s.Duplicates);
    }

    public static ImportSummary ImportDetailed(string sourceDbPath, ClipStore into, int maxFormatBytes = MaxImportFormatBytes)
    {
        using var src = OpenUntrusted(sourceDbPath);
        return Ingest(src, into, maxFormatBytes, ConvertWindowsFormats);
    }

    internal static SqliteConnection OpenUntrusted(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Database to import not found.", path);
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        var c = new SqliteConnection(cs);
        c.Open();
        try
        {
            foreach (var pragma in new[] { "PRAGMA trusted_schema = OFF", "PRAGMA query_only = ON", "PRAGMA cell_size_check = ON", "PRAGMA mmap_size = 0" })
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = pragma;
                cmd.ExecuteNonQuery();
            }
            foreach (var t in new[] { "Main", "Data" })
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT type FROM sqlite_master WHERE name = $n COLLATE NOCASE LIMIT 1";
                cmd.Parameters.AddWithValue("$n", t);
                if (cmd.ExecuteScalar() is string type && !type.Equals("table", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"source {t} is not a table");
            }
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    private sealed record SourceRow(long Id, long Date, string Text, bool IsGroup, long ParentId, bool DontAutoDelete,
        string QuickPasteText, double ClipOrder, long LastPasteDate, bool IsLocked);

    /// Fixed whitelist of Main columns read from a source database, with the literal used when absent.
    private static readonly (string Name, string Fallback)[] SourceColumns =
    [
        ("lID", "0"), ("lDate", "0"), ("mText", "''"), ("bIsGroup", "0"), ("lParentID", "-1"),
        ("lDontAutoDelete", "0"), ("QuickPasteText", "''"), ("clipOrder", "0"), ("lastPasteDate", "0"), ("isLocked", "0"),
    ];

    private static HashSet<string> TableColumns(SqliteConnection db, bool mainTable)
    {
        var cols = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.CommandText = mainTable ? "PRAGMA table_info(Main)" : "PRAGMA table_info(Data)";
        using var r = cmd.ExecuteReader();
        while (r.Read()) cols.Add(SqliteDb.Text(r, 1));
        return cols;
    }

    private static List<SourceRow> ReadSourceRows(SqliteConnection db)
    {
        var cols = TableColumns(db, true);
        if (!cols.Contains("lID")) throw new InvalidDataException("source has no Main table");
        // Identifiers come only from the constant whitelist above; text columns are truncated in SQL.
        var select = string.Join(", ", SourceColumns.Select(c =>
            !cols.Contains(c.Name) ? c.Fallback
            : c.Name is "mText" or "QuickPasteText" ? $"substr({c.Name}, 1, {MaxImportTextChars})" : c.Name));
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT " + select + " FROM Main ORDER BY " + (cols.Contains("clipOrder") ? "clipOrder" : "lID") + " ASC, lID ASC";
        using var r = cmd.ExecuteReader();
        var rows = new List<SourceRow>();
        while (r.Read())
            rows.Add(new SourceRow(SqliteDb.Long(r, 0), SqliteDb.Long(r, 1), SqliteDb.Text(r, 2), SqliteDb.Long(r, 3) != 0,
                SqliteDb.Long(r, 4), SqliteDb.Long(r, 5) != 0, SqliteDb.Text(r, 6), SqliteDb.Double(r, 7), SqliteDb.Long(r, 8), SqliteDb.Long(r, 9) != 0));
        return rows;
    }

    internal static ImportSummary Ingest(SqliteConnection src, ClipStore store, int maxFormatBytes, Func<List<ClipFormat>, List<ClipFormat>> convert)
    {
        var summary = new ImportSummary();
        var rows = ReadSourceRows(src);
        var dataCols = TableColumns(src, false);
        var hasData = dataCols.Contains("lParentID") && dataCols.Contains("strClipBoardFormat") && dataCols.Contains("ooData");
        // Encrypted (vault) blobs of a ClipFox v2 database are never imported: they are unreadable here.
        var dataSql = dataCols.Contains("encrypted")
            ? "SELECT substr(strClipBoardFormat, 1, 256), ooData FROM Data WHERE lParentID = $id AND length(ooData) <= $max AND encrypted = 0 ORDER BY lID"
            : "SELECT substr(strClipBoardFormat, 1, 256), ooData FROM Data WHERE lParentID = $id AND length(ooData) <= $max ORDER BY lID";

        // Groups, parents first; reuse existing groups with the same name under the same parent.
        var groupRows = rows.Where(r => r.IsGroup).ToList();
        var groupIds = groupRows.Select(g => g.Id).ToHashSet();
        var map = new Dictionary<long, long>();
        void Place(SourceRow g, long parent)
        {
            if (store.FindGroup(g.Text, parent) is { } existing) map[g.Id] = existing;
            else
            {
                map[g.Id] = store.CreateGroup(g.Text, parent);
                summary.GroupsCreated++;
            }
        }
        var pending = groupRows;
        while (pending.Count > 0)
        {
            var next = new List<SourceRow>();
            foreach (var g in pending)
            {
                if (!groupIds.Contains(g.ParentId) || g.ParentId == g.Id) Place(g, ClipConstants.TopLevelParent);
                else if (map.TryGetValue(g.ParentId, out var p)) Place(g, p);
                else next.Add(g);
            }
            if (next.Count == pending.Count)   // cycle in source data: flatten
            {
                foreach (var g in next) Place(g, ClipConstants.TopLevelParent);
                next.Clear();
            }
            pending = next;
        }

        foreach (var row in rows.Where(r => !r.IsGroup))
        {
            if (row.IsLocked) { summary.Skipped++; continue; }
            var formats = new List<ClipFormat>();
            if (hasData)
            {
                using var cmd = src.CreateCommand();
                cmd.CommandText = dataSql;
                cmd.Parameters.AddWithValue("$id", row.Id);
                cmd.Parameters.AddWithValue("$max", (long)maxFormatBytes);
                using var r = cmd.ExecuteReader();
                while (r.Read()) formats.Add(new ClipFormat(SqliteDb.Text(r, 0), SqliteDb.Blob(r, 1)));
            }
            formats = convert(formats);
            if (formats.Count == 0) { summary.Skipped++; continue; }
            var parent = map.TryGetValue(row.ParentId, out var mp) ? mp : ClipConstants.TopLevelParent;
            var description = row.Text;
            if (description.Length == 0)
            {
                if (formats.FirstOrDefault(f => f.Type == ClipTypes.PlainText) is { } t)
                {
                    var s = Encoding.UTF8.GetString(t.Data);
                    description = s.Length > 500 ? s[..500] : s;
                }
                else description = formats[0].Type;
            }
            var result = store.AddClip(formats, description, "", parent);
            switch (result.Kind)
            {
                case AddResultKind.Inserted:
                    summary.ClipsImported++;
                    if (store.Clip(result.Id) is { } c)
                    {
                        if (row.Date > 0) c.Date = ClipStore.FromSeconds(row.Date);
                        c.LastPasteDate = ClipStore.FromSeconds(Math.Max(row.Date, row.LastPasteDate));
                        if (row.Date <= 0 && row.LastPasteDate <= 0) c.LastPasteDate = c.Date;
                        c.DontAutoDelete = row.DontAutoDelete;
                        c.QuickPasteText = row.QuickPasteText;
                        store.Update(c);
                    }
                    break;
                case AddResultKind.DuplicateBumped: summary.Duplicates++; break;
                default: summary.Skipped++; break;
            }
        }
        return summary;
    }

    // MARK: Windows format conversion

    /// Maps Windows clipboard formats to the shared format types. CF_TEXT is used only when CF_UNICODETEXT is absent.
    public static List<ClipFormat> ConvertWindowsFormats(List<ClipFormat> formats)
    {
        string? text = null, ansi = null;
        byte[]? rtf = null, html = null, png = null;
        foreach (var f in formats)
        {
            switch (f.Type)
            {
                case "CF_UNICODETEXT": text ??= DecodeUtf16Le(f.Data); break;
                case "CF_TEXT": ansi ??= DecodeWindows1252(f.Data); break;
                case "Rich Text Format": rtf ??= StripTrailingNuls(f.Data); break;
                case "HTML Format": html ??= CfHtml.ExtractFragment(f.Data) is { } frag ? Encoding.UTF8.GetBytes(frag) : null; break;
                case "PNG": png ??= f.Data; break;
            }
        }
        var output = new List<ClipFormat>();
        if ((text ?? ansi) is { } t) output.Add(new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(t)));
        if (rtf is { Length: > 0 }) output.Add(new ClipFormat(ClipTypes.Rtf, rtf));
        if (html is { Length: > 0 }) output.Add(new ClipFormat(ClipTypes.Html, html));
        if (png is { Length: > 0 }) output.Add(new ClipFormat(ClipTypes.Png, png));
        return output;
    }

    /// UTF-16LE → string, cut at the first NUL.
    internal static string DecodeUtf16Le(byte[] data)
    {
        var n = 0;
        while (n + 1 < data.Length && (data[n] | data[n + 1]) != 0) n += 2;
        return Encoding.Unicode.GetString(data, 0, n);
    }

    /// Windows-1252 → string, cut at the first NUL.
    internal static string DecodeWindows1252(byte[] data)
    {
        var n = Array.IndexOf(data, (byte)0);
        if (n < 0) n = data.Length;
        try { return HtmlToMarkdown.Windows1252.GetString(data, 0, n); }
        catch { return Encoding.UTF8.GetString(data, 0, n); }
    }

    internal static byte[] StripTrailingNuls(byte[] data)
    {
        var n = data.Length;
        while (n > 0 && data[n - 1] == 0) n--;
        return n == data.Length ? data : data[..n];
    }
}
