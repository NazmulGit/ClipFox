using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// Same cases as the macOS HTMLToMarkdownTests.
public class HtmlToMarkdownTests
{
    private static string Md(string html) => HtmlToMarkdown.Convert(html);

    [Fact]
    public void Headings()
    {
        for (var level = 1; level <= 6; level++)
            Assert.Equal(new string('#', level) + " Title here", Md($"<h{level}>Title  here</h{level}>"));
        Assert.Equal("## Intro\n\nBody text.\n\n### Sub\n\nMore.", Md("<h2>Intro</h2><p>Body text.</p><h3>Sub</h3><p>More.</p>"));
        Assert.Equal("# Multi line *title*", Md("<h1>\n  Multi\n  line <em>title</em>\n</h1>"));
        Assert.Equal("x", Md("<h2></h2><p>x</p>"));
    }

    [Fact]
    public void ParagraphsDivsAndBreaks()
    {
        Assert.Equal("one\n\ntwo", Md("<p>one</p><p>two</p>"));
        Assert.Equal("a\n\nb", Md("<div>a</div><div>b</div>"));
        Assert.Equal("line one  \nline two", Md("<p>line one<br>line two</p>"));
        Assert.Equal("trailing break", Md("<p>trailing break<br></p>"));
        Assert.Equal("plain text with spaces", Md("plain   text\n\n  with   spaces"));
    }

    [Fact]
    public void WhitespaceCollapsesLikeABrowser()
    {
        Assert.Equal("a b", Md("<p>  a \n\t b  </p>"));
        Assert.Equal("x **y** z", Md("<p>x <b> y </b> z</p>"));
        Assert.Equal("a b", Md("<p>a&nbsp;b</p>"));
    }

    [Fact]
    public void InlineStyles()
    {
        Assert.Equal("**bold** and **b**", Md("<p><strong>bold</strong> and <b>b</b></p>"));
        Assert.Equal("*em* *i*", Md("<p><em>em</em> <i>i</i></p>"));
        Assert.Equal("**nested**", Md("<p><b><b>nested</b></b></p>"));
        Assert.Equal("~~gone~~", Md("<p><del>gone</del></p>"));
        Assert.Equal("use `let x = 1` here", Md("<p>use <code>let x = 1</code> here</p>"));
        Assert.Equal("``a`b``", Md("<p><code>a`b</code></p>"));
        Assert.Equal("x", Md("<p><b> </b>x</p>"));
    }

    [Fact]
    public void PreformattedBlocks()
    {
        Assert.Equal("```swift\nlet a = 1\n    indented   kept\n```", Md("<pre><code class=\"language-swift\">let a = 1\n    indented   kept\n</code></pre>"));
        Assert.Equal("````\nhas ``` fence\n````", Md("<pre>has ``` fence</pre>"));
        Assert.Equal("```\na <b>\n```", Md("<pre>a &lt;b&gt;</pre>"));
    }

    [Fact]
    public void EscapesMarkdownInText()
    {
        Assert.Equal("2 \\* 3 = 6 and snake\\_case \\[x\\]", Md("<p>2 * 3 = 6 and snake_case [x]</p>"));
        Assert.Equal("\\# not a heading", Md("<p># not a heading</p>"));
        Assert.Equal("1\\. not a list", Md("<p>1. not a list</p>"));
        Assert.Equal("\\- not a bullet", Md("<p>- not a bullet</p>"));
        Assert.Equal("\\<script>alert(1)\\</script>", Md("<p>&lt;script&gt;alert(1)&lt;/script&gt;</p>"));
    }

