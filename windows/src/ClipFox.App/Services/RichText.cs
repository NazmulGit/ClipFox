using System.IO;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Documents;

namespace ClipFox.App.Services;

/// <summary>
/// RTF conversions through WPF's own RTF reader (FlowDocument). Must run on an STA thread (the UI thread).
/// WPF's RTF importer never loads remote content; inline objects are ignored. Inputs are capped at 16 MiB.
/// </summary>
internal static class RichText
{
    public const int MaxRtfBytes = 16 * 1024 * 1024;

    public static FlowDocument? LoadRtf(byte[] rtf)
    {
        if (rtf.Length == 0 || rtf.Length > MaxRtfBytes) return null;
        try
        {
            var doc = new FlowDocument();
            var range = new TextRange(doc.ContentStart, doc.ContentEnd);
            using var ms = new MemoryStream(rtf, writable: false);
            range.Load(ms, DataFormats.Rtf);
            return doc;
        }
        catch { return null; }
    }

    public static string? RtfToPlainText(byte[] rtf)
    {
        var doc = LoadRtf(rtf);
        if (doc is null) return null;
        var text = new TextRange(doc.ContentStart, doc.ContentEnd).Text;
        return text.TrimEnd('\r', '\n');
    }

    public static byte[]? DocumentToRtf(FlowDocument doc)
    {
        try
        {
            var range = new TextRange(doc.ContentStart, doc.ContentEnd);
            using var ms = new MemoryStream();
            range.Save(ms, DataFormats.Rtf);
            return ms.ToArray();
        }
        catch { return null; }
    }

