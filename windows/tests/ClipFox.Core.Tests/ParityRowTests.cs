using System.Text;
using ClipFox.Core;
using ClipFox.Core.AccountSync;

namespace ClipFox.Core.Tests;

/// CF-D02B goal 5: named Core tests for parity rows the final matrix listed as "not independently established".
/// Each test covers only the Core part of its row; the App / Win32 part (WIC decode, the monitor's one-line NoCloud call,
/// the paste hotkey, the Properties dialog) is compiled but not executed on this host (see ROW_DISPOSITIONS.md).
/// Synthetic in-memory clipboard and stores only.
public class ParityRowTests
{
    // A minimal JFIF stream: SOI, APP0 "JFIF", EOI. Not decodable as a picture; enough for the capture path.
    private static readonly byte[] SyntheticJpeg =
        [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9];

    /// The App's last-resort rule (ImageCapture: no decoder could read the JPEG -> keep its raw bytes), as a fake decoder:
    /// the WIC decode itself is App code.
    private static ImageDecodeResult RawJpegDecoder(IReadOnlyList<ImageCandidate> c)
    {
        var jpeg = c.First(x => x.Kind == ImageKind.Jpeg);
        return new ImageDecodeResult(new ClipFormat(ClipTypes.Jpeg, jpeg.Data), null, "raw " + jpeg.Source, true, []);
    }

    // ---- F09: JFIF / image/jpeg

    [Theory]
    [InlineData("JFIF")]
    [InlineData("image/jpeg")]
    public void F09_JpegOnlyCopy_IsCaptured_AndStoredAsJpeg(string name)
    {
        var cb = new FakeClipboard().Add(name, SyntheticJpeg);
        var snap = cb.Read();
        var candidate = Assert.Single(snap.Images);
        Assert.Equal(ImageKind.Jpeg, candidate.Kind);
        Assert.Equal(name, candidate.Source);
        Assert.Equal(SyntheticJpeg, candidate.Data);
        var built = SnapshotConvert.Convert(snap, 500, RawJpegDecoder);
        var f = Assert.Single(built.Formats);
        Assert.Equal(ClipTypes.Jpeg, f.Type);
        Assert.Equal(SyntheticJpeg, f.Data);
        Assert.Equal("Image", built.Description);

        using var store = ClipStore.InMemory();
        var id = store.AddClip(built.Formats, built.Description, "SYNTHETIC.exe").Id;
        Assert.Equal(SyntheticJpeg, store.Data(id, ClipTypes.Jpeg));
    }

    [Fact]
    public void F09_PngNextToJpeg_WinsAndTheJpegIsNotRead()
    {
        var png = DibCodec.EncodePng(1, 1, [1, 2, 3, 255]);
        var cb = new FakeClipboard().Add("JFIF", SyntheticJpeg).Add("PNG", png);
        var snap = cb.Read();
        var candidate = Assert.Single(snap.Images);
        Assert.Equal(ImageKind.Png, candidate.Kind);
        Assert.DoesNotContain(cb.RegisterFormat("JFIF"), cb.Reads);   // a complete PNG stops the chain before JPEG
    }

    [Fact]
    public void F09_JpegIsPreferredOverGifAndTiff_AndIsNotTakenFromAFakeSignature()
    {
        var cb = new FakeClipboard().Add("GIF", "GIF89a\u0001\0\u0001\0"u8.ToArray()).Add("JFIF", SyntheticJpeg);
        var snap = cb.Read();
        Assert.Equal(ImageKind.Jpeg, snap.Images[0].Kind);
        Assert.DoesNotContain(cb.RegisterFormat("GIF"), cb.Reads);   // JPEG with a real SOI is "certain"

        var notJpeg = new FakeClipboard().Add("JFIF", "SYNTHETIC-NOT-A-JPEG"u8.ToArray()).Add("GIF", "GIF89a\u0001\0\u0001\0"u8.ToArray()).Read();
        Assert.Equal([ImageKind.Jpeg, ImageKind.Encoded], notJpeg.Images.Select(i => i.Kind));   // the GIF is still read as a fallback
    }