    [Fact]
    public void Links()
    {
        Assert.Equal("[Example](https://example.com/a)", Md("<a href=\"https://example.com/a\">Example</a>"));
        Assert.Equal("[x](http://x.org) [mail](mailto:me@x.org)", Md("<a href=\"http://x.org\">x</a> <a href=\"mailto:me@x.org\">mail</a>"));
        Assert.Equal("[p](https://e.com/p%281%29)", Md("<a href=\"https://e.com/p(1)\">p</a>"));
        Assert.Equal("see [here](https://e.com) !", Md("<p>see <a href=\"https://e.com\"> here </a>!</p>"));
        Assert.Equal("", Md("<a href=\"https://e.com\"></a>"));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("data:text/html,<b>x</b>")]
    [InlineData("vbscript:x")]
    [InlineData("/relative/path")]
    [InlineData("#anchor")]
    [InlineData("x-apple.systempreferences:foo")]
    [InlineData("smb://server/share")]
    [InlineData("https://")]
    [InlineData("  ")]
    public void DisallowedLinkSchemesKeepTextOnly(string href)
    {
        Assert.Equal("click", Md($"<a href=\"{href}\">click</a>"));
    }

    [Fact]
    public void Images()
    {
        Assert.Equal("![Logo](https://e.com/a.png)", Md("<img src=\"https://e.com/a.png\" alt=\"Logo\">"));
        Assert.Equal("", Md("<img src=\"http://e.com/a b.png\">"));
        Assert.Equal("inline", Md("<img src=\"data:image/png;base64,AAAA\" alt=\"inline\">"));
        Assert.Equal("f", Md("<img src=\"file:///x.png\" alt=\"f\">"));
        Assert.Equal("", Md("<img src=\"/rel.png\">"));
        Assert.Equal("[![i](https://e.com/i.png)](https://e.com)", Md("<a href=\"https://e.com\"><img src=\"https://e.com/i.png\" alt=\"i\"></a>"));
    }

    [Fact]
    public void UnorderedAndOrderedLists()
    {
        Assert.Equal("- a\n- b", Md("<ul><li>a</li><li>b</li></ul>"));
        Assert.Equal("1. one\n2. two\n3. three", Md("<ol><li>one</li><li>two</li><li>three</li></ol>"));
        Assert.Equal("7. x\n8. y", Md("<ol start=\"7\"><li>x</li><li>y</li></ol>"));
        Assert.Equal("- unclosed\n- items", Md("<ul><li>unclosed<li>items</ul>"));
        Assert.Equal("before\n\n- a\n\nafter", Md("<p>before</p><ul><li>a</li></ul><p>after</p>"));
    }

    [Fact]
    public void NestedLists()
    {
        var html = "<ul><li>Fruit<ul><li>Apple</li><li>Pear<ol><li>Green</li><li>Red</li></ol></li></ul></li><li>Veg</li></ul>";
        Assert.Equal("- Fruit\n  - Apple\n  - Pear\n    1. Green\n    2. Red\n- Veg", Md(html));
        Assert.Equal("1. a\n   - b\n2. c", Md("<ol><li>a</li><ul><li>b</li></ul><li>c</li></ol>"));
    }

    [Fact]
    public void ListItemWithParagraphsAndCode()
    {
        Assert.Equal("1. Step\n\n   ```\n   run it\n   ```", Md("<ol><li><p>Step</p><pre>run it</pre></li></ol>"));
    }

    [Fact]
    public void BlockquotesAndRules()
    {
        Assert.Equal("> quoted\n>\n> two", Md("<blockquote><p>quoted</p><p>two</p></blockquote>"));
        Assert.Equal("a\n\n---\n\nb", Md("<p>a</p><hr><p>b</p>"));
        Assert.Equal("> outer\n>\n> > inner", Md("<blockquote>outer<blockquote>inner</blockquote></blockquote>"));
    }

    [Fact]
    public void Tables()
    {
        var html = "<table><thead><tr><th>Name</th><th>Qty</th></tr></thead>\n<tbody><tr><td>Apple</td><td>3</td></tr><tr><td>Pear | half</td><td><b>1</b></td></tr></tbody></table>";
        Assert.Equal("| Name | Qty |\n| --- | --- |\n| Apple | 3 |\n| Pear \\| half | **1** |", Md(html));
        Assert.Equal("| a | b |\n| --- | --- |\n| c | |", Md("<table><tr><td>a</td><td>b</td></tr><tr><td>c</td></tr></table>"));
        Assert.Equal("| multi line para |\n| --- |", Md("<table><tr><td>multi<br>line <p>para</p></td></tr></table>"));
        Assert.Equal("", Md("<table></table>"));
    }

