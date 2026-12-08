// Minimal, dependency-free RTF helpers (RTF 1.9.1 syntax: control words, groups, \'hh, \uN). Not a renderer: used for
// plain-text fallbacks in Core and to build / merge RTF documents for multi-paste.
using System.Text;

namespace ClipFox.Core;

public static class RtfText
{
    public const int MaxRtfBytes = 16 * 1024 * 1024;

    /// Destinations whose text is not document text.
    private static readonly HashSet<string> SkippedDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "header", "footer", "headerl", "headerr", "headerf",
        "footerl", "footerr", "footerf", "footnote", "listtable", "listoverridetable", "rsidtbl", "generator", "filetbl",
        "revtbl", "latentstyles", "themedata", "colorschememapping", "datastore", "xmlnstbl", "pgdsctbl", "defchp", "defpap",
        "fldinst", "bkmkstart", "bkmkend", "nonshppict", "shppict", "field_inst", "mmathPr", "operator", "company", "title",
        "author", "comment", "doccomm", "keywords", "subject", "template", "userprops", "xe", "tc", "txe", "atnid", "atnauthor",
    };

    private static Encoding Latin1 => Encoding.Latin1;

    private static Encoding AnsiEncoding(int codePage)
    {
        try { return CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? Encoding.GetEncoding(codePage); }
        catch { return CodePagesEncodingProvider.Instance.GetEncoding(1252) ?? Latin1; }
    }

    /// Plain text of an RTF document (paragraphs → "\n", tabs kept, \uN and \'hh decoded). Null for non-RTF input.
    public static string? ToPlain(byte[] rtf)
    {
        if (rtf is null || rtf.Length == 0 || rtf.Length > MaxRtfBytes || !ClipboardSnapshotReader.LooksLikeRtf(rtf)) return null;
        var s = Latin1.GetString(rtf);
        var sb = new StringBuilder();
        var ansi = AnsiEncoding(1252);
        var stack = new Stack<(bool Skip, int Uc)>();
        bool skip = false; int uc = 1; int pendingSkip = 0;
        bool groupStart = false;
        var hexBytes = new List<byte>();
        void FlushHex()
        {
            if (hexBytes.Count == 0) return;
            if (!skip) sb.Append(ansi.GetString(hexBytes.ToArray()));
            hexBytes.Clear();
        }
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '{') { FlushHex(); stack.Push((skip, uc)); groupStart = true; i++; continue; }
            if (c == '}') { FlushHex(); if (stack.Count > 0) (skip, uc) = stack.Pop(); groupStart = false; i++; continue; }
            if (c == '\\')
            {
                if (i + 1 >= s.Length) break;
                char n = s[i + 1];
                if (n == '\'' && i + 3 < s.Length)
                {
                    if (pendingSkip > 0) { pendingSkip--; i += 4; continue; }
                    if (byte.TryParse(s.AsSpan(i + 2, 2), System.Globalization.NumberStyles.HexNumber, null, out var hb)) hexBytes.Add(hb);
                    i += 4; groupStart = false; continue;
                }
                FlushHex();
                if (n is '\\' or '{' or '}') { if (!skip) sb.Append(n); i += 2; groupStart = false; continue; }
                if (n == '*') { skip = true; i += 2; continue; }
                if (n == '~') { if (!skip) sb.Append(' '); i += 2; continue; }
                if (n is '-' or '_') { if (n == '_' && !skip) sb.Append('‑'); i += 2; continue; }
                if (n is '\r' or '\n') { if (!skip) sb.Append('\n'); i += 2; continue; }
                if (!char.IsAsciiLetter(n)) { i += 2; continue; }
                int j = i + 1;
                while (j < s.Length && char.IsAsciiLetter(s[j])) j++;
                var word = s[(i + 1)..j];
                int? param = null;
                int k = j;
                if (k < s.Length && (s[k] == '-' || char.IsAsciiDigit(s[k])))
                {
                    int st = k; k++;
                    while (k < s.Length && char.IsAsciiDigit(s[k])) k++;
                    if (int.TryParse(s.AsSpan(st, k - st), out var pv)) param = pv;
                }
                if (k < s.Length && s[k] == ' ') k++;
                i = k;
                if (groupStart && SkippedDestinations.Contains(word)) skip = true;
                groupStart = false;
                switch (word)
                {
                    case "bin":
                        i += Math.Max(0, param ?? 0);
                        break;
                    case "par" or "line" or "sect" or "page" or "row": if (!skip) sb.Append('\n'); break;
                    case "tab" or "cell": if (!skip) sb.Append('\t'); break;
                    case "uc": uc = Math.Max(0, param ?? 1); break;
                    case "u":
                        if (param is { } u && !skip) sb.Append((char)(u < 0 ? u + 65536 : u));
                        pendingSkip = uc;
                        break;
                    case "ansicpg": if (param is { } cp) ansi = AnsiEncoding(cp); break;
                    case "emdash": if (!skip) sb.Append('—'); break;
                    case "endash": if (!skip) sb.Append('–'); break;
                    case "bullet": if (!skip) sb.Append('•'); break;
                    case "lquote": if (!skip) sb.Append('‘'); break;
                    case "rquote": if (!skip) sb.Append('’'); break;
                    case "ldblquote": if (!skip) sb.Append('“'); break;
                    case "rdblquote": if (!skip) sb.Append('”'); break;
                }
                continue;
            }
            groupStart = false;
            if (c is '\r' or '\n') { i++; continue; }
            if (pendingSkip > 0) { pendingSkip--; i++; continue; }
            FlushHex();
            if (!skip) sb.Append(c);
            i++;
        }
        FlushHex();
        return sb.ToString().TrimEnd('\n');
    }

    /// Escapes plain text as RTF body text: \uN for non-ASCII (surrogate pairs as two \u), \par for line breaks.
    public static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '{': sb.Append(@"\{"); break;
                case '}': sb.Append(@"\}"); break;
                case '\t': sb.Append(@"\tab "); break;
                case '\r': if (i + 1 < text.Length && text[i + 1] == '\n') i++; sb.Append(@"\par "); break;
                case '\n': sb.Append(@"\par "); break;
                default:
                    if (c < 0x20) break;
                    if (c < 0x80) sb.Append(c);
                    else sb.Append(@"\u").Append((short)c).Append('?');
                    break;
            }
        }
        return sb.ToString();
    }

    /// A minimal RTF document holding <paramref name="text"/>.
    public static string FromPlain(string text) => @"{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0\fnil Segoe UI;}}\uc1\pard\f0 " + Escape(text) + "}";
}

public static class HtmlText
{
    /// HTML-escaped text; line breaks become &lt;br&gt;.
    public static string FromPlain(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\r': if (i + 1 < text.Length && text[i + 1] == '\n') i++; sb.Append("<br>"); break;
                case '\n': sb.Append("<br>"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
