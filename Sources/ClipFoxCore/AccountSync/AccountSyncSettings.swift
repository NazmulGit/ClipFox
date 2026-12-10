// AccountSyncSettings.swift — account-sync settings and the consent state (C# Settings.cs, spec §13, §14).
//
// Default OFF. While OFF (or without a consent record for the current consent text) the engine creates no key, reads and
// writes no relay file and scans nothing: every entry point checks `isOn` first. "Turn on" records the consent version and
// time; "Turn off" keeps the record (history) but stops everything. Stored apart from the existing settings, so nothing of
// ClipFox Sync (the .dmsync folder sync) changes.

import Foundation

public enum AccountSyncMode: String, Codable, Sendable, CaseIterable {
    case off
    /// Only what the user shares explicitly ("Send to my devices", selective sharing).
    case manualOnly
    /// Also new clips that pass every filter (desktop). iOS: foreground only, never in the background.
    case automatic
}

/// Limits of spec §14 ("hard" values cannot be exceeded by any setting).
public enum AccountSyncLimits {
    public static let retentionChoices = [1, 7, 30, 90]
    public static let defaultRetentionDays = 30
    public static let hardMaxRetentionDays = 90
    public static let defaultMaxItems = 2_000
    public static let hardMaxItems = 5_000
    public static let defaultTextItemBytes = 1 << 20
    public static let defaultImageItemBytes = 8 << 20
    public static let hardItemBytes = 16 << 20
    public static let defaultMaxDevices = 10
    public static let hardMaxDevices = AccountSyncRosterVerifier.hardMaxDevices
    public static let trashDays = 7
    public static let tombstoneDays = 90
    public static let maxPendingJoins = 3
    public static let pendingJoinTTL: TimeInterval = 15 * 60

    public static func clampRetention(_ days: Int) -> Int {
        if retentionChoices.contains(days) { return days }
        if days <= 0 { return defaultRetentionDays }
        switch min(days, hardMaxRetentionDays) {
        case ...1: return 1
        case ...7: return 7
        case ...30: return 30
        default: return 90
        }
    }
}

public struct AccountSyncSensitiveOptions: Codable, Equatable, Sendable {
    public var paymentCards = true
    public var ibans = true
    public var privateKeys = true
    public var apiTokens = true
    public var oneTimeCodes = true
    /// Off by default (false positives).
    public var highEntropy = false
    public init() {}
}

public struct AccountSyncConsent: Codable, Equatable, Sendable {
    public var version: Int
    public var acceptedAt: Date
    public init(version: Int, acceptedAt: Date) { self.version = version; self.acceptedAt = acceptedAt }
}

public struct AccountSyncSettings: Codable, Equatable, Sendable {
    /// Bump when the consent text changes: users then see the consent screen again (and sync stays OFF until they accept).
    public static let currentConsentVersion = 1
    /// Default "Never share from" source apps on macOS / iOS (bundle-id wildcards): terminals, password managers, banking.
    public static let defaultNeverSyncApps =
        "com.apple.Terminal;com.googlecode.iterm2;*terminal*;*keychainaccess*;com.apple.Passwords;*1password*;*bitwarden*;*keepass*;*lastpass*;*dashlane*;*bank*"

    public var schemaVersion = 1
    public var mode: AccountSyncMode = .off
    public var consent: AccountSyncConsent?
    public var recoveryKeySavedAt: Date?
    public var deviceName = ""
    public var syncText = true
    public var syncLinks = true
    public var syncRichText = false
    public var syncImages = false
    public var neverSyncApps = AccountSyncSettings.defaultNeverSyncApps
    public var onlySyncApps = ""
    /// Top-level groups whose clips are shared automatically (default none).
    public var syncedGroups: [String] = []
    public var sensitive = AccountSyncSensitiveOptions()
    public var retentionDays = AccountSyncLimits.defaultRetentionDays
    public var maxItems = AccountSyncLimits.defaultMaxItems
    public var maxDevices = AccountSyncLimits.defaultMaxDevices
    public var textItemMaxBytes = AccountSyncLimits.defaultTextItemBytes
    public var imageItemMaxBytes = AccountSyncLimits.defaultImageItemBytes

    public init() {}

    public var hasValidConsent: Bool { consent?.version == Self.currentConsentVersion }
    public var isOn: Bool { mode != .off && hasValidConsent }

    /// The consent screen's "Turn on": records consent and the chosen mode. Nothing else happens here.
    public mutating func turnOn(_ mode: AccountSyncMode, now: Date) throws {
        guard mode != .off else { throw AccountSyncError("MODE_REQUIRED") }
        consent = AccountSyncConsent(version: Self.currentConsentVersion, acceptedAt: now)
        self.mode = mode
    }

    /// Switches between manual-only and automatic (needs consent); off is always allowed.
    @discardableResult
    public mutating func setMode(_ mode: AccountSyncMode) -> Bool {
        if mode != .off && !hasValidConsent { return false }
        self.mode = mode
        return true
    }

    /// Turns sync off. The consent record stays (history).
    public mutating func turnOff() { mode = .off }

    public mutating func normalize() {
        if mode != .off && !hasValidConsent { mode = .off }
        retentionDays = AccountSyncLimits.clampRetention(retentionDays)
        maxItems = min(max(maxItems <= 0 ? AccountSyncLimits.defaultMaxItems : maxItems, 1), AccountSyncLimits.hardMaxItems)
        maxDevices = min(max(maxDevices <= 0 ? AccountSyncLimits.defaultMaxDevices : maxDevices, 2), AccountSyncLimits.hardMaxDevices)
        textItemMaxBytes = min(max(textItemMaxBytes <= 0 ? AccountSyncLimits.defaultTextItemBytes : textItemMaxBytes, 1024), AccountSyncLimits.hardItemBytes)
        imageItemMaxBytes = min(max(imageItemMaxBytes <= 0 ? AccountSyncLimits.defaultImageItemBytes : imageItemMaxBytes, 1024), AccountSyncLimits.hardItemBytes)
        deviceName = AccountSyncProtocol.cleanLabel(deviceName, SyncLimits.maxDeviceNameChars)
    }
}

/// Where the settings live. The app decides (UserDefaults below, or its own store); tests use the in-memory one.
public protocol AccountSyncSettingsStore: AnyObject {
    func load() -> AccountSyncSettings
    func save(_ settings: AccountSyncSettings)
}

public final class InMemoryAccountSyncSettingsStore: AccountSyncSettingsStore {
    public private(set) var saved: AccountSyncSettings
    public private(set) var saveCount = 0
    public init(_ initial: AccountSyncSettings = AccountSyncSettings()) { saved = initial }
    public func load() -> AccountSyncSettings { var s = saved; s.normalize(); return s }
    public func save(_ settings: AccountSyncSettings) { saved = settings; saveCount += 1 }
}

/// JSON in one UserDefaults key (separate from every existing settings key). Unreadable data loads as the default (OFF).
public final class UserDefaultsAccountSyncSettingsStore: AccountSyncSettingsStore {
    public static let key = "accountSyncSettings.v1"
    private let defaults: UserDefaults
    public init(defaults: UserDefaults) { self.defaults = defaults }

    public func load() -> AccountSyncSettings {
        var s = AccountSyncSettings()
        if let d = defaults.data(forKey: Self.key), d.count <= 1 << 20, let decoded = try? JSONDecoder().decode(AccountSyncSettings.self, from: d) {
            s = decoded
        }
        s.normalize()
        return s
    }

    public func save(_ settings: AccountSyncSettings) {
        if let d = try? JSONEncoder().encode(settings) { defaults.set(d, forKey: Self.key) }
    }
}
