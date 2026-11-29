// HTML → GitHub-flavoured Markdown (and → plain text). Port of HTMLToMarkdown.swift.
//
// No browser engine, no network, no XML parser: a small forgiving tokenizer builds a bounded tree (depth ≤ 200, node
// count capped) that is rendered to Markdown. Links are kept only when LinkPolicy allows them (http/https/mailto),
// images only for http/https sources — nothing is ever fetched. Input above MaxInputBytes is truncated first.
// Hostile or malformed markup never throws: unknown constructs degrade to text.
using System.Globalization;
using System.Text;

namespace ClipFox.Core;

public static class LinkPolicy
{
    /// True for `https`/`http` URLs with a host, or `mailto`. Everything else (`file:`, `javascript:`, custom schemes …)
    /// is refused, as are strings with control characters or whitespace inside.
    public static bool IsSafeToOpen(string s)
    {
        var t = (s ?? "").Trim();
        if (t.Length == 0) return false;
        foreach (var c in t) if (c < 0x21 || c == 0x7F) return false;
        var colon = t.IndexOf(':');
        if (colon <= 0) return false;
        var scheme = t[..colon].ToLowerInvariant();
        switch (scheme)
        {
            case "mailto": return true;
            case "http":
            case "https":
                if (!Uri.TryCreate(t, UriKind.Absolute, out var uri)) return false;
                return !string.IsNullOrEmpty(uri.Host) && t.Length > colon + 3 && t.AsSpan(colon + 1).StartsWith("//");
            default: return false;
        }
    }
}

public static class HtmlToMarkdown
{
    /// Larger inputs are truncated to this many UTF-8 bytes before conversion.
    public const int MaxInputBytes = 2 * 1024 * 1024;
    internal const int MaxDepth = 200;
    internal const int MaxNodes = 200_000;

    // Sentinels (private-use characters, stripped from all input).
    internal const char HardBreak = '\uE001';
    internal const char PreMark = '\uE002';
    internal const char IndentMark = '\uE003';
    internal const char QuoteMark = '\uE004';
    internal static bool IsSentinel(char c) => c >= '\uE000' && c <= '\uE00F';

    /// HTML → GitHub-flavoured Markdown. Never throws.
    public static string Convert(string html) => Render(html, markdown: true);

    public static string Convert(byte[] data) => Convert(Decode(data));

    /// HTML → readable plain text (block structure kept as line breaks, list bullets, tab-separated table cells).
    public static string PlainText(string html) => Render(html, markdown: false);

    public static string PlainText(byte[] data) => PlainText(Decode(data));

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static Encoding? _cp1252;

