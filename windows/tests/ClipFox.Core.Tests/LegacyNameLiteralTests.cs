using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipFox.Core;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core.Tests;

/// CF-D02B goal 4a (policy B7, docs/kb/legacy-compat.md): every Windows legacy identifier is pinned with its LITERAL
/// historical value, through the code path that reads it (not only through the constant). Synthetic data only.
public class LegacyNameLiteralTests
{
    // ---- category A: app-settings.json key of older Windows builds (read once, then dropped)

    /// Same shape as the App's UiSettings for this flag: a known property plus the unknown-keys bag.
    private sealed class SettingsShape
    {
        public bool HistoryImportOffered { get; set; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

        /// Mirrors UiSettings.Normalize (App): `if (LegacySettings.TakeImportOffered(Extra)) HistoryImportOffered = true;`
        public void Normalize() { if (LegacySettings.TakeImportOffered(Extra)) HistoryImportOffered = true; }
    }

    private static SettingsShape Load(string json) => JsonSerializer.Deserialize<SettingsShape>(json)!;

    [Fact]
    public void LegacyImportOfferedKey_True_IsCarriedOver_AndRemoved()
    {
        var s = Load("""{ "DittoImportOffered": true, "SyntheticOther": 1 }""");
        Assert.False(s.HistoryImportOffered);
        s.Normalize();
        Assert.True(s.HistoryImportOffered);
        Assert.False(s.Extra!.ContainsKey("DittoImportOffered"));
        Assert.True(s.Extra.ContainsKey("SyntheticOther"));   // other unknown keys are kept
        var saved = JsonSerializer.Serialize(s);
        Assert.DoesNotContain("DittoImportOffered", saved, StringComparison.Ordinal);   // never written again
        Assert.Contains("\"HistoryImportOffered\":true", saved, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "DittoImportOffered": false }""")]
    [InlineData("""{ "DittoImportOffered": "true" }""")]   // not a JSON boolean
    [InlineData("""{ "DittoImportOffered": 1 }""")]
    [InlineData("""{ "DittoImportOffered": null }""")]
    public void LegacyImportOfferedKey_NotTrue_IsDropped_WithoutSettingTheFlag(string json)
    {
        var s = Load(json);
        s.Normalize();
        Assert.False(s.HistoryImportOffered);
        Assert.False(s.Extra!.ContainsKey("DittoImportOffered"));
    }

    [Fact]
    public void LegacyImportOfferedKey_Absent_ChangesNothing()
    {
        var s = Load("""{ "HistoryImportOffered": false, "SyntheticOther": "x" }""");
        s.Normalize();
        Assert.False(s.HistoryImportOffered);
        Assert.Equal(["SyntheticOther"], s.Extra!.Keys);
        Assert.False(LegacySettings.TakeImportOffered(null));
        Assert.False(LegacySettings.TakeImportOffered(new Dictionary<string, JsonElement>()));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]    // the current key wins when it is already set
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void BothKeysPresent_TheFlagIsTheirOr_AndTheLegacyKeyIsRemoved(bool current, bool legacy, bool expected)
    {
        var s = Load($$"""{ "HistoryImportOffered": {{(current ? "true" : "false")}}, "DittoImportOffered": {{(legacy ? "true" : "false")}} }""");
        s.Normalize();
        Assert.Equal(expected, s.HistoryImportOffered);
        Assert.False(s.Extra?.ContainsKey("DittoImportOffered") ?? false);
    }

    [Fact]
    public void LegacyImportOfferedKey_IsReadOnce_Idempotent()
    {
        var extra = new Dictionary<string, JsonElement> { ["DittoImportOffered"] = JsonDocument.Parse("true").RootElement.Clone() };
        Assert.True(LegacySettings.TakeImportOffered(extra));
        Assert.Empty(extra);
        Assert.False(LegacySettings.TakeImportOffered(extra));
        Assert.Empty(extra);
        Assert.Equal("DittoImportOffered", LegacyNames.ImportOfferedSettingKey);
    }

    // ---- category A: vault labels, sync folder, sticky-note marker, with the literal values

    [Fact]
    public void VaultKey_WrappedWithTheLiteralFormerLabels_Unlocks_AndIsUpgraded()
    {
        var dk = VaultCrypto.NewKey();
        var salt = VaultCrypto.RandomBytes(VaultCrypto.SaltByteCount);
        var kek = VaultCrypto.Pbkdf2("SYNTHETIC-passphrase", salt, 1000, minimumIterations: 1000);
        var legacy = new VaultCrypto.WrappedKey
        {
            Salt = salt, Iterations = 1000,
            Wrapped = VaultCrypto.Seal(dk, kek, Encoding.UTF8.GetBytes("DittoMac vault wrap v1")),
            Verifier = VaultCrypto.PasswordVerifier(kek, Encoding.UTF8.GetBytes("DittoMac vault verifier v1")),
        };
        var opened = VaultCrypto.UnlockWithPassword(legacy, "SYNTHETIC-passphrase", minimumIterations: 1000);
        Assert.Equal(dk, opened.Key);
        Assert.NotNull(opened.Upgraded);
        // A near-miss of the literal is NOT accepted (proves the literal itself is what unlocks).
        var wrong = new VaultCrypto.WrappedKey
        {
            Salt = salt, Iterations = 1000,
            Wrapped = VaultCrypto.Seal(dk, kek, Encoding.UTF8.GetBytes("DittoMac vault wrap v2")),
            Verifier = VaultCrypto.PasswordVerifier(kek, Encoding.UTF8.GetBytes("DittoMac vault verifier v2")),
        };
        Assert.Throws<VaultException>(() => VaultCrypto.UnlockWithPassword(wrong, "SYNTHETIC-passphrase", minimumIterations: 1000));
    }

    [Fact]
    public void SyncFolder_WithTheLiteralFormerName_IsRenamedOnce()
    {
        var root = Path.Combine(HistoryImportKit.Root, "legacy-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var legacy = Path.Combine(root, "DittoMac Sync");
            Directory.CreateDirectory(legacy);
            File.WriteAllText(Path.Combine(legacy, "device-00000000-0000-0000-0000-00000000000a.dmsync"), "SYNTHETIC");
            Assert.Equal(Path.Combine(root, "ClipFox Sync"), SyncFolder.Open(root).Path);
            Assert.False(Directory.Exists(legacy));
            Assert.True(File.Exists(Path.Combine(root, "ClipFox Sync", "device-00000000-0000-0000-0000-00000000000a.dmsync")));
        }
        finally { HistoryImportKit.Remove(root); }
    }

    [Fact]
    public void StickyNoteRows_WithTheLiteralFormerMarker_AreUpgradedOnOpen()
    {
        var dir = Path.Combine(HistoryImportKit.Root, "legacy-note-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "notes.db");
            long id;
            using (var s = new ClipStore(path))
                id = s.AddClip([new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes("SYNTHETIC-NOTE"))], "SYNTHETIC-NOTE", "io.github.dittomac.note").Id;
            using (var s = new ClipStore(path))
                Assert.Equal(StickyNoteMarker.SourceApp, s.Clip(id)!.SourceApp);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            HistoryImportKit.Remove(dir);
        }
    }

    // ---- category B: literal values (complements HistoryImportLegacyNamesTests, which also uses literals)

    [Fact]
    public void CategoryB_Literals_ThroughTheirReaders()
    {
        Assert.EndsWith(Path.Combine("Ditto", "Ditto.db"), HistoryImport.DefaultPath, StringComparison.Ordinal);   // computed only
        Assert.Equal("Import from Ditto…", LegacyNames.ImportFromLabel);
        Assert.NotNull(WinFormats.Exclusion("Ditto", null));
        Assert.Equal("Ditto (imported)", HistoryImport.ImportedSourceApp);
    }
}
