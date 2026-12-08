// Stored Windows clipboard format NAME + bytes (as another clipboard manager keeps them) -> ClipFox format types.
// Names: standard formats by their CF_* names, others by their registered name
// (https://learn.microsoft.com/windows/win32/dataxchg/standard-clipboard-formats). See docs/kb/rich-formats.md (D02).
using System.Text;

namespace ClipFox.Core;

internal enum SourceFormatKind { Skip, UnicodeText, AnsiText, Rtf, Html, PngLegacy }

/// Converted formats of one clip, plus what the description needs.
internal sealed class ConvertedFormats
{
    public readonly List<ClipFormat> Formats = new();
    /// True when a format came from a mapping row added in 2.1.0 (image / file list / custom formats): such clips are
    /// also de-duplicated inside groups.
    public bool UsesNewMapping;
    public List<string>? Files;
    public (int W, int H)? ImageSize;
    public bool HasImage;
}

internal static class WindowsFormatMapping
{
    /// Longest format name accepted (longer = malformed).
    internal const int MaxNameChars = 256;

    /// What a stored format name is, and the reason it is skipped (null when it may be used).
    internal static (SourceFormatKind Kind, string? Reason) Classify(string? name, ImportOptions o)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameChars) return (SourceFormatKind.Skip, ImportSkipReasons.Malformed);
        switch (name)
        {
            case "CF_UNICODETEXT": return (SourceFormatKind.UnicodeText, null);
            case "CF_TEXT": return (SourceFormatKind.AnsiText, null);
            case "Rich Text Format": return (SourceFormatKind.Rtf, null);
            case "HTML Format": return (SourceFormatKind.Html, null);
            case "PNG": return (SourceFormatKind.PngLegacy, null);
        }
        if (name.StartsWith("CF_", StringComparison.Ordinal) && WinFormats.StandardId(name) is null)
            return (SourceFormatKind.Skip, ImportSkipReasons.UnsupportedFormat);
        if (WinFormats.Exclusion(name, o.ExcludedFormats) is not null) return (SourceFormatKind.Skip, ImportSkipReasons.ExcludedFormat);
        return (SourceFormatKind.Skip, ImportSkipReasons.CustomFormatDisabled);
    }

    /// Converts the formats of one clip (Type = stored format name). `skip` receives one reason per format left out.
    internal static ConvertedFormats Convert(IReadOnlyList<ClipFormat> formats, ImportOptions o, Action<string> skip, CancellationToken ct = default)
    {
        string? text = null, ansi = null;
        byte[]? rtf = null, html = null, png = null;
        foreach (var f in formats)
        {
            var (kind, reason) = Classify(f.Type, o);
            if (reason is not null) { skip(reason); continue; }
            switch (kind)
            {
                case SourceFormatKind.UnicodeText: if (text is null) text = HistoryImport.DecodeUtf16Le(f.Data); else skip(ImportSkipReasons.Redundant); break;
                case SourceFormatKind.AnsiText: if (ansi is null) ansi = HistoryImport.DecodeWindows1252(f.Data); else skip(ImportSkipReasons.Redundant); break;
                case SourceFormatKind.Rtf: if (rtf is null) rtf = HistoryImport.StripTrailingNuls(f.Data); else skip(ImportSkipReasons.Redundant); break;
                case SourceFormatKind.Html:
                    if (html is null) html = CfHtml.ExtractFragment(f.Data) is { } frag ? Encoding.UTF8.GetBytes(frag) : null;
                    else skip(ImportSkipReasons.Redundant);
                    break;
                case SourceFormatKind.PngLegacy: if (png is null) png = f.Data; else skip(ImportSkipReasons.Redundant); break;
            }
        }
        var r = new ConvertedFormats();
        if ((text ?? ansi) is { } t) r.Formats.Add(new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(t)));
        if (text is not null && ansi is not null) skip(ImportSkipReasons.Redundant);
        if (rtf is { Length: > 0 }) r.Formats.Add(new ClipFormat(ClipTypes.Rtf, rtf));
        if (html is { Length: > 0 }) r.Formats.Add(new ClipFormat(ClipTypes.Html, html));
        if (png is { Length: > 0 })
        {
            r.Formats.Add(new ClipFormat(ClipTypes.Png, png));
            r.HasImage = true;
        }
        return r;
    }
}
