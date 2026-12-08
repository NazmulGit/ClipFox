// History import from another clipboard manager's SQLite database (Main / Data tables, Windows clipboard format names;
// see LegacyNames for its default location). Same rules as the macOS importer.
// The source is attacker-controlled: opened read-only without creating any file beside it (SourceDatabase), only real
// tables are read, fixed SELECTs only, every size capped (ImportOptions), malformed rows skipped one by one. Formats are
// converted by WindowsFormatMapping (docs/kb/rich-formats.md, "Importing another clipboard manager's history").
// Groups are recreated (reused when one with the same name exists). Nothing is logged; the summary has counts only.
using System.Text;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core;

public static class HistoryImport
{
    /// Formats larger than this are skipped (bounded memory per clip).
    public const int MaxImportFormatBytes = 64 * 1024 * 1024;
    internal const int MaxImportTextChars = 100_000;

    /// Source app stored on every imported clip (provenance). To undo an import, delete the clips with this source app.
    public const string ImportedSourceApp = "Ditto (imported)";

    /// Largest stored description / quick-paste / group-name value read (bytes). A bigger value is not loaded: the clip's
    /// description is then derived from its formats, its quick-paste text is empty and a group gets an empty name.
    internal const long MaxSourceTextBytes = 1024 * 1024;

    /// substr of a TEXT column, only when its stored size is at most $textMax (octet_length doesn't load the value).
    private static string SmallText(string column) =>
        "CASE WHEN octet_length(" + column + ") <= $textMax THEN substr(" + column + ", 1, $chars) END";

    /// Where the importable database lives by default (LegacyNames.ImportDatabaseDefaultPath).
    public static string DefaultPath => LegacyNames.ImportDatabaseDefaultPath;

    /// Contract API: (clips imported, clips not imported — no usable formats or already present).
    public static (int Imported, int Skipped) Import(string sourceDbPath, ClipStore into)
    {
        var s = ImportDetailed(sourceDbPath, into);
        return (s.ClipsImported, s.Skipped + s.Duplicates);
    }

    public static ImportSummary ImportDetailed(string sourceDbPath, ClipStore into, int maxFormatBytes = MaxImportFormatBytes) =>
        ImportDetailed(sourceDbPath, into, new ImportOptions { MaxFormatBytes = maxFormatBytes });

    /// Imports the database at a path the user chose. Throws FileNotFoundException, ImportRejectedException (not a
    /// supported / readable history; content-free message) or InvalidDataException (Main / Data is a view).
    public static ImportSummary ImportDetailed(string sourceDbPath, ClipStore into, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(into);
        ArgumentNullException.ThrowIfNull(options);
        using var src = SourceDatabase.Open(sourceDbPath, options);
        return Ingest(src, into, options);
    }

    private sealed record GroupRow(long Id, string Name, long ParentId);

    /// One Data row of the source, without its blob. Name is null when missing or longer than the name limit.
    private readonly record struct DataEntry(long RowId, string? Name, string StorageClass, long Length, bool Encrypted);

    private sealed class ByteBudgetExceeded : Exception;

    internal static ImportSummary Ingest(SourceDatabase src, ClipStore store, ImportOptions o)
    {
        var summary = new ImportSummary();
        var ct = o.CancellationToken;
        var db = src.Connection;
        string Col(string name, string fallback) => src.MainColumns.Contains(name) ? name : fallback;
        var isGroup = "IFNULL(" + Col("bIsGroup", "0") + ", 0)";

        // ---- phase 1: groups, clip order, format metadata (no blobs, no clip text)
        var groups = SourceDatabase.Guard(() =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT lID, " + SmallText(Col("mText", "''")) + ", " + Col("lParentID", "-1") +
                              " FROM Main WHERE " + isGroup + " <> 0 ORDER BY lID LIMIT $n";
            cmd.Parameters.AddWithValue("$chars", (long)MaxImportTextChars);
            cmd.Parameters.AddWithValue("$textMax", MaxSourceTextBytes);
            cmd.Parameters.AddWithValue("$n", (long)Math.Max(0, o.MaxGroups));
            using var r = cmd.ExecuteReader();
            var list = new List<GroupRow>();
            while (r.Read()) list.Add(new GroupRow(SqliteDb.Long(r, 0), SqliteDb.Text(r, 1), SqliteDb.Long(r, 2)));
            return list;
        });
        var map = PlaceGroups(groups, store, summary);

