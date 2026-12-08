using System.Text;
using ClipFox.Core;
using ClipFox.Core.AccountSync;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// History import of custom / registered and other standard clipboard formats (CF-D02). Opt-in (off by default); when
/// on, the live "Keep all formats" rules apply (exclusions, caps) and the formats stay local-only. Synthetic data only.
public class HistoryImportCustomFormatTests : HistoryImportTestBase
{
    internal const string Designer = "SYNTHETIC Designer Object";
    internal static readonly byte[] DesignerBytes = Encoding.UTF8.GetBytes("SYNTHETIC-DESIGNER-BYTES");

    private static ImportOptions On(int maxFormats = 32) => new() { KeepCustomFormats = true, MaxFormatsPerClip = maxFormats };

    private (ImportSummary S, ClipStore Store) Run(Action<SourceFixture> build, ImportOptions o, string? dir = null)
    {
        using var f = new SourceFixture(dir ?? Dir);
        build(f);
        f.Dispose();
        var store = ClipStore.InMemory();
        return (HistoryImport.ImportDetailed(f.Path, store, o), store);
    }

    private static void TextAndCustom(SourceFixture f, string text = "SYNTHETIC-WITH-CUSTOM")
    {
        var id = f.Row(text);
        f.Data(id, "CF_UNICODETEXT", Utf16(text));
        f.Data(id, Designer, DesignerBytes);
    }

