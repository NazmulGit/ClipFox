using System.Globalization;
using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// CF-I0 parity rows F04 (RichEdit RTF names), F05 (CF_HTML SourceURL + context) and F12 (Preferred DropEffect), through the
/// in-memory clipboard, the Core snapshot conversion, the Core paste builder and the Core write plan. Synthetic data only.
/// Formats: richedit.h (CF_RTFNOOBJS / CF_RETEXTOBJ), https://learn.microsoft.com/windows/win32/dataxchg/html-clipboard-format ,
/// https://learn.microsoft.com/windows/win32/shell/clipboard#cfstr_preferreddropeffect .
/// </summary>
public class ParityRichTests
{
    private static ConvertedClip Convert(ClipboardSnapshot snap) => SnapshotConvert.Convert(snap, 500, null);

    private static List<ClipboardWriteItem> Original(IEnumerable<ClipFormat> stored, FakeClipboard registry, params IEnumerable<ClipFormat>[] more)
    {
        var clips = new List<PasteClip> { PasteClip.Load(stored) };
        clips.AddRange(more.Select(m => PasteClip.Load(m)));
        var payload = PasteBuilder.Build(clips, PasteFormat.Original, null, new PasteBuildOptions())!;
        return ClipboardWritePlan.Build(payload, registry.RegisterFormat, img => (img, null, null));
    }

    private static byte[] Nul(string s) => Encoding.ASCII.GetBytes(s + "\0");

    // ---------------------------------------------------------------- F04

    [Fact]
    public void F04_RtfWithoutObjectsOnly_IsStoredAsPublicRtf()
    {
        var cb = new FakeClipboard().Add(ClipboardFormatIds.RtfNoObjects, Nul(@"{\rtf1\ansi plain \b bold\b0}"));
        var snap = cb.Read();
        Assert.Equal(@"{\rtf1\ansi plain \b bold\b0}", Encoding.ASCII.GetString(snap.Rtf!));
        Assert.Equal(ClipboardFormatIds.RtfNoObjects, snap.RtfSource);
        Assert.Null(snap.IncompleteReason(true));
        var built = Convert(snap);
        Assert.Equal([ClipTypes.Rtf], built.Formats.Select(f => f.Type));
    }

    [Fact]
    public void F04_RichEditTextAndObjectsOnly_IsStoredAsPublicRtf()
    {
        var snap = new FakeClipboard().Add(ClipboardFormatIds.RtfTextAndObjects, Nul(@"  {\rtf1 obj}")).Read();
        Assert.NotNull(snap.Rtf);
        Assert.Equal(ClipboardFormatIds.RtfTextAndObjects, snap.RtfSource);
    }

    [Fact]
    public void F04_Precedence_RichTextFormatWins_AndVariantsAreNotRead()
    {
        var cb = new FakeClipboard()
            .Add(ClipboardFormatIds.RtfTextAndObjects, Nul(@"{\rtf1 three}"))
            .Add(ClipboardFormatIds.RtfNoObjects, Nul(@"{\rtf1 two}"))
            .Add(ClipboardFormatIds.Rtf, Nul(@"{\rtf1 one}"));
        var snap = cb.Read();
        Assert.Equal(@"{\rtf1 one}", Encoding.ASCII.GetString(snap.Rtf!));
        Assert.DoesNotContain(cb.RegisterFormat(ClipboardFormatIds.RtfNoObjects), cb.Reads);
        Assert.DoesNotContain(cb.RegisterFormat(ClipboardFormatIds.RtfTextAndObjects), cb.Reads);

        // Without "Rich Text Format": "Without Objects" before "Text and Objects".
        var cb2 = new FakeClipboard().Add(ClipboardFormatIds.RtfTextAndObjects, Nul(@"{\rtf1 three}")).Add(ClipboardFormatIds.RtfNoObjects, Nul(@"{\rtf1 two}"));
        Assert.Equal(@"{\rtf1 two}", Encoding.ASCII.GetString(cb2.Read().Rtf!));
    }

    [Fact]
    public void F04_VariantThatIsNotAnRtfDocument_IsIgnored()
    {
        var notes = new List<string>();
        var snap = new FakeClipboard().Text("x").Add(ClipboardFormatIds.RtfTextAndObjects, [0x01, 0x02, 0xFF, 0x00])
            .Read(new ClipboardReadOptions { Note = notes.Add });
        Assert.Null(snap.Rtf);
        Assert.Contains(notes, n => n.Contains("not an RTF document"));
    }

