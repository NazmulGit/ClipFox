// Shared helpers for the account-sync tests (CF-SM1). Vectors are read in place from docs/sync-vectors (located from
// #filePath, never copied). Every key, account and clip here is synthetic ("TEST ONLY - never real keys").
import Foundation
import CryptoKit
@testable import ClipFoxCore

enum ASV {
    struct VectorError: Error, CustomStringConvertible {
        let description: String
        init(_ d: String) { description = d }
    }

    static let vectorsDir: URL = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()        // ClipFoxCoreTests
        .deletingLastPathComponent()        // Tests
        .deletingLastPathComponent()        // repository root
        .appendingPathComponent("docs/sync-vectors", isDirectory: true)

    static func load(_ name: String) throws -> [String: Any] {
        let data = try Data(contentsOf: vectorsDir.appendingPathComponent(name))
        guard let o = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw VectorError("not an object: \(name)") }
        return o
    }

    static func obj(_ o: Any?, _ k: String) throws -> [String: Any] {
        guard let d = o as? [String: Any], let v = d[k] as? [String: Any] else { throw VectorError("missing object \(k)") }
        return v
    }

    static func arr(_ o: Any?, _ k: String) throws -> [[String: Any]] {
        guard let d = o as? [String: Any], let v = d[k] as? [Any] else { throw VectorError("missing array \(k)") }
        return v.compactMap { $0 as? [String: Any] }
    }

    static func str(_ o: Any?, _ k: String) throws -> String {
        guard let d = o as? [String: Any], let v = d[k] as? String else { throw VectorError("missing string \(k)") }
        return v
    }

    static func optStr(_ o: Any?, _ k: String) -> String? { (o as? [String: Any])?[k] as? String }

    static func int(_ o: Any?, _ k: String) throws -> Int64 {
        guard let d = o as? [String: Any], let v = d[k] as? NSNumber else { throw VectorError("missing number \(k)") }
        return v.int64Value
    }

    static func bool(_ o: Any?, _ k: String) throws -> Bool {
        guard let d = o as? [String: Any], let v = d[k] as? Bool else { throw VectorError("missing bool \(k)") }
        return v
    }

    static func hex(_ s: String) throws -> [UInt8] {
        guard let b = ASBytes.fromHex(s) else { throw VectorError("bad hex") }
        return b
    }

    static func hex(_ o: Any?, _ k: String) throws -> [UInt8] { try hex(try str(o, k)) }

    static func utf8(_ s: String) -> [UInt8] { Array(s.utf8) }

    /// "<Type>:<CODE>" of a thrown account-sync error, mapped to the C# exception names used by the vectors.
    static func reason(_ error: Error) -> String {
        switch error {
        case let e as AccountSyncCryptoError: return "AccountSyncCryptoException:" + e.code
        case let e as AccountSyncRosterError: return "RosterException:" + e.code
        case let e as AccountSyncRelayError: return "RelayException:" + e.code
        case let e as AccountSyncError: return "AccountSyncException:" + e.code
        default: return "Other:" + String(describing: type(of: error))
        }
    }

    static func outcome(_ body: () throws -> Void) -> String {
        do { try body(); return "OK" } catch { return reason(error) }
    }

    /// Fixed clock of the vectors: 2026-12-07T12:00:00Z.
    static let clock = Date(timeIntervalSince1970: 1_796_644_800)

    static func tempDir(_ label: String) throws -> URL {
        let u = FileManager.default.temporaryDirectory.appendingPathComponent("clipfox-accountsync-\(label)-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
        return u
    }
}

/// The synthetic fixture devices / SRKs of one vector file.
struct ASFixtures {
    let account: String
    let devices: [[String: Any]]
    let srks: [[String: Any]]

    init(_ file: [String: Any]) throws {
        let f = try ASV.obj(file, "fixtures")
        account = try ASV.str(f, "account")
        devices = try ASV.arr(f, "devices")
        srks = (try? ASV.arr(f, "srks")) ?? []
    }

    func device(_ name: String) throws -> [String: Any] {
        guard let d = devices.first(where: { ($0["name"] as? String) == name }) else { throw ASV.VectorError("no fixture device \(name)") }
        return d
    }

    func deviceId(_ name: String) throws -> String { try ASV.str(try device(name), "deviceId") }
    func dikScalar(_ name: String) throws -> [UInt8] { try ASV.hex(try ASV.obj(try device(name), "dik"), "scalar") }
    func dekScalar(_ name: String) throws -> [UInt8] { try ASV.hex(try ASV.obj(try device(name), "dek"), "scalar") }
    func dikPub(_ name: String) throws -> [UInt8] { try ASV.hex(try ASV.obj(try device(name), "dik"), "publicKey") }
    func dekPub(_ name: String) throws -> [UInt8] { try ASV.hex(try ASV.obj(try device(name), "dek"), "publicKey") }

    func srk(_ epoch: Int64) throws -> [UInt8] {
        guard let s = srks.first(where: { ($0["epoch"] as? NSNumber)?.int64Value == epoch }) else { throw ASV.VectorError("no srk \(epoch)") }
        return try ASV.hex(s, "srk")
    }