    // ---- C04: CanUploadToCloudClipboard = 0

    [Fact]
    public void C04_NoCloudCopy_IsStored_FlaggedNoCloud_AndAccountSyncNeverSendsIt()
    {
        var snap = new FakeClipboard().Text("SYNTHETIC-NO-CLOUD").Dword(ClipboardFormatIds.CanUploadToCloud, 0).Read();
        Assert.True(snap.NoCloud);
        var built = SnapshotConvert.Convert(snap, 500, null);
        Assert.Equal("SYNTHETIC-NO-CLOUD", built.Text);
        Assert.DoesNotContain(built.Formats, f => f.Type.Contains("CanUpload", StringComparison.OrdinalIgnoreCase));   // the marker itself is not stored

        using var store = ClipStore.InMemory();
        var id = store.AddClip(built.Formats, built.Description, "SYNTHETIC.exe").Id;
        if (snap.NoCloud) store.SetNoCloud(id, true);   // same one-line step as the App's ClipboardMonitor after AddClip
        Assert.True(store.SyncMeta(id)!.NoCloud);

        var settings = new AccountSyncSettings();
        foreach (var manual in new[] { false, true })
        {
            var d = OutboundFilter.Evaluate(store, id, settings, manual, confirmSensitive: true);
            Assert.False(d.Allowed);
            Assert.Equal(FilterCodes.HardNoCloud, d.Code);
            Assert.True(d.IsHardExclusion);
        }
    }

    [Fact]
    public void C04_CopyWithoutTheMarker_OrWithValueOne_IsNotFlagged()
    {
        foreach (var cb in new[] { new FakeClipboard().Text("SYNTHETIC-A"), new FakeClipboard().Text("SYNTHETIC-B").Dword(ClipboardFormatIds.CanUploadToCloud, 1) })
        {
            var snap = cb.Read();
            Assert.False(snap.NoCloud);
            using var store = ClipStore.InMemory();
            var built = SnapshotConvert.Convert(snap, 500, null);
            var id = store.AddClip(built.Formats, built.Description, "SYNTHETIC.exe").Id;
            Assert.False(store.SyncMeta(id)?.NoCloud ?? false);
            Assert.NotEqual(FilterCodes.HardNoCloud, OutboundFilter.Evaluate(store, id, new AccountSyncSettings(), manual: true, confirmSensitive: true).Code);
        }
    }

    // ---- P02: plain-text paste and the per-app plain-text list