    /// <summary>Plain text → minimal RTF (used when a "Rich Text" paste has no stored RTF).</summary>
    public static byte[] PlainTextToRtf(string text)
    {
        var sb = new StringBuilder(@"{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\f0\fs22 ");
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '{': sb.Append(@"\{"); break;
                case '}': sb.Append(@"\}"); break;
                case '\n': sb.Append(@"\par ").Append('\n'); break;
                case '\t': sb.Append(@"\tab "); break;
                default:
                    if (ch < 0x20) break;
                    if (ch < 0x80) sb.Append(ch);
                    else sb.Append(@"\u").Append((short)ch).Append('?');
                    break;
            }
        }
        sb.Append('}');
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// <summary>Plain text → escaped HTML (paragraph per line); used for "HTML Source" of text-only clips.</summary>
    public static string PlainTextToHtml(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        return string.Join("<br>\n", lines.Select(WebUtility.HtmlEncode));
    }

    /// <summary>
    /// RTF → GitHub Markdown, heuristically like the Mac app: headings from font size (≥1.6× body = #, ≥1.3× = ##,
    /// ≥1.15× = ###), bold/italic runs, lists, safe links (http/https/mailto only).
    /// </summary>
    public static string? RtfToMarkdown(byte[] rtf)
    {
        var doc = LoadRtf(rtf);
        if (doc is null) return null;
        double body = BodyFontSize(doc);
        var sb = new StringBuilder();
        foreach (var block in doc.Blocks) WriteBlock(block, sb, body, 0);
        return sb.ToString().TrimEnd() + "\n";
    }

    private static double BodyFontSize(FlowDocument doc)
    {
        var weights = new Dictionary<double, int>();
        void Walk(TextElement e)
        {
            if (e is Run r && r.Text.Length > 0)
                weights[Math.Round(r.FontSize, 1)] = weights.GetValueOrDefault(Math.Round(r.FontSize, 1)) + r.Text.Length;
            foreach (var child in LogicalTreeHelper.GetChildren(e).OfType<TextElement>()) Walk(child);
        }
        foreach (var b in doc.Blocks) Walk(b);
        return weights.Count == 0 ? 12 : weights.OrderByDescending(kv => kv.Value).First().Key;
    }

    private static void WriteBlock(Block block, StringBuilder sb, double body, int listDepth)
    {
        switch (block)
        {
            case Paragraph p:
            {
                var text = Inlines(p.Inlines);
                if (text.Trim().Length == 0) { sb.Append('\n'); return; }
                double max = MaxFont(p.Inlines);
                string prefix = "";
                if (text.Length <= 300 && body > 0)
                {
                    if (max >= body * 1.6) prefix = "# ";
                    else if (max >= body * 1.3) prefix = "## ";
                    else if (max >= body * 1.15) prefix = "### ";
                }
                if (prefix.Length > 0) text = text.Replace("**", "");
                sb.Append(prefix).Append(text.Trim()).Append("\n\n");
                break;
            }
            case List list:
            {
                int n = list.StartIndex;
                bool ordered = list.MarkerStyle is TextMarkerStyle.Decimal or TextMarkerStyle.LowerLatin or TextMarkerStyle.UpperLatin
                    or TextMarkerStyle.LowerRoman or TextMarkerStyle.UpperRoman;
                foreach (var item in list.ListItems)
                {
                    bool first = true;
                    foreach (var b in item.Blocks)
                    {
                        if (b is Paragraph ip && first)
                        {
                            sb.Append(new string(' ', listDepth * 2)).Append(ordered ? $"{n}. " : "- ").Append(Inlines(ip.Inlines).Trim()).Append('\n');
                            first = false;
                        }
                        else WriteBlock(b, sb, body, listDepth + 1);
                    }
                    n++;
                }
                if (listDepth == 0) sb.Append('\n');
                break;
            }
            case Section s:
                foreach (var b in s.Blocks) WriteBlock(b, sb, body, listDepth);
                break;
            case Table t:
                foreach (var group in t.RowGroups)
                {
                    bool header = true;
                    foreach (var row in group.Rows)
                    {
                        var cells = row.Cells.Select(c => string.Join(" ", c.Blocks.OfType<Paragraph>().Select(cp => Inlines(cp.Inlines).Trim())).Replace("|", "\\|"));
                        sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
                        if (header) { sb.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", row.Cells.Count))).Append('\n'); header = false; }
                    }
                }
                sb.Append('\n');
                break;
        }
    }

    private static double MaxFont(InlineCollection inlines)
    {
        double max = 0;
        foreach (var i in inlines)
        {
            if (i is Run r && r.Text.Trim().Length > 0) max = Math.Max(max, r.FontSize);
            else if (i is Span s) max = Math.Max(max, MaxFont(s.Inlines));
        }
        return max;
    }

    private static string Inlines(InlineCollection inlines)
    {
        var sb = new StringBuilder();
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Run r:
                {
                    var t = EscapeMarkdown(r.Text);
                    if (t.Trim().Length == 0) { sb.Append(t); break; }
                    bool bold = r.FontWeight.ToOpenTypeWeight() >= 600;
                    bool italic = r.FontStyle == FontStyles.Italic || r.FontStyle == FontStyles.Oblique;
                    bool mono = r.FontFamily?.Source?.Contains("Consolas", StringComparison.OrdinalIgnoreCase) == true
                        || r.FontFamily?.Source?.Contains("Courier", StringComparison.OrdinalIgnoreCase) == true;
                    if (mono) t = "`" + r.Text.Replace("`", "") + "`";
                    if (italic) t = "*" + t + "*";
                    if (bold) t = "**" + t + "**";
                    sb.Append(t);
                    break;
                }
                case LineBreak: sb.Append("  \n"); break;
                case Hyperlink h:
                {
                    var text = Inlines(h.Inlines);
                    var uri = h.NavigateUri;
                    if (uri is not null && uri.IsAbsoluteUri && (uri.Scheme is "http" or "https" && uri.Host.Length > 0 || uri.Scheme == "mailto"))
                        sb.Append('[').Append(text).Append("](").Append(uri.AbsoluteUri.Replace(")", "%29")).Append(')');
                    else sb.Append(text);
                    break;
                }
                case Span s: sb.Append(Inlines(s.Inlines)); break;
            }
        }
        return sb.ToString();
    }

    private static string EscapeMarkdown(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '#') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }
}
