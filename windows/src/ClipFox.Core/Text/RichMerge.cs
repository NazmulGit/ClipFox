// Original multi-paste of rich clips: one CF_HTML fragment and one RTF document, in the order and with the separator of
// the joined plain text. RTF structure per the RTF 1.9.1 specification (header tables, \binN data, control words).
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipFox.Core;

public static class RichMerge
{
    public const long MaxRtfBytes = 64L * 1024 * 1024;
    public const int MaxHtmlChars = 32 * 1024 * 1024;

    /// <summary>Fragments joined with the separator as HTML (line breaks → &lt;br&gt;, tab → &amp;#9;). Null over <paramref name="maxChars"/>.</summary>
    public static string? Html(IReadOnlyList<string> fragments, string separator, int maxChars = MaxHtmlChars)
    {
        var sep = SeparatorHtml(separator);
        var sb = new StringBuilder();
        for (int i = 0; i < fragments.Count; i++)
        {
            if (i > 0) sb.Append(sep);
            sb.Append(CfHtmlContext.StripMarkers(fragments[i]));
            if (sb.Length > maxChars) return null;
        }
        return sb.ToString();
    }

    public static string SeparatorHtml(string separator) => HtmlText.FromPlain(separator ?? "").Replace("\t", "&#9;");

    /// <summary>
    /// One RTF document from several: font and colour tables merged (duplicates shared) and every \f / \cf … reference
    /// renumbered, the first document's style sheet and list tables kept, other header groups (info, generator, …) dropped,
    /// each body wrapped in its own group with one trailing \par removed, the separator written as \par / \tab / text.
    /// A part that is not a well-formed RTF document (or has no RTF) is written from its plain text. Null when the input
    /// is over <paramref name="maxBytes"/> (the caller then pastes plain text only).
    /// </summary>
    public static byte[]? Rtf(IReadOnlyList<(byte[]? Rtf, string Plain)> docs, string separator, long maxBytes = MaxRtfBytes)
    {
        long total = 0;
        foreach (var (rtf, plain) in docs) total += rtf?.Length ?? (long)plain.Length * 8 + 80;
        if (total > maxBytes || docs.Count == 0) return null;

        var parsed = docs.Select(d => (d.Rtf is { } r ? RtfDoc.Parse(Encoding.Latin1.GetString(r)) : null) ?? RtfDoc.Parse(RtfText.FromPlain(d.Plain))!).ToList();
        var fonts = new List<string>();
        var fontIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var colors = new List<string> { "" };
        var colorIndex = new Dictionary<string, int>(StringComparer.Ordinal) { [""] = 0 };
        var bodies = new List<string>();
        string kept = "";
        int deff = 0;
        for (int k = 0; k < parsed.Count; k++)
        {
            var d = parsed[k];
            var fmap = new Dictionary<int, int>();
            foreach (var (id, rest) in d.Fonts)
            {
                var key = rest.Trim();
                if (!fontIndex.TryGetValue(key, out var n)) { n = fonts.Count; fonts.Add(rest); fontIndex[key] = n; }
                fmap.TryAdd(id, n);
            }
            var cmap = new Dictionary<int, int>();
            for (int i = 0; i < d.Colors.Count; i++)
            {
                var c = d.Colors[i];
                if (!colorIndex.TryGetValue(c, out var n)) { n = colors.Count; colors.Add(c); colorIndex[c] = n; }
                cmap[i] = n;
            }
            int docDefault = fmap.TryGetValue(d.DefaultFont, out var df) ? df : 0;
            if (k == 0)
            {
                deff = docDefault;
                kept = Renumber(d.KeptGroups, fmap, cmap, docDefault);
            }
            bodies.Add(StripTrailingPar(Renumber(d.Body, fmap, cmap, docDefault)));
        }

        var o = new StringBuilder((int)Math.Min(total + 1024, int.MaxValue / 2));
        o.Append(@"{\rtf1\ansi\ansicpg").Append(parsed[0].CodePage.ToString(CultureInfo.InvariantCulture))
         .Append(@"\deff").Append(deff.ToString(CultureInfo.InvariantCulture));
        o.Append(@"{\fonttbl");
        for (int i = 0; i < fonts.Count; i++)
        {
            o.Append(@"{\f").Append(i.ToString(CultureInfo.InvariantCulture));
            if (fonts[i].Length > 0 && fonts[i][0] is not ('\\' or ' ' or '{')) o.Append(' ');
            o.Append(fonts[i]).Append('}');
        }
        o.Append('}');
        if (colors.Count > 1)
        {
            o.Append(@"{\colortbl;");
            foreach (var c in colors.Skip(1)) o.Append(c).Append(';');
            o.Append('}');
        }
        o.Append(kept).Append("\r\n");
        var sep = RtfText.Escape(separator ?? "");
        for (int i = 0; i < bodies.Count; i++)
        {
            if (i > 0) o.Append(sep);
            o.Append('{');
            if (i > 0) o.Append(@"\pard\plain ");
            o.Append(bodies[i]).Append('}');
        }
        o.Append('}');
        if (o.Length > maxBytes) return null;
        return Encoding.Latin1.GetBytes(o.ToString());
    }

