// UpgradingKeychain.swift — generic-password access with a one-time upgrade from the Keychain service used by earlier
// versions. Pure logic over an injectable `KeychainBackend`, so tests never touch the real Keychain (the app plugs in
// a Security.framework backend). Secret values are never logged.
//
// Reading `account`:
//  1. read it under `service`; found → done;
//  2. otherwise, unless this account is already marked as upgraded, read it under `legacyService`; when found, write
//     it to `service`, read it back and compare; on success mark the account as upgraded, so only `service` is used
//     from then on. The legacy item is left in place (secrets are never deleted by the upgrade);
//  3. if the copy cannot be written or verified, the legacy value is still returned (the app keeps working), an
//     unverified copy is removed again, and the copy is retried on the next read.
// Writing or deleting an account also marks it as upgraded, so a value the user replaced or removed can never come
// back from the legacy item.
import Foundation

public enum KeychainReadResult: Equatable, Sendable {
    case found(Data)
    /// The item does not exist (the only definitive negative answer).
    case notFound
    /// Any other failure (access denied, user cancelled the prompt, Keychain locked): transient.
    case failed(Int32)
}

public struct KeychainBackendError: Error, Equatable, LocalizedError {
    public let status: Int32
    public init(status: Int32) { self.status = status }
    public var errorDescription: String? { "Keychain error \(status)" }
}

/// Minimal generic-password store. The production implementation uses SecItem*; tests use an in-memory one.
public protocol KeychainBackend: Sendable {
    func read(service: String, account: String) -> KeychainReadResult
    func write(_ data: Data, service: String, account: String) throws
    /// Existence check that does not fetch the secret (no access prompt).
    func exists(service: String, account: String) -> Bool
    func delete(service: String, account: String)
}

/// Remembers which accounts no longer consult the legacy service.
public protocol KeychainUpgradeMarkers: Sendable {
    func isUpgraded(service: String, account: String) -> Bool
    func markUpgraded(service: String, account: String)
}

/// Markers kept in UserDefaults (`keychainUpgraded.<service>.<account>`).
public struct DefaultsKeychainUpgradeMarkers: KeychainUpgradeMarkers, @unchecked Sendable {
    let defaults: UserDefaults
    public init(defaults: UserDefaults) { self.defaults = defaults }
    static func key(_ service: String, _ account: String) -> String { "keychainUpgraded.\(service).\(account)" }
    public func isUpgraded(service: String, account: String) -> Bool { defaults.bool(forKey: Self.key(service, account)) }
    public func markUpgraded(service: String, account: String) { defaults.set(true, forKey: Self.key(service, account)) }
}

public struct UpgradingKeychain: Sendable {
    public let service: String
    public let legacyService: String?
    public let backend: KeychainBackend
    public let markers: KeychainUpgradeMarkers
    /// Called after a legacy item was copied to `service` (account name only, never the value).
    public var onUpgrade: (@Sendable (String) -> Void)?

    public init(service: String, legacyService: String?, backend: KeychainBackend, markers: KeychainUpgradeMarkers,
                onUpgrade: (@Sendable (String) -> Void)? = nil) {
        self.service = service
        self.legacyService = legacyService
        self.backend = backend
        self.markers = markers
        self.onUpgrade = onUpgrade
    }

    /// The legacy service to consult for `account`, or nil once the account is upgraded (or there is none).
    private func legacy(for account: String) -> String? {
        guard let legacyService, legacyService != service, !markers.isUpgraded(service: service, account: account) else { return nil }
        return legacyService
    }

    public func read(account: String) -> KeychainReadResult {
        let current = backend.read(service: service, account: account)
        guard case .notFound = current, let legacyService = legacy(for: account) else { return current }
        let old = backend.read(service: legacyService, account: account)
        guard case .found(let value) = old else { return old }
        do {
            try backend.write(value, service: service, account: account)
            if case .found(let copy) = backend.read(service: service, account: account), copy == value {
                markers.markUpgraded(service: service, account: account)
                onUpgrade?(account)
            } else {
                backend.delete(service: service, account: account)   // unverified copy: drop it, retry next read
            }
        } catch {
            // Keep working with the legacy value; the copy is retried on the next read.
        }
        return .found(value)
    }

    public func get(account: String) -> Data? {
        if case .found(let d) = read(account: account) { return d }
        return nil
    }

    public func write(_ data: Data, account: String) throws {
        try backend.write(data, service: service, account: account)
        markers.markUpgraded(service: service, account: account)
    }

    public func exists(account: String) -> Bool {
        if backend.exists(service: service, account: account) { return true }
        guard let legacyService = legacy(for: account) else { return false }
        return backend.exists(service: legacyService, account: account)
    }

    /// Removes the item under `service` only; the legacy item (if any) is left alone but no longer consulted.
    public func delete(account: String) {
        backend.delete(service: service, account: account)
        markers.markUpgraded(service: service, account: account)
    }
}

/// In-memory backend (tests, offscreen proofs). Thread-safe.
public final class InMemoryKeychainBackend: KeychainBackend, @unchecked Sendable {
    private let lock = NSLock()
    private var items: [String: Data] = [:]
    private var failingReads: [String: Int32] = [:]
    /// When true every write throws (simulates a locked Keychain).
    public var failWrites = false
    /// When true, writes store a corrupted copy (simulates a copy that fails verification).
    public var corruptWrites = false

    public init() {}
    private static func k(_ s: String, _ a: String) -> String { s + "\u{0}" + a }

    public func read(service: String, account: String) -> KeychainReadResult {
        lock.lock(); defer { lock.unlock() }
        if let status = failingReads[Self.k(service, account)] { return .failed(status) }
        return items[Self.k(service, account)].map { .found($0) } ?? .notFound
    }

    public func write(_ data: Data, service: String, account: String) throws {
        lock.lock(); defer { lock.unlock() }
        if failWrites { throw KeychainBackendError(status: -25308) }
        items[Self.k(service, account)] = corruptWrites ? Data(data.reversed()) + Data([0]) : data
    }

    public func exists(service: String, account: String) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return items[Self.k(service, account)] != nil
    }

    public func delete(service: String, account: String) {
        lock.lock(); defer { lock.unlock() }
        items[Self.k(service, account)] = nil
    }

    /// Test helper: marks reads of `account` under `service` as failing with `status` (nil clears it).
    public func setFailingRead(_ status: Int32?, service: String, account: String) {
        lock.lock(); defer { lock.unlock() }
        failingReads[Self.k(service, account)] = status
    }
}
