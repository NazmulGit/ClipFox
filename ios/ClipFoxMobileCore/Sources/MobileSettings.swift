// ClipFox for iPhone - settings and storage locations.
// SPDX-License-Identifier: GPL-3.0-or-later

import Foundation

public struct MobileSettings: Codable, Equatable, Sendable {
    public static let maxItemChoices = [100, 250, 500, 1000]

    public var copyOptions: CopyOptions
    public var maxItems: Int

    public init(copyOptions: CopyOptions = .default, maxItems: Int = HistoryCaps.standard.maxItems) {
        self.copyOptions = copyOptions
        self.maxItems = maxItems
    }

    /// Account sync is opt-in and OFF by default. Its settings live apart from these (MobileAccountSync,
    /// key "accountSyncSettings.v1"), so turning it on never changes the history settings.
    public static let syncStatusTitle = "Account sync is OFF by default"
    public static let syncStatusDetail =
        "Your history stays on this iPhone unless you turn on account sync, accept its consent screen and choose a " +
        "folder. ClipFox has no server; it syncs only while open (\(MobileSyncText.testLevel))."

    func normalized() -> MobileSettings {
        var copy = self
        if !Self.maxItemChoices.contains(copy.maxItems) {
            copy.maxItems = HistoryCaps.standard.maxItems
        }
        return copy
    }
}

/// Persists `MobileSettings` as JSON in UserDefaults (the app group suite when available).
public final class SettingsStore {
    public static let key = "clipfox.ios.settings.v1"
    private let defaults: UserDefaults

    public init(defaults: UserDefaults) {
        self.defaults = defaults
    }

    public func load() -> MobileSettings {
        guard
            let data = defaults.data(forKey: Self.key),
            let settings = try? JSONDecoder().decode(MobileSettings.self, from: data)
        else {
            return MobileSettings()
        }
        return settings.normalized()
    }

    public func save(_ settings: MobileSettings) {
        guard let data = try? JSONEncoder().encode(settings.normalized()) else { return }
        defaults.set(data, forKey: Self.key)
    }
}

/// Shared container between the app and its Share extension.
public enum ClipFoxAppGroup {
    public static let identifier = "group.com.clipfox.ios"
    public static let keychainService = "com.clipfox.ios.history-key"
    public static let keychainAccount = "history-encryption-key-v1"

    public struct StorageRoot: Equatable {
        public let url: URL
        /// True when the app group container is available (signed build with the app group entitlement).
        public let isShared: Bool

        public init(url: URL, isShared: Bool) {
            self.url = url
            self.isShared = isShared
        }

        public var historyDirectory: URL { url.appendingPathComponent("History", isDirectory: true) }
        public var inboxDirectory: URL { url.appendingPathComponent("Inbox", isDirectory: true) }
    }

    public static func resolveStorageRoot(fileManager: FileManager = .default) -> StorageRoot {
        if let container = fileManager.containerURL(forSecurityApplicationGroupIdentifier: identifier) {
            return StorageRoot(url: container.appendingPathComponent("ClipFox", isDirectory: true), isShared: true)
        }
        let base = (try? fileManager.url(
            for: .applicationSupportDirectory,
            in: .userDomainMask,
            appropriateFor: nil,
            create: true
        )) ?? fileManager.temporaryDirectory
        return StorageRoot(url: base.appendingPathComponent("ClipFox", isDirectory: true), isShared: false)
    }

    public static func makeKeyProvider(for root: StorageRoot) -> KeychainKeyProvider {
        KeychainKeyProvider(
            service: keychainService,
            account: keychainAccount,
            accessGroup: root.isShared ? identifier : nil
        )
    }

    public static func makeDefaults(for root: StorageRoot) -> UserDefaults {
        if root.isShared, let suite = UserDefaults(suiteName: identifier) {
            return suite
        }
        return .standard
    }
}
