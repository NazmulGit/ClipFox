// AccountSyncRelay.swift — what the engine needs from a relay (C# ISyncTransport, synchronous here), and an in-memory relay
// for tests and loopback. The only real transport in this release is the folder relay (FolderRelay.swift): files in a folder
// the user picked. There is no hosted relay, no sign-in and no network code.
//
// A relay only stores opaque, signed or encrypted objects. It can withhold, delete or replay them (availability), but every
// object is verified by the engine (roster chain, signatures, AEAD, replay sets), so it cannot forge or read anything.

import Foundation

public struct AccountSyncStoredItem: Equatable, Sendable {
    public let seq: Int64
    public let itemId: [UInt8]
    public let envelope: [UInt8]
    public let expiresAt: Date
    public init(seq: Int64, itemId: [UInt8], envelope: [UInt8], expiresAt: Date) {
        self.seq = seq; self.itemId = itemId; self.envelope = envelope; self.expiresAt = expiresAt
    }
    public var itemIdString: String { AccountSyncIds.guidString(itemId, uppercase: false) }
}

public struct AccountSyncItemPage: Equatable, Sendable {
    public let items: [AccountSyncStoredItem]
    public let cursor: String
    public let more: Bool
    public init(items: [AccountSyncStoredItem], cursor: String, more: Bool) { self.items = items; self.cursor = cursor; self.more = more }
}

public struct AccountSyncPutResult: Equatable, Sendable {
    public let stored: Bool
    public let duplicate: Bool
    public let trimmedOldest: Int
    public init(stored: Bool, duplicate: Bool, trimmedOldest: Int) { self.stored = stored; self.duplicate = duplicate; self.trimmedOldest = trimmedOldest }
}

/// Relay operations. Implementations throw `AccountSyncRelayError` with a code only.
public protocol AccountSyncTransport: AnyObject {
    /// True when the relay measures the pending-join TTL itself (from first sight), so the approver does not use the
    /// requester's clock (folder relay).
    var joinExpiryByTransport: Bool { get }
    /// The account id of the relay; with `create` a new random one is made when there is none (first device).
    func ensureAccount(create: Bool) throws -> String
    /// Binds this relay instance to one device of the account.
    func registerDevice(_ deviceId: String) throws
    func roster() throws -> [AccountSyncSignedEntry]
    func appendRoster(_ entry: AccountSyncSignedEntry) throws
    func postJoinRequest(_ request: AccountSyncSignedJoin) throws
    func pendingJoins() throws -> [AccountSyncSignedJoin]
    func denyJoin(_ deviceId: String) throws
    func removeJoin(_ deviceId: String) throws
    func putWrap(to deviceId: String, _ wrap: AccountSyncKeyWrap) throws
    func wraps() throws -> [AccountSyncKeyWrap]
    func deleteWraps(for deviceId: String) throws
    func putItem(_ envelope: [UInt8], itemId: [UInt8], dedupeTag: String, expiresAt: Date, replace: Bool) throws -> AccountSyncPutResult
    func items(cursor: String?) throws -> AccountSyncItemPage
    func deleteItem(_ itemId: [UInt8]) throws
    func putRecovery(_ record: AccountSyncRecoveryRecord) throws
    func recovery() throws -> AccountSyncRecoveryRecord?
}

/// In-memory relay shared by several engines in one process (tests, loopback). It stores what it is given and applies the
/// same structural checks as the folder relay where they matter to the engine (chain continuity, item header vs id).
/// Not thread-safe: use it from one thread.
public final class AccountSyncMemoryRelay: AccountSyncTransport {
    public final class Storage {
        public var accountId: String?
        public var roster: [AccountSyncSignedEntry] = []
        public var joins: [String: AccountSyncSignedJoin] = [:]
        public var denied: Set<String> = []
        public var wraps: [(to: String, from: String, wrap: AccountSyncKeyWrap)] = []
        public var items: [(sender: String, item: AccountSyncStoredItem)] = []
        public var recovery: AccountSyncRecoveryRecord?
        public var nextSeq: Int64 = 0
        /// Number of relay calls (consent tests: nothing may touch the relay while sync is OFF).
        public var calls = 0
        public init() {}
    }

    public let storage: Storage
    public private(set) var deviceId: String?
    public var joinExpiryByTransport: Bool { false }

    public init(storage: Storage = Storage()) { self.storage = storage }

    private func touch() { storage.calls += 1 }

    private func bound() throws -> String {
        guard let d = deviceId else { throw AccountSyncRelayError("SESSION_UNBOUND") }
        return d
    }