        var (order, total) = SourceDatabase.Guard(() =>
        {
            using var count = db.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM Main WHERE " + isGroup + " = 0";
            var n = (long)(count.ExecuteScalar() ?? 0L);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT rowid, lID FROM Main WHERE " + isGroup + " = 0 ORDER BY " +
                              (src.MainColumns.Contains("clipOrder") ? "clipOrder" : "lID") + " ASC, lID ASC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", (long)Math.Max(0, o.MaxRows));
            using var r = cmd.ExecuteReader();
            var list = new List<(long RowId, long Id)>();
            while (r.Read()) list.Add((SqliteDb.Long(r, 0), SqliteDb.Long(r, 1)));
            return (list, n);
        });
        summary.Skip(ImportSkipReasons.RowCap, (int)Math.Min(int.MaxValue, total - order.Count));

        var wanted = order.Select(x => x.Id).ToHashSet();
        var formats = new Dictionary<long, List<DataEntry>>();
        var extra = new Dictionary<long, int>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);   // one string per distinct format name
        var scanCancelled = SourceDatabase.Guard(() =>
        {
            using var cmd = db.CreateCommand();
            // A name is read only when it is TEXT of at most MaxNameChars * 4 + 4 bytes, and the size only for BLOBs:
            // octet_length / length of those don't load the value, so a huge TEXT value is never read.
            cmd.CommandText = "SELECT lParentID, rowid, CASE WHEN typeof(strClipBoardFormat) = 'text' AND octet_length(strClipBoardFormat) <= $nameMax " +
                              "THEN strClipBoardFormat END, typeof(ooData), CASE typeof(ooData) WHEN 'blob' THEN length(ooData) ELSE -1 END, " +
                              (src.DataColumns.Contains("encrypted") ? "encrypted" : "0") + " FROM Data";
            cmd.Parameters.AddWithValue("$nameMax", (long)WindowsFormatMapping.MaxNameChars * 4 + 4);
            using var r = cmd.ExecuteReader();
            var seen = 0;
            while (r.Read())
            {
                if ((++seen & 1023) == 0 && ct.IsCancellationRequested) return true;
                var parent = SqliteDb.Long(r, 0);
                if (!wanted.Contains(parent)) continue;
                if (!formats.TryGetValue(parent, out var list)) formats[parent] = list = new List<DataEntry>();
                if (list.Count >= Math.Max(1, o.MaxFormatsPerClip)) { extra[parent] = extra.GetValueOrDefault(parent) + 1; continue; }
                string? name = null;
                if (!r.IsDBNull(2))
                {
                    var raw = SqliteDb.Text(r, 2);
                    if (raw.Length is > 0 and <= WindowsFormatMapping.MaxNameChars)
                    {
                        if (!names.TryGetValue(raw, out name)) names[raw] = name = raw;
                    }
                }
                list.Add(new DataEntry(SqliteDb.Long(r, 1), name, SqliteDb.Text(r, 3), SqliteDb.Long(r, 4), SqliteDb.Long(r, 5) != 0));
            }
            return false;
        });
        if (scanCancelled || ct.IsCancellationRequested)
        {
            summary.Cancelled = true;
            summary.Skip(ImportSkipReasons.Cancelled, order.Count);
            return summary;
        }

        // ---- phase 2: one clip at a time
        var rowSql = "SELECT " + Col("lDate", "0") + ", " + SmallText(Col("mText", "''")) + ", " + Col("lParentID", "-1") + ", " +
                     Col("lDontAutoDelete", "0") + ", " + SmallText(Col("QuickPasteText", "''")) + ", " + Col("lastPasteDate", "0") + ", " +
                     Col("isLocked", "0") + " FROM Main WHERE rowid = $r";
        var groupCrcs = new Dictionary<long, HashSet<int>>();
        for (var i = 0; i < order.Count; i++)
        {
            var remaining = order.Count - i;
            if (ct.IsCancellationRequested)
            {
                summary.Cancelled = true;
                summary.Skip(ImportSkipReasons.Cancelled, remaining);
                break;
            }
            if (summary.BytesRead >= o.MaxTotalBytes) { summary.Skip(ImportSkipReasons.ByteCap, remaining); break; }
            summary.RowsSeen++;
            try
            {
                var entries = formats.GetValueOrDefault(order[i].Id) ?? [];
                ImportRow(db, rowSql, order[i].RowId, entries, extra.GetValueOrDefault(order[i].Id), map, groupCrcs, store, o, summary);
            }
            catch (ByteBudgetExceeded) { summary.Skip(ImportSkipReasons.ByteCap, remaining); break; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                summary.Cancelled = true;
                summary.Skip(ImportSkipReasons.Cancelled, remaining);
                break;
            }
            catch (SqliteException e) when (SourceDatabase.IsBusy(e)) { summary.Skip(ImportSkipReasons.SourceBusy, remaining); break; }
            catch (Exception) { summary.Skip(ImportSkipReasons.Malformed); }   // one bad row never stops the import; no message kept
        }
        return summary;
    }

    private static Dictionary<long, long> PlaceGroups(List<GroupRow> groupRows, ClipStore store, ImportSummary summary)
    {
        // Parents first; reuse existing groups with the same name under the same parent.
        var groupIds = groupRows.Select(g => g.Id).ToHashSet();
        var map = new Dictionary<long, long>();
        void Place(GroupRow g, long parent)
        {
            if (store.FindGroup(g.Name, parent) is { } existing) map[g.Id] = existing;
            else
            {
                map[g.Id] = store.CreateGroup(g.Name, parent);
                summary.GroupsCreated++;
            }
        }
        var pending = groupRows;
        while (pending.Count > 0)
        {
            var next = new List<GroupRow>();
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
        return map;
    }

    private static void ImportRow(SqliteConnection db, string rowSql, long rowId, List<DataEntry> entries, int extraFormats,
        Dictionary<long, long> map, Dictionary<long, HashSet<int>> groupCrcs, ClipStore store, ImportOptions o, ImportSummary summary)
    {
        var ct = o.CancellationToken;
        long date, parentId, lastPaste;
        string text, quickPaste;
        bool dontAutoDelete, locked;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = rowSql;
            cmd.Parameters.AddWithValue("$chars", (long)MaxImportTextChars);
            cmd.Parameters.AddWithValue("$textMax", MaxSourceTextBytes);
            cmd.Parameters.AddWithValue("$r", rowId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) { summary.Skip(ImportSkipReasons.Malformed); return; }
            date = SqliteDb.Long(r, 0);
            text = SqliteDb.Text(r, 1);
            parentId = SqliteDb.Long(r, 2);
            dontAutoDelete = SqliteDb.Long(r, 3) != 0;
            quickPaste = SqliteDb.Text(r, 4);
            lastPaste = SqliteDb.Long(r, 5);
            locked = SqliteDb.Long(r, 6) != 0;
        }
        if (locked) { summary.Skip(ImportSkipReasons.LockedClip); return; }
        Charge(summary, o, (long)text.Length + quickPaste.Length);

        var rowReasons = new List<string>();
        void Fmt(string reason)
        {
            rowReasons.Add(reason);
            summary.SkipFormat(reason);
        }
        if (extraFormats > 0)   // counted in one step: a clip may have any number of extra rows
        {
            rowReasons.Add(ImportSkipReasons.TooManyFormats);
            summary.SkipFormat(ImportSkipReasons.TooManyFormats, extraFormats);
        }

        // Read only the blobs the mapping can use (first of each kind; custom formats within their caps); everything else
        // is counted without being read, so one clip holds at most MaxClipBytes of source data in memory.
        var loaded = new List<ClipFormat>();
        var kinds = new HashSet<SourceFormatKind>();
        long clipBytes = 0, customBytes = 0;
        var customCount = 0;
        foreach (var e in entries)
        {
            if (e.Encrypted) { Fmt(ImportSkipReasons.LockedClip); continue; }
            var (kind, reason) = WindowsFormatMapping.Classify(e.Name, o);
            if (reason is not null) { Fmt(reason); continue; }
            if (e.StorageClass != "blob") { Fmt(ImportSkipReasons.Malformed); continue; }
            if (e.Length > o.EffectiveFormatBytes) { Fmt(ImportSkipReasons.BlobTooLarge); continue; }
            if (kind == SourceFormatKind.HDrop && e.Length > WindowsFormatMapping.MaxFileListBytes) { Fmt(ImportSkipReasons.BlobTooLarge); continue; }
            if (kind == SourceFormatKind.Custom)
            {
                if (e.Length == 0) { Fmt(ImportSkipReasons.Malformed); continue; }
                if (e.Length > WinFormats.MaxCustomFormatBytes) { Fmt(ImportSkipReasons.BlobTooLarge); continue; }
                if (customCount >= WinFormats.MaxCustomFormats || customBytes + e.Length > WinFormats.MaxCustomTotalBytes) { Fmt(ImportSkipReasons.CustomCap); continue; }
            }
            else if (kind != SourceFormatKind.Html && !kinds.Add(kind)) { Fmt(ImportSkipReasons.Redundant); continue; }   // HTML: a later one is used when the first has no fragment, as before
            if (clipBytes + e.Length > o.MaxClipBytes) { Fmt(ImportSkipReasons.BlobTooLarge); continue; }
            ct.ThrowIfCancellationRequested();
            Charge(summary, o, e.Length);
            clipBytes += e.Length;
            if (kind == SourceFormatKind.Custom) { customCount++; customBytes += e.Length; }
            loaded.Add(new ClipFormat(e.Name!, ReadBlob(db, e.RowId)));
        }
        var converted = WindowsFormatMapping.Convert(loaded, o, Fmt, ct);
        loaded.Clear();
        var output = converted.Formats;
        if (output.Count == 0)
        {
            summary.Skip(ImportSkipReasons.ClipPriority.FirstOrDefault(rowReasons.Contains) ?? ImportSkipReasons.NoUsableFormat);
            return;
        }

        var parent = map.TryGetValue(parentId, out var mp) ? mp : ClipConstants.TopLevelParent;
        if (parent != ClipConstants.TopLevelParent && converted.UsesNewMapping)
        {
            // In-group de-duplication for clips with the 2.1.0 formats (legacy-only clips keep the old behaviour).
            if (!groupCrcs.TryGetValue(parent, out var known))
                groupCrcs[parent] = known = store.Children(parent).Where(c => !c.IsGroup && !c.IsLocked).Select(c => c.Crc).ToHashSet();
            if (known.Contains(Crc32.ClipCrc(output))) { summary.Duplicates++; return; }
        }

        var description = text;
        if (description.Length == 0) description = Describe(converted);
        var result = store.AddClip(output, description, ImportedSourceApp, parent);
        switch (result.Kind)
        {
            case AddResultKind.Inserted:
                summary.ClipsImported++;
                if (groupCrcs.TryGetValue(parent, out var set)) set.Add(Crc32.ClipCrc(output));
                try
                {
                    if (store.Clip(result.Id) is { } c)
                    {
                        if (date > 0) c.Date = ClipStore.FromSeconds(date);
                        c.LastPasteDate = ClipStore.FromSeconds(Math.Max(date, lastPaste));
                        if (date <= 0 && lastPaste <= 0) c.LastPasteDate = c.Date;
                        c.DontAutoDelete = dontAutoDelete;
                        c.QuickPasteText = quickPaste;
                        store.Update(c);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The clip is stored (counted once); only its original dates / flags could not be applied.
                }
                break;
            case AddResultKind.DuplicateBumped: summary.Duplicates++; break;
            default: summary.Skip(ImportSkipReasons.NoUsableFormat); break;
        }
    }

    private static void Charge(ImportSummary summary, ImportOptions o, long bytes)
    {
        if (summary.BytesRead + bytes > o.MaxTotalBytes) throw new ByteBudgetExceeded();
        summary.BytesRead += bytes;
    }

    private static byte[] ReadBlob(SqliteConnection db, long rowId)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT ooData FROM Data WHERE rowid = $r";
        cmd.Parameters.AddWithValue("$r", rowId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? SqliteDb.Blob(r, 0) : [];
    }

    /// Description of a clip whose source row has none (same rules as before for text; files / images as capture does).
    private static string Describe(ConvertedFormats c)
    {
        if (c.Formats.FirstOrDefault(f => f.Type == ClipTypes.PlainText) is { } t)
        {
            var s = Encoding.UTF8.GetString(t.Data);
            return s.Length > 500 ? s[..500] : s;
        }
        if (!c.UsesNewMapping) return c.Formats[0].Type;
        if (c.Files is { Count: > 0 } files) return SnapshotConvert.Describe(null, files.Count > 512 ? files.GetRange(0, 512) : files, null, 500);
        if (c.HasImage) return c.ImageSize is { } sz ? SnapshotConvert.Describe(null, null, sz, 500) : "Image";
        return ClipTypes.DisplayName(c.Formats[0].Type);
    }

    // MARK: Windows format conversion

    /// Maps Windows clipboard formats to the shared format types. CF_TEXT is used only when CF_UNICODETEXT is absent.
    /// Text, "Rich Text Format", "HTML Format" and "PNG" only (the pre-2.1.0 rows); the overload with ImportOptions adds
    /// images, file lists and (opt-in) custom formats.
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

    /// Same as ConvertWindowsFormats plus the 2.1.0 rows (DIB / DIBV5 / image types -> image, CF_HDROP -> file list,
    /// custom formats when options.KeepCustomFormats). Skipped formats are counted in `tally` when given.
    public static List<ClipFormat> ConvertWindowsFormats(List<ClipFormat> formats, ImportOptions options, ImportSummary? tally = null)
    {
        ArgumentNullException.ThrowIfNull(formats);
        ArgumentNullException.ThrowIfNull(options);
        return WindowsFormatMapping.Convert(formats, options, reason => tally?.SkipFormat(reason), options.CancellationToken).Formats;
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
