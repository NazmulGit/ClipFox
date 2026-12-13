// DeviceKeyStore.swift — where a device keeps its private keys and the epoch keys (SRKs) it received (spec §3.2).
//
// Keys never leave the store as bytes except through `sign` / `openWrap` and the SRK secrets the engine needs to derive
// epoch keys. The Keychain-backed store uses the existing `KeychainBackend` abstraction (UpgradingKeychain.swift): the app
// plugs in its Security.framework backend (Sources/ClipFox/Services/Keychain.swift), tests plug in
// `InMemoryKeychainBackend`. Nothing here logs a key.

import Foundation
import CryptoKit

public protocol AccountSyncDeviceKeyStore: AnyObject {
    /// True when the device's identity keys exist.
    func hasKeys(_ deviceId: String) -> Bool
    /// The device's public DIK and DEK (65-byte points); creates the keys on first use.
    func publicKeys(_ deviceId: String) throws -> (dik: [UInt8], dek: [UInt8])
    /// P1363 signature with the DIK.
    func sign(_ deviceId: String, _ data: [UInt8]) throws -> [UInt8]
    /// HPKE-opens a key wrap addressed to this device with its DEK.
    func openWrap(_ deviceId: String, _ body: AccountSyncKeyWrapBody, account: String) throws -> [UInt8]
    func putSecret(_ deviceId: String, _ name: String, _ value: [UInt8]) throws
    func secret(_ deviceId: String, _ name: String) -> [UInt8]?
    func secretNames(_ deviceId: String) -> [String]
    /// Deletes every key and secret of the device ("Leave sync").
    func destroy(_ deviceId: String)
}

/// Device key store over a generic-password backend. Items (account names under one service):
///   "<id>.dik", "<id>.dek"        32-byte private scalars
///   "<id>.secret.<name>"          secrets (SRKs: "srk-<epoch>")
///   "<id>.secrets"                index of secret names (the backend cannot enumerate), newline-separated
public final class AccountSyncKeychainKeyStore: AccountSyncDeviceKeyStore {
    public static let defaultService = "app.clipfox.account-sync"
    private let backend: KeychainBackend
    private let service: String

    public init(backend: KeychainBackend, service: String = AccountSyncKeychainKeyStore.defaultService) {
        self.backend = backend
        self.service = service
    }

    /// For tests: a store over an in-memory backend.
    public static func inMemory() -> AccountSyncKeychainKeyStore { AccountSyncKeychainKeyStore(backend: InMemoryKeychainBackend()) }

    private func read(_ account: String) -> [UInt8]? {
        if case .found(let d) = backend.read(service: service, account: account) { return Array(d) }
        return nil
    }

    /// Writes and reads the item back (the UpgradingKeychain convention): a copy that does not verify is removed and the
    /// write fails, so a key is never "saved" in a form that cannot be read.
    private func write(_ account: String, _ value: [UInt8]) throws {
        do { try backend.write(Data(value), service: service, account: account) } catch { throw AccountSyncError("KEYSTORE_WRITE_FAILED") }
        guard read(account) == value else {
            backend.delete(service: service, account: account)
            throw AccountSyncError("KEYSTORE_VERIFY_FAILED")
        }
    }

    private func signingKey(_ id: String) throws -> P256.Signing.PrivateKey {
        guard let s = read(id + ".dik") else { throw AccountSyncError("NO_DEVICE_KEY") }
        return try AccountSyncP256.signingKey(scalar: s)
    }

    private func agreementKey(_ id: String) throws -> P256.KeyAgreement.PrivateKey {
        guard let s = read(id + ".dek") else { throw AccountSyncError("NO_DEVICE_KEY") }
        return try AccountSyncP256.agreementKey(scalar: s)
    }

    public func hasKeys(_ deviceId: String) -> Bool {
        backend.exists(service: service, account: deviceId + ".dik") && backend.exists(service: service, account: deviceId + ".dek")
    }

    public func publicKeys(_ deviceId: String) throws -> (dik: [UInt8], dek: [UInt8]) {
        if !hasKeys(deviceId) {
            try write(deviceId + ".dik", Array(P256.Signing.PrivateKey().rawRepresentation))
            try write(deviceId + ".dek", Array(P256.KeyAgreement.PrivateKey().rawRepresentation))
        }
        return (AccountSyncP256.publicKey(try signingKey(deviceId)), AccountSyncP256.publicKey(try agreementKey(deviceId)))
    }

    /// Imports fixed private scalars (vector tests use the synthetic fixture keys).
    public func importKeys(_ deviceId: String, dikScalar: [UInt8], dekScalar: [UInt8]) throws {
        _ = try AccountSyncP256.signingKey(scalar: dikScalar)
        _ = try AccountSyncP256.agreementKey(scalar: dekScalar)
        try write(deviceId + ".dik", dikScalar)
        try write(deviceId + ".dek", dekScalar)
    }

    public func sign(_ deviceId: String, _ data: [UInt8]) throws -> [UInt8] {
        try AccountSyncP256.sign(try signingKey(deviceId), data)
    }

    public func openWrap(_ deviceId: String, _ body: AccountSyncKeyWrapBody, account: String) throws -> [UInt8] {
        try AccountSyncKeyWrap.open(body, recipient: try agreementKey(deviceId), account: account, to: deviceId)
    }

    public func secretNames(_ deviceId: String) -> [String] {
        guard let d = read(deviceId + ".secrets") else { return [] }
        return String(decoding: d, as: UTF8.self).split(separator: "\n").map(String.init)
    }

    public func putSecret(_ deviceId: String, _ name: String, _ value: [UInt8]) throws {
        guard !name.isEmpty, !name.contains("\n") else { throw AccountSyncError("SECRET_NAME_BAD") }
        try write(deviceId + ".secret." + name, value)
        var names = secretNames(deviceId)
        if !names.contains(name) {
            names.append(name)
            try write(deviceId + ".secrets", Array(names.joined(separator: "\n").utf8))
        }
    }

    public func secret(_ deviceId: String, _ name: String) -> [UInt8]? { read(deviceId + ".secret." + name) }

    public func destroy(_ deviceId: String) {
        for n in secretNames(deviceId) { backend.delete(service: service, account: deviceId + ".secret." + n) }
        for suffix in [".secrets", ".dik", ".dek"] { backend.delete(service: service, account: deviceId + suffix) }
    }
}
