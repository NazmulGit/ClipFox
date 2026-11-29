// Keychain.swift — generic-password wrapper for passphrases and upload secrets. Values never logged.
// Items live under the service "io.github.clipfox"; items stored by earlier versions are copied over on first read
// (`UpgradingKeychain`, ClipFoxCore — the legacy item is left in place).

import ClipFoxCore
import Foundation
import Security

/// SecItem-based `KeychainBackend` for the login Keychain (this device only, never synchronised).
struct SecItemKeychainBackend: KeychainBackend {
    /// kSecAttrAccessible value used for new and updated items.
    let accessible: String
    /// Optional kSecAttrLabel shown in Keychain Access.
    let label: String?

    private func baseQuery(_ service: String, _ account: String) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: service,
         kSecAttrAccount as String: account]
    }

    func read(service: String, account: String) -> KeychainReadResult {
        var q = baseQuery(service, account)
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: CFTypeRef?
        let status = SecItemCopyMatching(q as CFDictionary, &out)
        switch status {
        case errSecSuccess:
            if let d = out as? Data { return .found(d) }
            return .failed(errSecDecode)
        case errSecItemNotFound: return .notFound
        default: return .failed(status)
        }
    }

    func write(_ data: Data, service: String, account: String) throws {
        var attrs: [String: Any] = [kSecValueData as String: data,
                                    kSecAttrAccessible as String: accessible,
                                    kSecAttrSynchronizable as String: false]
        if let label { attrs[kSecAttrLabel as String] = label }
        var status = SecItemUpdate(baseQuery(service, account) as CFDictionary, attrs as CFDictionary)
        if status == errSecItemNotFound {
            var add = baseQuery(service, account)
            add.merge(attrs) { $1 }
            status = SecItemAdd(add as CFDictionary, nil)
        }
        guard status == errSecSuccess else { throw KeychainBackendError(status: status) }
    }

    func exists(service: String, account: String) -> Bool {
        var q = baseQuery(service, account)
        q[kSecReturnAttributes as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: CFTypeRef?
        return SecItemCopyMatching(q as CFDictionary, &out) == errSecSuccess
    }

    func delete(service: String, account: String) {
        SecItemDelete(baseQuery(service, account) as CFDictionary)
    }
}

enum Keychain {
    static let service = "io.github.clipfox"

    /// The store used by the app. Replaceable for offscreen proofs (never the real Keychain in tests).
    nonisolated(unsafe) static var store = UpgradingKeychain(
        service: service, legacyService: LegacyNames.keychainService,
        backend: SecItemKeychainBackend(accessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly as String, label: nil),
        markers: DefaultsKeychainUpgradeMarkers(defaults: Settings.shared.defaults),
        onUpgrade: { account in NSLog("ClipFox: Keychain item %@ moved to the current service", account) })

    static func set(_ value: String, account: String) throws {
        try store.write(Data(value.utf8), account: account)
        setPresence(true, account: account)
    }

    static func get(account: String) -> String? {
        store.get(account: account).flatMap { String(data: $0, encoding: .utf8) }
    }

    static func delete(account: String) {
        store.delete(account: account)
        setPresence(false, account: account)
    }

    // MARK: presence (no secret read)

    private static let presenceLock = NSLock()
    nonisolated(unsafe) private static var presence: [String: Bool] = [:]

    private static func setPresence(_ v: Bool, account: String) {
        presenceLock.lock(); presence[account] = v; presenceLock.unlock()
    }

    /// Existence check that never fetches the secret (attributes only, so no Keychain access prompt).
    static func exists(account: String) -> Bool { store.exists(account: account) }

    /// Cached `exists`: the Keychain is queried once per account and then only after `set` / `delete` (or
    /// `refreshPresence`). Safe to call from SwiftUI bodies on the main thread.
    static func has(account: String) -> Bool {
        presenceLock.lock()
        let cached = presence[account]
        presenceLock.unlock()
        if let cached { return cached }
        let v = exists(account: account)
        setPresence(v, account: account)
        return v
    }

    /// Forgets the cached answer for `account` (the next `has` asks the Keychain again).
    static func refreshPresence(account: String) {
        presenceLock.lock(); presence[account] = nil; presenceLock.unlock()
    }
}