    func epochKeys(_ epoch: Int64) throws -> AccountSyncEpochKeys { try AccountSyncEpochKeys(epoch: UInt32(epoch), srk: try srk(epoch)) }

    /// Fixture whose DEK public key is `pub` (devices and the recovery keys rk1 / rk2).
    func nameForDek(_ pub: [UInt8]) throws -> String {
        for d in devices {
            if let dek = d["dek"] as? [String: Any], let p = dek["publicKey"] as? String, p == ASBytes.hex(pub), let n = d["name"] as? String { return n }
        }
        throw ASV.VectorError("no fixture with that DEK")
    }

    func signingKey(_ name: String) throws -> P256.Signing.PrivateKey { try AccountSyncP256.signingKey(scalar: try dikScalar(name)) }
    func agreementKey(_ name: String) throws -> P256.KeyAgreement.PrivateKey { try AccountSyncP256.agreementKey(scalar: try dekScalar(name)) }
}

/// A signed roster entry from a vector record ({body, sig, coSig}).
func asSignedEntry(_ e: [String: Any]) throws -> AccountSyncSignedEntry {
    let co = ASV.optStr(e, "coSig")
    return AccountSyncSignedEntry(body: try ASV.hex(e, "body"), sig: try ASV.hex(e, "sig"), coSig: try co.map { try ASV.hex($0) })
}

/// Runs one engine vector case (negative.json engineCases, rotation.json engine) and returns what the vectors compare.
struct ASEngineOutcome {
    var resumed: Bool
    var status: String
    var received: Int
    var drops: [String: Int]
    var tamper: [String]
    var keysReceived: [String]
    var clipsInStore: Int
}

func asRunEngineCase(_ c: [String: Any], fixtures fx: ASFixtures, rosterSource: [[String: Any]]) throws -> ASEngineOutcome {
    let devName = try ASV.str(c, "device")
    let devId = try fx.deviceId(devName)
    let keys = AccountSyncKeychainKeyStore.inMemory()
    try keys.importKeys(devId, dikScalar: try fx.dikScalar(devName), dekScalar: try fx.dekScalar(devName))
    var settings = AccountSyncSettings()
    try settings.turnOn(.manualOnly, now: ASV.clock)
    let settingsStore = InMemoryAccountSyncSettingsStore(settings)

    let storage = AccountSyncMemoryRelay.Storage()
    storage.accountId = fx.account
    let rosterSpec = try ASV.obj(c, "roster")
    let prefix = Int(try ASV.int(rosterSpec, "prefix"))
    var entries = try rosterSource.prefix(prefix).map(asSignedEntry)
    if let append = rosterSpec["append"] as? [Any] {
        entries += try append.compactMap { $0 as? [String: Any] }.map(asSignedEntry)
    }
    storage.roster = entries
    for w in try ASV.arr(c, "wraps") {
        storage.wraps.append((to: devId, from: "relay", wrap: AccountSyncKeyWrap(body: try ASV.hex(w, "body"), sig: try ASV.hex(w, "sig"))))
    }
    for (i, it) in try ASV.arr(c, "items").enumerated() {
        guard let id = AccountSyncIds.guidBytes(try ASV.str(it, "recordItemId")) else { throw ASV.VectorError("bad item id") }
        storage.items.append((sender: "relay", item: AccountSyncStoredItem(seq: Int64(i + 1), itemId: id, envelope: try ASV.hex(it, "envelope"),
                                                                            expiresAt: ASV.clock.addingTimeInterval(30 * 86_400))))
    }
    storage.nextSeq = Int64(storage.items.count)
    let relay = AccountSyncMemoryRelay(storage: storage)

    let p = try ASV.obj(c, "persisted")
    let processed = (p["processed"] as? [String]) ?? []
    let persisted = AccountSyncPersistedState(accountId: fx.account, deviceId: devId, status: .active, pinnedGenesis: try ASV.str(p, "genesis"),
                                              headSeq: try ASV.int(p, "headSeq"), headHash: try ASV.str(p, "headHash"), processed: processed)
    let inbox = InMemoryAccountSyncInbox()
    let engine = AccountSyncEngine(device: AccountSyncDeviceInfo(id: devId, name: "Synthetic device \(devName)", platform: "macos", isMobile: false),
                                   settings: settingsStore, keys: keys, relay: relay, inbox: inbox,
                                   stateStore: InMemoryAccountSyncStateStore(persisted), now: { ASV.clock })
    for e in (c["srkEpochs"] as? [NSNumber]) ?? [] { try engine.installSrkForTesting(epoch: e.uint32Value, srk: try fx.srk(e.int64Value)) }
    let resumed = try engine.resume()
    let r = engine.syncRound()
    let statusName: String
    switch r.status {
    case .active: statusName = "Active"
    case .possibleTampering: statusName = "PossibleTampering"
    case .removedFromSync: statusName = "RemovedFromSync"
    case .awaitingApproval: statusName = "AwaitingApproval"
    case .awaitingRecoveryConfirmation: statusName = "AwaitingRecoveryConfirmation"
    case .off: statusName = "Off"
    }
    return ASEngineOutcome(resumed: resumed, status: statusName, received: engine.receivedCount, drops: engine.drops,
                           tamper: engine.events.filter { $0.hasPrefix("ROSTER_TAMPER_") },
                           keysReceived: engine.events.filter { $0.hasPrefix("KEY_RECEIVED") },
                           clipsInStore: inbox.clips.count)
}