    private static readonly Regex TrailingPar = new(@"\\par\s*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Drops one \par at the very end of a body (not an escaped "\\par" text).</summary>
    private static string StripTrailingPar(string body)
    {
        var m = TrailingPar.Match(body);
        if (!m.Success) return body.TrimEnd('\r', '\n');
        int slashes = 0;
        for (int i = m.Index; i >= 0 && body[i] == '\\'; i--) slashes++;
        return slashes % 2 == 1 ? body[..m.Index] : body.TrimEnd('\r', '\n');
    }

    private static readonly HashSet<string> FontWords = new(StringComparer.Ordinal) { "f", "af", "pnf" };
    private static readonly HashSet<string> ColorWords = new(StringComparer.Ordinal)
    {
        "cf", "cb", "highlight", "chcbpat", "chcfpat", "cbpat", "cfpat", "clcbpat", "clcfpat", "clcbpatraw", "clcfpatraw",
        "brdrcf", "trcbpat", "trcfpat", "ulc", "pncf",
    };

    /// <summary>Rewrites font / colour numbers of control words; \binN data and \'hh escapes are copied untouched.</summary>
    internal static string Renumber(string text, Dictionary<int, int> fmap, Dictionary<int, int> cmap, int defaultFont)
    {
        if (text.Length == 0) return text;
        var sb = new StringBuilder(text.Length + 16);
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] != '\\') { sb.Append(text[i++]); continue; }
            var t = RtfDoc.Control(text, i);
            if (t is null) { sb.Append(text, i, text.Length - i); break; }
            var (name, param, paramEnd, end) = t.Value;
            if (name == "bin" && param is { } n)
            {
                int dataEnd = (int)Math.Min(text.Length, (long)end + Math.Max(0, n));
                sb.Append(text, i, dataEnd - i);
                i = dataEnd;
                continue;
            }
            if (param is { } p && (FontWords.Contains(name) || ColorWords.Contains(name)))
            {
                int mapped = FontWords.Contains(name) ? (fmap.TryGetValue(p, out var f) ? f : defaultFont) : (cmap.TryGetValue(p, out var c) ? c : 0);
                sb.Append('\\').Append(name).Append(mapped.ToString(CultureInfo.InvariantCulture)).Append(text, paramEnd, end - paramEnd);
            }
            else sb.Append(text, i, end - i);
            i = end;
        }
        return sb.ToString();
    }

    /// <summary>A parsed RTF document: header tables and the body (top-level content without header groups / words).</summary>
    private sealed class RtfDoc
    {
        public readonly List<(int Id, string Entry)> Fonts = new();
        public readonly List<string> Colors = new();
        public string Body = "", KeptGroups = "";
        public int CodePage = 1252, DefaultFont;

        private static readonly HashSet<string> StripWords = new(StringComparer.Ordinal)
        {
            "rtf", "ansi", "mac", "pc", "pca", "ansicpg", "deff", "adeff", "deflang", "deflangfe", "adeflang",
            "stshfdbch", "stshfloch", "stshfhich", "stshfbi", "fromtext", "fromhtml",
        };
        private static readonly HashSet<string> KeepGroups = new(StringComparer.Ordinal) { "stylesheet", "listtable", "listoverridetable" };
        private static readonly HashSet<string> DropGroups = new(StringComparer.Ordinal)
        {
            "info", "generator", "rsidtbl", "xmlnstbl", "themedata", "colorschememapping", "latentstyles", "datastore",
            "revtbl", "filetbl", "pgdsctbl", "defchp", "defpap", "userprops", "mmathPr", "wgrffmtfilter", "pgptbl",
        };

        /// <summary>Control word / symbol at <paramref name="i"/> (a backslash): name, numeric parameter, end of the parameter, end of the token.</summary>
        public static (string Name, int? Param, int ParamEnd, int End)? Control(string s, int i)
        {
            if (i + 1 >= s.Length) return null;
            char c = s[i + 1];
            if (c == '\'') return i + 4 <= s.Length ? ("'", null, i + 4, i + 4) : null;
            if (!char.IsAsciiLetter(c)) return (c.ToString(), null, i + 2, i + 2);
            int j = i + 1;
            while (j < s.Length && char.IsAsciiLetter(s[j]) && j - i <= 32) j++;
            var name = s[(i + 1)..j];
            int? param = null;
            if (j < s.Length && (s[j] == '-' || char.IsAsciiDigit(s[j])))
            {
                int k = j + 1;
                while (k < s.Length && char.IsAsciiDigit(s[k]) && k - j <= 10) k++;
                if (int.TryParse(s.AsSpan(j, k - j), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)) param = v;
                j = k;
            }
            int paramEnd = j;
            if (j < s.Length && s[j] == ' ') j++;
            return (name, param, paramEnd, j);
        }

        /// <summary>Index just past the group starting at <paramref name="i"/> ('{'), or -1 when unbalanced.</summary>
        private static int SkipGroup(string s, int i)
        {
            int depth = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\\')
                {
                    var t = Control(s, i);
                    if (t is null) return -1;
                    i = t.Value.Name == "bin" && t.Value.Param is { } n ? (int)Math.Min((long)t.Value.End + Math.Max(0, n), s.Length) : t.Value.End;
                    continue;
                }
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return i + 1;
                i++;
            }
            return -1;
        }

        /// <summary>The destination name of a group ("fonttbl", "info", …), skipping \*.</summary>
        private static string GroupName(string g)
        {
            int i = 1;
            while (i < g.Length && g[i] is ' ' or '\r' or '\n') i++;
            if (i < g.Length && g[i] == '\\' && Control(g, i) is { Name: "*" } star) i = star.End;
            while (i < g.Length && g[i] is ' ' or '\r' or '\n') i++;
            return i < g.Length && g[i] == '\\' && Control(g, i) is { } t ? t.Name : "";
        }

        public static RtfDoc? Parse(string s)
        {
            int start = 0;
            while (start < s.Length && char.IsWhiteSpace(s[start])) start++;
            if (!s.AsSpan(start).StartsWith(@"{\rtf", StringComparison.Ordinal)) return null;
            var d = new RtfDoc();
            var body = new StringBuilder();
            var kept = new StringBuilder();
            int i = start + 1;
            bool closed = false;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '}') { closed = true; break; }
                if (c == '{')
                {
                    int j = SkipGroup(s, i);
                    if (j < 0) return null;
                    var g = s[i..j];
                    var name = GroupName(g);
                    if (name == "fonttbl") d.ParseFonts(g);
                    else if (name == "colortbl") d.ParseColors(g);
                    else if (KeepGroups.Contains(name)) kept.Append(g);
                    else if (!DropGroups.Contains(name)) body.Append(g);
                    i = j;
                    continue;
                }
                if (c == '\\')
                {
                    var t = Control(s, i);
                    if (t is null) return null;
                    var (w, p, _, end) = t.Value;
                    if (w == "bin" && p is { } n)
                    {
                        int dataEnd = (int)Math.Min((long)end + Math.Max(0, n), s.Length);
                        body.Append(s, i, dataEnd - i);
                        i = dataEnd;
                        continue;
                    }
                    if (StripWords.Contains(w))
                    {
                        if (w == "ansicpg" && p is > 0 and < 65536) d.CodePage = p.Value;
                        if (w == "deff" && p is >= 0) d.DefaultFont = p.Value;
                    }
                    else body.Append(s, i, end - i);
                    i = end;
                    continue;
                }
                body.Append(c);
                i++;
            }
            if (!closed) return null;
            d.Body = body.ToString().TrimStart('\r', '\n');
            d.KeptGroups = kept.ToString();
            return d;
        }

        /// <summary>{\fonttbl{\f0\fswiss Arial;}…} or the ungrouped form {\fonttbl\f0\fswiss Arial;\f1 …;}.</summary>
        private void ParseFonts(string g)
        {
            var inner = g[1..^1];
            int i = 0;
            if (Control(inner, inner.IndexOf('\\')) is { Name: "fonttbl" } t) i = t.End;
            var acc = new StringBuilder();
            while (i < inner.Length)
            {
                char c = inner[i];
                if (c == '{')
                {
                    int j = SkipGroup(inner, i);
                    if (j < 0) return;
                    if (acc.Length > 0 && acc.ToString().Contains(@"\f", StringComparison.Ordinal)) acc.Append(inner, i, j - i);   // \*\panose etc. of an ungrouped entry
                    else AddFont(inner[(i + 1)..(j - 1)]);
                    i = j;
                    continue;
                }
                if (c == '\\' && Control(inner, i) is { } ct) { acc.Append(inner, i, ct.End - i); i = ct.End; continue; }
                acc.Append(c);
                i++;
                if (c == ';') { AddFont(acc.ToString()); acc.Clear(); }
            }
        }

        private void AddFont(string entry)
        {
            for (int i = 0; i < entry.Length; i++)
            {
                if (entry[i] != '\\') continue;
                var t = Control(entry, i);
                if (t is null) return;
                if (t.Value.Name == "f" && t.Value.Param is { } id)
                {
                    // Keep the delimiter space only when text follows, so "\f0 Arial;" → " Arial;" and "\f0\fswiss" → "\fswiss".
                    var rest = entry[..i] + entry[t.Value.ParamEnd..];
                    Fonts.Add((id, rest.TrimStart('\r', '\n')));
                    return;
                }
                if (t.Value.Name == "bin") return;
                i = t.Value.End - 1;
            }
        }

        private void ParseColors(string g)
        {
            var inner = g[1..^1];
            int i = inner.IndexOf(@"\colortbl", StringComparison.Ordinal);
            if (i < 0) return;
            i += @"\colortbl".Length;
            var parts = inner[i..].Split(';');
            for (int k = 0; k < parts.Length - 1; k++) Colors.Add(parts[k].Trim(' ', '\r', '\n'));
        }
    }
}