    private static PasteClip RichClip() => PasteClip.Load(
    [
        new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes("SYNTHETIC plain")),
        new ClipFormat(ClipTypes.Rtf, Encoding.ASCII.GetBytes(@"{\rtf1 SYNTHETIC \b bold\b0}")),
        new ClipFormat(ClipTypes.Html, Encoding.UTF8.GetBytes("<b>SYNTHETIC</b>")),
        new ClipFormat(ClipTypes.Png, DibCodec.EncodePng(1, 1, [1, 2, 3, 255])),
    ]);

    [Fact]
    public void P02_PlainTextPaste_CarriesOnlyText()
    {
        var p = PasteBuilder.Build([RichClip()], PasteFormat.PlainText, null, new PasteBuildOptions())!;
        Assert.Equal("SYNTHETIC plain", p.Text);
        Assert.Null(p.Rtf);
        Assert.Null(p.HtmlFragment);
        Assert.Null(p.Image);
        Assert.Null(p.Files);
        Assert.Null(p.CustomFormats);
        var original = PasteBuilder.Build([RichClip()], PasteFormat.Original, null, new PasteBuildOptions())!;
        Assert.NotNull(original.Rtf);   // control: Original keeps the rich formats
    }

    [Fact]
    public void P02_PlainTextPaste_OfAnHtmlOnlyClip_DerivesText()
    {
        var clip = PasteClip.Load([new ClipFormat(ClipTypes.Html, Encoding.UTF8.GetBytes("<p>SYNTHETIC <b>html</b></p>"))]);
        var p = PasteBuilder.Build([clip], PasteFormat.PlainText, null, new PasteBuildOptions())!;
        Assert.Contains("SYNTHETIC", p.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", p.Text, StringComparison.Ordinal);
        Assert.Null(p.HtmlFragment);
    }

    [Theory]
    [InlineData("cmd.exe; WindowsTerminal.exe", "cmd.exe", "", true)]
    [InlineData("cmd", "cmd.exe", "", true)]                    // without the extension
    [InlineData("cmd.exe", "cmd", "", true)]                    // the list has it, the process name doesn't
    [InlineData("*putty*", "putty64.exe", "", true)]
    [InlineData("SYNTHETIC Terminal", "x.exe", "SYNTHETIC Terminal", true)]   // display name
    [InlineData("notepad.exe", "cmd.exe", "Command Prompt", false)]
    [InlineData("", "cmd.exe", "", false)]
    [InlineData(" ; ", "cmd.exe", "", false)]
    public void P02_PerAppPlainTextList_Matches(string list, string process, string app, bool expected)
    {
        Assert.Equal(expected, PasteFormats.AppMatches(list, process, app));
    }

    [Fact]
    public void P02_LockedClip_PlainTextPaste_StaysConcealed()
    {
        var clip = PasteClip.Load([new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes("SYNTHETIC secret"))], locked: true);
        Assert.True(PasteBuilder.Build([clip], PasteFormat.PlainText, null, new PasteBuildOptions())!.Concealed);
    }

    // ---- U04: formats list + delete one format (store part; the Properties dialog is App UI)

    [Fact]
    public void U04_FormatsAreListedWithIds_AndOneCanBeDeleted()
    {
        using var store = ClipStore.InMemory();
        var id = store.AddClip(
        [
            new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes("SYNTHETIC-U04")),
            new ClipFormat(ClipTypes.Rtf, Encoding.ASCII.GetBytes(@"{\rtf1 SYNTHETIC-U04}")),
            new ClipFormat(ClipTypes.Html, Encoding.UTF8.GetBytes("<i>SYNTHETIC-U04</i>")),
        ], "SYNTHETIC-U04", "SYNTHETIC.exe").Id;
        var formats = store.Formats(id);
        Assert.Equal([ClipTypes.PlainText, ClipTypes.Rtf, ClipTypes.Html], formats.Select(f => f.Type));
        Assert.All(formats, f => Assert.True(f.Id > 0));
        Assert.Equal(formats.Select(f => (f.Type, f.Data.Length)), store.FormatTypes(id).Select(t => (t.Type, t.Size)));
        var crcBefore = store.Clip(id)!.Crc;

        store.DeleteFormat(formats.Single(f => f.Type == ClipTypes.Rtf).Id);
        Assert.Equal([ClipTypes.PlainText, ClipTypes.Html], store.Formats(id).Select(f => f.Type));
        Assert.Equal(Encoding.UTF8.GetBytes("SYNTHETIC-U04"), store.Data(id, ClipTypes.PlainText));
        Assert.NotEqual(crcBefore, store.Clip(id)!.Crc);   // the CRC follows the remaining formats

        store.DeleteFormat(999_999);   // unknown id: nothing happens
        Assert.Equal(2, store.Formats(id).Count);
    }

    [Fact]
    public void U04_LockedClip_FormatsCantBeDeletedWhileTheVaultIsLocked()
    {
        using var store = ClipStore.InMemory();
        var id = store.AddClip(
        [
            new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes("SYNTHETIC-LOCKED")),
            new ClipFormat(ClipTypes.Html, Encoding.UTF8.GetBytes("<i>SYNTHETIC-LOCKED</i>")),
        ], "SYNTHETIC-LOCKED", "SYNTHETIC.exe").Id;
        var formatIds = store.Formats(id).Select(f => f.Id).ToList();
        var key = VaultCrypto.NewKey();
        store.Lock([id], key);
        store.VaultKey = null;
        store.DeleteFormat(formatIds[1]);
        store.VaultKey = key;
        Assert.Equal(2, store.Formats(id).Count);
    }
}
