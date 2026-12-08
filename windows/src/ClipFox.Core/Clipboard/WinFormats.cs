// Custom / registered clipboard formats kept with the opt-in "Keep all formats" setting.
// Format names: RegisterClipboardFormat / GetClipboardFormatName / EnumClipboardFormats
// (https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats). Shell / OLE format names:
// https://learn.microsoft.com/windows/win32/shell/clipboard and https://learn.microsoft.com/windows/win32/com/clipboard-formats .
using System.Globalization;
using System.Text;

namespace ClipFox.Core;

public static class WinFormats
{
    public const int MaxCustomFormats = 32;
    public const long MaxCustomFormatBytes = 16L * 1024 * 1024;
    public const long MaxCustomTotalBytes = 32L * 1024 * 1024;
    private const int MaxTypeChars = 512;

    /// <summary>Standard formats that are plain HGLOBAL data and that ClipFox does not otherwise read.</summary>
    private static readonly Dictionary<uint, string> StandardHGlobal = new()
    {
        [4] = "CF_SYLK", [5] = "CF_DIF", [10] = "CF_PENDATA", [11] = "CF_RIFF", [12] = "CF_WAVE",
    };

    /// <summary>Names ClipFox reads, writes or treats as markers: never stored a second time as a custom format.</summary>
    private static readonly string[] HandledNames =
    [
        ClipboardFormatIds.Rtf, ClipboardFormatIds.Html, ClipboardFormatIds.RtfNoObjects, ClipboardFormatIds.RtfTextAndObjects,
        ClipboardFormatIds.Png, ClipboardFormatIds.PngMime, ClipboardFormatIds.Jfif, ClipboardFormatIds.JpegMime,
        ClipboardFormatIds.Gif, ClipboardFormatIds.GifMime, ClipboardFormatIds.Tiff, ClipboardFormatIds.TiffMime,
        ClipboardFormatIds.InternalMarker, ClipboardFormatIds.ExcludeFromMonitor, ClipboardFormatIds.ViewerIgnore,
        ClipboardFormatIds.CanIncludeInHistory, ClipboardFormatIds.CanUploadToCloud, ClipboardFormatIds.PreferredDropEffect,
        ClipboardFormatIds.FileGroupDescriptorW, ClipboardFormatIds.FileContents, ClipboardFormatIds.ShellIdList,
    ];

    /// <summary>
    /// Shell / OLE formats that are only meaningful inside the process or drag operation that created them (object
    /// handles, drag state, paste feedback, file names already covered by CF_HDROP): never kept.
    /// </summary>
    private static readonly HashSet<string> Volatile = new(StringComparer.OrdinalIgnoreCase)
    {
        "DataObject", "Ole Private Data", "Object Descriptor", "Link Source Descriptor", "Embed Source", "Embedded Object",
        "Link Source", "OwnerLink", "ObjectLink", "Native", "DataObjectAttributes", "DataObjectAttributesRequiringElevation",
        "Shell Object Offsets", "Performed DropEffect", "Paste Succeeded", "Logical Performed DropEffect", "UntrustedDragDrop",
        "DragContext", "DragImageBits", "DragSourceHelperFlags", "DropDescription", "DisableDragText", "IsShowingLayered",
        "IsShowingText", "IsComputingImage", "UsingDefaultDragImage", "InShellDragLoop", "TargetCLSID", "FileName", "FileNameW",
        "FileNameMap", "FileNameMapW", "FileGroupDescriptor", "Chromium internal source URL", "Chromium internal source RFH token",
    };

    /// <summary>
    /// Substrings that mark privacy markers or password-manager data (case-insensitive). Password managers normally also
    /// set ExcludeClipboardContentFromMonitorProcessing, which stops the whole read first; this is a second line.
    /// </summary>
    private static readonly string[] SensitiveMarkers =
    [
        "password", "passwd", "keepass", "1password", "bitwarden", "lastpass", "dashlane", "keeper", "enpass", "nordpass",
        "concealed", "transient", "excludeclipboard", "clipboardhistory", "uploadtocloud", "viewer ignore", "clipfox",
    ];

