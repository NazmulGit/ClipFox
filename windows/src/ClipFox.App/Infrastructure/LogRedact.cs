using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipFox.App.Infrastructure;

/// <summary>
/// Redaction for the local log, crash reports and the diagnostics report (G7). Two layers:
/// <list type="bullet">
/// <item>Fail-closed exception rendering: <see cref="ExceptionForLog"/> and <see cref="CrashText"/> never include
/// exception message text or source file paths — only type names, HResults and method frames.</item>
/// <item>Belt and braces: <see cref="Text"/> replaces paths, URLs, e-mail addresses, file / executable names, JSON
/// member names and custom clipboard format names that still reach a log line with fixed tokens
/// (<c>&lt;path&gt;</c>, <c>&lt;unc&gt;</c>, <c>&lt;file&gt;</c>, <c>&lt;url&gt;</c>, <c>&lt;email&gt;</c>,
/// <c>&lt;format&gt;</c>, <c>&lt;exe&gt;</c>, <c>&lt;var&gt;</c>, <c>&lt;json-key&gt;</c>).</item>
/// </list>
/// Never throws; when redaction cannot finish it returns a fixed placeholder instead of the input.
/// </summary>
internal static class LogRedact
{
    /// <summary>Longer input is cut before redaction (log lines are short; crash texts are frames only).</summary>
    public const int MaxInput = 256 * 1024;
    public const string Failed = "<redaction-failed>";

    internal sealed record Pass(string Name, Regex Rx, MatchEvaluator Replace);

    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(500);

    // Path body: anything but whitespace, quotes, <>|*? and ':' (so a frame's ":line 12" survives as code location).
    private const string PC = @"[^\s'""<>|*?:]";
    // One space-separated word of a path without a separator.
    private const string PW = @"[^\s'""<>|*?:\\/]";
    // Rest of a path: continues over spaces while the next word contains a separator ("Secret Project\q3.xlsx"),
    // and takes one last space-separated word that ends in an extension ("…\q3 budget.xlsx").
    private const string Tail = PC + @"*(?:[ ]+" + PW + @"+[\\/]" + PC + @"*)*(?:[ ]+" + PW + @"+\.[a-z0-9]{1,8}(?![\w(]|\.\w))?";

    private const string Exts =
        "txt|log|csv|tsv|json|jsonl|xml|yaml|yml|ini|cfg|conf|config|toml|md|rtf|pdf|doc|docx|docm|dot|dotx|xls|xlsx|xlsm|xlsb|ppt|pptx|pptm|" +
        "odt|ods|odp|pages|numbers|key|png|jpg|jpeg|jfif|gif|bmp|dib|tif|tiff|webp|heic|heif|avif|ico|svg|emf|wmf|psd|raw|cr2|nef|dng|" +
        "mp3|wav|flac|aac|m4a|ogg|opus|mp4|m4v|mov|avi|mkv|webm|wmv|zip|7z|rar|tar|gz|tgz|bz2|xz|cab|iso|img|vhd|vhdx|dll|sys|db|sqlite|" +
        "sqlite3|mdb|accdb|kdbx|pfx|p12|pem|crt|cer|ppk|ovpn|rdp|eml|msg|pst|ost|vcf|ics|htm|html|mht|mhtml|url|js|ts|py|cs|cpp|java|" +
        "go|rs|rb|php|sh|vbs|sql|bak|tmp|dat|bin|apk|ipa|dmg|pkg|deb|rpm|torrent|epub|mobi|one|vsdx|dwg|dxf|stl|sln|csproj|slnx|pdb|xaml";
    private const string ExeExts = "exe|bat|cmd|msi|scr|ps1|lnk|appref-ms|appx|msix";

