// Stored file lists: ClipTypes.FileUrl = "\n"-joined file:// URLs (shared with the macOS app and sync).
// File URI form: RFC 8089 (https://www.rfc-editor.org/rfc/rfc8089) with the Windows drive-letter and UNC mappings of
// its appendix E; Windows path forms: https://learn.microsoft.com/windows/win32/fileio/naming-a-file
using System.Text;

namespace ClipFox.Core;

public static class FileUrls
{
    /// <summary>
    /// Windows path → file URL, or null when it can't be expressed as one (relative path, empty).
    /// "C:\a b\x" → "file:///C:/a%20b/x"; "\\server\share\x" → "file://server/share/x". Extended-length prefixes
    /// (\\?\C:\…, \\?\UNC\server\…) are dropped from the URL. Every '%' is encoded, so a file literally named
    /// "%E6%97%A5.txt" survives the round trip. Ordinary paths get exactly the bytes ClipFox 2.0.2 wrote.
    /// </summary>
    public static string? FromPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0')) return null;
        var p = path;
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
        else if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal)) p = p[4..];
        p = p.Replace('\\', '/');

        if (p.Length >= 3 && IsDriveLetter(p[0]) && p[1] == ':' && p[2] == '/')
            return "file:///" + p[0] + ":" + Escape(p[2..]);
        if (p.StartsWith("//", StringComparison.Ordinal))
        {
            int slash = p.IndexOf('/', 2);
            var host = slash < 0 ? p[2..] : p[2..slash];
            if (host.Length == 0 || host == "?" || host == ".") return null;
            return "file://" + Escape(host).ToLowerInvariant() + (slash < 0 ? "/" : Escape(p[slash..]));
        }
        if (p.StartsWith('/')) return "file://" + Escape(p);
        return null;
    }

    /// <summary>
    /// File URL → path, or null when it is not a file URL. Accepts the forms ClipFox and the macOS app write and the
    /// common variants: file:///C:/x, file://localhost/C:/x, file:/C:/x, file:///C|/x, file://server/share/x, file:////server/share/x.
    /// Query and fragment are ignored. Drive and UNC results use backslashes. Long paths come back without an
    /// extended-length prefix (a URL can't carry it), as 2.0.2 returned them.
    /// </summary>
    public static string? ToPath(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = url[5..];
        int cut = rest.IndexOfAny(['?', '#']);
        if (cut >= 0) rest = rest[..cut];

        string host = "";
        if (rest.StartsWith("//", StringComparison.Ordinal))
        {
            int slash = rest.IndexOf('/', 2);
            host = slash < 0 ? rest[2..] : rest[2..slash];
            rest = slash < 0 ? "/" : rest[slash..];
        }
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) host = "";
        var decoded = Unescape(rest);
        var unescapedHost = Unescape(host);
        if (decoded is null || unescapedHost is null || decoded.Contains('\0') || unescapedHost.Contains('\0')) return null;
        host = unescapedHost;

        string result;
        if (host.Length == 0 && decoded.StartsWith("//", StringComparison.Ordinal) && decoded.TrimStart('/').Length > 0)
            result = @"\\" + decoded.TrimStart('/').Replace('/', '\\');   // file:////server/share (UNC, four or more slashes)
        else if (host.Length > 0)
            result = @"\\" + host + decoded.Replace('/', '\\');
        else if (decoded.Length >= 3 && decoded[0] == '/' && IsDriveLetter(decoded[1]) && decoded[2] is ':' or '|')
        {
            var tail = decoded[3..];
            result = decoded[1] + ":" + (tail.Length == 0 ? "\\" : tail.Replace('/', '\\'));
        }
        else if (decoded.StartsWith('/')) return decoded;            // POSIX path (a file URL written on a Mac)
        else return null;

        return result;
    }

    /// <summary>Paths → stored "\n"-joined URLs (paths that can't be converted are left out).</summary>
    public static string Join(IEnumerable<string> paths) =>
        string.Join("\n", paths.Select(FromPath).Where(u => u is not null));

    /// <summary>Stored "\n"-joined URLs → paths.</summary>
    public static List<string> Split(string joined)
    {
        var list = new List<string>();
        foreach (var line in joined.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (ToPath(line) is { } p) list.Add(p);
        return list;
    }

    private static bool IsDriveLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    /// <summary>
    /// Characters kept as they are: RFC 3986 unreserved, sub-delims, ':' '@' '/', and '[' ']' (kept by System.Uri,
    /// which wrote the URLs of earlier versions). Everything else is UTF-8 percent-encoded with upper-case hex.
    /// </summary>
    private static bool Keep(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
            or '-' or '.' or '_' or '~' or '!' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or ';' or '='
            or ':' or '@' or '/' or '[' or ']';

    private static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        Span<byte> buf = stackalloc byte[4];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x80 && Keep(c)) { sb.Append(c); continue; }
            int n;
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                n = Encoding.UTF8.GetBytes(s.AsSpan(i, 2), buf);
                i++;
            }
            else n = Encoding.UTF8.GetBytes(s.AsSpan(i, 1), buf);
            for (int k = 0; k < n; k++) sb.Append('%').Append(buf[k].ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>Percent-decodes UTF-8; a '%' not followed by two hex digits is kept literally. Null for invalid UTF-8.</summary>
    private static string? Unescape(string s)
    {
        if (s.IndexOf('%') < 0) return s;
        var bytes = new List<byte>(s.Length);
        Span<byte> buf = stackalloc byte[4];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '%' && i + 2 < s.Length && IsHex(s[i + 1]) && IsHex(s[i + 2]))
            {
                bytes.Add((byte)Convert.ToInt32(s.Substring(i + 1, 2), 16));
                i += 2;
                continue;
            }
            int n;
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                n = Encoding.UTF8.GetBytes(s.AsSpan(i, 2), buf);
                i++;
            }
            else n = Encoding.UTF8.GetBytes(s.AsSpan(i, 1), buf);
            for (int k = 0; k < n; k++) bytes.Add(buf[k]);
        }
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.ToArray()); }
        catch (DecoderFallbackException) { return null; }
    }

    private static bool IsHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
}
