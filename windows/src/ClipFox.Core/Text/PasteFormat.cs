// The formats a clip can be pasted / copied / saved in, and the per-app plain-text rule. Port of PasteFormat.swift.
namespace ClipFox.Core;

public enum PasteFormat
{
    /// Every stored format, byte for byte: the target picks the richest.
    Original,
    /// Plain text only; all formatting removed.
    PlainText,
    /// RTF (+ plain text): headings, bold, links and lists survive; images and HTML are dropped.
    RichText,
    /// GitHub-flavoured Markdown as plain text.
    Markdown,
    /// The HTML markup itself, pasted as plain text.
    HtmlSource,
}

public static class PasteFormats
{
    public static IReadOnlyList<PasteFormat> All { get; } = Enum.GetValues<PasteFormat>();

    public static string Title(PasteFormat f) => f switch
    {
        PasteFormat.Original => "Original (keep all formatting)",
        PasteFormat.PlainText => "Plain Text",
        PasteFormat.RichText => "Rich Text (no images)",
        PasteFormat.Markdown => "Markdown",
        PasteFormat.HtmlSource => "HTML Source",
        _ => f.ToString(),
    };

    /// Parses a settings value ("Original", "plainText", …); unknown values give Original.
    public static PasteFormat Parse(string? value) =>
        Enum.TryParse<PasteFormat>(value, ignoreCase: true, out var f) && Enum.IsDefined(f) ? f : PasteFormat.Original;

    /// True when `list` (";"-separated wildcards on the process name (e.g. "notepad.exe" / "notepad") or the app's
    /// display name) names the app. An empty list matches nothing.
    public static bool AppMatches(string list, string processName, string appName)
    {
        var l = (list ?? "").Trim();
        if (l.Length == 0 || !l.Any(c => c != ';' && !char.IsWhiteSpace(c))) return false;
        if (!string.IsNullOrEmpty(processName))
        {
            if (CopyRuleEngine.WildcardMatch(l, processName)) return true;
            var noExt = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName[..^4] : processName + ".exe";
            if (CopyRuleEngine.WildcardMatch(l, noExt)) return true;
        }
        return !string.IsNullOrEmpty(appName) && CopyRuleEngine.WildcardMatch(l, appName);
    }

    /// Plain text of a clip's formats for PlainText / Markdown / HtmlSource pastes: stored plain text first, else
    /// text derived from HTML. Returns null when nothing textual is stored.
    public static string? TextFor(PasteFormat format, IReadOnlyList<ClipFormat> formats)
    {
        string? Get(string type) => formats.FirstOrDefault(f => f.Type == type) is { } f ? System.Text.Encoding.UTF8.GetString(f.Data) : null;
        var plain = Get(ClipTypes.PlainText);
        var htmlBytes = formats.FirstOrDefault(f => f.Type == ClipTypes.Html)?.Data;
        switch (format)
        {
            case PasteFormat.Markdown:
                if (htmlBytes is { Length: > 0 }) return HtmlToMarkdown.Convert(HtmlToMarkdown.Decode(htmlBytes));
                return plain;
            case PasteFormat.HtmlSource:
                if (htmlBytes is { Length: > 0 }) return HtmlToMarkdown.Decode(htmlBytes);
                return plain;
            default:
                if (plain is not null) return plain;
                if (htmlBytes is { Length: > 0 }) return HtmlToMarkdown.PlainText(HtmlToMarkdown.Decode(htmlBytes));
                return null;
        }
    }
}
