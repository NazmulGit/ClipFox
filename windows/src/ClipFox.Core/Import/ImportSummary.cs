// Result of a history import: counts and reason names only (never clip content, paths or format names).
using System.Globalization;
using System.Text;

namespace ClipFox.Core;

public sealed class ImportSummary
{
    public int ClipsImported, GroupsCreated;
    /// Already present (bumped at top level; skipped inside a group for clips with image / file / custom formats).
    public int Duplicates;
    /// Clips not imported, all reasons (= the sum of SkippedByReason).
    public int Skipped;

    /// Same as ClipsImported.
    public int Imported => ClipsImported;
    /// The import was cancelled; the clips imported before that stay.
    public bool Cancelled { get; internal set; }
    /// Clip rows looked at (not counting groups or rows over the row cap).
    public int RowsSeen { get; internal set; }
    /// Bytes read from the source (format blobs + description / quick-paste characters).
    public long BytesRead { get; internal set; }
    /// Skipped clips per reason (ImportSkipReasons).
    public Dictionary<string, int> SkippedByReason { get; } = new(StringComparer.Ordinal);
    /// Skipped formats per reason, including formats left out of clips that were imported.
    public Dictionary<string, int> FormatsSkippedByReason { get; } = new(StringComparer.Ordinal);

    internal void Skip(string reason, int count = 1)
    {
        if (count <= 0) return;
        Skipped += count;
        SkippedByReason[reason] = SkippedByReason.GetValueOrDefault(reason) + count;
    }

    internal void SkipFormat(string reason, int count = 1)
    {
        if (count <= 0) return;
        FormatsSkippedByReason[reason] = FormatsSkippedByReason.GetValueOrDefault(reason) + count;
    }

    /// One-paragraph summary for the user: counts and reason names only.
    public string ToUserMessage()
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Imported {ClipsImported} {Plural(ClipsImported, "clip", "clips")}");
        if (GroupsCreated > 0) sb.Append(CultureInfo.InvariantCulture, $", {GroupsCreated} {Plural(GroupsCreated, "group", "groups")} created");
        if (Duplicates > 0) sb.Append(CultureInfo.InvariantCulture, $", {Duplicates} already here");
        if (Skipped > 0) sb.Append(CultureInfo.InvariantCulture, $", {Skipped} skipped ({Reasons(SkippedByReason)})");
        sb.Append('.');
        if (FormatsSkippedByReason.Count > 0)
            sb.Append(CultureInfo.InvariantCulture, $" Formats not imported: {Reasons(FormatsSkippedByReason)}.");
        if (Cancelled) sb.Append(" The import was cancelled; clips imported before that were kept.");
        return sb.ToString();
    }

    private static string Plural(int n, string one, string many) => n == 1 ? one : many;

    private static string Reasons(Dictionary<string, int> map) =>
        string.Join(", ", map.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + " " + kv.Value.ToString(CultureInfo.InvariantCulture)));
}