func asExpectedEngine(_ c: [String: Any]) throws -> ASEngineOutcome {
    let e = try ASV.obj(c, "expect")
    var drops: [String: Int] = [:]
    for (k, v) in (e["drops"] as? [String: Any]) ?? [:] { drops[k] = (v as? NSNumber)?.intValue ?? -1 }
    return ASEngineOutcome(resumed: try ASV.bool(e, "resumed"), status: try ASV.str(e, "status"), received: Int(try ASV.int(e, "received")),
                           drops: drops, tamper: (e["tamper"] as? [String]) ?? [], keysReceived: (e["keysReceived"] as? [String]) ?? [],
                           clipsInStore: Int(try ASV.int(e, "clipsInStore")))
}

/// A synthetic outbound candidate (text only).
func asTextCandidate(_ text: String, sourceApp: String? = nil, captureTypes: [String] = []) -> AccountSyncOutboundCandidate {
    AccountSyncOutboundCandidate(formats: [SyncFormat(type: ClipUTI.plainText, data: Data(text.utf8))], description: text,
                                 date: ASV.clock, sourceApp: sourceApp, captureTypes: captureTypes)
}

/// Mutable test clock (engines and relays read it through a closure).
final class ASClock {
    var now: Date
    init(_ d: Date = ASV.clock) { now = d }
    func advance(_ s: TimeInterval) { now = now.addingTimeInterval(s) }
}

/// One synthetic device: in-memory keys, settings, state and inbox; any transport. Consent is given unless `consent: false`.
final class ASTestDevice {
    let id: String
    let keys: AccountSyncKeychainKeyStore
    let settings: InMemoryAccountSyncSettingsStore
    let state: InMemoryAccountSyncStateStore
    let inbox: InMemoryAccountSyncInbox
    let relay: AccountSyncTransport
    let engine: AccountSyncEngine

    init(_ name: String, relay: AccountSyncTransport, clock: ASClock, consent: Bool = true, mode: AccountSyncMode = .manualOnly,
         platform: String = "macos", isMobile: Bool = false, configure: (inout AccountSyncSettings) -> Void = { _ in }) throws {
        let newId = AccountSyncIds.newDeviceId()
        let k = AccountSyncKeychainKeyStore.inMemory()
        var s = AccountSyncSettings()
        if consent { try s.turnOn(mode, now: clock.now) }
        configure(&s)
        let store = InMemoryAccountSyncSettingsStore(s)
        let st = InMemoryAccountSyncStateStore()
        let ib = InMemoryAccountSyncInbox()
        let e = AccountSyncEngine(device: AccountSyncDeviceInfo(id: newId, name: "Synthetic device " + name, platform: platform, isMobile: isMobile),
                                  settings: store, keys: k, relay: relay, inbox: ib, stateStore: st, now: { clock.now })
        id = newId; keys = k; settings = store; state = st; inbox = ib; self.relay = relay; engine = e
    }

    /// First device of a new account, recovery key confirmed. Returns the recovery key text.
    @discardableResult
    func startAccount() throws -> String {
        let setup = try engine.turnOnAsFirstDevice()
        try engine.confirmRecoveryKeySaved(groupA: setup.confirmGroupA, typedA: AccountSyncRecoveryKey.group(setup.recoveryKey, setup.confirmGroupA),
                                           groupB: setup.confirmGroupB, typedB: AccountSyncRecoveryKey.group(setup.recoveryKey, setup.confirmGroupB))
        return setup.recoveryKey
    }

    /// The held SRK of `epoch` (test inspection only).
    func srk(_ epoch: UInt32) -> [UInt8]? { keys.secret(id, "srk-" + String(epoch)) }
}

/// `joiner` asks to join; `approver` compares the safety code and approves; `joiner` picks up the roster and its keys.
func asPair(approver: ASTestDevice, joiner: ASTestDevice) throws {
    let ticket = try joiner.engine.requestJoin()
    let pending = try approver.engine.pendingJoins()
    guard let p = pending.first(where: { $0.deviceId == joiner.id }) else { throw ASV.VectorError("join request not visible") }
    guard p.safetyCode == ticket.safetyCode else { throw ASV.VectorError("safety codes differ") }
    try approver.engine.approve(deviceId: joiner.id, safetyCode: ticket.safetyCode)
    joiner.engine.syncRound()
}

/// Clip texts in an inbox, in arrival order.
func asTexts(_ inbox: InMemoryAccountSyncInbox) -> [String] {
    inbox.clips.compactMap { c in c.clip.formats.first { $0.type == ClipUTI.plainText }.map { String(decoding: $0.data, as: UTF8.self) } }
}
