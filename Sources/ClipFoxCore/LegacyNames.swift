// LegacyNames.swift — the only place that spells out the app's former identifiers.
import Foundation

/// Names used by the app before it was renamed; read only for one-time upgrades.
///
/// Nothing new is ever written under these names. Each value is something an existing installation may still have on
/// disk, in its preferences or in its Keychain, and that the upgrade code (`LegacyMigration`, `UpgradingKeychain`,
/// `Vault`, `SyncFolder`, `ClipStore`) must recognise once in order to carry it over to ClipFox's own names.
public enum LegacyNames {
    /// Former bundle identifier, which is also the preferences domain the old settings live in.
    public static let preferencesDomain = "io.github.dittomac.DittoMac"
    /// Former folder under ~/Library/Application Support.
    public static let supportFolderName = "DittoMac"
    /// Database file name used up to ClipFox 2.0.0.
    public static let databaseFileName = "Ditto.db"
    /// Keychain service for passphrases and upload secrets.
    public static let keychainService = "io.github.dittomac"
    /// Keychain service for the vault (locked notes) key.
    public static let vaultKeychainService = "io.github.dittomac.vault"
    /// Sync sub-folder name inside the user's cloud folder.
    public static let syncFolderName = "DittoMac Sync"
    /// AES-GCM AAD the vault data key was wrapped with.
    public static let vaultWrapLabel = "DittoMac vault wrap v1"
    /// HMAC label of the vault password verifier.
    public static let vaultVerifierLabel = "DittoMac vault verifier v1"
    /// Source-app value stored on sticky-note rows.
    public static let stickyNoteSourceApp = "io.github.dittomac.note"
    /// `format` value of theme files saved in the Themes folder.
    public static let themeFormatID = "dittomac-theme"
    /// Stored name of the built-in theme now called "Darker".
    public static let darkerThemeName = "DarkerDitto"
    /// Preferences flag that recorded the completed folder/preferences hand-over.
    public static let migrationFlagKey = "migratedFromDittoMac"
}
