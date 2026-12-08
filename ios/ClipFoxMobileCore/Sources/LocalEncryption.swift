// ClipFox for iPhone - local encryption at rest.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// History, blobs and the share inbox are sealed with AES-256-GCM (CryptoKit). The 256-bit key is
// created on first use and kept in the Keychain as a this-device-only item that is readable only
// while the device is unlocked; it is never synced or exported. Files are additionally written
// with complete Data Protection.

import CryptoKit
import Foundation
import Security

public protocol KeyProviding: AnyObject {
    func symmetricKey() throws -> SymmetricKey
}

/// Test and preview key provider; the key lives only in memory.
public final class InMemoryKeyProvider: KeyProviding {
    private let key: SymmetricKey

    public init(key: SymmetricKey = SymmetricKey(size: .bits256)) {
        self.key = key
    }

    public func symmetricKey() throws -> SymmetricKey { key }
}

public enum KeychainError: Error, Equatable {
    case unexpectedStatus(OSStatus)
    case invalidKeyLength(Int)
}

/// Keeps the history key in the Keychain (generic password, WhenUnlockedThisDeviceOnly, not synchronizable).
/// When `accessGroup` is the app group identifier, the app and its Share extension share the key.
public final class KeychainKeyProvider: KeyProviding {
    public let service: String
    public let account: String
    public let accessGroup: String?

    private var cached: SymmetricKey?
    private let lock = NSLock()

    public init(service: String, account: String, accessGroup: String?) {
        self.service = service
        self.account = account
        self.accessGroup = accessGroup
    }

    public func symmetricKey() throws -> SymmetricKey {
        lock.lock()
        defer { lock.unlock() }
        if let key = cached { return key }
        if let existing = try readKey() {
            cached = existing
            return existing
        }
        let fresh = SymmetricKey(size: .bits256)
        let status = addKey(fresh)
        if status == errSecSuccess {
            cached = fresh
            return fresh
        }
        if status == errSecDuplicateItem, let existing = try readKey() {
            cached = existing
            return existing
        }
        throw KeychainError.unexpectedStatus(status)
    }

    /// Removes the key item (used by "Delete all history" style resets and by tests).
    @discardableResult
    public func removeKey() -> OSStatus {
        lock.lock()
        defer { lock.unlock() }
        cached = nil
        return SecItemDelete(baseQuery() as CFDictionary)
    }

    private func baseQuery() -> [String: Any] {
        var query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        if let group = accessGroup {
            query[kSecAttrAccessGroup as String] = group
        }
        return query
    }

    private func readKey() throws -> SymmetricKey? {
        var query = baseQuery()
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else {
            throw KeychainError.unexpectedStatus(status)
        }
        guard data.count == 32 else { throw KeychainError.invalidKeyLength(data.count) }
        return SymmetricKey(data: data)
    }

    private func addKey(_ key: SymmetricKey) -> OSStatus {
        var query = baseQuery()
        query[kSecValueData as String] = key.withUnsafeBytes { Data($0) }
        query[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        query[kSecAttrSynchronizable as String] = kCFBooleanFalse
        return SecItemAdd(query as CFDictionary, nil)
    }
}

public enum SealedCodecError: Error, Equatable {
    case badFormat
    case sealFailed
}

/// File format: 4-byte magic "CFX1" followed by the AES-GCM combined box (nonce | ciphertext | tag).
public enum SealedCodec {
    public static let magic = Data([0x43, 0x46, 0x58, 0x31])
    private static let minimumBoxLength = 12 + 16

    public static func seal(_ plaintext: Data, key: SymmetricKey) throws -> Data {
        let box = try AES.GCM.seal(plaintext, using: key)
        guard let combined = box.combined else { throw SealedCodecError.sealFailed }
        return magic + combined
    }

    public static func open(_ sealed: Data, key: SymmetricKey) throws -> Data {
        guard sealed.count >= magic.count + minimumBoxLength, sealed.prefix(magic.count) == magic else {
            throw SealedCodecError.badFormat
        }
        let box = try AES.GCM.SealedBox(combined: Data(sealed.dropFirst(magic.count)))
        return try AES.GCM.open(box, using: key)
    }
}

/// File writes with complete Data Protection (file is unreadable while the device is locked).
public enum ProtectedFileIO {
    public static func ensureDirectory(_ url: URL) throws {
        try FileManager.default.createDirectory(
            at: url,
            withIntermediateDirectories: true,
            attributes: [FileAttributeKey.protectionKey: FileProtectionType.complete]
        )
    }

    public static func write(_ data: Data, to url: URL) throws {
        try data.write(to: url, options: [.atomic, .completeFileProtection])
    }
}
