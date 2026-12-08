using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// Pins every identifier that spells another product's name (policy B7, docs/kb/legacy-compat.md). Category A: the
/// app's own former name, kept so data written before the 2.0.0 rename upgrades in place. Category B: names of the other
/// clipboard manager's public data, needed to import its history or to skip its internal clipboard formats. Changing
/// one of these values breaks an upgrade or the import, so a change must fail here first. Pure constants; the default
/// path is only computed (never opened, listed or checked).
public class HistoryImportLegacyNamesTests
{
    [Fact]
    public void CategoryA_FormerAppNames_AreUnchanged()
    {
        Assert.Equal("DittoMac Sync", LegacyNames.SyncFolderName);
        Assert.Equal(LegacyNames.SyncFolderName, SyncFolder.LegacyDirectoryName);
        Assert.Equal("DittoMac vault wrap v1", LegacyNames.VaultWrapAad);
        Assert.Equal("DittoMac vault verifier v1", LegacyNames.VaultVerifierLabel);
        Assert.Equal("io.github.dittomac.note", LegacyNames.NoteSourceApp);
        Assert.Equal("DittoImportOffered", LegacyNames.ImportOfferedSettingKey);
    }

    [Fact]
    public void CategoryB_ImportNames_AreUnchanged()
    {
        Assert.Equal("Import from Ditto…", LegacyNames.ImportFromLabel);
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ditto", "Ditto.db");
        Assert.Equal(expected, LegacyNames.ImportDatabaseDefaultPath);   // string only: nothing is opened
        Assert.Equal(LegacyNames.ImportDatabaseDefaultPath, HistoryImport.DefaultPath);
        Assert.Equal("Ditto (imported)", HistoryImport.ImportedSourceApp);
    }

    [Theory]
    [InlineData("Ditto")]
    [InlineData("DittoSynthetic")]
    [InlineData("ditto synthetic info")]
    public void CategoryB_OtherManagersInternalFormats_AreExcluded(string name)
    {
        Assert.Equal("another clipboard manager's internal format", WinFormats.Exclusion(name, null));
        Assert.Equal(ImportSkipReasons.ExcludedFormat, WindowsFormatMapping.Classify(name, new ImportOptions { KeepCustomFormats = true }).Reason);
    }
}