    [Fact]
    public void CustomFormats_AreOffByDefault_AndCounted()
    {
        var (s, store) = Run(f =>
        {
            TextAndCustom(f);
            var only = f.Row("SYNTHETIC-CUSTOM-ONLY");
            f.Data(only, Designer, DesignerBytes);
        }, new ImportOptions());
        using (store)
        {
            Assert.False(new ImportOptions().KeepCustomFormats);
            Assert.Equal(1, s.ClipsImported);
            Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.CustomFormatDisabled]);
            Assert.Equal(2, s.FormatsSkippedByReason[ImportSkipReasons.CustomFormatDisabled]);
            Assert.DoesNotContain(store.TypesWithPrefix(ClipTypes.WinFormatPrefix), _ => true);
            Assert.DoesNotContain(Designer, s.ToUserMessage());
        }
    }

    [Fact]
    public void CustomFormats_WhenOn_AreStoredByteForByte_AsLocalOnlyTypes()
    {
        var (s, store) = Run(f =>
        {
            TextAndCustom(f);
            var only = f.Row("");
            f.Data(only, Designer, DesignerBytes);
        }, On());
        using (store)
        {
            Assert.Equal(2, s.ClipsImported);
            var type = WinFormats.TypeFor(Designer)!;
            Assert.Equal("com.clipfox.win.SYNTHETIC_0020Designer_0020Object", type);
            Assert.True(ClipTypes.IsLocalOnly(type));
            var all = store.Clips(new ClipFilter { Limit = 0 });
            var both = all.Single(c => c.Text == "SYNTHETIC-WITH-CUSTOM");
            Assert.Equal([ClipTypes.PlainText, type], store.Formats(both.Id).Select(x => x.Type));
            Assert.Equal(DesignerBytes, store.Data(both.Id, type));
            var only = all.Single(c => c.Id != both.Id);
            Assert.Equal("Windows Format: " + Designer, only.Text);
            Assert.All(all, c => Assert.Equal(HistoryImport.ImportedSourceApp, c.SourceApp));
        }
    }

    [Fact]
    public void ExcludedNames_AreNeverStored_EvenWhenOn()
    {
        string[] excluded =
        [
            "DittoSyntheticInternalFormat", "Ditto Synthetic Info", "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory",
            "Clipboard Viewer Ignore", "SYNTHETIC KeePass Marker", "SYNTHETIC password field", "Ole Private Data", "DataObject",
            "Rich Text Format Without Objects", "SYNTHETIC-USER-EXCLUDED-1",
        ];
        var (s, store) = Run(f =>
        {
            var id = f.Row("SYNTHETIC-EXCLUSIONS");
            f.Data(id, "CF_UNICODETEXT", Utf16("SYNTHETIC-EXCLUSIONS"));
            foreach (var n in excluded) f.Data(id, n, Encoding.UTF8.GetBytes("SYNTHETIC-" + n));
        }, new ImportOptions { KeepCustomFormats = true, MaxFormatsPerClip = 64, ExcludedFormats = ["SYNTHETIC-USER-*"] });
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            Assert.Equal(excluded.Length, s.FormatsSkippedByReason[ImportSkipReasons.ExcludedFormat]);
            Assert.Empty(store.TypesWithPrefix(ClipTypes.WinFormatPrefix));
            foreach (var n in excluded) Assert.NotNull(WinFormats.Exclusion(n, ["SYNTHETIC-USER-*"]));
        }
    }

    [Fact]
    public void StandardHGlobalFormats_FollowTheCustomSetting()
    {
        void Build(SourceFixture f)
        {
            var id = f.Row("SYNTHETIC-SYLK");
            f.Data(id, "CF_SYLK", Encoding.ASCII.GetBytes("ID;SYNTHETIC"));
            f.Data(id, "CF_WAVE", Encoding.ASCII.GetBytes("RIFFSYNTHETIC"));
        }
        var (off, storeOff) = Run(Build, new ImportOptions());
        using (storeOff)
        {
            Assert.Equal(0, off.ClipsImported);
            Assert.Equal(2, off.FormatsSkippedByReason[ImportSkipReasons.CustomFormatDisabled]);
        }
        var onDir = Path.Combine(Dir, "on");
        Directory.CreateDirectory(onDir);
        var (on, storeOn) = Run(Build, On(), onDir);
        using (storeOn)
        {
            Assert.Equal(1, on.ClipsImported);
            var c = storeOn.Clips(new ClipFilter { Limit = 0 }).Single();
            Assert.Equal([WinFormats.TypeFor("CF_SYLK"), WinFormats.TypeFor("CF_WAVE")], storeOn.Formats(c.Id).Select(x => x.Type));
            Assert.Equal("CF_SYLK", WinFormats.NameFromType(storeOn.Formats(c.Id)[0].Type));
            Assert.Equal(4u, WinFormats.StandardId("CF_SYLK"));
        }
    }

    [Fact]
    public void UnsupportedStandardFormats_AreCounted_AndSkipped_EvenWhenOn()
    {
        string[] names = ["CF_ENHMETAFILE", "CF_METAFILEPICT", "CF_BITMAP", "CF_PALETTE", "CF_OEMTEXT", "CF_LOCALE", "CF_DSPTEXT", "CF_OWNERDISPLAY", "CF_SYNTHETIC_UNKNOWN"];
        foreach (var o in new[] { new ImportOptions(), On() })
        {
            var sub = Path.Combine(Dir, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sub);
            using var f = new SourceFixture(sub);
            var id = f.Row("SYNTHETIC-UNSUPPORTED");
            foreach (var n in names) f.Data(id, n, Encoding.ASCII.GetBytes("SYNTHETIC"));
            f.Dispose();
            using var store = ClipStore.InMemory();
            var s = HistoryImport.ImportDetailed(f.Path, store, o);
            Assert.Equal(0, s.ClipsImported);
            Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.UnsupportedFormat]);
            Assert.Equal(names.Length, s.FormatsSkippedByReason[ImportSkipReasons.UnsupportedFormat]);
        }
    }

    [Fact]
    public void PerFormatCap_SkipsTheOversizeFormat()
    {
        var big = new byte[WinFormats.MaxCustomFormatBytes + 1];
        var (s, store) = Run(f =>
        {
            var id = f.Row("SYNTHETIC-PER-FORMAT");
            f.Data(id, "CF_UNICODETEXT", Utf16("SYNTHETIC-PER-FORMAT"));
            f.Data(id, "SYNTHETIC Big Format", big);
            f.Data(id, Designer, DesignerBytes);
        }, On());
        using (store)
        {
            Assert.Equal(1, s.FormatsSkippedByReason[ImportSkipReasons.BlobTooLarge]);
            var c = store.Clips(new ClipFilter { Limit = 0 }).Single();
            Assert.Equal([ClipTypes.PlainText, WinFormats.TypeFor(Designer)], store.Formats(c.Id).Select(x => x.Type));
        }
    }

    [Fact]
    public void CountCap_KeepsTheFirst32CustomFormats()
    {
        var (s, store) = Run(f =>
        {
            var id = f.Row("SYNTHETIC-COUNT");
            for (var i = 0; i < WinFormats.MaxCustomFormats + 8; i++) f.Data(id, $"SYNTHETIC Format {i:D2}", new byte[] { (byte)i });
        }, On(maxFormats: 64));
        using (store)
        {
            var c = store.Clips(new ClipFilter { Limit = 0 }).Single();
            Assert.Equal(WinFormats.MaxCustomFormats, store.Formats(c.Id).Count);
            Assert.Equal(WinFormats.TypeFor("SYNTHETIC Format 00"), store.Formats(c.Id)[0].Type);
            Assert.Equal(8, s.FormatsSkippedByReason[ImportSkipReasons.CustomCap]);
        }
    }

    [Fact]
    public void TotalCap_StopsKeepingCustomFormatsOfTheClip()
    {
        var chunk = new byte[12 * 1024 * 1024];
        var (s, store) = Run(f =>
        {
            var id = f.Row("SYNTHETIC-TOTAL");
            f.Data(id, "SYNTHETIC Chunk A", chunk);
            f.Data(id, "SYNTHETIC Chunk B", chunk);
            f.Data(id, "SYNTHETIC Chunk C", chunk);   // 36 MiB > 32 MiB total
        }, On());
        using (store)
        {
            var c = store.Clips(new ClipFilter { Limit = 0 }).Single();
            Assert.Equal([WinFormats.TypeFor("SYNTHETIC Chunk A"), WinFormats.TypeFor("SYNTHETIC Chunk B")], store.Formats(c.Id).Select(x => x.Type));
            Assert.Equal(1, s.FormatsSkippedByReason[ImportSkipReasons.CustomCap]);
        }
    }

    [Fact]
    public void SecondImport_AddsNoCustomFormatClips_InGroups()
    {
        using var f = new SourceFixture(Dir);
        var g = f.Group("SYNTHETIC-CUSTOM-GROUP");
        var id = f.Row("SYNTHETIC-IN-GROUP", parent: g);
        f.Data(id, Designer, DesignerBytes);
        TextAndCustom(f);
        f.Dispose();
        using var store = ClipStore.InMemory();
        Assert.Equal(2, HistoryImport.ImportDetailed(f.Path, store, On()).ClipsImported);
        var second = HistoryImport.ImportDetailed(f.Path, store, On());
        Assert.Equal(0, second.ClipsImported);
        Assert.Equal(2, second.Duplicates);
    }

    /// Folder sync / backups (.dmsync, SyncEngine snapshot) never carry an imported custom format.
    [Fact]
    public void ImportedCustomFormats_AreLeftOutOfTheSyncSnapshot()
    {
        var (_, store) = Run(f =>
        {
            TextAndCustom(f);
            var only = f.Row("SYNTHETIC-CUSTOM-ONLY");
            f.Data(only, Designer, DesignerBytes);
        }, On());
        using (store)
        {
            var snap = new SyncEngine(store, new SyncOptions { DeviceName = "SYNTHETIC-PC", Iterations = 1000 }).MakeSnapshot();
            Assert.Contains(snap.Clips, c => c.Description == "SYNTHETIC-WITH-CUSTOM");
            Assert.DoesNotContain(snap.Clips, c => c.Description == "SYNTHETIC-CUSTOM-ONLY");
            Assert.All(snap.Clips, c => Assert.DoesNotContain(c.Formats, x => ClipTypes.IsLocalOnly(x.Type)));
        }
    }
}

