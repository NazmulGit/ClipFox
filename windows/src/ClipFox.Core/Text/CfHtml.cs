// Windows "HTML Format" (CF_HTML) clipboard payloads: header with UTF-8 byte offsets around an HTML fragment.
// https://learn.microsoft.com/windows/win32/dataxchg/html-clipboard-format
using System.Globalization;
using System.Text;

namespace ClipFox.Core;

public static class CfHtml
{
    private const string StartMarker = "<!--StartFragment-->";
    private const string EndMarker = "<!--EndFragment-->";
    private const int HeaderScanBytes = 4096;

    /// Wraps an HTML fragment in a CF_HTML document. Offsets are UTF-8 byte offsets, so put the result on the clipboard
    /// as UTF-8 bytes (see WrapBytes). A fragment that already is a full document (has &lt;html&gt; / &lt;body&gt;) is
    /// placed inside the body unchanged.
    public static string Wrap(string htmlFragment) => Encoding.UTF8.GetString(WrapBytes(htmlFragment));

    public static byte[] WrapBytes(string htmlFragment)
    {
        const string headerTemplate = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        var prefix = "<html><body>\r\n" + StartMarker;
        var suffix = EndMarker + "\r\n</body>\r\n</html>";
        var fragment = Encoding.UTF8.GetBytes((htmlFragment ?? "").Replace("\0", ""));
        var headerLength = Encoding.ASCII.GetByteCount(string.Format(CultureInfo.InvariantCulture, headerTemplate, 0, 0, 0, 0));
        var prefixBytes = Encoding.UTF8.GetBytes(prefix);
        var suffixBytes = Encoding.UTF8.GetBytes(suffix);
        var startHtml = headerLength;
        var startFragment = startHtml + prefixBytes.Length;
        var endFragment = startFragment + fragment.Length;
        var endHtml = endFragment + suffixBytes.Length;
        var header = Encoding.ASCII.GetBytes(string.Format(CultureInfo.InvariantCulture, headerTemplate, startHtml, endHtml, startFragment, endFragment));
        var output = new byte[endHtml];
        header.CopyTo(output, 0);
        prefixBytes.CopyTo(output, startHtml);
        fragment.CopyTo(output, startFragment);
        suffixBytes.CopyTo(output, endFragment);
        return output;
    }

    /// Extracts the fragment from a CF_HTML string. Null for empty input. Offsets are bounds-checked; falls back to the
    /// fragment comment markers, then StartHTML/EndHTML, then everything after the header.
    public static string? ExtractFragment(string cfHtml)
    {
        if (string.IsNullOrEmpty(cfHtml)) return null;
        return ExtractFragment(Encoding.UTF8.GetBytes(cfHtml));
    }

    /// Byte variant for raw clipboard data (UTF-8; trailing NULs ignored). Never throws.
    public static string? ExtractFragment(byte[] data)
    {
        if (data is null) return null;
        var len = data.Length;
        while (len > 0 && data[len - 1] == 0) len--;
        if (len == 0) return null;
        var d = len == data.Length ? data : data[..len];
        var header = Encoding.UTF8.GetString(d, 0, Math.Min(len, HeaderScanBytes));
        int? Offset(string key)
        {
            var i = header.IndexOf(key + ":", StringComparison.Ordinal);
            if (i < 0) return null;
            var j = i + key.Length + 1;
            var k = j;
            while (k < header.Length && header[k] is >= '0' and <= '9') k++;
            if (k == j || k - j > 10) return null;
            return long.TryParse(header.AsSpan(j, k - j), NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v <= int.MaxValue ? (int)v : null;
        }
        string? Slice(int? s, int? e)
        {
            if (s is not { } a || e is not { } b || a < 0 || a > b || b > len) return null;
            return Encoding.UTF8.GetString(d, a, b - a);
        }
        var hasHeader = header.StartsWith("Version:", StringComparison.Ordinal) || Offset("StartHTML") is not null || Offset("StartFragment") is not null;
        int? sf = Offset("StartFragment"), ef = Offset("EndFragment");
        if (Slice(sf, ef) is { Length: > 0 } frag)
        {
            // Some producers write character counts instead of UTF-8 byte counts, or keep a stale header. Such offsets
            // land before / inside the first <!--StartFragment-->, past the last <!--EndFragment-->, inside a UTF-8
            // sequence, or leave markup between the offset and its marker. Then the outer markers are the boundary.
            // Correct offsets win otherwise, also when the fragment itself contains marker comments (pasted Office
            // markup) and when they skip whitespace next to a marker.
            int s = sf!.Value, e = ef!.Value;
            int smAt = IndexOfAscii(d, len, StartMarker, last: false);
            int smEnd = smAt >= 0 ? smAt + StartMarker.Length : -1;
            int emAt = smEnd >= 0 ? IndexOfAscii(d, len, EndMarker, last: true) : -1;
            if (smEnd >= 0 && emAt >= smEnd)
            {
                bool bad = IsContinuation(d, s, len) || IsContinuation(d, e, len)
                    || s < smEnd || !AllWhitespace(d, smEnd, s)
                    || e > emAt || !AllWhitespace(d, e, emAt);
                if (bad) return Encoding.UTF8.GetString(d, smEnd, emAt - smEnd);
            }
            return frag;
        }
        var text = Encoding.UTF8.GetString(d);
        var sm = text.IndexOf(StartMarker, StringComparison.OrdinalIgnoreCase);
        var em = sm >= 0 ? text.IndexOf(EndMarker, sm + StartMarker.Length, StringComparison.OrdinalIgnoreCase) : -1;
        if (sm >= 0 && em > sm) return text[(sm + StartMarker.Length)..em];
        if (Slice(Offset("StartHTML"), Offset("EndHTML")) is { Length: > 0 } whole) return whole;
        if (hasHeader)
        {
            var lt = text.IndexOf('<');
            return lt >= 0 ? text[lt..] : "";
        }
        return text;
    }

    private static bool IsContinuation(byte[] d, int i, int len) => i < len && (d[i] & 0xC0) == 0x80;

    private static bool AllWhitespace(byte[] d, int from, int to)
    {
        for (int i = from; i < to; i++)
            if (d[i] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) return false;
        return true;
    }

    /// Case-insensitive search for an ASCII marker in the first <paramref name="len"/> bytes (first or last match).
    private static int IndexOfAscii(byte[] d, int len, string marker, bool last)
    {
        int found = -1;
        for (int i = 0; i + marker.Length <= len; i++)
        {
            int k = 0;
            while (k < marker.Length && char.ToLowerInvariant((char)d[i + k]) == char.ToLowerInvariant(marker[k])) k++;
            if (k < marker.Length) continue;
            if (!last) return i;
            found = i;
        }
        return found;
    }
}
