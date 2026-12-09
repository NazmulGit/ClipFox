using ClipFox.Core;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// CF-D02B goal 2, parity row F15 for CF_METAFILEPICT. Decision (b), platform-limited: ClipFox never reads the
/// METAFILEPICT handle (a GDI HMETAFILE inside an HGLOBAL). It asks only for CF_ENHMETAFILE, which Windows synthesizes
/// from CF_METAFILEPICT (https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats#synthesized-clipboard-formats),
/// keeps the EMF and renders it to PNG. When no EMF can be had, the copy is not recorded and the reason is a fixed,
/// content-free MetafileSkipReasons value (never a silent drop). Synthetic in-memory clipboard; the GDI renderer is App code.
public class ParityMetafilePictTests
{
    [Fact]
    public void F15_MetafilePictOnly_IsCapturedThroughTheSynthesizedEmf_AndTheHandleIsNeverRead()
    {
        var emf = ParityShellMetafileTests.SyntheticEmf(0, 0, 9, 4);
        var cb = new FakeClipboard { EnhMetafileBits = emf }.Handle(ClipboardFormatIds.CF_METAFILEPICT);
        var snap = cb.Read();
        Assert.Same(emf, snap.EnhMetafile);
        Assert.Null(snap.MetafileSkip);
        Assert.DoesNotContain(ClipboardFormatIds.CF_METAFILEPICT, cb.Reads);   // never read as bytes / handle
        Assert.Contains(ClipboardFormatIds.CF_ENHMETAFILE, cb.Reads);           // only the EMF is requested
    }

    [Fact]
    public void F15_MetafilePictWithoutAnEmf_IsADistinctContentFreeSkip_NotASilentDrop()
    {
        var cb = new FakeClipboard { EnhMetafileBits = null }.Handle(ClipboardFormatIds.CF_METAFILEPICT);
        var snap = cb.Read();
        Assert.Null(snap.EnhMetafile);
        Assert.Equal(MetafileSkipReasons.PictWithoutEmf, snap.MetafileSkip);
        Assert.DoesNotContain(ClipboardFormatIds.CF_METAFILEPICT, cb.Reads);
        var built = SnapshotConvert.Convert(snap, 500, _ => null);
        Assert.Empty(built.Formats);   // nothing stored: no raw handle, no placeholder
    }

    [Fact]
    public void F15_EnhMetafileListedWithoutData_HasItsOwnReason()
    {
        var snap = new FakeClipboard { EnhMetafileBits = null }.Handle(ClipboardFormatIds.CF_ENHMETAFILE).Read();
        Assert.Equal(MetafileSkipReasons.NoEmfData, snap.MetafileSkip);
    }

    [Fact]
    public void F15_OversizeEmf_IsSkippedWithTheSizeReason()
    {
        var emf = ParityShellMetafileTests.SyntheticEmf(0, 0, 9, 4);
        var snap = new FakeClipboard { EnhMetafileBits = emf }.Handle(ClipboardFormatIds.CF_METAFILEPICT)
            .Read(new ClipboardReadOptions { MaxTotalBytes = emf.Length - 1 });
        Assert.Null(snap.EnhMetafile);
        Assert.Equal(MetafileSkipReasons.TooLarge, snap.MetafileSkip);
    }

    [Fact]
    public void F15_InvalidEmf_IsSkippedWithTheHeaderReason()
    {
        var bogus = new byte[200];
        bogus[0] = 1;   // EMR_HEADER type, but no " EMF" signature
        var snap = new FakeClipboard { EnhMetafileBits = bogus }.Handle(ClipboardFormatIds.CF_METAFILEPICT).Read();
        Assert.Null(snap.EnhMetafile);
        Assert.Equal(MetafileSkipReasons.InvalidEmf, snap.MetafileSkip);
    }

    [Fact]
    public void F15_MetafileNextToText_IsNotRead_AndNoSkipIsReported()
    {
        var cb = new FakeClipboard { EnhMetafileBits = ParityShellMetafileTests.SyntheticEmf(0, 0, 9, 4) }
            .Text("SYNTHETIC-OFFICE-TEXT").Handle(ClipboardFormatIds.CF_METAFILEPICT);
        var snap = cb.Read();
        Assert.Null(snap.EnhMetafile);
        Assert.Null(snap.MetafileSkip);
        Assert.DoesNotContain(ClipboardFormatIds.CF_ENHMETAFILE, cb.Reads);
    }

    [Fact]
    public void F15_SkipReasons_AreFixedAndContentFree()
    {
        foreach (var r in new[] { MetafileSkipReasons.PictWithoutEmf, MetafileSkipReasons.NoEmfData, MetafileSkipReasons.TooLarge, MetafileSkipReasons.InvalidEmf })
        {
            Assert.False(string.IsNullOrWhiteSpace(r));
            Assert.DoesNotMatch(@"\d", r);   // no sizes, counts or handle values
        }
        Assert.Equal(4, new[] { MetafileSkipReasons.PictWithoutEmf, MetafileSkipReasons.NoEmfData, MetafileSkipReasons.TooLarge, MetafileSkipReasons.InvalidEmf }.Distinct().Count());
    }
}

/// F15 in the history import: metafile rows (CF_ENHMETAFILE, CF_METAFILEPICT and their DSP variants) are always skipped
/// and counted as unsupported-format, also with custom formats on, and never stored as raw bytes.
public class HistoryImportMetafileTests : HistoryImportTestBase
{
    public static TheoryData<string, bool> Rows => new()
    {
        { "CF_ENHMETAFILE", false }, { "CF_ENHMETAFILE", true },
        { "CF_METAFILEPICT", false }, { "CF_METAFILEPICT", true },
        { "CF_DSPENHMETAFILE", true }, { "CF_DSPMETAFILEPICT", true },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void MetafileRows_AreSkippedAsUnsupported_AndNeverStored(string name, bool keepCustom)
    {
        var emf = ParityShellMetafileTests.SyntheticEmf(0, 0, 9, 4);
        using var f = new SourceFixture(Dir);
        var only = f.Row("SYNTHETIC-METAFILE-ONLY");
        f.Data(only, name, emf);
        var both = f.Row("SYNTHETIC-TEXT-WITH-METAFILE");
        f.Data(both, "CF_UNICODETEXT", Utf16("SYNTHETIC-TEXT-WITH-METAFILE"));
        f.Data(both, name, emf);
        f.Dispose();

        Assert.Equal(ImportSkipReasons.UnsupportedFormat, WindowsFormatMapping.Classify(name, new ImportOptions { KeepCustomFormats = keepCustom }).Reason);
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions { KeepCustomFormats = keepCustom });
        Assert.Equal(1, s.ClipsImported);
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.UnsupportedFormat]);
        Assert.Equal(2, s.FormatsSkippedByReason[ImportSkipReasons.UnsupportedFormat]);
        var clip = Assert.Single(store.Clips(new ClipFilter { Limit = 0 }));
        Assert.Equal([ClipTypes.PlainText], store.Formats(clip.Id).Select(x => x.Type));
        Assert.Empty(store.TypesWithPrefix(ClipTypes.WinFormatPrefix));
        Assert.DoesNotContain(store.Formats(clip.Id), x => x.Type == ClipTypes.Emf);
    }
}
