// Names used before the app was renamed, or by other apps we import from; read-only.
// This is the only file that spells them. Nothing new is written under the old names: each value is something an
// existing installation may still have on disk and that upgrade code must recognise once, or a name the history
// import needs to find and label the other app's database.
namespace ClipFox.Core;

/// Names used before the app was renamed, or by other apps we import from; read-only.
public static class LegacyNames
{
    // ---- names used before the rename

    /// Sync sub-folder name used before the rename. Found inside the chosen cloud folder (and no "ClipFox Sync" next
    /// to it), it is renamed once to "ClipFox Sync"; when both exist, "ClipFox Sync" is used.
    public const string SyncFolderName = "DittoMac Sync";

    /// AES-GCM associated data / HMAC label a password-wrapped vault key had before the rename. Accepted once at
    /// unlock; the key is then re-wrapped with the current labels (VaultCrypto).
    public const string VaultWrapAad = "DittoMac vault wrap v1";
    public const string VaultVerifierLabel = "DittoMac vault verifier v1";

    /// Source-app value on sticky-note rows written before the rename; rewritten to StickyNoteMarker.SourceApp when the
    /// database is opened (ClipStore.UpgradeLegacyNoteMarkers).
    public const string NoteSourceApp = "io.github.dittomac.note";

    /// app-settings.json key of the "history import offered" flag in older Windows builds (read once, then dropped).
    public const string ImportOfferedSettingKey = "DittoImportOffered";

    // ---- the other clipboard manager whose history database can be imported

    /// UI label of the history-import action (Settings button, welcome offer, dialogs).
    public const string ImportFromLabel = "Import from Ditto…";

    /// Default location of that app's history database: %APPDATA%\Ditto\Ditto.db
    public static string ImportDatabaseDefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ditto", "Ditto.db");
}

/// One-time carry-over of settings written under a former name (read once, then dropped; never written again).
public static class LegacySettings
{
    /// The "history import offered" flag of older Windows builds lives under LegacyNames.ImportOfferedSettingKey in the
    /// unknown-keys part of app-settings.json. Removes that key (whatever its value) and returns true only when it held
    /// JSON true. Idempotent: a second call finds no key and returns false. A null dictionary returns false.
    public static bool TakeImportOffered(IDictionary<string, System.Text.Json.JsonElement>? extra)
    {
        if (extra is null || !extra.Remove(LegacyNames.ImportOfferedSettingKey, out var value)) return false;
        return value.ValueKind == System.Text.Json.JsonValueKind.True;
    }
}