    [Fact]
    public void Entities()
    {
        Assert.Equal("& < > \" ' ' © é …", HtmlToMarkdown.DecodeEntities("&amp; &lt; &gt; &quot; &#39; &#x27; &copy; &eacute; &hellip;"));
        Assert.Equal("😀 😀", HtmlToMarkdown.DecodeEntities("&#128512; &#x1F600;"));
        Assert.Equal("\uFFFD \uFFFD \uFFFD \uFFFD", HtmlToMarkdown.DecodeEntities("&#0; &#xD800; &#x110000; &#99999999999;"));
        Assert.Equal("&unknown; & &#; &", HtmlToMarkdown.DecodeEntities("&unknown; &amp &#; &"));
        Assert.Equal("–", HtmlToMarkdown.DecodeEntities("&#150;"));
        Assert.Equal("Fish & Chips — £5", Md("<p>Fish &amp; Chips &mdash; &pound;5</p>"));
    }

    [Fact]
    public void StripsScriptStyleHead()
    {
        var html = "<!DOCTYPE html><html><head><title>T</title><style>p{color:red}</style>\n<script>var x = \"<p>not text</p>\";</script></head>\n" +
                   "<body><!-- comment --><p>visible</p><script type=\"x\">alert(1)</script><noscript>ns</noscript></body></html>";
        Assert.Equal("visible", Md(html));
        Assert.Equal("a\n\nb", Md("<p>a</p><SCRIPT>bad()</SCRIPT ><p>b</p>"));
        Assert.Equal("ok", Md("<svg><text>svg text</text></svg><p>ok</p>"));
        Assert.Equal("Body text without body tag", Md("<head><meta charset=utf-8>Body text without body tag"));
    }

    [Fact]
    public void RealisticWebCopy()
    {
        var html = "<meta charset='utf-8'><h2 style=\"font-family: Georgia\">Getting started</h2>\n" +
                   "<p style=\"margin: 0\">Install with <code>brew install clipfox</code>, then read\n" +
                   "<a href=\"https://example.com/docs\" target=\"_blank\">the docs</a>.</p>\n" +
                   "<h3>Features</h3><ul><li><strong>Fast</strong> search</li><li>Rich <em>formatting</em></li></ul>\n" +
                   "<img src=\"https://example.com/shot.png\" alt=\"Screenshot\">";
        var expected = "## Getting started\n\nInstall with `brew install clipfox`, then read [the docs](https://example.com/docs).\n\n" +
                       "### Features\n\n- **Fast** search\n- Rich *formatting*\n\n![Screenshot](https://example.com/shot.png)";
        Assert.Equal(expected, Md(html));
    }

    [Fact]
    public void PlainTextMode()
    {
        var html = "<h1>Title</h1><p>Para with <b>bold</b> &amp; <a href='https://x.y'>link</a>.</p><ul><li>a</li><li>b</li></ul>" +
                   "<table><tr><td>c1</td><td>c2</td></tr></table><p>x<br>y</p>";
        Assert.Equal("Title\n\nPara with bold & link.\n\n• a\n• b\n\nc1\tc2\n\nx\ny", HtmlToMarkdown.PlainText(html));
        Assert.Equal("2 * 3 _x_", HtmlToMarkdown.PlainText("<p>2 * 3 _x_</p>"));
        Assert.Equal("café", HtmlToMarkdown.PlainText(Encoding.UTF8.GetBytes("<p>caf\u00e9</p>")));
    }

