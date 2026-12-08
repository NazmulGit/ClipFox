using System.Text;
using System.Text.Json;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// CF-I0 parity rows F16 (custom / registered formats with the opt-in "Keep all formats") and P01 (Original paste writes
/// them back under their registered names), plus the local-only rule: com.clipfox.win.* / com.clipfox.winmeta.* types are
/// never synced, and sync output for clips without them is byte-identical. Synthetic formats only.
/// </summary>
public class ParityCustomFormatTests
{
    private const string Designer = "Synthetic Designer Object";
    private static readonly byte[] DesignerBytes = [0x00, 0x01, 0xFE, 0xFF, (byte)'d', 0x00];

    private static ClipboardReadOptions KeepAll(Action<string>? note = null, long max = 0, params string[] excluded) =>
        new() { KeepAllFormats = true, ExcludedFormats = excluded, Note = note, MaxTotalBytes = max };

    // ---------------------------------------------------------------- capture

    [Fact]
    public void F16_Default_CustomFormatsAreNotKept()
    {
        Assert.False(new AppSettings().KeepAllFormats);
        var cb = new FakeClipboard().Text("t").Add(Designer, DesignerBytes);
        var snap = cb.Read();
        Assert.Empty(snap.CustomFormats);
        Assert.DoesNotContain(cb.RegisterFormat(Designer), cb.Reads);
        Assert.Equal(0, cb.FormatNameCalls);
    }

    [Fact]
    public void F16_KeepAllFormats_StoresTheBytesUnderANamespacedType()
    {
        var snap = new FakeClipboard().Text("t").Add(Designer, DesignerBytes).Read(KeepAll());
        var built = SnapshotConvert.Convert(snap, 500, null);
        Assert.Equal([ClipTypes.PlainText, "com.clipfox.win.Synthetic_0020Designer_0020Object"], built.Formats.Select(f => f.Type));
        Assert.Equal(DesignerBytes, built.Formats[1].Data);
        Assert.True(ClipTypes.IsLocalOnly(built.Formats[1].Type));
    }

    [Fact]
    public void F16_CustomOnlyCopy_IsRecorded()
    {
        var snap = new FakeClipboard().Add(Designer, DesignerBytes).Read(KeepAll());
        var built = SnapshotConvert.Convert(snap, 500, null);
        Assert.Single(built.Formats);
        Assert.Equal("Windows Format: " + Designer, built.Description);
    }

