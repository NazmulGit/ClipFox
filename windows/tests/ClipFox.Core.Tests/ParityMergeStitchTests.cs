using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// CF-I0 parity rows P04 (Original multi-paste merges HTML and RTF) and P05 (stitched images). Core logic only, synthetic
/// clips. CF_HTML: https://learn.microsoft.com/windows/win32/dataxchg/html-clipboard-format ; RTF 1.9.1 specification
/// (font / colour tables, \binN). Stitching follows the Mac app: selection order, first image left / on top, 16384 px per side.
/// </summary>
public class ParityMergeStitchTests
{
    private static PasteClip Clip(string? text = null, string? html = null, string? rtf = null)
    {
        var f = new List<ClipFormat>();
        if (text is not null) f.Add(new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(text)));
        if (rtf is not null) f.Add(new ClipFormat(ClipTypes.Rtf, Encoding.Latin1.GetBytes(rtf)));
        if (html is not null) f.Add(new ClipFormat(ClipTypes.Html, Encoding.UTF8.GetBytes(html)));
        return PasteClip.Load(f);
    }

    private static PastePayload Original(PasteBuildOptions o, params PasteClip[] clips) =>
        PasteBuilder.Build(clips, PasteFormat.Original, null, o)!;

    private static PasteBuildOptions Opts(string sep = "[LF]", bool reverse = false) => new() { Separator = sep, Reverse = reverse };

    private static int Header(string cf, string key) => int.Parse(Regex.Match(cf, key + @":(\d+)").Groups[1].Value);

    /// <summary>One RTF document: starts with {\rtf1, one \rtf, braces balanced (escapes and \binN data honoured), nothing after the end.</summary>
    private static void AssertOneRtfDocument(byte[] rtf)
    {
        var s = Encoding.Latin1.GetString(rtf);
        Assert.StartsWith(@"{\rtf1", s);
        Assert.Single(Regex.Matches(s, @"\\rtf1"));
        Assert.Single(Regex.Matches(s, @"\\fonttbl"));
        int depth = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\')
            {
                var m = Regex.Match(s[(i + 1)..], @"^bin(\d+) ?");
                if (m.Success) { i += m.Length + int.Parse(m.Groups[1].Value); continue; }
                i++;
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}') { depth--; Assert.True(depth >= 0); if (depth == 0) Assert.True(s[(i + 1)..].Trim('\0', ' ', '\r', '\n').Length == 0, "content after the document end"); }
        }
        Assert.Equal(0, depth);
    }

    private const string RedArial = "{\\rtf1\\ansi\\ansicpg1252\\deff0{\\fonttbl{\\f0\\fswiss Arial;}}{\\colortbl ;\\red255\\green0\\blue0;}\\pard\\f0\\cf1 Red\\par\r\n}";
    private const string BlueCourier = "{\\rtf1\\ansi\\deff0{\\fonttbl{\\f0\\fmodern Courier New;}{\\f1\\fswiss Arial;}}{\\colortbl ;\\red0\\green0\\blue255;\\red255\\green0\\blue0;}\\pard\\f0\\cf1 Blue \\f1\\cf2 red\\par\r\n}";

    // ---------------------------------------------------------------- P04 HTML

    [Fact]
    public void P04_OriginalMultiPaste_MergesHtml_WithValidCfHtmlOffsets()
    {
        var payload = Original(Opts(), Clip("one", "<b>one</b>"), Clip("two", "<i>two</i>"));
        Assert.Equal("one\ntwo", payload.Text);
        Assert.Equal("<b>one</b><br><i>two</i>", payload.HtmlFragment);

        var cb = new FakeClipboard();
        var plan = ClipboardWritePlan.Build(payload, cb.RegisterFormat, null);
        var item = plan.Single(i => i.Name == ClipboardFormatIds.Html);
        var bytes = item.Data.AsSpan().TrimEnd((byte)0).ToArray();
        var cf = Encoding.UTF8.GetString(bytes);
        int sh = Header(cf, "StartHTML"), eh = Header(cf, "EndHTML"), sf = Header(cf, "StartFragment"), ef = Header(cf, "EndFragment");
        Assert.True(sh < sf && sf <= ef && ef <= eh && eh == bytes.Length);
        Assert.Equal("<b>one</b><br><i>two</i>", Encoding.UTF8.GetString(bytes, sf, ef - sf));
        Assert.StartsWith("<html", Encoding.UTF8.GetString(bytes, sh, eh - sh), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("<b>one</b><br><i>two</i>", CfHtml.ExtractFragment(item.Data));
    }

    [Fact]
    public void P04_PlainClipInHtmlMerge_IsEscaped_AndUnicodeSurvivesTheByteOffsets()
    {
        var payload = Original(Opts("[TAB]"), Clip("日本 😀", "<b>日本 😀</b>"), Clip("a < b & c مرحبا e\u0301"));
        Assert.Equal("<b>日本 😀</b>&#9;a &lt; b &amp; c مرحبا e\u0301", payload.HtmlFragment);
        Assert.Null(payload.Rtf);                                                        // no clip had RTF
        var data = ClipboardWritePlan.Build(payload, new FakeClipboard().RegisterFormat, null).Single(i => i.Name == ClipboardFormatIds.Html).Data;
        Assert.Equal(payload.HtmlFragment, CfHtml.ExtractFragment(data));
    }

    [Fact]
    public void P04_HtmlFragmentsWithMarkerComments_AreMergedWithoutStrayMarkers()
    {
        var payload = Original(Opts(), Clip("x", "<!--StartFragment-->x<!--EndFragment-->"), Clip("y", "<p>y</p>"));
        Assert.Equal("x<br><p>y</p>", payload.HtmlFragment);
    }

    [Fact]
    public void P04_Reverse_IsRespected_InTextHtmlAndRtf()
    {
        var payload = Original(Opts(reverse: true), Clip("one", "<b>one</b>", RedArial), Clip("two", "<i>two</i>", BlueCourier));
        Assert.Equal("two\none", payload.Text);
        Assert.Equal("<i>two</i><br><b>one</b>", payload.HtmlFragment);
        Assert.Equal("Blue red\nRed", RtfText.ToPlain(payload.Rtf!));
        AssertOneRtfDocument(payload.Rtf!);
    }

    [Fact]
    public void P04_OnlyPlainClips_KeepTheTextOnlyPayload()
    {
        var payload = Original(Opts(), Clip("a"), Clip("b"));
        Assert.Equal("a\nb", payload.Text);
        Assert.Null(payload.Rtf);
        Assert.Null(payload.HtmlFragment);
    }

    [Fact]
    public void MultiPaste_Expand_HandlesAllTokens()
    {
        Assert.Equal("\n--\t\r", MultiPaste.Expand("[LF]--[TAB][CR]"));
        Assert.Equal("", MultiPaste.Expand(null));
    }

    // ---------------------------------------------------------------- P04 RTF

    [Fact]
    public void P04_RtfMerge_ProducesOneValidDocument_WithRenumberedFontsAndColours()
    {
        var payload = Original(Opts(), Clip("Red", rtf: RedArial), Clip("Blue red", rtf: BlueCourier));
        var rtf = payload.Rtf!;
        AssertOneRtfDocument(rtf);
        var s = Encoding.Latin1.GetString(rtf);
        Assert.Matches(@"\{\\fonttbl\{\\f0\\fswiss Arial;\}\{\\f1\\fmodern Courier New;\}\}", s);
        Assert.Matches(@"\{\\colortbl ?;\\red255\\green0\\blue0;\\red0\\green0\\blue255;\}", s);
        Assert.Contains(@"\f1\cf2 Blue \f0\cf1 red", s);                               // second document renumbered
        Assert.Contains(@"\f0\cf1 Red", s);
        Assert.Equal("Red\nBlue red", RtfText.ToPlain(rtf));                            // one trailing \par per part dropped
        Assert.Equal("Red\nBlue red", payload.Text);
    }

    [Fact]
    public void P04_RtfMerge_PlainClip_UnicodeAndTabSeparator()
    {
        var payload = Original(Opts("[TAB]"), Clip("Red", rtf: RedArial), Clip("😀 مرحبا e\u0301 日本"));
        AssertOneRtfDocument(payload.Rtf!);
        Assert.Equal("Red\t😀 مرحبا e\u0301 日本", RtfText.ToPlain(payload.Rtf!));
    }

    [Fact]
    public void P04_BrokenRtf_FallsBackToItsPlainText()
    {
        var payload = Original(Opts(), Clip("Red", rtf: RedArial), Clip("fallback", rtf: @"{\rtf1 unbalanced {\b x"));
        AssertOneRtfDocument(payload.Rtf!);
        Assert.Equal("Red\nfallback", RtfText.ToPlain(payload.Rtf!));
    }

    [Fact]
    public void P04_BinaryPictureData_IsCopiedUntouched()
    {
        var withPict = "{\\rtf1\\ansi\\deff0{\\fonttbl{\\f0\\fmodern Courier New;}}\\pard\\f0 Pic{\\*\\shppict{\\pict\\pngblip\\bin3 \\f0}}\\par\r\n}";
        var payload = Original(Opts(), Clip("Red", rtf: RedArial), Clip("Pic", rtf: withPict));
        var s = Encoding.Latin1.GetString(payload.Rtf!);
        AssertOneRtfDocument(payload.Rtf!);
        Assert.Contains(@"\f1 Pic", s);                                                  // the control word is renumbered
        Assert.Contains(@"\bin3 \f0}", s);                                               // the 3 data bytes are not
    }

    [Fact]
    public void P04_HeaderGroupsOfLaterDocuments_AreDropped()
    {
        var second = "{\\rtf1\\ansi\\deff0{\\fonttbl{\\f0 Arial;}}{\\stylesheet{\\s0 Normal;}}{\\info{\\title secret title}}{\\*\\generator Other;}\\pard\\f0 B\\par\r\n}";
        var payload = Original(Opts(), Clip("Red", rtf: RedArial), Clip("B", rtf: second));
        var s = Encoding.Latin1.GetString(payload.Rtf!);
        AssertOneRtfDocument(payload.Rtf!);
        Assert.DoesNotContain("secret title", s);
        Assert.DoesNotContain("generator", s);
        Assert.DoesNotContain("stylesheet", s);
        Assert.Equal("Red\nB", RtfText.ToPlain(payload.Rtf!));
    }

    [Fact]
    public void P04_TooLarge_FallsBackToPlainTextOnly()
    {
        Assert.Null(RichMerge.Rtf([(Encoding.ASCII.GetBytes(RedArial), "Red"), (null, "x")], "\n", maxBytes: 50));
        Assert.Null(RichMerge.Html(["<b>aaaa</b>", "<i>bbbb</i>"], "\n", maxChars: 10));
        Assert.NotNull(RichMerge.Html(["<b>aaaa</b>", "<i>bbbb</i>"], "\n"));
    }

    // ---------------------------------------------------------------- P05 stitch

    private static DibCodec.Image Solid(int w, int h, byte r, byte g, byte b, byte a = 255)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = r; px[i + 1] = g; px[i + 2] = b; px[i + 3] = a; }
        return new DibCodec.Image(w, h, px);
    }

    private static (byte R, byte G, byte B, byte A) Px(DibCodec.Image img, int x, int y)
    {
        int o = (y * img.Width + x) * 4;
        return (img.Rgba[o], img.Rgba[o + 1], img.Rgba[o + 2], img.Rgba[o + 3]);
    }

    /// <summary>Image clips stored as PNG; the "decoder" maps the PNG bytes back to the pixels (the app uses WIC).</summary>
    private sealed class FakeDecoder
    {
        private readonly Dictionary<string, DibCodec.Image> _map = new();
        public int Calls;
        public PasteClip Add(DibCodec.Image img)
        {
            var png = DibCodec.EncodePng(img.Width, img.Height, img.Rgba);
            _map[System.Convert.ToHexString(png)] = img;
            return PasteClip.Load([new ClipFormat(ClipTypes.Png, png)]);
        }
        public DibCodec.Image? Decode(byte[] data) { Calls++; return _map.GetValueOrDefault(System.Convert.ToHexString(data)); }
    }

    [Fact]
    public void P05_Horizontal_FirstImageLeft_TopAligned_TransparentGap()
    {
        var img = ImageStitch.Compose([Solid(2, 1, 255, 0, 0), Solid(1, 2, 0, 0, 255)], StitchDirection.Horizontal, out var err)!;
        Assert.Null(err);
        Assert.Equal((3, 2), (img.Width, img.Height));
        Assert.Equal((255, 0, 0, 255), Px(img, 0, 0));
        Assert.Equal((255, 0, 0, 255), Px(img, 1, 0));
        Assert.Equal((0, 0, 255, 255), Px(img, 2, 0));
        Assert.Equal((0, 0, 255, 255), Px(img, 2, 1));
        Assert.Equal(0, Px(img, 0, 1).A);                                                // below the shorter first image
    }

    [Fact]
    public void P05_Vertical_FirstImageOnTop_LeftAligned_AlphaKept()
    {
        var img = ImageStitch.Compose([Solid(2, 1, 255, 0, 0), Solid(1, 2, 0, 0, 255, 128)], StitchDirection.Vertical, out var err)!;
        Assert.Null(err);
        Assert.Equal((2, 3), (img.Width, img.Height));
        Assert.Equal((255, 0, 0, 255), Px(img, 1, 0));
        Assert.Equal((0, 0, 255, 128), Px(img, 0, 1));                                   // semi-transparent pixels are copied as they are
        Assert.Equal(0, Px(img, 1, 1).A);
    }

    [Fact]
    public void P05_OverTheSideLimit_ClearMessage_NoImage()
    {
        var img = ImageStitch.Compose([Solid(8193, 1, 1, 1, 1), Solid(8192, 1, 1, 1, 1)], StitchDirection.Horizontal, out var err);
        Assert.Null(img);
        Assert.Contains("16385 × 1", err);
        Assert.Contains("16384", err);
    }

    [Fact]
    public void P05_OverThePixelLimit_ClearMessage_NoImage()
    {
        var img = ImageStitch.Compose([Solid(10, 10, 1, 1, 1), Solid(10, 10, 1, 1, 1)], StitchDirection.Vertical, out var err, maxPixels: 150);
        Assert.Null(img);
        Assert.Contains("megapixel", err);
    }

    [Fact]
    public void P05_Stitch_SkipsTextClipsAndUndecodableImages_AndEncodesPng()
    {
        var dec = new FakeDecoder();
        var a = dec.Add(Solid(3, 2, 10, 20, 30));
        var b = dec.Add(Solid(4, 5, 40, 50, 60));
        var broken = PasteClip.Load([new ClipFormat(ClipTypes.Png, DibCodec.EncodePng(1, 1, [1, 2, 3, 4]))]);  // not known to the decoder
        var (payload, r) = PasteBuilder.BuildStitched([a, Clip("text"), broken, b], StitchDirection.Horizontal, dec.Decode);
        Assert.NotNull(payload);
        Assert.Null(r.Error);
        Assert.Equal((7, 5, 2), (r.Width, r.Height, r.Used));
        Assert.Equal(2, r.Skipped.Count);
        Assert.Equal((7, 5), ImageStitch.PixelSize(payload!.Image!));
        Assert.True(ImageSniff.IsPng(payload.Image!));
    }

    [Fact]
    public void P05_RawDibClips_AreStitchedToo()
    {
        var dec = new FakeDecoder();
        var dib = new byte[40 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 32);
        dib[40] = 0xFF; dib[43] = 0xFF;                                                   // BGRA: blue, opaque
        var raw = PasteClip.Load([new ClipFormat(ClipTypes.RawDib, dib)]);
        var (payload, r) = PasteBuilder.BuildStitched([dec.Add(Solid(1, 1, 255, 0, 0)), raw], StitchDirection.Vertical, dec.Decode);
        Assert.NotNull(payload);
        Assert.Equal((1, 2, 2), (r.Width, r.Height, r.Used));
    }

    [Fact]
    public void P05_NoImages_GivesAClearMessage()
    {
        var (payload, r) = PasteBuilder.BuildStitched([Clip("a"), Clip("b")], StitchDirection.Vertical, _ => null);
        Assert.Null(payload);
        Assert.Contains("image", r.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void P05_OversizedImage_IsSkippedFromItsHeader_WithoutDecoding()
    {
        var dec = new FakeDecoder();
        var huge = DibCodec.EncodePng(1, 1, [0, 0, 0, 255]);
        BinaryPrimitives.WriteInt32BigEndian(huge.AsSpan(16), 20000);                   // IHDR width (CRC no longer matches: never decoded)
        var (payload, r) = PasteBuilder.BuildStitched([PasteClip.Load([new ClipFormat(ClipTypes.Png, huge)]), dec.Add(Solid(2, 2, 1, 1, 1))],
            StitchDirection.Horizontal, dec.Decode);
        Assert.Equal(1, dec.Calls);
        Assert.NotNull(payload);
        Assert.Equal(1, r.Used);
        Assert.Contains(r.Skipped, s => s.Contains("20000"));
    }

    [Fact]
    public void P05_BigImages_AreStitched()
    {
        var dec = new FakeDecoder();
        var big = Solid(2048, 1536, 0, 128, 255, 200);
        var (payload, r) = PasteBuilder.BuildStitched([dec.Add(big), dec.Add(Solid(16, 16, 1, 2, 3))], StitchDirection.Horizontal, dec.Decode);
        Assert.NotNull(payload);
        Assert.Equal((2064, 1536), (r.Width, r.Height));
    }

    [Fact]
    public void P05_StitchedPaste_IsMarkedAsOwnWrite_AndConcealedForLockedClips()
    {
        var dec = new FakeDecoder();
        var locked = dec.Add(Solid(1, 1, 9, 9, 9));
        locked.Locked = true;
        var (payload, _) = PasteBuilder.BuildStitched([locked, dec.Add(Solid(1, 1, 1, 1, 1))], StitchDirection.Vertical, dec.Decode);
        Assert.True(payload!.Concealed);
        Assert.Equal("own write", FakeClipboard.FromPlan(payload).Read().IgnoreReason);
    }
}
