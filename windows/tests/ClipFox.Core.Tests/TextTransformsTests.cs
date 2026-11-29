using System.Globalization;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

public class TextTransformsTests
{
    private static string Apply(TextTransform t, string s) => TextTransforms.Apply(t, s);

    [Fact]
    public void CaseTransforms()
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            Assert.Equal("HELLO", Apply(TextTransform.UpperCase, "Hello"));
            Assert.Equal("hello", Apply(TextTransform.LowerCase, "HeLLo"));
            Assert.Equal("Hello World Foo", Apply(TextTransform.Capitalize, "hELLO wORLD foo"));
            Assert.Equal("Hello world. This is. Ok! Yes? Fine", Apply(TextTransform.SentenceCase, "hello WORLD. this is. ok! yes? fine"));
            Assert.Equal("hELLO 1!", Apply(TextTransform.InvertCase, "Hello 1!"));
            Assert.Equal("HelloWorldFoo", Apply(TextTransform.CamelCase, "hello world  foo"));
            Assert.Equal("x Y", Apply(TextTransform.PlainText, "x Y"));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void WhitespaceAndAscii()
    {
        Assert.Equal("hi there", Apply(TextTransform.TrimWhiteSpace, " \t\r\n hi there \n"));
        Assert.Equal("caf  ok ", Apply(TextTransform.AsciiOnly, "café ñ ok €"));
    }

    [Fact]
    public void LineFeeds()
    {
        Assert.Equal("a b c d", Apply(TextTransform.RemoveLineFeeds, "a\r\nb\rc\nd"));
        Assert.Equal("a\n", Apply(TextTransform.AddOneLineFeed, "a"));
        Assert.Equal("a\n\n", Apply(TextTransform.AddTwoLineFeeds, "a"));
    }

    [Fact]
    public void CurrentTime()
    {
        var output = TextTransforms.Apply(TextTransform.AddCurrentTime, "x", "-", DateTimeOffset.FromUnixTimeSeconds(0), new Random(1));
        Assert.StartsWith("x\n", output);
        Assert.True(output.Length > 4);
    }

    [Fact]
    public void Typoglycemia()
    {
        var output = TextTransforms.Apply(TextTransform.Typoglycemia, "The quick, brownish fox.", "-", DateTimeOffset.Now, new Random(42));
        var words = output.Split(' ');
        Assert.Equal(4, words.Length);
        Assert.Equal("The", words[0]);
        Assert.Equal('q', words[1][0]);
        Assert.Equal(',', words[1][^1]);
        Assert.Equal("quick".Order(), words[1][..^1].Order());
        Assert.Equal('b', words[2][0]);
        Assert.Equal('h', words[2][^1]);
        Assert.Equal("brownish".Order(), words[2].Order());
        Assert.Equal("fox.", words[3]);
    }

    [Fact]
    public void Slugify()
    {
        Assert.Equal("hello-world-foo-bar", Apply(TextTransform.Slugify, "  Héllo, Wörld!! Foo__Bar  "));
        Assert.Equal("a_b", TextTransforms.Apply(TextTransform.Slugify, "A b", "_", DateTimeOffset.Now, new Random(1)));
        Assert.Equal("abc-123", Apply(TextTransform.Slugify, "ＡＢＣ 123"));   // width-insensitive
    }

    [Fact]
    public void TitlesMatchMacApp()
    {
        Assert.Equal("UPPER CASE", TextTransforms.Title(TextTransform.UpperCase));
        Assert.Equal("Paste + Two Line Feeds", TextTransforms.Title(TextTransform.AddTwoLineFeeds));
        Assert.Equal(15, TextTransforms.All.Count);
        Assert.Equal(
            ["Plain Text Only", "UPPER CASE", "lower case", "Capitalize Case", "Sentence case", "Invert Case", "Trim White Space", "CamelCase",
             "ASCII Text Only", "Remove Line Feeds", "Paste + One Line Feed", "Paste + Two Line Feeds", "Paste + Current Time", "Typoglycemia", "Slugify"],
            TextTransforms.All.Select(TextTransforms.Title));
    }