    /// <summary>Clipboard format names that are standard or registered by Windows / common apps (not user data).</summary>
    private static readonly HashSet<string> StandardFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "CF_TEXT", "CF_BITMAP", "CF_METAFILEPICT", "CF_SYLK", "CF_DIF", "CF_TIFF", "CF_OEMTEXT", "CF_DIB", "CF_PALETTE",
        "CF_PENDATA", "CF_RIFF", "CF_WAVE", "CF_UNICODETEXT", "CF_ENHMETAFILE", "CF_HDROP", "CF_LOCALE", "CF_DIBV5",
        "HTML Format", "Rich Text Format", "Rich Text Format Without Objects", "RTF As Text", "PNG", "image/png", "JFIF",
        "image/jpeg", "GIF", "image/gif", "image/bmp", "image/svg+xml", "FileGroupDescriptor", "FileGroupDescriptorW", "FileContents",
        "FileName", "FileNameW", "UniformResourceLocator", "UniformResourceLocatorW", "Shell IDList Array", "Preferred DropEffect",
        "Performed DropEffect", "Paste Succeeded", "DataObject", "Ole Private Data", "Object Descriptor", "Link Source Descriptor",
        "Embed Source", "Link Source", "Native", "OwnerLink", "ObjectLink", "Hyperlink", "CSV", "XML Spreadsheet", "Biff5", "Biff8",
        "Biff12", "text/html", "text/plain", "text/uri-list", "text/rtf", "ExcludeClipboardContentFromMonitorProcessing",
        "Clipboard Viewer Ignore", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard", "ClipFoxInternal",
        "<format>",
    };
    private static readonly Regex NumberedFormat = new(@"^(?:CF_\d{1,5}|0x[0-9a-f]{4}|… \(\+\d+\))$", Opt);

    /// <summary>ClipFox's own fixed file names (not user data) stay readable in event names.</summary>
    private static readonly Regex AppFile = new(@"^(?:vault\.json|settings\.json|app-settings\.json|uploads\.json|ClipFox\.db|clipfox-\d{8}\.log|crash-\d{8}-\d{6}\.txt)$", Opt, Timeout);
    private static readonly Regex QuotedInJsonLine = new(@"(['""])(?!<json-key>\1)[^'""\r\n]*\1", Opt, Timeout);
    private static readonly Regex Token = new(@"^<(?:path|unc|file|url|email|format|exe|var|json-key)>$", Opt, Timeout);
    private static readonly Regex QuotedLooksLikeFile = new(@"[\\/]|~\d|\.[a-z0-9]{1,8}[\s.]*$", Opt, Timeout);

    private static Regex R(string pattern, RegexOptions extra = RegexOptions.None) => new(pattern, Opt | extra, Timeout);
    private static MatchEvaluator Fixed(string token) => _ => token;

    /// <summary>The redaction passes, in order. Earlier passes consume the widest constructs (URLs before paths,
    /// paths before file names), so later passes only see what is left.</summary>
    internal static readonly IReadOnlyList<Pass> Passes =
    [
        new("url", R(@"\b(?:https?|ftps?|wss?|file|smb|sftp):(?:/{1,3}|\\\\)[^\s'""<>]*"), Fixed("<url>")),
        new("email", R(@"(?<![\w.+-])[\w.+-]+@[a-z0-9-]+(?:\.[a-z0-9-]+)+"), Fixed("<email>")),
        new("long-unc", R(@"\\\\[?.]\\UNC\\" + Tail), Fixed("<unc>")),
        new("long-path", R(@"\\\\[?.]\\(?:[a-z]:)?" + Tail), Fixed("<path>")),
        new("unc", R(@"(?<![\\\w])\\\\[^\s\\/'""<>|*?:]+(?:[\\/]" + Tail + ")?"), Fixed("<unc>")),
        new("unc-slash", R(@"(?<![:\w/<])//[a-z0-9][\w.$-]*/" + Tail), Fixed("<unc>")),
        new("drive", R(@"[a-z]:[\\/]" + Tail), Fixed("<path>")),
        new("rooted-path", R(@"(?<![\w\\<>])\\(?!\\)[^\s\\/'""<>|*?:]+\\" + Tail), Fixed("<path>")),
        new("env-var", R(@"(?:%[a-z_][\w()]*%|\$env:[a-z_]\w*|\$\{?(?:HOME|USERPROFILE|APPDATA|LOCALAPPDATA|TEMP|TMP)\b\}?)(?:[\\/]" + Tail + ")?"), Fixed("<var>")),
        new("home-path", R(@"(?<![\w~])~[\\/]" + Tail), Fixed("<path>")),
        new("url-encoded", R(@"[^\s'""<>|]*%(?:5c|2f|3a)[^\s'""<>|]*"), Fixed("<path>")),
        new("unix-path", R(@"(?<![\w:/.<>-])/(?:Users|home|private|var|tmp|Volumes|mnt|media|opt|etc|root|Library|Applications|System)/" + Tail), Fixed("<path>")),
        new("held-by", R(@"\b(held by) (?!another app\b)[^;\r\n|]+?(?=;| after \d|\s+\||\r|\n|$)"), m => m.Groups[1].Value + " <exe>"),
        new("exe", R(@"[^\s\\/:*?""'<>|,;()\[\]]+\.(?:" + ExeExts + @")(?![\w(]|\.\w)"), Fixed("<exe>")),
        new("json-path", R(@"\$(?:\.[^\s|,;'""]+|\['[^'\r\n]*'\]|\[\d+\])+"), Fixed("<json-key>")),
        new("json-quoted", R(@"^.*json.*$", RegexOptions.Multiline), m => QuotedInJsonLine.Replace(m.Value, q => q.Groups[1].Value + "<json-key>" + q.Groups[1].Value)),
        new("format-list", R(@"(\bformats: )([^|\r\n]*?)(?=\s+\||\r|\n|$)"), m => m.Groups[1].Value + Formats(m.Groups[2].Value)),
        new("windows-format", R(@"(Windows Format: )[^+)\r\n|]*"), m => m.Groups[1].Value + "<format>"),
        new("format-type", R(@"(com\.clipfox\.win\.)[^\s,+)|]+"), m => m.Groups[1].Value + "<format>"),
        new("quoted-file", R(@"(['""])([^'""\r\n]{1,1024}?)\1"), QuotedFile),
        new("short-8.3", R(@"(?<![\w~])[a-z0-9_$#&!-]{1,8}~\d{1,6}(?:\.[a-z0-9]{1,3})?(?![\w~])"), Fixed("<file>")),
        new("file-ext", R(@"[^\s\\/:*?""'<>|,;()\[\]=]+\.(?:" + Exts + @")(?![\w(]|\.\w)"), m => AppFile.IsMatch(m.Value) ? m.Value : "<file>"),
        new("frame-location", R(@"\s+in\s+<(?:path|unc|var|file)>:line\s+\d+"), Fixed("")),
    ];

    private static string QuotedFile(Match m)
    {
        var q = m.Groups[1].Value;
        var body = m.Groups[2].Value;
        if (Token.IsMatch(body)) return m.Value;
        return QuotedLooksLikeFile.IsMatch(body) ? q + "<file>" + q : m.Value;
    }

    /// <summary>A comma-separated format list with every name that is not a standard / well-known format replaced by
    /// <c>&lt;format&gt;</c> (the number of entries stays visible).</summary>
    public static string Formats(string? formats)
    {
        if (string.IsNullOrEmpty(formats)) return "";
        try
        {
            var parts = formats.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                var name = parts[i].Trim();
                parts[i] = name.Length == 0 || StandardFormats.Contains(name) || NumberedFormat.IsMatch(name) ? name : "<format>";
            }
            return string.Join(", ", parts);
        }
        catch { return Failed; }
    }

    /// <summary>Redacts <paramref name="s"/> with all passes (until nothing changes; at most 4 rounds).</summary>
    public static string Text(string? s) => Apply(s, Passes);

    internal static string Apply(string? s, IReadOnlyList<Pass> passes)
    {
        if (string.IsNullOrEmpty(s)) return "";
        try
        {
            // Fixpoint of (passes, then cap): the result is never longer than MaxInput and passes leave it unchanged,
            // so Text(Text(x)) == Text(x).
            var cur = Cap(s);
            for (int round = 0; round < 4; round++)
            {
                var next = cur;
                foreach (var p in passes) next = p.Rx.Replace(next, p.Replace);
                next = Cap(next);
                if (next == cur) return cur;
                cur = next;
            }
            return Failed;
        }
        catch { return Failed; }
    }

    private const string CutMarker = " …(cut)";
    private static string Cap(string s) => s.Length <= MaxInput ? s : s[..(MaxInput - CutMarker.Length)] + CutMarker;

    /// <summary>"System.IO.DirectoryNotFoundException (0x80070003) &lt;- inner (0x…)"; aggregates list every inner
    /// exception in brackets. Never the message.</summary>
    public static string ExceptionForLog(Exception? ex)
    {
        if (ex is null) return "";
        try
        {
            var sb = new StringBuilder();
            int budget = 32;
            AppendChain(sb, ex, 0, ref budget);
            return Text(sb.ToString());
        }
        catch { return Failed; }
    }

    private static string TypeAndHResult(Exception e) => $"{e.GetType().FullName ?? e.GetType().Name} (0x{e.HResult:X8})";

    private static void AppendChain(StringBuilder sb, Exception e, int depth, ref int budget)
    {
        if (budget-- <= 0 || depth > 8) { sb.Append('…'); return; }
        sb.Append(TypeAndHResult(e));
        if (e is AggregateException ae && ae.InnerExceptions.Count > 0)
        {
            sb.Append(" [");
            for (int i = 0; i < ae.InnerExceptions.Count; i++)
            {
                if (i > 0) sb.Append(" | ");
                AppendChain(sb, ae.InnerExceptions[i], depth + 1, ref budget);
            }
            sb.Append(']');
        }
        else if (e.InnerException is { } inner)
        {
            sb.Append(" <- ");
            AppendChain(sb, inner, depth + 1, ref budget);
        }
    }

    /// <summary>Crash-report body: every exception of the chain (aggregates flattened) as type + HResult followed by
    /// its stack frames as "at Namespace.Type.Method(ParamTypes)" — no message text, no source file paths or lines.</summary>
    public static string CrashText(Exception? ex)
    {
        if (ex is null) return "(no exception object)";
        try
        {
            var sb = new StringBuilder();
            var list = new List<(string Label, Exception E)>();
            Flatten(ex, "Exception", list, 0);
            foreach (var (label, e) in list)
            {
                sb.Append(label).Append(": ").AppendLine(TypeAndHResult(e));
                foreach (var f in new StackTrace(e, false).GetFrames())
                {
                    var m = f.GetMethod();
                    if (m is null) { sb.AppendLine("   at <unknown>"); continue; }
                    var ps = string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name));
                    sb.Append("   at ").Append(m.DeclaringType?.FullName ?? "<global>").Append('.').Append(m.Name).Append('(').Append(ps).AppendLine(")");
                }
            }
            return Text(sb.ToString());
        }
        catch { return Failed; }
    }

    private static void Flatten(Exception e, string label, List<(string, Exception)> list, int depth)
    {
        if (list.Count >= 32 || depth > 8) return;
        list.Add((label, e));
        if (e is AggregateException ae)
            for (int i = 0; i < ae.InnerExceptions.Count; i++) Flatten(ae.InnerExceptions[i], $"{label} > inner {i + 1}", list, depth + 1);
        else if (e.InnerException is { } inner) Flatten(inner, label + " > inner", list, depth + 1);
    }
}