    public func ensureAccount(create: Bool) throws -> String {
        touch()
        if let a = storage.accountId { return a }
        guard create else { throw AccountSyncRelayError("NO_ACCOUNT") }
        let a = AccountSyncIds.newAccountId()
        storage.accountId = a
        return a
    }

    public func registerDevice(_ deviceId: String) throws {
        touch()
        guard AccountSyncIds.isCanonicalDeviceId(deviceId) else { throw AccountSyncRelayError("DEVICE_ID_BAD") }
        self.deviceId = deviceId
    }

    public func roster() throws -> [AccountSyncSignedEntry] { touch(); return storage.roster }

    public func appendRoster(_ entry: AccountSyncSignedEntry) throws {
        touch()
        guard let e = try? entry.parse() else { throw AccountSyncRelayError("ENTRY_BAD") }
        let head = storage.roster.last?.hash ?? AccountSyncProtocol.genesisPrevHash
        guard e.seq == Int64(storage.roster.count + 1), e.prevHash == head else { throw AccountSyncRelayError("ROSTER_CONFLICT") }
        storage.roster.append(entry)
    }

    public func postJoinRequest(_ request: AccountSyncSignedJoin) throws {
        touch()
        let me = try bound()
        guard let j = try? request.verify(), j.deviceId == me else { throw AccountSyncRelayError("JOIN_BAD") }
        guard !storage.denied.contains(me) else { throw AccountSyncRelayError("JOIN_DENIED") }
        storage.joins[me] = request
    }

    public func pendingJoins() throws -> [AccountSyncSignedJoin] {
        touch()
        return storage.joins.keys.sorted().compactMap { storage.denied.contains($0) ? nil : storage.joins[$0] }
    }

    public func denyJoin(_ deviceId: String) throws { touch(); storage.denied.insert(deviceId); storage.joins[deviceId] = nil }
    public func removeJoin(_ deviceId: String) throws { touch(); storage.joins[deviceId] = nil }

    public func putWrap(to deviceId: String, _ wrap: AccountSyncKeyWrap) throws {
        touch()
        let me = try bound()
        storage.wraps.append((to: deviceId, from: me, wrap: wrap))
    }

    public func wraps() throws -> [AccountSyncKeyWrap] {
        touch()
        let me = try bound()
        return storage.wraps.filter { $0.to == me }.map { $0.wrap }
    }

    public func deleteWraps(for deviceId: String) throws {
        touch()
        let me = try bound()
        storage.wraps.removeAll { $0.to == deviceId && $0.from == me }
    }

    public func putItem(_ envelope: [UInt8], itemId: [UInt8], dedupeTag: String, expiresAt: Date, replace: Bool) throws -> AccountSyncPutResult {
        touch()
        let me = try bound()
        guard envelope.count <= AccountSyncEnvelope.maxEnvelopeBytes else { throw AccountSyncRelayError("ITEM_TOO_LARGE") }
        guard let h = try? AccountSyncEnvelope.parseHeader(envelope), h.itemId == itemId, h.senderId == me else {
            throw AccountSyncRelayError("ITEM_BAD")
        }
        if storage.items.contains(where: { $0.item.itemId == itemId }) {
            guard replace else { return AccountSyncPutResult(stored: false, duplicate: true, trimmedOldest: 0) }
            storage.items.removeAll { $0.item.itemId == itemId }
        }
        storage.nextSeq += 1
        storage.items.append((sender: me, item: AccountSyncStoredItem(seq: storage.nextSeq, itemId: itemId, envelope: envelope, expiresAt: expiresAt)))
        return AccountSyncPutResult(stored: true, duplicate: false, trimmedOldest: 0)
    }

    /// Cursor "m1;<seq>": items with a higher relay sequence number.
    public func items(cursor: String?) throws -> AccountSyncItemPage {
        touch()
        var after: Int64 = 0
        if let c = cursor, c.hasPrefix("m1;"), let n = Int64(c.dropFirst(3)) { after = n }
        let list = storage.items.map { $0.item }.filter { $0.seq > after }.sorted { $0.seq < $1.seq }
        let page = Array(list.prefix(AccountSyncFolderLimits.pageSize))
        return AccountSyncItemPage(items: page, cursor: "m1;\(page.last?.seq ?? after)", more: list.count > page.count)
    }

    public func deleteItem(_ itemId: [UInt8]) throws { touch(); storage.items.removeAll { $0.item.itemId == itemId } }
    public func putRecovery(_ record: AccountSyncRecoveryRecord) throws { touch(); storage.recovery = record }
    public func recovery() throws -> AccountSyncRecoveryRecord? { touch(); return storage.recovery }
}
