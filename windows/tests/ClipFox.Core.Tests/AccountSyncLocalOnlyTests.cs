using System.Text;
using ClipFox.Core.AccountSync;

namespace ClipFox.Core.Tests;

/// Integration (P0 + P1): Windows-only custom formats ("com.clipfox.win.*") and capture metadata ("com.clipfox.winmeta.*")
/// stay on this PC. Folder sync (.dmsync) already drops them (SyncEngine.Includes); account sync must drop them too, in
/// automatic and manual sends. In-process fakes only, synthetic data only.
public class AccountSyncLocalOnlyTests : AccountSyncTestBase
{
    private static readonly string CustomType = ClipTypes.WinFormatPrefix + "CF-SYNTH-FORMAT";

    private static List<ClipFormat> WithLocalOnly(string text) =>
    [
        new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(text)),
        new ClipFormat(CustomType, Encoding.UTF8.GetBytes("CF-SYNTH-CUSTOM-BYTES")),
        new ClipFormat(ClipTypes.HtmlContext, Encoding.UTF8.GetBytes("{\"sourceUrl\":\"https://example.com/cf/0900\"}")),
        new ClipFormat(ClipTypes.DropEffect, [2, 0, 0, 0]),
    ];

    [Fact]
    public void Filter_DropsLocalOnlyFormats_KeepsTheRest()
    {
        var hub = NewHub();
        var (win, _, _) = AliceAsync(hub, "alice-mac").GetAwaiter().GetResult();
        var id = win.Store.AddClip(WithLocalOnly(Synth.Text(900)), Synth.Text(900), "notepad.exe").Id;
        var onlyLocal = win.Store.AddClip([new ClipFormat(CustomType, [1, 2, 3])], Synth.Text(901), "notepad.exe").Id;

        foreach (var manual in new[] { false, true })
        {
            var d = OutboundFilter.Evaluate(win.Store, id, win.Settings, manual, confirmSensitive: true);
            Assert.True(d.Allowed, d.Code);
            Assert.DoesNotContain(d.Formats, f => ClipTypes.IsLocalOnly(f.Type));
            Assert.Contains(d.Formats, f => f.Type == ClipTypes.PlainText);

            var o = OutboundFilter.Evaluate(win.Store, onlyLocal, win.Settings, manual, confirmSensitive: true);
            Assert.False(o.Allowed);
            Assert.Empty(o.Formats);
        }
    }

    [Fact]
    public async Task EndToEnd_LocalOnlyFormatsNeverReachTheOtherDevice()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        var id = win.Store.AddClip(WithLocalOnly(Synth.Text(902)), Synth.Text(902), "notepad.exe").Id;
        win.Store.AddClip([new ClipFormat(CustomType, [4, 5, 6])], Synth.Text(903), "notepad.exe");
        for (var i = 0; i < 3; i++) await hub.RoundAsync();

        Assert.True(Has(mac, Synth.Text(902)));
        Assert.False(Has(mac, Synth.Text(903)));
        var macId = mac.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == Synth.Text(902)).Id;
        Assert.DoesNotContain(mac.Store.Formats(macId), f => ClipTypes.IsLocalOnly(f.Type));
        Assert.DoesNotContain(mac.Engine.Log.Lines, l => l.Contains("HASH_MISMATCH", StringComparison.Ordinal));
        Assert.Contains(win.Store.Formats(id), f => f.Type == CustomType);   // still kept on this PC
    }
}

/// Integration (P0 + P1): P0 moved the clipboard read into Core (ClipboardSnapshotReader); P1's NoCloud flag
/// ("CanUploadToCloudClipboard" = 0) is read there. Recorded as usual, only marked; synthetic in-memory clipboard.
public class ClipboardNoCloudReadTests
{
    [Fact]
    public void CanUploadToCloudClipboardZero_IsRecorded_AndMarkedNoCloud()
    {
        var zero = new FakeClipboard().Text("t").Dword(ClipboardFormatIds.CanUploadToCloud, 0).Read();
        Assert.True(zero.NoCloud);
        Assert.Null(zero.IgnoreReason);
        Assert.Equal("t", zero.Text);
        var one = new FakeClipboard().Text("t").Dword(ClipboardFormatIds.CanUploadToCloud, 1).Read();
        Assert.False(one.NoCloud);
        Assert.False(new FakeClipboard().Text("t").Read().NoCloud);
    }
}