    [Fact]
    public void F04_VariantRtf_IsPastedBackAsRichTextFormat()
    {
        var cb = new FakeClipboard();
        var snap = new FakeClipboard().Text("x").Add(ClipboardFormatIds.RtfNoObjects, Nul(@"{\rtf1 x}")).Read();
        var plan = Original(Convert(snap).Formats, cb);
        var rtf = Assert.Single(plan, i => i.Name == ClipboardFormatIds.Rtf);
        Assert.Equal(cb.RegisterFormat(ClipboardFormatIds.Rtf), rtf.Format);
        Assert.DoesNotContain(plan, i => i.Name == ClipboardFormatIds.RtfNoObjects);
    }

    // ---------------------------------------------------------------- F05

    private const string Url = "https://example.test/path/page?q=1&r=%C3%A9#frag";

    /// <summary>A browser-style CF_HTML document: SourceURL, real context around the fragment, correct byte offsets.</summary>
    private static byte[] BrowserCfHtml(string before, string fragment, string after, string? url = Url)
    {
        var tpl = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n" + (url is null ? "" : "SourceURL:" + url + "\r\n");
        int header = Encoding.UTF8.GetByteCount(string.Format(CultureInfo.InvariantCulture, tpl, 0, 0, 0, 0));
        var pre = before + "<!--StartFragment-->";
        var post = "<!--EndFragment-->" + after;
        int sh = header, sf = sh + Encoding.UTF8.GetByteCount(pre), ef = sf + Encoding.UTF8.GetByteCount(fragment), eh = ef + Encoding.UTF8.GetByteCount(post);
        return Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, tpl, sh, eh, sf, ef) + pre + fragment + post);
    }

    private const string Before = "<html><head><style>td{color:red}</style></head><body><table><tr>";
    private const string After = "</tr></table></body></html>";
    private const string Fragment = "<td>naïve café — 日本語 🦊 עברית e\u0301</td>";

    [Fact]
    public void F05_SourceUrlAndContext_AreKeptNextToTheFragment()
    {
        var snap = new FakeClipboard().Text("x").Add(ClipboardFormatIds.Html, BrowserCfHtml(Before, Fragment, After)).Read();
        var built = Convert(snap);
        Assert.Equal(Fragment, Encoding.UTF8.GetString(built.Formats.Single(f => f.Type == ClipTypes.Html).Data));
        var ctx = CfHtmlContext.Deserialize(built.Formats.Single(f => f.Type == ClipTypes.HtmlContext).Data)!;
        Assert.Equal(Url, ctx.SourceUrl);
        Assert.Equal(Before, ctx.Before);
        Assert.Equal(After, ctx.After);
        Assert.True(ClipTypes.IsLocalOnly(ClipTypes.HtmlContext));
    }

    [Fact]
    public void F05_OriginalPaste_ReemitsSourceUrlAndContext_WithCorrectByteOffsets()
    {
        var snap = new FakeClipboard().Text("x").Add(ClipboardFormatIds.Html, BrowserCfHtml(Before, Fragment, After)).Read();
        var cb = new FakeClipboard();
        var html = Original(Convert(snap).Formats, cb).Single(i => i.Name == ClipboardFormatIds.Html).Data;
        Assert.Equal(0, html[^1]);
        var doc = html[..^1];
        var header = Encoding.ASCII.GetString(doc, 0, 200);
        Assert.Contains("SourceURL:" + Url + "\r\n", header);
        int Off(string k) => int.Parse(header.Substring(header.IndexOf(k + ":", StringComparison.Ordinal) + k.Length + 1, 10), CultureInfo.InvariantCulture);
        Assert.Equal(Fragment, Encoding.UTF8.GetString(doc, Off("StartFragment"), Off("EndFragment") - Off("StartFragment")));
        Assert.Equal(Before + "<!--StartFragment-->", Encoding.UTF8.GetString(doc, Off("StartHTML"), Off("StartFragment") - Off("StartHTML")));
        Assert.Equal("<!--EndFragment-->" + After, Encoding.UTF8.GetString(doc, Off("EndFragment"), Off("EndHTML") - Off("EndFragment")));
        Assert.Equal(doc.Length, Off("EndHTML"));
        Assert.Equal(Fragment, CfHtml.ExtractFragment(doc));
        Assert.Equal(new CfHtmlContext(Url, Before, After), CfHtml.ReadContext(doc));
    }

    [Fact]
    public void F05_DefaultWrapperWithoutSourceUrl_StoresExactlyWhat202Stored()
    {
        var snap = new FakeClipboard().Text("x").Add(ClipboardFormatIds.Html, CfHtml.WrapBytes("<b>x</b>")).Read();
        Assert.Equal([ClipTypes.PlainText, ClipTypes.Html], Convert(snap).Formats.Select(f => f.Type));
        // And a clip without context pastes exactly the 2.0.2 wrapper.
        var html = Original(Convert(snap).Formats, new FakeClipboard()).Single(i => i.Name == ClipboardFormatIds.Html).Data;
        Assert.Equal(ClipboardWritePlan.WithNul(CfHtml.WrapBytes("<b>x</b>")), html);
    }

    [Fact]
    public void F05_UrlOnly_IsKeptWithoutContext()
    {
        var doc = BrowserCfHtml("<html><body>\r\n", "<i>u</i>", "\r\n</body>\r\n</html>");
        var ctx = CfHtml.ReadContext(doc)!;
        Assert.Equal(Url, ctx.SourceUrl);
        Assert.Equal("", ctx.Before);
        Assert.Equal("", ctx.After);
    }

    [Fact]
    public void F05_OversizedContext_KeepsOnlyTheUrl()
    {
        var big = "<div>" + new string('x', CfHtmlContext.MaxContextBytes) + "</div>";
        var ctx = CfHtml.ReadContext(BrowserCfHtml("<html><body>" + big, "<p>f</p>", "</body></html>"))!;
        Assert.Equal(Url, ctx.SourceUrl);
        Assert.Equal("", ctx.Before);
    }

    [Theory]
    [InlineData("javascript-free text with spaces")]
    [InlineData("relative/path.html")]
    public void F05_InvalidSourceUrl_IsDropped(string url)
    {
        var ctx = CfHtml.ReadContext(BrowserCfHtml(Before, "<p>f</p>", After, url));
        Assert.NotNull(ctx);
        Assert.Null(ctx!.SourceUrl);
        Assert.Null(CfHtmlContext.CleanUrl("https://a.test/x\u0007y"));
    }

    [Fact]
    public void F05_ContextMarkersAreStripped_SoReWrappedOffsetsStillWin()
    {
        var ctx = new CfHtmlContext(null, "<body><!--StartFragment--><div>", "</div><!--EndFragment--></body>");
        var doc = CfHtml.WrapBytes("<p>frag</p>", ctx);
        Assert.Equal("<p>frag</p>", CfHtml.ExtractFragment(doc));
        Assert.Equal("<body><div>", CfHtml.ReadContext(doc)!.Before);
    }

    [Fact]
    public void F05_CharacterOffsetProducer_StillYieldsFragmentAndContext()
    {
        // Character counts instead of UTF-8 bytes (a known producer bug): fragment from the markers, context still read.
        const string tpl = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\nSourceURL:https://x.test/\r\n";
        int header = string.Format(CultureInfo.InvariantCulture, tpl, 0, 0, 0, 0).Length;
        var pre = "<html><body><p>Ünïcödé</p><!--StartFragment-->";
        const string frag = "<b>日本</b>";
        var post = "<!--EndFragment--></body></html>";
        int sf = header + pre.Length, ef = sf + frag.Length, eh = ef + post.Length;
        var doc = Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, tpl, header, eh, sf, ef) + pre + frag + post);
        Assert.Equal(frag, CfHtml.ExtractFragment(doc));
        Assert.Equal("https://x.test/", CfHtml.ReadContext(doc)!.SourceUrl);
    }

    [Fact]
    public void F05_ContextSerialization_RoundTripsAndRejectsGarbage()
    {
        var ctx = new CfHtmlContext(Url, Before, After);
        Assert.Equal(ctx, CfHtmlContext.Deserialize(ctx.Serialize()));
        Assert.Null(CfHtmlContext.Deserialize([1, 2, 3]));
        Assert.Null(CfHtmlContext.Deserialize(Encoding.UTF8.GetBytes("{\"v\":2}")));
    }

    // ---------------------------------------------------------------- F12

    private static byte[] Drop(params string[] files) => DropFiles.Build(files);

    [Fact]
    public void F12_CutFileList_KeepsMove_AndOriginalPasteOffersItBack()
    {
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_HDROP, Drop(@"C:\synthetic\a.txt"))
            .Dword(ClipboardFormatIds.PreferredDropEffect, 2).Read();
        Assert.Equal(2u, snap.DropEffect);
        var built = Convert(snap);
        Assert.Equal([ClipTypes.FileUrl, ClipTypes.DropEffect], built.Formats.Select(f => f.Type));
        var cb = new FakeClipboard();
        var plan = Original(built.Formats, cb);
        Assert.Contains(plan, i => i.Format == ClipboardFormatIds.CF_HDROP);
        var de = plan.Single(i => i.Name == ClipboardFormatIds.PreferredDropEffect);
        Assert.Equal(cb.RegisterFormat(ClipboardFormatIds.PreferredDropEffect), de.Format);
        Assert.Equal(2u, BitConverter.ToUInt32(de.Data));
    }

    [Theory]
    [InlineData(5u)]   // Explorer copy: COPY | LINK
    [InlineData(1u)]
    public void F12_CopyFileList_StoresNoFlag_SameBytesAs202(uint effect)
    {
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_HDROP, Drop(@"C:\synthetic\a.txt")).Dword(ClipboardFormatIds.PreferredDropEffect, effect).Read();
        Assert.Equal([ClipTypes.FileUrl], Convert(snap).Formats.Select(f => f.Type));
    }

    [Fact]
    public void F12_AbsentDropEffect_PastesAsCopy()
    {
        var stored = new[] { new ClipFormat(ClipTypes.FileUrl, Encoding.UTF8.GetBytes(FileUrls.Join([@"C:\synthetic\b.txt"]))) };
        var de = Original(stored, new FakeClipboard()).Single(i => i.Name == ClipboardFormatIds.PreferredDropEffect);
        Assert.Equal(ClipboardWritePlan.DropEffectCopy, BitConverter.ToUInt32(de.Data));
    }

    [Fact]
    public void F12_DropEffectWithoutFiles_IsIgnored()
    {
        var snap = new FakeClipboard().Text("t").Dword(ClipboardFormatIds.PreferredDropEffect, 2).Read();
        Assert.Null(snap.DropEffect);
        Assert.DoesNotContain(ClipTypes.DropEffect, Convert(snap).Formats.Select(f => f.Type));
    }

    [Fact]
    public void F12_MultiPasteOfCutAndCopiedFiles_IsACopy()
    {
        ClipFormat[] Clip(string path, uint? effect)
        {
            var list = new List<ClipFormat> { new(ClipTypes.FileUrl, Encoding.UTF8.GetBytes(FileUrls.Join([path]))) };
            if (effect is { } e) list.Add(new ClipFormat(ClipTypes.DropEffect, BitConverter.GetBytes(e)));
            return list.ToArray();
        }
        var mixed = Original(Clip(@"C:\s\1.txt", 2), new FakeClipboard(), Clip(@"C:\s\2.txt", null));
        Assert.Equal(1u, BitConverter.ToUInt32(mixed.Single(i => i.Name == ClipboardFormatIds.PreferredDropEffect).Data));
        var allCut = Original(Clip(@"C:\s\1.txt", 2), new FakeClipboard(), Clip(@"C:\s\2.txt", 2));
        Assert.Equal(2u, BitConverter.ToUInt32(allCut.Single(i => i.Name == ClipboardFormatIds.PreferredDropEffect).Data));
        Assert.Equal(2, DropFiles.Parse(allCut.Single(i => i.Format == ClipboardFormatIds.CF_HDROP).Data)!.Count);
    }

    // ---------------------------------------------------------------- copy loop (new paths)

    [Fact]
    public void OwnPaste_WithContextCutFlagAndRtfVariant_IsNotRecaptured()
    {
        var payload = new PastePayload
        {
            Text = "t", Rtf = Encoding.ASCII.GetBytes(@"{\rtf1 t}"), HtmlFragment = "<b>t</b>", HtmlContext = new CfHtmlContext(Url, Before, After),
            Files = [@"C:\synthetic\a.txt"], DropEffect = 2,
        };
        var snap = FakeClipboard.FromPlan(payload).Read();
        Assert.Equal("own write", snap.IgnoreReason);
        Assert.Null(snap.Text);
        Assert.Null(snap.Files);
    }
}
