// ScreenshotFileName.cs — file-name templates and safe, never-overwriting save paths for screenshots (port of the macOS
// ScreenshotFileName in ScreenshotGeometry.swift, plus Windows reserved names). Lives next to Upload because the
// screenshot settings partial (AppSettings.Screenshots.cs) is here too.
using System.Globalization;
using System.Text;

namespace ClipFox.Core.Upload;

/// <summary>What happens after a capture (Enter, full-screen hotkey, window click).</summary>
public static class ScreenshotActions
{
    public const string Copy = "copy", Save = "save", Upload = "upload", Editor = "editor";
    public static IReadOnlyList<string> All { get; } = [Copy, Save, Upload, Editor];
    public static string Sanitize(string? raw, string fallback) => All.Contains((raw ?? "").Trim().ToLowerInvariant()) ? raw!.Trim().ToLowerInvariant() : fallback;
    public static string Title(string a) => a switch
    {
        Copy => "Copy to clipboard",
        Save => "Save to file",
        Upload => "Upload and copy link",
        _ => "Open the editor",
    };
}

public static class ScreenshotFormats
{
    public const string Png = "png", Jpg = "jpg", Bmp = "bmp";
    public static IReadOnlyList<string> All { get; } = [Png, Jpg, Bmp];
    public static string Sanitize(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch { "jpg" or "jpeg" => Jpg, "bmp" => Bmp, _ => Png };
    public static string MimeType(string f) => Sanitize(f) switch { Jpg => "image/jpeg", Bmp => "image/bmp", _ => "image/png" };
    /// <summary>JPEG quality limited to 0.6…1.0 (non-finite → 0.9).</summary>
    public static double ClampJpegQuality(double q) => double.IsFinite(q) ? Math.Clamp(q, 0.6, 1.0) : 0.9;
    public static IReadOnlyList<int> DelayChoices { get; } = [0, 3, 5, 10];
    public static int SanitizeDelay(int s) => DelayChoices.Contains(s) ? s : 0;
    public static double ClampDimOpacity(double d) => double.IsFinite(d) ? Math.Clamp(d, 0, 0.85) : 0.45;
}

public static class ScreenshotFileName
{
    public const string DefaultTemplate = "Screenshot yyyy-MM-dd 'at' HH.mm.ss";
    public const int MaxLength = 180;

    /// <summary>Date tokens recognised in templates (longest first). Everything else is literal; text in 'single quotes'
    /// is always literal ('' = a quote).</summary>
    public static IReadOnlyList<string> Tokens { get; } = ["yyyy", "EEEE", "MMMM", "MMM", "EEE", "SSS", "yy", "MM", "dd", "HH", "hh", "mm", "ss", "a"];

    static string FormatToken(string token, DateTime d) => token switch
    {
        "yyyy" => d.ToString("yyyy", CultureInfo.InvariantCulture),
        "yy" => d.ToString("yy", CultureInfo.InvariantCulture),
        "MMMM" => d.ToString("MMMM", CultureInfo.InvariantCulture),
        "MMM" => d.ToString("MMM", CultureInfo.InvariantCulture),
        "MM" => d.ToString("MM", CultureInfo.InvariantCulture),
        "dd" => d.ToString("dd", CultureInfo.InvariantCulture),
        "EEEE" => d.ToString("dddd", CultureInfo.InvariantCulture),
        "EEE" => d.ToString("ddd", CultureInfo.InvariantCulture),
        "HH" => d.ToString("HH", CultureInfo.InvariantCulture),
        "hh" => d.ToString("hh", CultureInfo.InvariantCulture),
        "mm" => d.ToString("mm", CultureInfo.InvariantCulture),
        "ss" => d.ToString("ss", CultureInfo.InvariantCulture),
        "SSS" => d.ToString("fff", CultureInfo.InvariantCulture),
        "a" => d.Hour < 12 ? "AM" : "PM",
        _ => token,
    };

    /// <summary>"Screenshot yyyy-MM-dd 'at' HH.mm.ss" → "Screenshot 2026-11-24 at 16.00.00" (local time as given), sanitised.</summary>
    public static string Format(string? template, DateTime date)
    {
        var t = (template ?? "").Trim();
        if (t.Length == 0) t = DefaultTemplate;
        var sb = new StringBuilder();
        var i = 0;
        while (i < t.Length)
        {
            var c = t[i];
            if (c == '\'')
            {
                if (i + 1 < t.Length && t[i + 1] == '\'') { sb.Append('\''); i += 2; continue; }
                var j = i + 1;
                while (j < t.Length)
                {
                    if (t[j] == '\'')
                    {
                        if (j + 1 < t.Length && t[j + 1] == '\'') { sb.Append('\''); j += 2; continue; }
                        break;
                    }
                    sb.Append(t[j]);
                    j++;
                }
                i = j + 1;
                continue;
            }
            var tok = Tokens.FirstOrDefault(k => i + k.Length <= t.Length && string.CompareOrdinal(t, i, k, 0, k.Length) == 0);
            if (tok is not null) { sb.Append(FormatToken(tok, date)); i += tok.Length; continue; }
            sb.Append(c);
            i++;
        }
        return Sanitize(sb.ToString());
    }

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "CONIN$", "CONOUT$",
    };

    /// <summary>A safe single Windows path component: no <c>\ / : * ? " &lt; &gt; |</c>, control or format characters, no
    /// leading dots/tilde/spaces, no trailing dots/spaces, not a reserved device name, ≤ 180 characters; empty → "Screenshot".</summary>
    public static string Sanitize(string? name)
    {
        var sb = new StringBuilder();
        foreach (var r in (name ?? "").EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(r);
            var bad = r.Value is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or 0
                      || cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            sb.Append(bad ? "-" : r.ToString());
        }
        var o = sb.ToString().Trim();
        o = o.TrimStart('.', '~', ' ');
        if (o.Length > MaxLength)
        {
            var cut = MaxLength;
            if (char.IsHighSurrogate(o[cut - 1])) cut--;
            o = o[..cut];
        }
        o = o.TrimEnd('.', ' ');
        if (o.Length == 0) return "Screenshot";
        var stem = o.Split('.')[0].Trim();
        if (Reserved.Contains(stem)) o = "_" + o;
        return o;
    }

    /// <summary>First non-existing "base.ext", "base 2.ext", "base 3.ext", … in <paramref name="directory"/>. Never overwrites.</summary>
    public static string UniquePath(string directory, string baseName, string ext, Func<string, bool>? exists = null)
    {
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        var b = Sanitize(baseName);
        var e = (ext ?? "").Trim('.', ' ');
        string P(long n)
        {
            var name = n <= 1 ? b : $"{b} {n}";
            return Path.Combine(directory, e.Length == 0 ? name : $"{name}.{e}");
        }
        long i = 1;
        while (exists(P(i)) && i < 100_000) i++;
        return i >= 100_000 ? P(DateTimeOffset.UtcNow.ToUnixTimeSeconds()) : P(i);
    }
}