    public static HashSet<uint> HandledIds(IClipboardSource src)
    {
        var ids = new HashSet<uint>
        {
            ClipboardFormatIds.CF_TEXT, ClipboardFormatIds.CF_BITMAP, ClipboardFormatIds.CF_METAFILEPICT, ClipboardFormatIds.CF_TIFF,
            ClipboardFormatIds.CF_OEMTEXT, ClipboardFormatIds.CF_DIB, ClipboardFormatIds.CF_PALETTE, ClipboardFormatIds.CF_UNICODETEXT,
            ClipboardFormatIds.CF_ENHMETAFILE, ClipboardFormatIds.CF_HDROP, ClipboardFormatIds.CF_LOCALE, ClipboardFormatIds.CF_DIBV5,
        };
        foreach (var n in HandledNames) ids.Add(src.RegisterFormat(n));
        return ids;
    }

    /// <summary>Name of a standard HGLOBAL format ClipFox can keep (CF_SYLK, CF_DIF, CF_PENDATA, CF_RIFF, CF_WAVE), else null.</summary>
    public static string? StandardName(uint id) => StandardHGlobal.TryGetValue(id, out var n) ? n : null;

    public static uint? StandardId(string name)
    {
        foreach (var (id, n) in StandardHGlobal) if (n == name) return id;
        return null;
    }

    /// <summary>Why a format must not be kept (or written back), or null when it may be.</summary>
    public static string? Exclusion(string name, IReadOnlyList<string>? userExcluded)
    {
        if (string.IsNullOrWhiteSpace(name)) return "no name";
        if (HandledNames.Any(h => string.Equals(h, name, StringComparison.OrdinalIgnoreCase))) return "read by ClipFox already";
        if (Volatile.Contains(name)) return "process-local or drag-and-drop state";
        if (name.StartsWith("Ditto", StringComparison.OrdinalIgnoreCase)) return "another clipboard manager's internal format";
        foreach (var m in SensitiveMarkers)
            if (name.Contains(m, StringComparison.OrdinalIgnoreCase)) return "privacy or password-manager marker";
        if (userExcluded is { Count: > 0 })
            foreach (var pattern in userExcluded)
                if (pattern.Length > 0 && Wildcard(pattern, name)) return "in your excluded formats list";
        return null;
    }

    /// <summary>
    /// "com.clipfox.win." + the name with every character outside [A-Za-z0-9.-] written as "_" + 4 hex digits (UTF-16
    /// code unit), so the type is reversible and uses only type-safe characters. Null when the result is too long.
    /// </summary>
    public static string? TypeFor(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var sb = new StringBuilder(ClipTypes.WinFormatPrefix, ClipTypes.WinFormatPrefix.Length + name.Length * 2);
        foreach (var c in name)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-') sb.Append(c);
            else sb.Append('_').Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            if (sb.Length > MaxTypeChars) return null;
        }
        return sb.ToString();
    }

    /// <summary>The registered name encoded in a com.clipfox.win.* type, or null for any other / malformed type.</summary>
    public static string? NameFromType(string type)
    {
        if (type is null || !type.StartsWith(ClipTypes.WinFormatPrefix, StringComparison.Ordinal) || type.Length > MaxTypeChars) return null;
        var s = type.AsSpan(ClipTypes.WinFormatPrefix.Length);
        if (s.Length == 0) return null;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '_')
            {
                if (i + 5 > s.Length || !ushort.TryParse(s.Slice(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var u)) return null;
                sb.Append((char)u);
                i += 4;
            }
            else if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-') sb.Append(c);
            else return null;
        }
        return sb.ToString();
    }

    /// <summary>Case-insensitive wildcard match (* any run, ? one character) over the whole name.</summary>
    public static bool Wildcard(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t]))) { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