    [Theory]
    [InlineData("Synthetic Designer Object")]
    [InlineData("under_score/slash:colon")]
    [InlineData("日本語 フォーマット")]
    [InlineData("emoji 🦊 + RTL עברית + combining é")]
    [InlineData("image/svg+xml")]
    public void F16_TypeNames_AreReversible_AndUseOnlySafeCharacters(string name)
    {
        var type = WinFormats.TypeFor(name)!;
        Assert.StartsWith(ClipTypes.WinFormatPrefix, type);
        Assert.True(type.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'), type);
        Assert.Equal(name, WinFormats.NameFromType(type));
    }

    [Theory]
    [InlineData("com.clipfox.win.")]
    [InlineData("com.clipfox.win.bad_zz")]
    [InlineData("com.clipfox.win.trunc_00")]
    [InlineData("public.rtf")]
    public void F16_InvalidTypeNames_DoNotDecode(string type) => Assert.Null(WinFormats.NameFromType(type));

    [Theory]
    [InlineData("ClipFoxInternal")]
    [InlineData("ExcludeClipboardContentFromMonitorProcessing")]
    [InlineData("CanIncludeInClipboardHistory")]
    [InlineData("Clipboard Viewer Ignore")]
    [InlineData("Ditto Something")]
    [InlineData("KeePass Synthetic Marker")]
    [InlineData("Synthetic Password Field")]
    [InlineData("org.nspasteboard.ConcealedType")]
    [InlineData("Ole Private Data")]
    [InlineData("DataObject")]
    [InlineData("Shell IDList Array")]
    [InlineData("Paste Succeeded")]
    [InlineData("FileNameW")]
    public void F16_HardExclusions_AreNeverKept(string name)
    {
        Assert.NotNull(WinFormats.Exclusion(name, null));
        var notes = new List<string>();
        var snap = new FakeClipboard().Text("t").Add(name, [1, 2, 3]).Read(KeepAll(notes.Add));
        if (snap.IgnoreReason is null) Assert.Empty(snap.CustomFormats);
    }

    [Fact]
    public void F16_UserExcludedFormats_WithWildcards_AreNotKept()
    {
        var notes = new List<string>();
        var snap = new FakeClipboard().Text("t").Add("Acme Secret Blob", [1]).Add("acme preview", [2]).Add(Designer, DesignerBytes)
            .Read(KeepAll(notes.Add, 0, "acme*", "Other"));
        Assert.Equal([Designer], snap.CustomFormats.Select(c => c.Name));
        Assert.Contains(notes, n => n.Contains("excluded formats list"));
        var s = new AppSettings { ExcludedFormats = " acme* ;\nOther;; " };
        Assert.Equal(["acme*", "Other"], s.ExcludedFormatList);
    }

    [Fact]
    public void F16_FormatsClipFoxAlreadyReads_AreNotDuplicated()
    {
        var snap = new FakeClipboard().Text("t")
            .Add(ClipboardFormatIds.Rtf, Encoding.ASCII.GetBytes(@"{\rtf1 t}"))
            .Add(ClipboardFormatIds.Html, CfHtml.WrapBytes("t"))
            .Add(ClipboardFormatIds.PreferredDropEffect, [1, 0, 0, 0])
            .Add(ClipboardFormatIds.RtfNoObjects, Encoding.ASCII.GetBytes(@"{\rtf1 t}"))
            .Read(KeepAll());
        Assert.Empty(snap.CustomFormats);
    }

    [Fact]
    public void F16_StandardHGlobalFormat_IsKept_AndWrittenBackWithItsId()
    {
        var snap = new FakeClipboard().Add(11u /* CF_RIFF */, [(byte)'R', (byte)'I', (byte)'F', (byte)'F']).Read(KeepAll());
        var built = SnapshotConvert.Convert(snap, 500, null);
        Assert.Equal(["com.clipfox.win.CF_005FRIFF"], built.Formats.Select(f => f.Type));   // "_" is the escape character
        Assert.Equal("CF_RIFF", WinFormats.NameFromType(built.Formats[0].Type));
        var payload = PasteBuilder.Build([PasteClip.Load(built.Formats)], PasteFormat.Original, null, new PasteBuildOptions())!;
        var plan = ClipboardWritePlan.Build(payload, new FakeClipboard().RegisterFormat, null);
        Assert.Contains(plan, i => i.Format == 11u && i.Data.Length == 4);
    }

    [Theory]
    [InlineData(0x0080u)] // CF_OWNERDISPLAY
    [InlineData(0x0081u)] // CF_DSPTEXT
    [InlineData(0x0200u)] // CF_PRIVATEFIRST
    [InlineData(0x0300u)] // CF_GDIOBJFIRST
    [InlineData(0x0002u)] // CF_BITMAP
    public void F16_NonHGlobalHandles_AreNeverRead(uint id)
    {
        var cb = new FakeClipboard().Text("t").Add(id, [1, 2, 3]);
        var snap = cb.Read(KeepAll());
        Assert.Empty(snap.CustomFormats);
        Assert.DoesNotContain(id, cb.Reads);
    }

    [Fact]
    public void F16_DelayedRenderedCustomFormat_IsSkipped_WithoutRetry()
    {
        var cb = new FakeClipboard().Text("t").Add(Designer, null);
        var snap = cb.Read(KeepAll());
        Assert.Empty(snap.CustomFormats);
        Assert.Single(cb.Reads, r => r == cb.RegisterFormat(Designer));
        Assert.Null(snap.IncompleteReason(true));
    }

    [Fact]
    public void F16_PerFormatCap_SkipsOnlyThatFormat()
    {
        var notes = new List<string>();
        var snap = new FakeClipboard().Text("t").Add("Big Synthetic", new byte[5000]).Add(Designer, DesignerBytes).Read(KeepAll(notes.Add, max: 1000));
        Assert.Equal([Designer], snap.CustomFormats.Select(c => c.Name));
        Assert.False(snap.SkippedOversize);
        Assert.Contains(notes, n => n.StartsWith("Big Synthetic: larger than"));
    }

    [Fact]
    public void F16_TotalAndCountCaps()
    {
        var mib12 = new byte[12 * 1024 * 1024];
        var big = new FakeClipboard().Add("Synthetic A", mib12).Add("Synthetic B", mib12).Add("Synthetic C", mib12).Read(KeepAll());
        Assert.Equal(["Synthetic A", "Synthetic B"], big.CustomFormats.Select(c => c.Name));
        Assert.True(big.CustomFormats.Sum(c => (long)c.Data.Length) <= WinFormats.MaxCustomTotalBytes);

        var many = new FakeClipboard();
        for (int i = 0; i < 40; i++) many.Add($"Synthetic {i:D2}", [(byte)i]);
        Assert.Equal(WinFormats.MaxCustomFormats, many.Read(KeepAll()).CustomFormats.Count);
    }

    // ---------------------------------------------------------------- P01 paste back

    [Fact]
    public void P01_OriginalPaste_WritesCustomFormatsUnderTheirRegisteredNames()
    {
        var src = new FakeClipboard().Text("t").Add(Designer, DesignerBytes).Add("日本語 フォーマット", [9, 8, 7]);
        var built = SnapshotConvert.Convert(src.Read(KeepAll()), 500, null);
        var target = new FakeClipboard();
        var payload = PasteBuilder.Build([PasteClip.Load(built.Formats)], PasteFormat.Original, null, new PasteBuildOptions())!;
        var plan = ClipboardWritePlan.Build(payload, target.RegisterFormat, null);
        Assert.Equal(DesignerBytes, plan.Single(i => i.Format == target.RegisterFormat(Designer)).Data);
        Assert.Equal([9, 8, 7], plan.Single(i => i.Format == target.RegisterFormat("日本語 フォーマット")).Data);
        Assert.Equal(ClipboardFormatIds.InternalMarker, plan[^1].Name);

        foreach (var f in new[] { PasteFormat.PlainText, PasteFormat.RichText, PasteFormat.Markdown })
            Assert.Null(PasteBuilder.Build([PasteClip.Load(built.Formats)], f, null, new PasteBuildOptions())!.CustomFormats);
    }

    [Fact]
    public void P01_ForgedStoredTypeForAMarker_IsNeverWritten()
    {
        var stored = new[]
        {
            TestUtil.Text("t"),
            new ClipFormat(WinFormats.TypeFor("ExcludeClipboardContentFromMonitorProcessing")!, [1, 0, 0, 0]),
            new ClipFormat(WinFormats.TypeFor("Ditto Something")!, [1]),
        };
        var payload = PasteBuilder.Build([PasteClip.Load(stored)], PasteFormat.Original, null, new PasteBuildOptions())!;
        var plan = ClipboardWritePlan.Build(payload, new FakeClipboard().RegisterFormat, null);
        Assert.DoesNotContain(plan, i => i.Name.StartsWith("Ditto") || i.Name == ClipboardFormatIds.ExcludeFromMonitor);
    }

    [Fact]
    public void P01_OwnPasteOfCustomFormats_IsNotRecaptured()
    {
        var built = SnapshotConvert.Convert(new FakeClipboard().Text("t").Add(Designer, DesignerBytes).Read(KeepAll()), 500, null);
        var payload = PasteBuilder.Build([PasteClip.Load(built.Formats)], PasteFormat.Original, null, new PasteBuildOptions())!;
        var again = FakeClipboard.FromPlan(payload).Read(KeepAll());
        Assert.Equal("own write", again.IgnoreReason);
        Assert.Empty(again.CustomFormats);
    }

    // ---------------------------------------------------------------- sync / export: local-only

    private static SyncEngine Engine(ClipStore store) =>
        new(store, new SyncOptions { DeviceId = "0F0E0D0C-0B0A-0908-0706-050403020100", DeviceName = "Test", Iterations = 1000 });

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void F16_Sync_NeverCarriesLocalOnlyTypes()
    {
        using var store = ClipStore.InMemory();
        store.AddClip([TestUtil.Text("with extras"), new ClipFormat(WinFormats.TypeFor(Designer)!, DesignerBytes),
            new ClipFormat(ClipTypes.HtmlContext, new CfHtmlContext("https://x.test/", "", "").Serialize()),
            new ClipFormat(ClipTypes.Emf, ParityShellMetafileTests.SyntheticEmf(0, 0, 1, 1)),
            new ClipFormat(ClipTypes.VirtualFileCachePrefix + "abc", [1])], "with extras", "test");
        store.AddClip([new ClipFormat(WinFormats.TypeFor(Designer)!, DesignerBytes)], "custom only", "test");
        var snap = Engine(store).MakeSnapshot(Now);
        var clip = Assert.Single(snap.Clips);
        Assert.Equal([ClipTypes.PlainText], clip.Formats.Select(f => f.Type));
    }

    [Fact]
    public void F16_Sync_IsByteIdenticalForClipsWithoutLocalOnlyTypes()
    {
        using var store = ClipStore.InMemory();
        TestUtil.Add(store, "alpha");
        store.AddClip([TestUtil.Text("beta"), new ClipFormat(ClipTypes.Html, Encoding.UTF8.GetBytes("<b>beta</b>"))], "beta", "test");
        var before = JsonSerializer.Serialize(Engine(store).MakeSnapshot(Now));
        store.AddClip([new ClipFormat(WinFormats.TypeFor(Designer)!, DesignerBytes)], "custom only", "test");
        store.AddClip([new ClipFormat(ClipTypes.DropEffect, [2, 0, 0, 0])], "flag only", "test");
        var after = JsonSerializer.Serialize(Engine(store).MakeSnapshot(Now));
        Assert.Equal(before, after);
    }

    [Fact]
    public void F16_SyncMerge_DropsLocalOnlyTypesFromOtherDevices()
    {
        using var a = ClipStore.InMemory();
        a.AddClip([TestUtil.Text("remote")], "remote", "test");
        var snap = Engine(a).MakeSnapshot(Now);
        snap.Clips[0].Formats.Add(new SyncFormat(WinFormats.TypeFor(Designer)!, DesignerBytes));
        snap.Clips[0].Formats.Add(new SyncFormat(ClipTypes.Emf, [1, 2, 3]));
        using var b = ClipStore.InMemory();
        var merged = new SyncEngine(b, new SyncOptions { DeviceId = Guid.NewGuid().ToString(), Iterations = 1000 }).Merge(snap, now: Now);
        Assert.Equal(1, merged.Imported);
        var id = b.Clips(new ClipFilter()).Single().Id;
        Assert.Equal([ClipTypes.PlainText], b.Formats(id).Select(f => f.Type));
    }

    // ---------------------------------------------------------------- settings

    [Fact]
    public void Settings_NewCaptureOptions_DefaultOff_RoundTrip_AndOldFilesLoad()
    {
        var d = new AppSettings();
        Assert.False(d.KeepAllFormats);
        Assert.False(d.CaptureVirtualFiles);
        Assert.False(d.CopyFileContents);
        Assert.Equal("", d.ExcludedFormats);

        var dir = FakeClipboard.NewTestDir();
        try
        {
            // A 2.0.2-style settings.json (none of the new keys) loads with the defaults.
            var old = Path.Combine(dir, "old.json");
            File.WriteAllText(old, """{ "connectedToClipboard": true, "maxEntries": 321, "multiPasteSeparator": "[LF]", "futureKey": { "x": 1 } }""");
            var s = AppSettings.Load(old);
            Assert.Equal(321, s.MaxEntries);
            Assert.False(s.KeepAllFormats || s.CaptureVirtualFiles || s.CopyFileContents);

            s.KeepAllFormats = true; s.CaptureVirtualFiles = true; s.CopyFileContents = true; s.ExcludedFormats = "acme*; Other";
            s.Save();
            var json = File.ReadAllText(old);
            Assert.Contains("\"keepAllFormats\": true", json);
            Assert.Contains("\"futureKey\"", json);                       // unknown keys preserved
            Assert.DoesNotContain("excludedFormatList", json);
            var back = AppSettings.Load(old);
            Assert.True(back.KeepAllFormats && back.CaptureVirtualFiles && back.CopyFileContents);
            Assert.Equal("acme*; Other", back.ExcludedFormats);
        }
        finally { Directory.Delete(dir, true); }
    }
}