    [Fact]
    public void DecodesBytes()
    {
        Assert.Equal("hi", HtmlToMarkdown.Decode([0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i']));
        Assert.Equal("café", HtmlToMarkdown.Decode([0x63, 0x61, 0x66, 0xE9]));   // not UTF-8 → CP1252
        Assert.Equal("ok", HtmlToMarkdown.Decode([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("ok")]));
    }

    [Fact]
    public void MalformedMarkupNeverThrows()
    {
        var cases = new[]
        {
            "", "<", ">", "<<<>>>", "</", "</>", "<!--", "<!-- unterminated", "<!", "<?", "<a", "<a href=", "<a href=\"",
            "<p", "<p>unclosed <b>bold <i>both", "</p></div></b>stray closers", "<ul><li><ul><li>", "<table><td>x",
            "<tr><td>orphan cells</td></tr>", "<li>orphan</li>", "<pre>", "<code>", "&", "&#", "&#x", "&#xZZ;",
            "<a href='javascript:x'><a href='https://ok.com'>nested</a></a>", "<img>", "<img src>", "<br/><hr/>",
            "<script>never closed", "<style>", "<p attr=\"\uE001\uE002\">sentinels \uE003\uE004</p>",
            "<\0p>", "<p>\0nul</p>", new string('<', 1000), "\uD800 lone surrogate <b>\uDC00</b>",
        };
        foreach (var c in cases)
        {
            HtmlToMarkdown.Convert(c);
            HtmlToMarkdown.PlainText(c);
        }
        Assert.Equal("ab", Md("<p attr=\"\uE001\">a\uE003b</p>"));
        Assert.Equal("bold **unclosed**", Md("<p>bold <b>unclosed"));
        Assert.Equal("", HtmlToMarkdown.Convert((string)null!));
    }

    [Fact]
    public void DeepNestingIsBounded()
    {
        const int depth = 5000;
        var html = string.Concat(Enumerable.Repeat("<div><b>", depth)) + "deep" + string.Concat(Enumerable.Repeat("</b></div>", depth));
        Assert.Contains("deep", Md(html));
        Assert.NotEmpty(Md(string.Concat(Enumerable.Repeat("<ul><li>x", 2000))));
    }

    [Fact]
    public void FuzzRandomMarkup()
    {
        var rng = new SplitMix64(0xD1770);
        var alphabet = "<>/=\"' &;#xabcdefghijklmnopqrstuvwxyz0123456789\n\t-*_[]()`!?|".Select(c => c.ToString())
            .Concat(["<p>", "</p>", "<li>", "<ul>", "</ul>", "<ol>", "<table>", "<tr>", "<td>", "<pre>", "<a href=\"https://e.com\">",
                     "</a>", "<b>", "</b>", "<h2>", "<br>", "<!--", "-->", "<script>", "</script>", "&amp;", "&#x1F600;", "é", "\uE002"]).ToArray();
        for (var n = 0; n < 300; n++)
        {
            var len = (int)(rng.Next() % 400);
            var sb = new StringBuilder();
            for (var i = 0; i < len; i++) sb.Append(alphabet[(int)(rng.Next() % (ulong)alphabet.Length)]);
            var output = HtmlToMarkdown.Convert(sb.ToString());
            Assert.DoesNotContain(output, c => c >= '\uE000' && c <= '\uE00F');
            HtmlToMarkdown.PlainText(sb.ToString());
        }
    }

    [Fact]
    public void OversizedInputIsTruncated()
    {
        var big = string.Concat(Enumerable.Repeat("<p>word</p>", HtmlToMarkdown.MaxInputBytes / 11 + 5000));
        var output = HtmlToMarkdown.PlainText(big);
        Assert.StartsWith("word", output);
        Assert.True(Encoding.UTF8.GetByteCount(output) < HtmlToMarkdown.MaxInputBytes);
    }

    [Fact]
    public void LinkPolicy()
    {
        Assert.True(Core.LinkPolicy.IsSafeToOpen("https://example.com"));
        Assert.True(Core.LinkPolicy.IsSafeToOpen("mailto:a@b.c"));
        Assert.False(Core.LinkPolicy.IsSafeToOpen("https://"));
        Assert.False(Core.LinkPolicy.IsSafeToOpen("file:///C:/Windows"));
        Assert.False(Core.LinkPolicy.IsSafeToOpen("ms-settings:privacy"));
    }
}

public class CfHtmlTests
{
    [Fact]
    public void WrapProducesValidOffsetsAndRoundTrips()
    {
        var frag = "<b>Grüße</b> & 😀";
        var bytes = CfHtml.WrapBytes(frag);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.StartsWith("Version:0.9\r\nStartHTML:", text);
        int Offset(string key)
        {
            var i = text.IndexOf(key + ":", StringComparison.Ordinal) + key.Length + 1;
            return int.Parse(text.AsSpan(i, 10));
        }
        Assert.Equal(frag, Encoding.UTF8.GetString(bytes, Offset("StartFragment"), Offset("EndFragment") - Offset("StartFragment")));
        Assert.Equal(bytes.Length, Offset("EndHTML"));
        Assert.StartsWith("<html>", Encoding.UTF8.GetString(bytes, Offset("StartHTML"), 6));
        Assert.Equal(frag, CfHtml.ExtractFragment(CfHtml.Wrap(frag)));
        Assert.Equal(frag, CfHtml.ExtractFragment([.. bytes, 0, 0]));   // trailing NULs
        Assert.Equal("", CfHtml.ExtractFragment(CfHtml.Wrap("")) is { } e ? e.Trim() : null);
    }

    [Fact]
    public void ParsesRealWorldHeader()
    {
        // Chrome-style payload with lower-precision offsets.
        var body = "<html><body>\r\n<!--StartFragment--><p>hi</p><!--EndFragment-->\r\n</body></html>";
        var header = "Version:0.9\r\nStartHTML:0000000097\r\nEndHTML:{0:D10}\r\nStartFragment:{1:D10}\r\nEndFragment:{2:D10}\r\nSourceURL:https://x/\r\n";
        var probe = string.Format(header, 0, 0, 0);
        var start = probe.Length;
        var sf = start + body.IndexOf("<p>", StringComparison.Ordinal);
        var ef = start + body.IndexOf("<!--EndFragment", StringComparison.Ordinal);
        var full = string.Format(header, start + body.Length, sf, ef).Replace("0000000097", start.ToString("D10")) + body;
        Assert.Equal("<p>hi</p>", CfHtml.ExtractFragment(full));
    }

    [Theory]
    [InlineData("Version:0.9\r\nStartHTML:-1\r\nEndHTML:99999999999\r\nStartFragment:500\r\nEndFragment:400\r\n<p>x</p>")]
    [InlineData("Version:0.9\r\nStartFragment:999999\r\nEndFragment:9999999\r\n<b>y</b>")]
    [InlineData("Version:0.9\r\nStartFragment:abc\r\n")]
    [InlineData("StartFragment:00000\r\nEndFragment:00000")]
    [InlineData("<p>no header at all</p>")]
    [InlineData("\0\0\0")]
    public void MalformedInputIsBoundsCheckedAndNeverThrows(string input)
    {
        var r = CfHtml.ExtractFragment(input);
        if (input.Trim('\0').Length == 0) Assert.Null(r);
        else Assert.NotNull(r);
        if (input.StartsWith("<p>no header")) Assert.Equal(input, r);
        if (input.Contains("<p>x</p>")) Assert.Equal("<p>x</p>", r);
        if (input.Contains("<b>y</b>")) Assert.Equal("<b>y</b>", r);
    }

    [Fact]
    public void MarkersUsedWhenOffsetsAreWrong()
    {
        var s = "Version:0.9\r\nStartHTML:0000000000\r\nEndHTML:0000000000\r\nStartFragment:0000000000\r\nEndFragment:0000000000\r\n<html><body><!--StartFragment-->frag<!--EndFragment--></body></html>";
        Assert.Equal("frag", CfHtml.ExtractFragment(s));
        Assert.Null(CfHtml.ExtractFragment(""));
        Assert.Null(CfHtml.ExtractFragment(Array.Empty<byte>()));
    }
}