    [Fact]
    public void MultiPasteJoin()
    {
        Assert.Equal("a\nb\nc", MultiPaste.Join(["a", "b", "c"], "[LF]", false));
        Assert.Equal("c\tb\ta", MultiPaste.Join(["a", "b", "c"], "[TAB]", true));
        Assert.Equal("a\r\nb", MultiPaste.Join(["a", "b"], "[CR][LF]", false));
        Assert.Equal("", MultiPaste.Join([], ",", true));
    }

    [Fact]
    public void RtfRemoveLineFeeds()
    {
        Assert.Equal("{\\rtf1 a b c\\pard d}", RtfTransform.RemoveLineFeeds("{\\rtf1 a\\par b\\par\nc\\pard d}"));
    }

    [Fact]
    public void PasteFormatHelpers()
    {
        Assert.Equal("Original (keep all formatting)", PasteFormats.Title(PasteFormat.Original));
        Assert.Equal(PasteFormat.Markdown, PasteFormats.Parse("markdown"));
        Assert.Equal(PasteFormat.Original, PasteFormats.Parse("nonsense"));
        Assert.True(PasteFormats.AppMatches("notepad*;code.exe", "notepad.exe", "Notepad"));
        Assert.True(PasteFormats.AppMatches("code", "Code.exe", ""));
        Assert.True(PasteFormats.AppMatches("Visual Studio*", "devenv.exe", "Visual Studio Code"));
        Assert.False(PasteFormats.AppMatches("", "notepad.exe", "Notepad"));
        Assert.False(PasteFormats.AppMatches(" ; ", "notepad.exe", "Notepad"));
        Assert.False(PasteFormats.AppMatches("word.exe", "notepad.exe", "Notepad"));
        var formats = new List<ClipFormat> { new(ClipTypes.Html, "<p>Hi <b>there</b></p>"u8.ToArray()) };
        Assert.Equal("Hi **there**", PasteFormats.TextFor(PasteFormat.Markdown, formats));
        Assert.Equal("Hi there", PasteFormats.TextFor(PasteFormat.PlainText, formats));
        Assert.Equal("<p>Hi <b>there</b></p>", PasteFormats.TextFor(PasteFormat.HtmlSource, formats));
    }
}

public class CopyRulesTests
{
    [Fact]
    public void RulesApplyInOrder()
    {
        var rules = new List<CopyRule>
        {
            new() { AppPattern = "keepass*", Action = CopyRule.ActionKind.Ignore },
            new() { TextRegex = "^secret", Action = CopyRule.ActionKind.NeverAutoDelete },
            new() { TextRegex = @"(\d{3})-(\d{4})", Action = CopyRule.ActionKind.ReplaceRegex, Replacement = "$2-$1" },
            new() { AppPattern = "code.exe", Action = CopyRule.ActionKind.MoveToGroup, GroupName = "Code" },
            new() { Enabled = false, Action = CopyRule.ActionKind.Ignore },
        };
        Assert.True(CopyRuleEngine.Evaluate(rules, "x", "KeePassXC.exe", "KeePassXC").Ignore);
        var o = CopyRuleEngine.Evaluate(rules, "secret 555-1234", "code.exe", "Visual Studio Code");
        Assert.False(o.Ignore);
        Assert.True(o.NeverAutoDelete);
        Assert.Equal("secret 1234-555", o.Text);
        Assert.Equal("Code", o.GroupName);
        var none = CopyRuleEngine.Evaluate(rules, null, "notepad.exe", "Notepad");
        Assert.Null(none.Text);
        Assert.False(none.NeverAutoDelete);
    }

    [Fact]
    public void WildcardMatchAndJsonRoundTrip()
    {
        Assert.True(CopyRuleEngine.WildcardMatch("*.exe", "a.EXE"));
        Assert.True(CopyRuleEngine.WildcardMatch("a?c;x", "abc"));
        Assert.False(CopyRuleEngine.WildcardMatch("a?c", "abbc"));
        Assert.True(CopyRuleEngine.WildcardMatch("", "anything"));
        var json = CopyRule.Encode([new CopyRule { Name = "n", Action = CopyRule.ActionKind.MakeTopSticky }]);
        Assert.Contains("\"makeTopSticky\"", json);
        var back = CopyRule.Decode(json)!;
        Assert.Equal(CopyRule.ActionKind.MakeTopSticky, back[0].Action);
        Assert.Null(CopyRule.Decode("not json"));
    }
}
