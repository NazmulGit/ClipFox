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

    public static byte[] WrapBytes(string htmlFragment) => WrapBytes(htmlFragment, null);

    private const string DefaultBefore = "<html><body>\r\n", DefaultAfter = "\r\n</body>\r\n</html>";

    /// Like WrapBytes(fragment), with the captured SourceURL and the HTML around the fragment (see ReadContext) when
    /// <paramref name="context"/> is set. Offsets are always recomputed (UTF-8 bytes).
    public static byte[] WrapBytes(string htmlFragment, CfHtmlContext? context)
    {
        var url = context?.SourceUrl is { } u && CfHtmlContext.CleanUrl(u) is { } cu ? cu : null;
        var headerTemplate = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n"
                             + (url is null ? "" : "SourceURL:" + url.Replace("{", "{{").Replace("}", "}}") + "\r\n");
        var before = context is { Before.Length: > 0 } ? CfHtmlContext.StripMarkers(context.Before) : DefaultBefore;
        var after = context is { After.Length: > 0 } ? CfHtmlContext.StripMarkers(context.After) : DefaultAfter;
        var prefix = before + StartMarker;
        var suffix = EndMarker + after;
        var fragment = Encoding.UTF8.GetBytes((htmlFragment ?? "").Replace("\0", ""));
        var headerLength = Encoding.UTF8.GetByteCount(string.Format(CultureInfo.InvariantCulture, headerTemplate, 0, 0, 0, 0));
        var prefixBytes = Encoding.UTF8.GetBytes(prefix);
        var suffixBytes = Encoding.UTF8.GetBytes(suffix);
        var startHtml = headerLength;
        var startFragment = startHtml + prefixBytes.Length;
        var endFragment = startFragment + fragment.Length;
        var endHtml = endFragment + suffixBytes.Length;
        var header = Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, headerTemplate, startHtml, endHtml, startFragment, endFragment));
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
        int? Offset(string key) => HeaderOffset(header, key);
        string? Slice(int? s, int? e)
        {
            if (s is not { } a || e is not { } b || a < 0 || a > b || b > len) return null;
            return Encoding.UTF8.GetString(d, a, b - a);
        }
        var hasHeader = header.StartsWith("Version:", StringComparison.Ordinal) || Offset("StartHTML") is not null || Offset("StartFragment") is not null;
        if (OffsetFragmentRange(d, len, header) is { } r) return Encoding.UTF8.GetString(d, r.Start, r.End - r.Start);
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

    private static int? HeaderOffset(string header, string key)
    {
        var i = header.IndexOf(key + ":", StringComparison.Ordinal);
        if (i < 0) return null;
        var j = i + key.Length + 1;
        var k = j;
        while (k < header.Length && header[k] is >= '0' and <= '9') k++;
        if (k == j || k - j > 10) return null;
        return long.TryParse(header.AsSpan(j, k - j), NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v <= int.MaxValue ? (int)v : null;
    }

    /// Byte range of the fragment from StartFragment/EndFragment (corrected to the outer markers when the offsets are
    /// demonstrably wrong), or null when the offsets are missing, out of range or select nothing.
    private static (int Start, int End)? OffsetFragmentRange(byte[] d, int len, string header)
    {
        int? sf = HeaderOffset(header, "StartFragment"), ef = HeaderOffset(header, "EndFragment");
        if (sf is not { } s || ef is not { } e || s < 0 || s >= e || e > len) return null;
        // Some producers write character counts instead of UTF-8 byte counts, or keep a stale header. Such offsets
        // land before / inside the first <!--StartFragment-->, past the last <!--EndFragment-->, inside a UTF-8
        // sequence, or leave markup between the offset and its marker. Then the outer markers are the boundary.
        // Correct offsets win otherwise, also when the fragment itself contains marker comments (pasted Office
        // markup) and when they skip whitespace next to a marker.
        int smAt = IndexOfAscii(d, len, StartMarker, last: false);
        int smEnd = smAt >= 0 ? smAt + StartMarker.Length : -1;
        int emAt = smEnd >= 0 ? IndexOfAscii(d, len, EndMarker, last: true) : -1;
        if (smEnd >= 0 && emAt >= smEnd)
        {
            bool bad = IsContinuation(d, s, len) || IsContinuation(d, e, len)
                || s < smEnd || !AllWhitespace(d, smEnd, s)
                || e > emAt || !AllWhitespace(d, e, emAt);
            if (bad) return (smEnd, emAt);
        }
        return (s, e);
    }

    /// <summary>
    /// SourceURL and the HTML around the fragment (from StartHTML to the fragment, and from the fragment to EndHTML),
    /// fragment marker comments removed. Null when the payload has neither a SourceURL nor context beyond the default
    /// wrapper ClipFox writes anyway. Context over <see cref="CfHtmlContext.MaxContextBytes"/> is dropped (the URL is
    /// kept). Never throws.
    /// </summary>
    public static CfHtmlContext? ReadContext(byte[]? data)
    {
        if (data is null) return null;
        try
        {
            var len = data.Length;
            while (len > 0 && data[len - 1] == 0) len--;
            if (len == 0) return null;
            var header = Encoding.UTF8.GetString(data, 0, Math.Min(len, HeaderScanBytes));
            int? sh = HeaderOffset(header, "StartHTML"), eh = HeaderOffset(header, "EndHTML");
            (int Start, int End)? range = OffsetFragmentRange(data, len, header);
            if (range is null)
            {
                int smAt = IndexOfAscii(data, len, StartMarker, last: false);
                int emAt = smAt >= 0 ? IndexOfAscii(data, len, EndMarker, last: true) : -1;
                if (smAt < 0 || emAt < smAt + StartMarker.Length) return null;
                range = (smAt + StartMarker.Length, emAt);
            }
            var (fs, fe) = range.Value;
            // The header ends where the HTML starts (StartHTML), else at the first '<'.
            int headerEnd = sh is { } a && a >= 0 && a <= fs ? a : Math.Max(0, Array.IndexOf(data, (byte)'<', 0, fs));
            string? url = null;
            var headerText = Encoding.UTF8.GetString(data, 0, Math.Min(headerEnd, HeaderScanBytes));
            var ui = headerText.IndexOf("SourceURL:", StringComparison.Ordinal);
            if (ui >= 0)
            {
                var start = ui + "SourceURL:".Length;
                var stop = headerText.IndexOfAny(['\r', '\n'], start);
                url = CfHtmlContext.CleanUrl(headerText[start..(stop < 0 ? headerText.Length : stop)]);
            }
            string before = "", after = "";
            if (sh is { } b0 && b0 >= 0 && b0 <= fs) before = Encoding.UTF8.GetString(data, b0, fs - b0);
            if (eh is { } e0 && e0 >= fe && e0 <= len) after = Encoding.UTF8.GetString(data, fe, e0 - fe);
            before = CfHtmlContext.StripMarkers(before);
            after = CfHtmlContext.StripMarkers(after);
            if (Encoding.UTF8.GetByteCount(before) + Encoding.UTF8.GetByteCount(after) > CfHtmlContext.MaxContextBytes) before = after = "";
            bool defaultWrapper = IsDefault(before, DefaultBefore) && IsDefault(after, DefaultAfter);
            if (url is null && defaultWrapper) return null;
            return new CfHtmlContext(url, defaultWrapper ? "" : before, defaultWrapper ? "" : after);
        }
        catch (Exception e) when (e is ArgumentException or DecoderFallbackException) { return null; }
    }

    private static bool IsDefault(string s, string wrapper) =>
        s.Length == 0 || string.Equals(s.Replace("\r", "").Replace("\n", "").Trim(), wrapper.Replace("\r", "").Replace("\n", "").Trim(), StringComparison.OrdinalIgnoreCase);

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

/// CF_HTML SourceURL and the HTML around the fragment, kept next to public.html (stored as ClipTypes.HtmlContext, JSON).
public sealed record CfHtmlContext(string? SourceUrl, string Before, string After)
{
    /// Larger context (some apps put the whole page there) is not kept; the SourceURL still is.
    public const int MaxContextBytes = 256 * 1024;
    public const int MaxUrlChars = 2048;

    private sealed class Dto
    {
        [System.Text.Json.Serialization.JsonPropertyName("v")] public int V { get; set; } = 1;
        [System.Text.Json.Serialization.JsonPropertyName("sourceUrl")] public string? SourceUrl { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("before")] public string Before { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("after")] public string After { get; set; } = "";
    }

    public byte[] Serialize() => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Dto { SourceUrl = SourceUrl, Before = Before, After = After });

    /// Null for anything that is not a version-1 context of sane size.
    public static CfHtmlContext? Deserialize(byte[]? data)
    {
        if (data is null || data.Length == 0 || data.Length > MaxContextBytes * 2 + MaxUrlChars * 4 + 1024) return null;
        try
        {
            var d = System.Text.Json.JsonSerializer.Deserialize<Dto>(data);
            if (d is null || d.V != 1) return null;
            return new CfHtmlContext(d.SourceUrl is { } u ? CleanUrl(u) : null, d.Before ?? "", d.After ?? "");
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// A single-line absolute URL of at most MaxUrlChars characters (no control characters), else null.
    public static string? CleanUrl(string s)
    {
        s = s.Trim();
        if (s.Length == 0 || s.Length > MaxUrlChars) return null;
        foreach (var c in s) if (char.IsControl(c)) return null;
        return Uri.TryCreate(s, UriKind.Absolute, out _) ? s : null;
    }

    /// Removes fragment marker comments, so re-wrapped offsets and markers always agree.
    public static string StripMarkers(string s) =>
        s.Replace("<!--StartFragment-->", "", StringComparison.OrdinalIgnoreCase).Replace("<!--EndFragment-->", "", StringComparison.OrdinalIgnoreCase);
}
