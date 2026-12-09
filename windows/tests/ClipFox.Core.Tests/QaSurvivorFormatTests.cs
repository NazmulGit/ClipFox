using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// Tests written by the independent QA pass CF-QA1c. They close mutants of rows F05, F15 and F16 (and one P04 cap check)
/// that survived the other committed tests: F05-b (SourceURL cleaning), F15-c (oversize-EMF note), F15-d (per-side render
/// scaling), F15-h (paste-back EMF header check), F16-e (16 MiB per-format cap), F16-j (no delayed-render retry for
/// custom formats) and F16-m (empty custom format dropped). Synthetic data only; in-memory FakeClipboard, no real
/// clipboard, no files, no network.
/// </summary>
public class FormatSurvivorTests
{
    [Fact]
    public void F05_WrapBytes_DropsSourceUrlWithLineBreak_NoHeaderInjection()
    {
        var bytes = CfHtml.WrapBytes("x", new CfHtmlContext("http://a.example/p\r\nEvil: 1", "", ""));
        var s = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("Evil:", s);
        Assert.DoesNotContain("SourceURL:", s);
    }

    [Fact]
    public void F15_StoredInvalidEmf_IsNotWrittenBackOnPaste()
    {
        var png = DibCodec.EncodePng(2, 2, new byte[16]);
        var stored = new[] { new ClipFormat(ClipTypes.Png, png), new ClipFormat(ClipTypes.Emf, new byte[200]) };
        var original = PasteBuilder.Build([PasteClip.Load(stored)], PasteFormat.Original, null, new PasteBuildOptions())!;
        var plan = ClipboardWritePlan.Build(original, new FakeClipboard().RegisterFormat, img => (img, null, null));
        Assert.DoesNotContain(plan, i => i.Format == ClipboardFormatIds.CF_ENHMETAFILE);
    }

    [Fact]
    public void F15_ThinHugeBounds_RenderSizeKeepsAspectWithinTheSideCap()
    {
        var size = Emf.RenderSize(Emf.Probe(ParityShellMetafileTests.SyntheticEmf(0, 0, 99_999, 9))!)!.Value;
        Assert.True(size.W <= Emf.MaxRenderDimension);
        Assert.True(size.W / (double)size.H > 5000, $"{size.W}x{size.H}");
    }

    [Fact]
    public void F16_CustomFormatOver16MiB_IsSkippedEvenWithNoClipCap()
    {
        var snap = new FakeClipboard().Text("t").Add("Big Synthetic", new byte[17 * 1024 * 1024]).Read(new ClipboardReadOptions { KeepAllFormats = true, MaxTotalBytes = 0 });
        Assert.Empty(snap.CustomFormats);
    }

    [Fact]
    public void F16_EmptyCustomFormat_IsNotKept()
    {
        var snap = new FakeClipboard().Text("t").Add("Empty Synthetic", new byte[0]).Read(new ClipboardReadOptions { KeepAllFormats = true });
        Assert.Empty(snap.CustomFormats);
    }

    [Fact]
    public void P04_RtfMerge_OverTheByteCap_ReturnsNull()
    {
        var rtf = Encoding.ASCII.GetBytes(@"{\rtf1\ansi " + new string('a', 200) + "}");
        var docs = new List<(byte[]? Rtf, string Plain)> { (rtf, "a"), (rtf, "b") };
        Assert.Null(RichMerge.Rtf(docs, "\t", maxBytes: 100));
        Assert.NotNull(RichMerge.Rtf(docs, "\t", maxBytes: 100000));
    }

    /// <summary>Wraps a FakeClipboard and records the retry flag of every ReadBytes call.</summary>
    private sealed class RetrySpy : IClipboardSource
    {
        private readonly FakeClipboard _in;
        public readonly List<(uint Id, bool Retry)> Calls = new();
        public RetrySpy(FakeClipboard inner) { _in = inner; }
        public uint Sequence => _in.Sequence;
        public IntPtr Owner => _in.Owner;
        public IEnumerable<uint> EnumFormats() => _in.EnumFormats();
        public uint RegisterFormat(string name) => _in.RegisterFormat(name);
        public byte[]? ReadBytes(uint format, long cap, bool retry, out bool oversize) { Calls.Add((format, retry)); return _in.ReadBytes(format, cap, retry, out oversize); }
        public ImageCandidate? ReadBitmap(long cap, ClipboardSnapshot snap, Action<string>? note) => _in.ReadBitmap(cap, snap, note);
        public string? FormatName(uint format) => _in.FormatName(format);
    }

    [Fact]
    public void F16_CustomFormatReads_NeverRequestDelayedRenderRetry()
    {
        var spy = new RetrySpy(new FakeClipboard().Text("t").Add("Synthetic Designer Object", new byte[] { 1, 2, 3 }));
        var snap = ClipboardSnapshotReader.ReadOpen(spy, new ClipboardReadOptions { KeepAllFormats = true });
        Assert.Single(snap.CustomFormats);
        var id = spy.RegisterFormat("Synthetic Designer Object");
        Assert.All(spy.Calls.Where(c => c.Id == id), c => Assert.False(c.Retry));
        Assert.Contains(spy.Calls, c => c.Id == id);
    }

    [Fact]
    public void F15_OversizeEmf_ReportsAMetafileLimitNote()
    {
        var emf = ParityShellMetafileTests.SyntheticEmf(0, 0, 9, 4);
        var notes = new List<string>();
        var snap = new FakeClipboard { EnhMetafileBits = emf }.Handle(ClipboardFormatIds.CF_METAFILEPICT)
            .Read(new ClipboardReadOptions { MaxTotalBytes = emf.Length - 1, Note = notes.Add });
        Assert.Contains(notes, n => n.Contains("metafile limit"));
    }
}