/// Imported custom formats and account sync (P1 outbound filter): reuses the account-sync test kit read-only.
public class HistoryImportLocalOnlySyncTests : AccountSyncTestBase
{
    private static long ImportInto(ClipStore store, string dir)
    {
        using (var f = new SourceFixture(dir))
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var id = f.Row("SYNTHETIC-IMPORTED-WITH-CUSTOM", date: now);
            f.Data(id, "CF_UNICODETEXT", HistoryImportKit.Utf16("SYNTHETIC-IMPORTED-WITH-CUSTOM"));
            f.Data(id, HistoryImportCustomFormatTests.Designer, HistoryImportCustomFormatTests.DesignerBytes);
            var only = f.Row("SYNTHETIC-IMPORTED-CUSTOM-ONLY", date: now);
            f.Data(only, HistoryImportCustomFormatTests.Designer, HistoryImportCustomFormatTests.DesignerBytes);
            f.Dispose();
            var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions { KeepCustomFormats = true });
            Assert.Equal(2, s.ClipsImported);
        }
        return store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == "SYNTHETIC-IMPORTED-WITH-CUSTOM").Id;
    }

    [Fact]
    public async Task ImportedCustomFormats_NeverLeaveThisPc()
    {
        var dir = HistoryImportKit.NewDir();
        try
        {
            var hub = NewHub();
            var (win, others, _) = await AliceAsync(hub, "alice-mac");
            var mac = others[0];
            var id = ImportInto(win.Store, dir);
            var onlyLocal = win.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == "SYNTHETIC-IMPORTED-CUSTOM-ONLY").Id;
            var type = WinFormats.TypeFor(HistoryImportCustomFormatTests.Designer)!;

            foreach (var manual in new[] { false, true })
            {
                var d = OutboundFilter.Evaluate(win.Store, id, win.Settings, manual, confirmSensitive: true);
                Assert.True(d.Allowed, d.Code);
                Assert.DoesNotContain(d.Formats, x => ClipTypes.IsLocalOnly(x.Type));
                Assert.Contains(d.Formats, x => x.Type == ClipTypes.PlainText);
                var o = OutboundFilter.Evaluate(win.Store, onlyLocal, win.Settings, manual, confirmSensitive: true);
                Assert.False(o.Allowed);
                Assert.Empty(o.Formats);
            }

            for (var i = 0; i < 3; i++) await hub.RoundAsync();
            Assert.True(Has(mac, "SYNTHETIC-IMPORTED-WITH-CUSTOM"));
            Assert.False(Has(mac, "SYNTHETIC-IMPORTED-CUSTOM-ONLY"));
            var macId = mac.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == "SYNTHETIC-IMPORTED-WITH-CUSTOM").Id;
            Assert.DoesNotContain(mac.Store.Formats(macId), x => ClipTypes.IsLocalOnly(x.Type));
            Assert.Contains(win.Store.Formats(id), x => x.Type == type);   // still kept on this PC
        }
        finally
        {
            HistoryImportKit.Remove(dir);
            HistoryImportGuard.AssertClean();
        }
    }
}