    internal static Encoding Windows1252
    {
        get
        {
            if (_cp1252 is null)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _cp1252 = Encoding.GetEncoding(1252);
            }
            return _cp1252;
        }
    }

    /// Decodes HTML bytes from the clipboard: BOM-aware, UTF-8 by default, Windows-1252 if the bytes aren't UTF-8.
    public static string Decode(byte[] data)
    {
        if (data is null || data.Length == 0) return "";
        var truncated = data.Length > MaxInputBytes;
        var d = truncated ? data.AsSpan(0, MaxInputBytes) : data.AsSpan();
        if (d.Length >= 2 && ((d[0] == 0xFF && d[1] == 0xFE) || (d[0] == 0xFE && d[1] == 0xFF)))
        {
            var enc = d[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode;
            return enc.GetString(d[2..]);
        }
        if (d.Length >= 3 && d[0] == 0xEF && d[1] == 0xBB && d[2] == 0xBF) return Encoding.UTF8.GetString(d[3..]);
        try { return StrictUtf8.GetString(d); }
        catch (DecoderFallbackException) { }
        // Truncation may have cut a multi-byte sequence: repair rather than switching encodings.
        if (truncated) return Encoding.UTF8.GetString(d);
        try { return Windows1252.GetString(d); } catch { return Encoding.UTF8.GetString(d); }
    }

    private static string Render(string html, bool markdown)
    {
        try
        {
            var input = html ?? "";
            if (Encoding.UTF8.GetByteCount(input) > MaxInputBytes)
            {
                var bytes = Encoding.UTF8.GetBytes(input);
                input = Encoding.UTF8.GetString(bytes, 0, MaxInputBytes);
            }
            string output = "";
            Exception? failure = null;
            // The renderer recurses once per nesting level (≤ MaxDepth): run on a thread with a known-large stack.
            var thread = new Thread(() =>
            {
                try
                {
                    var root = new HtmlTreeBuilder(input).Build();
                    var raw = new MarkdownRenderer(markdown).Render(root, new MarkdownRenderer.Ctx());
                    output = MarkdownRenderer.PostProcess(raw, markdown);
                }
                catch (Exception e) { failure = e; }
            }, 16 * 1024 * 1024) { IsBackground = true, Name = "HtmlToMarkdown" };
            thread.Start();
            thread.Join();
            return failure is null ? output : Fallback(input);
        }
        catch
        {
            return "";
        }
    }

    private static string Fallback(string input)
    {
        var sb = new StringBuilder();
        var inTag = false;
        foreach (var c in input)
        {
            if (c == '<') inTag = true;
            else if (c == '>') inTag = false;
            else if (!inTag && !IsSentinel(c)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    // MARK: Escaping

    /// Backslash-escapes Markdown punctuation in literal text so it renders as typed (and inline HTML stays inert).
    public static string EscapeMarkdown(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        var first = 0;
        while (first < s.Length && s[first] == ' ') first++;
        var escapeAt = -1;
        if (first < s.Length)
        {
            var c = s[first];
            char? next = first + 1 < s.Length ? s[first + 1] : null;
            if (c is '#' or '>' or '=') escapeAt = first;
            else if (c is '-' or '+' && (next is null || next == ' ')) escapeAt = first;
            else if (c is >= '0' and <= '9')
            {
                var j = first;
                while (j < s.Length && s[j] is >= '0' and <= '9') j++;
                if (j < s.Length && s[j] is '.' or ')' && (j + 1 == s.Length || s[j + 1] == ' ')) escapeAt = j;
            }
        }
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '~' or '|': sb.Append('\\'); break;
                default: if (i == escapeAt) sb.Append('\\'); break;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    // MARK: Entities

    /// Decodes named (common set) and numeric character references. Invalid code points become U+FFFD.
    public static string DecodeEntities(string s)
    {
        if (!s.Contains('&')) return s;
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] == '&' && Entity(s, i) is { } e)
            {
                sb.Append(e.Value);
                i += e.Length;
                continue;
            }
            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
    private static bool IsAsciiHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private static (string Value, int Length)? Entity(string u, int start)
    {
        var i = start + 1;
        if (i >= u.Length) return null;
        if (u[i] == '#')
        {
            i++;
            var hex = false;
            if (i < u.Length && u[i] is 'x' or 'X') { hex = true; i++; }
            uint value = 0;
            var digits = 0;
            while (i < u.Length && digits < 10)
            {
                var c = u[i];
                uint? d = null;
                if (IsAsciiDigit(c)) d = (uint)(c - '0');
                else if (hex && c is >= 'a' and <= 'f') d = (uint)(c - 87);
                else if (hex && c is >= 'A' and <= 'F') d = (uint)(c - 55);
                if (d is null) break;
                value = unchecked(value * (hex ? 16u : 10u) + d.Value);
                if (value > 0x10FFFF) value = 0x110000;   // saturate: stays invalid
                digits++;
                i++;
            }
            if (digits == 0) return null;
            while (i < u.Length && (IsAsciiDigit(u[i]) || (hex && IsAsciiHex(u[i])))) i++;   // overlong
            if (i < u.Length && u[i] == ';') i++;
            string scalar;
            if (value == 0 || value > 0x10FFFF || value is >= 0xD800 and <= 0xDFFF) scalar = "\uFFFD";
            else if (Windows1252Map.TryGetValue(value, out var w)) scalar = w.ToString();
            else scalar = char.ConvertFromUtf32((int)value);
            if (scalar.Length == 1 && IsSentinel(scalar[0])) scalar = "\uFFFD";
            return (scalar, i - start);
        }
        var name = new StringBuilder();
        while (i < u.Length && name.Length < 32 && (char.IsLetter(u[i]) || IsAsciiDigit(u[i])))
        {
            name.Append(u[i]);
            i++;
        }
        if (name.Length == 0) return null;
        var n = name.ToString();
        if (i < u.Length && u[i] == ';' && NamedEntities.TryGetValue(n, out var v)) return (v, i + 1 - start);
        // Legacy references that browsers accept without the semicolon.
        if (NamedEntities.TryGetValue(n, out var v2) && LegacyNoSemicolon.Contains(n)) return (v2, i - start);
        return null;
    }

    private static readonly HashSet<string> LegacyNoSemicolon = ["amp", "lt", "gt", "quot", "nbsp", "copy", "reg", "AMP", "LT", "GT"];

    /// C1 control references that browsers map to Windows-1252 characters.
    private static readonly Dictionary<uint, char> Windows1252Map = new()
    {
        [0x80] = '€', [0x82] = '‚', [0x83] = 'ƒ', [0x84] = '„', [0x85] = '…', [0x86] = '†',
        [0x87] = '‡', [0x88] = 'ˆ', [0x89] = '‰', [0x8A] = 'Š', [0x8B] = '‹', [0x8C] = 'Œ',
        [0x8E] = 'Ž', [0x91] = '‘', [0x92] = '’', [0x93] = '“', [0x94] = '”', [0x95] = '•',
        [0x96] = '–', [0x97] = '—', [0x98] = '˜', [0x99] = '™', [0x9A] = 'š', [0x9B] = '›',
        [0x9C] = 'œ', [0x9E] = 'ž', [0x9F] = 'Ÿ',
    };

    internal static readonly Dictionary<string, string> NamedEntities = new(StringComparer.Ordinal)
    {
        ["amp"] = "&", ["AMP"] = "&", ["lt"] = "<", ["LT"] = "<", ["gt"] = ">", ["GT"] = ">", ["quot"] = "\"", ["QUOT"] = "\"", ["apos"] = "'",
        ["nbsp"] = "\u00A0", ["ensp"] = "\u2002", ["emsp"] = "\u2003", ["thinsp"] = "\u2009", ["zwnj"] = "\u200C",
        ["zwj"] = "\u200D", ["shy"] = "\u00AD", ["copy"] = "©", ["reg"] = "®", ["trade"] = "™", ["hellip"] = "…", ["mdash"] = "—",
        ["ndash"] = "–", ["lsquo"] = "‘", ["rsquo"] = "’", ["sbquo"] = "‚", ["ldquo"] = "“", ["rdquo"] = "”", ["bdquo"] = "„",
        ["laquo"] = "«", ["raquo"] = "»", ["lsaquo"] = "‹", ["rsaquo"] = "›", ["bull"] = "•", ["middot"] = "·", ["deg"] = "°",
        ["plusmn"] = "±", ["times"] = "×", ["divide"] = "÷", ["frac12"] = "½", ["frac14"] = "¼", ["frac34"] = "¾", ["sup1"] = "¹",
        ["sup2"] = "²", ["sup3"] = "³", ["micro"] = "µ", ["para"] = "¶", ["sect"] = "§", ["euro"] = "€", ["pound"] = "£", ["yen"] = "¥",
        ["cent"] = "¢", ["curren"] = "¤", ["iexcl"] = "¡", ["iquest"] = "¿", ["not"] = "¬", ["macr"] = "¯", ["acute"] = "´",
        ["cedil"] = "¸", ["uml"] = "¨", ["ordf"] = "ª", ["ordm"] = "º", ["brvbar"] = "¦", ["dagger"] = "†", ["Dagger"] = "‡",
        ["permil"] = "‰", ["prime"] = "′", ["Prime"] = "″", ["larr"] = "←", ["rarr"] = "→", ["uarr"] = "↑", ["darr"] = "↓",
        ["harr"] = "↔", ["lArr"] = "⇐", ["rArr"] = "⇒", ["hArr"] = "⇔", ["minus"] = "−", ["le"] = "≤", ["ge"] = "≥", ["ne"] = "≠",
        ["asymp"] = "≈", ["infin"] = "∞", ["sum"] = "∑", ["prod"] = "∏", ["radic"] = "√", ["check"] = "✓", ["hearts"] = "♥",
        ["spades"] = "♠", ["clubs"] = "♣", ["diams"] = "♦", ["loz"] = "◊", ["star"] = "☆", ["alpha"] = "α", ["beta"] = "β",
        ["gamma"] = "γ", ["delta"] = "δ", ["pi"] = "π", ["sigma"] = "σ", ["omega"] = "ω", ["mu"] = "μ", ["lambda"] = "λ",
        ["Agrave"] = "À", ["Aacute"] = "Á", ["Acirc"] = "Â", ["Atilde"] = "Ã", ["Auml"] = "Ä", ["Aring"] = "Å", ["AElig"] = "Æ",
        ["Ccedil"] = "Ç", ["Egrave"] = "È", ["Eacute"] = "É", ["Ecirc"] = "Ê", ["Euml"] = "Ë", ["Igrave"] = "Ì", ["Iacute"] = "Í",
        ["Icirc"] = "Î", ["Iuml"] = "Ï", ["ETH"] = "Ð", ["Ntilde"] = "Ñ", ["Ograve"] = "Ò", ["Oacute"] = "Ó", ["Ocirc"] = "Ô",
        ["Otilde"] = "Õ", ["Ouml"] = "Ö", ["Oslash"] = "Ø", ["Ugrave"] = "Ù", ["Uacute"] = "Ú", ["Ucirc"] = "Û", ["Uuml"] = "Ü",
        ["Yacute"] = "Ý", ["THORN"] = "Þ", ["szlig"] = "ß", ["agrave"] = "à", ["aacute"] = "á", ["acirc"] = "â", ["atilde"] = "ã",
        ["auml"] = "ä", ["aring"] = "å", ["aelig"] = "æ", ["ccedil"] = "ç", ["egrave"] = "è", ["eacute"] = "é", ["ecirc"] = "ê",
        ["euml"] = "ë", ["igrave"] = "ì", ["iacute"] = "í", ["icirc"] = "î", ["iuml"] = "ï", ["eth"] = "ð", ["ntilde"] = "ñ",
        ["ograve"] = "ò", ["oacute"] = "ó", ["ocirc"] = "ô", ["otilde"] = "õ", ["ouml"] = "ö", ["oslash"] = "ø", ["ugrave"] = "ù",
        ["uacute"] = "ú", ["ucirc"] = "û", ["uuml"] = "ü", ["yacute"] = "ý", ["thorn"] = "þ", ["yuml"] = "ÿ", ["OElig"] = "Œ",
        ["oelig"] = "œ", ["Scaron"] = "Š", ["scaron"] = "š", ["Yuml"] = "Ÿ", ["fnof"] = "ƒ", ["circ"] = "ˆ", ["tilde"] = "˜",
    };

    internal static string StripSentinels(string s)
    {
        foreach (var c in s)
            if (IsSentinel(c)) return string.Concat(s.Where(x => !IsSentinel(x)));
        return s;
    }
}

// MARK: - Tree

internal sealed class HtmlNode(string name, Dictionary<string, string>? attrs = null, string text = "")
{
    public readonly string Name = name;   // lower-case tag name, "#text" or "#root"
    public Dictionary<string, string> Attrs = attrs ?? [];
    public List<HtmlNode> Children = [];
    public StringBuilder Text = new(text);
}

/// Forgiving HTML tokenizer + tree builder with the handful of implied-end-tag rules that matter for structure.
internal sealed class HtmlTreeBuilder
{
    private readonly string _s;
    private int _i;
    private readonly HtmlNode _root = new("#root");
    private readonly List<HtmlNode> _stack;
    private int _nodeCount;
    private readonly StringBuilder _text = new();

    internal static readonly HashSet<string> VoidElements =
    [
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr", "keygen", "image",
    ];
    /// Elements whose content is raw text; they are skipped entirely.
    internal static readonly HashSet<string> RawTextElements =
    [
        "script", "style", "title", "textarea", "xmp", "iframe", "noembed", "noframes", "noscript", "plaintext",
    ];
    /// Elements dropped from the output together with their content.
    internal static readonly HashSet<string> DroppedElements =
    [
        "head", "template", "svg", "math", "object", "embed", "applet", "canvas", "video", "audio", "select",
        "button", "input", "option", "datalist", "map", "frameset", "frame", "dialog", "meta", "link", "base",
        "picture", "source", "track", "param", "form-hidden",
    ];
    private static readonly HashSet<string> ClosesP =
    [
        "address", "article", "aside", "blockquote", "center", "details", "dialog", "dir", "div", "dl", "fieldset",
        "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "main",
        "menu", "nav", "ol", "p", "pre", "section", "summary", "table", "ul", "li", "dd", "dt",
    ];
    private static readonly HashSet<string> ScopeBoundaries = ["table", "td", "th", "caption", "button", "object", "template", "applet"];
    private static readonly HashSet<string> LiBoundaries = [.. ScopeBoundaries, "ul", "ol", "menu", "dir"];
    private static readonly HashSet<string> DlBoundaries = [.. ScopeBoundaries, "dl"];
    private static readonly HashSet<string> Headings = ["h1", "h2", "h3", "h4", "h5", "h6"];
    private static readonly HashSet<string> HeadContent = ["meta", "link", "base", "title", "style", "script", "noscript", "template"];

    public HtmlTreeBuilder(string html)
    {
        _s = html;
        _stack = [_root];
    }

    public HtmlNode Build()
    {
        while (_i < _s.Length)
        {
            if (_s[_i] == '<' && ParseMarkup()) continue;
            _text.Append(_s[_i]);
            _i++;
        }
        FlushText();
        return _root;
    }

    private HtmlNode Top => _stack[^1];

    // MARK: Text

    private void FlushText()
    {
        if (_text.Length == 0) return;
        var decoded = HtmlToMarkdown.DecodeEntities(_text.ToString());
        _text.Clear();
        var clean = HtmlToMarkdown.StripSentinels(decoded);
        if (clean.Length == 0) return;
        // A body-level text run while <head> is still open ends the head (as browsers do).
        if (Top.Name == "head" && clean.Any(c => !char.IsWhiteSpace(c)))
        {
            _stack.RemoveAt(_stack.Count - 1);
            AppendText(clean);
            return;
        }
        AppendText(clean);
    }

    private void AppendText(string t)
    {
        var top = Top;
        if (top.Children.Count > 0 && top.Children[^1].Name == "#text") { top.Children[^1].Text.Append(t); return; }
        if (_nodeCount >= HtmlToMarkdown.MaxNodes) return;
        _nodeCount++;
        top.Children.Add(new HtmlNode("#text", text: t));
    }

    // MARK: Markup

    private static bool IsLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    private static bool IsSpace(char c) => c is ' ' or '\n' or '\t' or '\r' or '\f';

    private bool StartsWith(string lit, int j) => j >= 0 && j + lit.Length <= _s.Length && string.CompareOrdinal(_s, j, lit, 0, lit.Length) == 0;

    private int SkipPast(char ch, int j)
    {
        var k = j;
        while (k < _s.Length && _s[k] != ch) k++;
        return Math.Min(k + 1, _s.Length);
    }

    /// At `<`. Consumes a tag / comment / declaration and returns true, or returns false if `<` is literal text.
    private bool ParseMarkup()
    {
        var n = _i + 1;
        if (n >= _s.Length) return false;
        if (_s[n] == '!')
        {
            FlushText();
            if (StartsWith("--", n + 1))
            {
                var k = n + 3;
                while (k < _s.Length && !StartsWith("-->", k)) k++;
                _i = Math.Min(k + 3, _s.Length);
            }
            else _i = SkipPast('>', n);            // <!DOCTYPE …>, <![CDATA[ … ]]> (dropped)
            return true;
        }
        if (_s[n] == '?')
        {
            FlushText();
            _i = SkipPast('>', n);
            return true;
        }
        var j = n;
        var isEnd = false;
        if (_s[j] == '/') { isEnd = true; j++; }
        if (j >= _s.Length || !IsLetter(_s[j]))
        {
            if (isEnd && j < _s.Length)            // "</ foo>" / "</>": bogus comment
            {
                FlushText();
                _i = SkipPast('>', j);
                return true;
            }
            return false;
        }
        var nameSb = new StringBuilder();
        while (j < _s.Length && !IsSpace(_s[j]) && _s[j] != '/' && _s[j] != '>')
        {
            if (nameSb.Length < 64) nameSb.Append(_s[j]);
            j++;
        }
        var name = nameSb.ToString().ToLowerInvariant();
        var attrs = new Dictionary<string, string>();
        var selfClosing = false;
        var closed = false;
        while (j < _s.Length)
        {
            while (j < _s.Length && IsSpace(_s[j])) j++;
            if (j >= _s.Length) break;
            if (_s[j] == '>') { j++; closed = true; break; }
            if (_s[j] == '/') { selfClosing = true; j++; continue; }
            selfClosing = false;
            var an = new StringBuilder();
            while (j < _s.Length && !IsSpace(_s[j]) && _s[j] != '/' && _s[j] != '>' && (_s[j] != '=' || an.Length == 0))
            {
                if (an.Length < 64) an.Append(_s[j]);
                j++;
            }
            while (j < _s.Length && IsSpace(_s[j])) j++;
            var value = new StringBuilder();
            if (j < _s.Length && _s[j] == '=')
            {
                j++;
                while (j < _s.Length && IsSpace(_s[j])) j++;
                if (j < _s.Length && _s[j] is '"' or '\'')
                {
                    var q = _s[j];
                    j++;
                    while (j < _s.Length && _s[j] != q)
                    {
                        if (value.Length < 16_384) value.Append(_s[j]);
                        j++;
                    }
                    if (j < _s.Length) j++;
                }
                else
                {
                    while (j < _s.Length && !IsSpace(_s[j]) && _s[j] != '>')
                    {
                        if (value.Length < 16_384) value.Append(_s[j]);
                        j++;
                    }
                }
            }
            var key = an.ToString().ToLowerInvariant();
            if (key.Length > 0 && !attrs.ContainsKey(key) && attrs.Count < 64)
                attrs[key] = HtmlToMarkdown.StripSentinels(HtmlToMarkdown.DecodeEntities(value.ToString()));
        }
        FlushText();
        _i = j;
        if (!closed) return true;            // unterminated tag at end of input: dropped
        if (isEnd) EndTag(name);
        else
        {
            StartTag(name, attrs, selfClosing);
            if (RawTextElements.Contains(name)) SkipRawText(name);
        }
        return true;
    }

    /// Skips the content of a raw-text element up to and including its end tag.
    private void SkipRawText(string name)
    {
        var idx = _stack.FindLastIndex(x => x.Name == name);
        if (idx > 0) _stack.RemoveRange(idx, _stack.Count - idx);
        if (name == "plaintext") { _i = _s.Length; return; }
        var target = "</" + name;
        var k = _i;
        while (k < _s.Length)
        {
            if (_s[k] == '<' && k + target.Length <= _s.Length &&
                string.Compare(_s, k, target, 0, target.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                var after = k + target.Length;
                if (after >= _s.Length || IsSpace(_s[after]) || _s[after] == '>' || _s[after] == '/')
                {
                    _i = SkipPast('>', after);
                    return;
                }
            }
            k++;
        }
        _i = _s.Length;
    }

    private int? Has(string name, HashSet<string> boundaries)
    {
        for (var k = _stack.Count - 1; k > 0; k--)
        {
            var n = _stack[k].Name;
            if (n == name) return k;
            if (boundaries.Contains(n)) return null;
        }
        return null;
    }

    private void PopTo(int idx)
    {
        if (idx > 0 && idx < _stack.Count) _stack.RemoveRange(idx, _stack.Count - idx);
    }

    private void StartTag(string name, Dictionary<string, string> attrs, bool selfClosing)
    {
        if (name == "html") return;
        if (name == "body")
        {
            var h = _stack.FindLastIndex(x => x.Name == "head");
            if (h > 0) PopTo(h);
            return;
        }
        if (Top.Name == "head" && !HeadContent.Contains(name)) _stack.RemoveAt(_stack.Count - 1);

        if (ClosesP.Contains(name) && Has("p", ScopeBoundaries) is { } p) PopTo(p);
        switch (name)
        {
            case "li":
                if (Has("li", LiBoundaries) is { } li) PopTo(li);
                break;
            case "dt" or "dd":
                if ((Has("dd", DlBoundaries) ?? Has("dt", DlBoundaries)) is { } d) PopTo(d);
                break;
            case "tr":
            {
                var table = Math.Max(0, _stack.FindLastIndex(x => x.Name is "table" or "thead" or "tbody" or "tfoot"));
                var tr = _stack.FindLastIndex(x => x.Name == "tr");
                if (tr >= 0 && tr > table) PopTo(tr);
                break;
            }
            case "td" or "th":
            {
                var row = Math.Max(0, _stack.FindLastIndex(x => x.Name is "tr" or "table"));
                var cell = _stack.FindLastIndex(x => x.Name is "td" or "th");
                if (cell >= 0 && cell > row) PopTo(cell);
                break;
            }
            case "thead" or "tbody" or "tfoot":
            {
                var t = _stack.FindLastIndex(x => x.Name == "table");
                if (t >= 0 && t + 1 < _stack.Count) PopTo(t + 1);
                break;
            }
            case "a":
                if (Has("a", ScopeBoundaries) is { } a) PopTo(a);
                break;
            default:
                if (Headings.Contains(name) && Headings.Contains(Top.Name)) _stack.RemoveAt(_stack.Count - 1);
                break;
        }

        if (_nodeCount >= HtmlToMarkdown.MaxNodes) return;
        _nodeCount++;
        var node = new HtmlNode(name, attrs);
        Top.Children.Add(node);
        if (VoidElements.Contains(name) || (selfClosing && !RawTextElements.Contains(name))) return;
        if (_stack.Count < HtmlToMarkdown.MaxDepth) _stack.Add(node);
    }

    private void EndTag(string name)
    {
        switch (name)
        {
            case "br": StartTag("br", [], true); return;
            case "html" or "body": return;
        }
        var idx = _stack.FindLastIndex(x => x.Name == name);
        if (idx > 0) PopTo(idx);
    }
}

// MARK: - Rendering

internal sealed class MarkdownRenderer(bool markdown)
{
    internal record struct Ctx(bool Pre, bool Table, bool InLink, bool InItem, bool Bold, bool Italic, bool Strike);

    private readonly bool _markdown = markdown;

    private static readonly HashSet<string> BlockElements =
    [
        "p", "div", "section", "article", "header", "footer", "main", "nav", "aside", "figure", "figcaption", "address",
        "details", "summary", "center", "dl", "dt", "dd", "form", "fieldset", "legend", "hgroup", "body", "html",
        "menuitem", "caption", "tr", "frame-body",
    ];

    private static readonly string Hb = HtmlToMarkdown.HardBreak.ToString();

    private string Children(HtmlNode n, Ctx ctx)
    {
        var sb = new StringBuilder();
        foreach (var c in n.Children) sb.Append(Render(c, ctx));
        return sb.ToString();
    }

    public string Render(HtmlNode n, Ctx ctx)
    {
        if (HtmlTreeBuilder.DroppedElements.Contains(n.Name) || HtmlTreeBuilder.RawTextElements.Contains(n.Name)) return "";
        switch (n.Name)
        {
            case "#text": return TextNode(n, ctx);
            case "#root": return Children(n, ctx);
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6": return Heading(n, ctx);
            case "br": return ctx.Table ? " " : (_markdown ? Hb + "\n" : "\n");
            case "hr": return ctx.Table ? " " : (_markdown ? Block("---") : "\n\n");
            case "b" or "strong": return Emphasis(n, ctx, "**");
            case "i" or "em" or "cite" or "dfn" or "var": return Emphasis(n, ctx, "*");
            case "s" or "del" or "strike": return Emphasis(n, ctx, "~~");
            case "code" or "kbd" or "samp" or "tt": return InlineCode(n, ctx);
            case "pre": return Pre(n, ctx);
            case "a": return Link(n, ctx);
            case "img": return Image(n);
            case "ul" or "ol" or "menu" or "dir": return List(n, n.Name == "ol", ctx);
            case "li": return OrphanItem(n, ctx);
            case "blockquote": return Blockquote(n, ctx);
            case "table": return ctx.Table ? " " + SingleLine(Children(n, ctx)) + " " : Table(n, ctx);
            case "td" or "th": return Children(n, ctx) + (ctx.Table ? "" : " ");
            default:
                if (BlockElements.Contains(n.Name))
                    return ctx.Table ? " " + Children(n, ctx) + " " : Block(Children(n, ctx));
                return Children(n, ctx);
        }
    }

    private string TextNode(HtmlNode n, Ctx ctx)
    {
        var text = n.Text.ToString();
        if (ctx.Pre) return text;
        var collapsed = Collapse(text);
        return _markdown ? HtmlToMarkdown.EscapeMarkdown(collapsed) : collapsed;
    }

    private string Heading(HtmlNode n, Ctx ctx)
    {
        var content = SingleLine(Children(n, ctx));
        if (content.Length == 0) return "";
        if (ctx.Table) return content;
        var level = int.TryParse(n.Name.AsSpan(1), out var l) ? l : 1;
        return Block(_markdown ? new string('#', level) + " " + content : content);
    }

    private string Emphasis(HtmlNode n, Ctx ctx, string marker)
    {
        var c = ctx;
        switch (marker)
        {
            case "**": if (ctx.Bold || !_markdown) return Children(n, ctx); c.Bold = true; break;
            case "*": if (ctx.Italic || !_markdown) return Children(n, ctx); c.Italic = true; break;
            default: if (ctx.Strike || !_markdown) return Children(n, ctx); c.Strike = true; break;
        }
        return Wrap(Children(n, c), marker);
    }

    private string InlineCode(HtmlNode n, Ctx ctx)
    {
        if (ctx.Pre) return Children(n, ctx);
        var t = Collapse(TextContent(n));
        if (!_markdown) return t;
        var core = TrimWhitespaces(t);
        if (core.Length == 0) return t;
        return (t.StartsWith(' ') ? " " : "") + CodeSpan(core) + (t.EndsWith(' ') ? " " : "");
    }

    private string OrphanItem(HtmlNode n, Ctx ctx)
    {
        // An item with no enclosing list: render like a one-item bulleted list.
        var wrapper = new HtmlNode("ul") { Children = [n] };
        return List(wrapper, false, ctx);
    }

    private string Blockquote(HtmlNode n, Ctx ctx)
    {
        var c = ctx with { InItem = false };
        var content = TrimBlock(Children(n, c));
        if (content.Length == 0) return "";
        if (ctx.Table) return SingleLine(content);
        var prefix = _markdown
            ? HtmlToMarkdown.QuoteMark.ToString() + HtmlToMarkdown.IndentMark
            : HtmlToMarkdown.IndentMark.ToString() + HtmlToMarkdown.IndentMark;
        return "\n\n" + string.Join("\n", content.Split('\n').Select(l => prefix + l)) + "\n\n";
    }

    // MARK: Pieces

    private static string Block(string s)
    {
        var t = TrimBlock(s);
        return t.Length == 0 ? "" : "\n\n" + t + "\n\n";
    }

    private static string Wrap(string inner, string marker)
    {
        var core = inner.Trim();
        if (core.Length == 0) return inner;
        var leadLen = 0;
        while (leadLen < inner.Length && char.IsWhiteSpace(inner[leadLen])) leadLen++;
        var trailLen = 0;
        while (trailLen < inner.Length - leadLen && char.IsWhiteSpace(inner[inner.Length - 1 - trailLen])) trailLen++;
        return inner[..leadLen] + marker + core + marker + inner[(inner.Length - trailLen)..];
    }

    private string Pre(HtmlNode n, Ctx ctx)
    {
        var text = TextContent(n);
        if (text.StartsWith("\r\n", StringComparison.Ordinal)) text = text[2..];
        else if (text.StartsWith('\n')) text = text[1..];
        text = text.Replace("\r\n", "\n").Replace("\r", "\n");
        text = text.TrimEnd('\n');
        if (ctx.Table)
        {
            var t = TrimWhitespaces(Collapse(text));
            return _markdown && t.Length > 0 ? CodeSpan(t) : t;
        }
        if (string.IsNullOrWhiteSpace(text)) return "";
        var mark = HtmlToMarkdown.PreMark.ToString();
        var lines = text.Split('\n').ToList();
        if (_markdown)
        {
            var fence = new string('`', Math.Max(3, LongestBacktickRun(text) + 1));
            var lang = Language(n);
            lines.Insert(0, fence + lang);
            lines.Add(fence);
        }
        return "\n\n" + string.Join("\n", lines.Select(l => mark + l)) + "\n\n";
    }

    private static int LongestBacktickRun(string text)
    {
        int longest = 0, run = 0;
        foreach (var ch in text)
        {
            if (ch == '`') { run++; longest = Math.Max(longest, run); } else run = 0;
        }
        return longest;
    }

    private static string Language(HtmlNode n)
    {
        var classes = n.Attrs.GetValueOrDefault("class") ?? "";
        var code = n.Children.FirstOrDefault(c => c.Name == "code");
        if (code is not null) classes += " " + (code.Attrs.GetValueOrDefault("class") ?? "");
        foreach (var c in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var p in new[] { "language-", "lang-" })
            {
                if (!c.StartsWith(p, StringComparison.Ordinal)) continue;
                var l = string.Concat(c[p.Length..].Where(ch => char.IsAscii(ch) && (char.IsLetterOrDigit(ch) || "+-#_.".Contains(ch))));
                if (l.Length > 0) return l.Length > 32 ? l[..32] : l;
            }
        }
        return "";
    }

    private static string StripTabsNewlines(string s) => string.Concat(s.Where(c => c is not ('\n' or '\r' or '\t')));

    private string Link(HtmlNode n, Ctx ctx)
    {
        var inner = Children(n, ctx with { InLink = true });
        if (!_markdown || ctx.InLink || !n.Attrs.TryGetValue("href", out var raw)) return inner;
        var href = TrimWhitespaces(StripTabsNewlines(raw));
        if (!LinkPolicy.IsSafeToOpen(href)) return inner;
        var core = SingleLine(inner);
        if (core.Length == 0) return inner;
        var lead = inner.StartsWith(' ') ? " " : "";
        var trail = inner.EndsWith(' ') ? " " : "";
        return lead + "[" + core + "](" + EscapeUrl(href) + ")" + trail;
    }

    private string Image(HtmlNode n)
    {
        if (!_markdown) return "";
        var alt = TrimWhitespaces(Collapse(n.Attrs.GetValueOrDefault("alt") ?? ""));
        var src = TrimWhitespaces(StripTabsNewlines(n.Attrs.GetValueOrDefault("src") ?? ""));
        var colon = src.IndexOf(':');
        var scheme = colon > 0 ? src[..colon].ToLowerInvariant() : "";
        if (scheme is "http" or "https" && LinkPolicy.IsSafeToOpen(src))
            return "![" + HtmlToMarkdown.EscapeMarkdown(alt) + "](" + EscapeUrl(src) + ")";
        return alt.Length == 0 ? "" : HtmlToMarkdown.EscapeMarkdown(alt);
    }

    private string List(HtmlNode n, bool ordered, Ctx ctx)
    {
        var items = new List<string>();
        var itemCtx = ctx with { InItem = true };
        void AppendToLast(string s, string separator)
        {
            if (items.Count == 0) items.Add(s); else items[^1] += separator + s;
        }
        foreach (var child in n.Children)
        {
            switch (child.Name)
            {
                case "li":
                    items.Add(CollapseNewlines(TrimBlock(Children(child, itemCtx))));
                    break;
                case "ul" or "ol" or "menu" or "dir":
                {
                    var nested = TrimBlock(List(child, child.Name == "ol", itemCtx));
                    if (nested.Length > 0) AppendToLast(nested, "\n");
                    break;
                }
                default:
                {
                    var r = TrimBlock(Render(child, itemCtx));
                    if (r.Length > 0) AppendToLast(r, " ");
                    break;
                }
            }
        }
        items = items.Where(x => x.Length > 0).ToList();
        if (items.Count == 0) return "";
        if (ctx.Table) return " " + string.Join("; ", items) + " ";
        var start = 1;
        if (ordered && n.Attrs.TryGetValue("start", out var st) && int.TryParse(TrimWhitespaces(st), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var sv))
            start = Math.Min(Math.Max(sv, 0), 999_999_999);
        var indent = HtmlToMarkdown.IndentMark;
        var lines = new List<string>();
        for (var k = 0; k < items.Count; k++)
        {
            var marker = ordered ? (start + k).ToString(CultureInfo.InvariantCulture) + "." : (_markdown ? "-" : "•");
            var prefix = marker + " ";
            var pad = new string(indent, prefix.Length);
            var itemLines = items[k].Split('\n');
            for (var li = 0; li < itemLines.Length; li++)
            {
                var line = itemLines[li];
                if (li == 0) lines.Add(prefix + line); else lines.Add(line.Length == 0 ? "" : pad + line);
            }
        }
        var body = string.Join("\n", lines);
        return ctx.InItem ? "\n" + body + "\n" : "\n\n" + body + "\n\n";
    }

    private string Table(HtmlNode n, Ctx ctx)
    {
        var rows = new List<List<string>>();
        var caption = "";
        var cellCtx = ctx with { Table = true, InItem = false };
        string Cell(HtmlNode c)
        {
            var t = SingleLine(Children(c, cellCtx));
            if (!_markdown) t = t.Replace("\t", " ");
            return t;
        }
        void Collect(HtmlNode node, int depth)
        {
            if (depth >= 8) return;
            foreach (var c in node.Children)
            {
                switch (c.Name)
                {
                    case "tr":
                        var cells = c.Children.Where(x => x.Name is "td" or "th").Take(64).Select(Cell).ToList();
                        if (cells.Count > 0 && rows.Count < 10_000) rows.Add(cells);
                        break;
                    case "caption":
                        caption = SingleLine(Children(c, cellCtx));
                        break;
                    case "#text" or "table":
                        continue;
                    default:
                        Collect(c, depth + 1);
                        break;
                }
            }
        }
        Collect(n, 0);
        if (rows.Count == 0) return caption.Length == 0 ? "" : Block(caption);
        var output = caption.Length == 0 ? "" : caption + "\n\n";
        if (_markdown)
        {
            var cols = rows.Max(r => r.Count);
            string Line(List<string> cells)
            {
                var padded = cells.Concat(Enumerable.Repeat("", Math.Max(0, cols - cells.Count)));
                return "| " + string.Join(" | ", padded) + " |";
            }
            var lines = new List<string> { Line(rows[0]), "| " + string.Join(" | ", Enumerable.Repeat("---", cols)) + " |" };
            lines.AddRange(rows.Skip(1).Select(Line));
            output += string.Join("\n", lines);
        }
        else output += string.Join("\n", rows.Select(r => string.Join("\t", r)));
        return "\n\n" + output + "\n\n";
    }

    // MARK: Helpers

    /// Browser whitespace collapsing: runs of ASCII whitespace become one space (NBSP is kept).
    internal static string Collapse(string s)
    {
        var sb = new StringBuilder(s.Length);
        var lastSpace = false;
        foreach (var u in s)
        {
            if (u is ' ' or '\n' or '\t' or '\r' or '\f')
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
            }
            else
            {
                sb.Append(u);
                lastSpace = false;
            }
        }
        return sb.ToString();
    }

    /// Text of a subtree (for code / pre), with &lt;br&gt; as a newline and dropped elements skipped.
    internal static string TextContent(HtmlNode n)
    {
        var sb = new StringBuilder();
        void Walk(HtmlNode x, int depth)
        {
            if (x.Name == "#text") { sb.Append(x.Text); return; }
            if (x.Name == "br") { sb.Append('\n'); return; }
            if (HtmlTreeBuilder.DroppedElements.Contains(x.Name) || HtmlTreeBuilder.RawTextElements.Contains(x.Name)) return;
            if (depth > HtmlToMarkdown.MaxDepth + 2) return;
            foreach (var c in x.Children) Walk(c, depth + 1);
        }
        Walk(n, 0);
        return sb.ToString();
    }

    internal static string TrimBlock(string s)
    {
        static bool Trimmable(char u) => u is ' ' or '\n' or '\t' or '\r' or HtmlToMarkdown.HardBreak;
        int a = 0, b = s.Length;
        while (a < b && Trimmable(s[a])) a++;
        while (b > a && Trimmable(s[b - 1])) b--;
        return s[a..b];
    }

    /// Swift `.whitespaces`: horizontal whitespace (space separators and tab), not newlines.
    internal static string TrimWhitespaces(string s)
    {
        static bool Ws(char c) => c == '\t' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        int a = 0, b = s.Length;
        while (a < b && Ws(s[a])) a++;
        while (b > a && Ws(s[b - 1])) b--;
        return s[a..b];
    }

    /// One line: newlines / hard breaks / block markers become spaces.
    internal static string SingleLine(string s)
    {
        var mapped = new StringBuilder(s.Length);
        foreach (var u in s) mapped.Append(u is '\n' or '\r' || HtmlToMarkdown.IsSentinel(u) ? ' ' : u);
        return TrimWhitespaces(Collapse(mapped.ToString()));
    }

    internal static string CollapseNewlines(string s)
    {
        var sb = new StringBuilder(s.Length);
        var newlines = 0;
        foreach (var ch in s)
        {
            if (ch == '\n')
            {
                newlines++;
                if (newlines <= 2) sb.Append(ch);
            }
            else
            {
                newlines = 0;
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    internal static string CodeSpan(string t)
    {
        var fence = new string('`', LongestBacktickRun(t) + 1);
        var pad = t.StartsWith('`') || t.EndsWith('`') ? " " : "";
        return fence + pad + t + pad + fence;
    }

    internal static string EscapeUrl(string u)
    {
        var sb = new StringBuilder(u.Length);
        foreach (var ch in u)
        {
            switch (ch)
            {
                case ' ': sb.Append("%20"); break;
                case '(': sb.Append("%28"); break;
                case ')': sb.Append("%29"); break;
                case '<': sb.Append("%3C"); break;
                case '>': sb.Append("%3E"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    /// Line-level clean-up: indentation markers → spaces / `>`, collapsed inner spaces, trailing spaces removed, hard
    /// breaks → two trailing spaces, at most one blank line in a row; preformatted lines are left untouched.
    internal static string PostProcess(string raw, bool markdown)
    {
        var output = new List<string>();
        string? lastBlankIndent = null;
        foreach (var line in raw.Split('\n'))
        {
            var k = 0;
            var indent = new StringBuilder();
            while (k < line.Length)
            {
                var u = line[k];
                if (u == HtmlToMarkdown.IndentMark) indent.Append(' ');
                else if (u == HtmlToMarkdown.QuoteMark) indent.Append('>');
                else if (u != ' ') break;
                k++;
            }
            var ind = indent.ToString();
            if (k < line.Length && line[k] == HtmlToMarkdown.PreMark)
            {
                output.Add(ind + HtmlToMarkdown.StripSentinels(line[k..]));
                lastBlankIndent = null;
                continue;
            }
            var rest = new StringBuilder();
            var lastWasSpace = false;
            var hardBreak = false;
            for (var x = k; x < line.Length; x++)
            {
                var u = line[x];
                if (u == HtmlToMarkdown.HardBreak) { hardBreak = true; continue; }
                if (HtmlToMarkdown.IsSentinel(u)) continue;
                var isSpace = u is ' ' or '\u00A0' || (markdown && u == '\t');   // plain tables use tabs
                if (isSpace)
                {
                    if (!lastWasSpace) rest.Append(' ');
                    lastWasSpace = true;
                }
                else
                {
                    rest.Append(u);
                    lastWasSpace = false;
                }
            }
            var r = rest.ToString().TrimEnd(' ');
            if (r.Length == 0)
            {
                var blank = ind.Contains('>') ? ind.TrimEnd(' ') : "";
                if (lastBlankIndent == blank) continue;
                if (output.Count == 0 && blank.Length == 0) continue;
                output.Add(blank);
                lastBlankIndent = blank;
                continue;
            }
            lastBlankIndent = null;
            output.Add(ind + r + (hardBreak && markdown ? "  " : ""));
        }
        while (output.Count > 0 && (output[^1].Length == 0 || output[^1] == ">")) output.RemoveAt(output.Count - 1);
        return string.Join("\n", output);
    }
}
