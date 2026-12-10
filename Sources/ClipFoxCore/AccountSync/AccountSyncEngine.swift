// AccountSyncEngine.swift — account sync for one device (spec §8–§10, §16; C# AccountSyncEngine.cs, receive order mirrored
// exactly so the engine vectors give the same drop counters and tamper events).
//
// Consent first: while settings are OFF (or the consent record is missing / outdated) no entry point touches the relay, the
// key store or the inbox. No timers, no background work: the app calls `syncRound()` while it is in the foreground (iOS:
// foreground only). Events and drop counters carry codes only, never content, names or keys.
// Not thread-safe: call it from one serial queue.

import Foundation
import CryptoKit

public enum AccountSyncStatus: String, Codable, Sendable {
    case off, awaitingRecoveryConfirmation, awaitingApproval, active, possibleTampering, removedFromSync
}

public enum AccountSyncMessage {
    public static let joinExpired = "JOIN_EXPIRED"
    public static let safetyCodeMismatch = "SAFETY_CODE_MISMATCH"
    public static let qrMismatch = "QR_MISMATCH"
    public static let deviceLimit = "DEVICE_LIMIT"
    public static let recoveryKeyWrong = "RECOVERY_KEY_WRONG"
    public static let itemTooLarge = "ITEM_TOO_LARGE"
    public static let possibleTampering = "POSSIBLE_TAMPERING"
}

public struct AccountSyncDeviceInfo: Equatable, Sendable {
    public let id: String
    public var name: String
    public var platform: String
    public var isMobile: Bool
    public init(id: String, name: String, platform: String, isMobile: Bool) {
        self.id = id; self.name = name; self.platform = platform; self.isMobile = isMobile
    }
}

public struct AccountSyncRecoveryKeySetup: Equatable, Sendable {
    /// Shown once; never stored by the engine after confirmation.
    public let recoveryKey: String
    public let confirmGroupA: Int
    public let confirmGroupB: Int
}

public struct AccountSyncJoinTicket: Equatable, Sendable {
    public let safetyCode: String
    public let qrPayload: [UInt8]
}

public struct AccountSyncPendingJoin: Equatable, Sendable {
    public let deviceId: String
    public let name: String
    public let platform: String
    public let safetyCode: String
    public let createdAtMs: Int64
}

public struct AccountSyncRosterDeviceInfo: Equatable, Sendable {
    public let deviceId: String
    public let name: String
    public let platform: String
    public let active: Bool
    public let thisDevice: Bool
    public let viaRecoveryKey: Bool
}

public struct AccountSyncRoundResult: Equatable, Sendable {
    public var sent = 0
    public var received = 0
    public var dropped = 0
    public var tombstoned = 0
    public var status: AccountSyncStatus = .off
}

/// State that survives a restart (no secrets: keys live in the key store).
public struct AccountSyncPersistedState: Codable, Equatable, Sendable {
    public static let maxIds = 20_000
    public var accountId: String
    public var deviceId: String
    public var status: AccountSyncStatus
    public var tamper: Bool
    public var pinnedGenesis: String?
    public var headSeq: Int64
    public var headHash: String
    public var cursor: String?
    public var processed: [String]
    public var sensitive: [String]
    public var acceptedFrom: [String: [String]]

    public init(accountId: String, deviceId: String, status: AccountSyncStatus, tamper: Bool = false, pinnedGenesis: String?,
                headSeq: Int64, headHash: String, cursor: String? = nil, processed: [String] = [], sensitive: [String] = [],
                acceptedFrom: [String: [String]] = [:]) {
        self.accountId = accountId; self.deviceId = deviceId; self.status = status; self.tamper = tamper
        self.pinnedGenesis = pinnedGenesis; self.headSeq = headSeq; self.headHash = headHash; self.cursor = cursor
        self.processed = processed; self.sensitive = sensitive; self.acceptedFrom = acceptedFrom
    }
}

public protocol AccountSyncStateStore: AnyObject {
    func load() -> AccountSyncPersistedState?
    func save(_ state: AccountSyncPersistedState)
    func clear()
}

public final class InMemoryAccountSyncStateStore: AccountSyncStateStore {
    public var state: AccountSyncPersistedState?
    public init(_ state: AccountSyncPersistedState? = nil) { self.state = state }
    public func load() -> AccountSyncPersistedState? { state }
    public func save(_ state: AccountSyncPersistedState) { self.state = state }
    public func clear() { state = nil }
}

// MARK: - Inbox (where received clips go)

public struct AccountSyncReceivedClip: Equatable, Sendable {
    public let itemId: String
    public let senderId: String
    /// Already filtered, hash-checked and sanitised (SyncValidator).
    public let clip: SyncClip
    public let groupName: String?
    /// The sender flagged it as sensitive (sent manually after a warning): keep it local-only / expiring.
    public let sensitive: Bool
}

public enum AccountSyncInboxResult: Sendable { case imported, alreadyPresent, tombstoned }

/// The app's clip store adapter. Called only from `syncRound()` with verified, decrypted, sanitised content.
public protocol AccountSyncInbox: AnyObject {
    func receive(_ clip: AccountSyncReceivedClip) -> AccountSyncInboxResult
    /// "Delete everywhere" from another device: move the clip (by item id, else by content hash) to Trash. Locked clips stay.
    func applyTombstone(deletedItemId: String?, deletedHash: String?)
}

/// In-memory inbox for tests and loopback: deduplicates by content hash, honours tombstones.
public final class InMemoryAccountSyncInbox: AccountSyncInbox {
    public private(set) var clips: [AccountSyncReceivedClip] = []
    public private(set) var deletedHashes: Set<String> = []
    public init() {}

    public func receive(_ clip: AccountSyncReceivedClip) -> AccountSyncInboxResult {
        if deletedHashes.contains(clip.clip.contentHash) { return .tombstoned }
        if clips.contains(where: { $0.clip.contentHash == clip.clip.contentHash }) { return .alreadyPresent }
        clips.append(clip)
        return .imported
    }

    public func applyTombstone(deletedItemId: String?, deletedHash: String?) {
        if let id = deletedItemId, let i = clips.firstIndex(where: { $0.itemId == id }) {
            deletedHashes.insert(clips[i].clip.contentHash)
            clips.remove(at: i)
        } else if let h = deletedHash {
            deletedHashes.insert(h)
            clips.removeAll { $0.clip.contentHash == h }
        }
    }
}

// MARK: - Engine

public final class AccountSyncEngine {
    private static let srkPrefix = "srk-"
    private static let maxEvents = 2_000
    private static let maxPagesPerRound = 1_000

    public let device: AccountSyncDeviceInfo
    public private(set) var settings: AccountSyncSettings
    public private(set) var status: AccountSyncStatus = .off
    public private(set) var accountId: String?
    public private(set) var roster: AccountSyncRosterState?
    public private(set) var events: [String] = []
    public private(set) var drops: [String: Int] = [:]
    public private(set) var sentCount = 0
    public private(set) var receivedCount = 0
    public var isTampered: Bool { tamperFlag }
    public var droppedTotal: Int { drops.values.reduce(0, +) }

    private let settingsStore: AccountSyncSettingsStore
    private let keys: AccountSyncDeviceKeyStore
    private let relay: AccountSyncTransport
    private let inbox: AccountSyncInbox
    private let stateStore: AccountSyncStateStore?
    private let now: () -> Date

    private var epochs: [UInt32: AccountSyncEpochKeys] = [:]
    private var processed: Set<String> = []
    private var sensitiveItems: Set<String> = []
    private var acceptedFrom: [String: Set<[UInt8]>] = [:]
    private var peerViews: [(seq: Int64, head: String)] = []
    private var pinnedGenesis: String?
    private var highSeq: Int64 = 0
    private var highHash = AccountSyncProtocol.genesisPrevHash
    private var cursor: String?
    private var tamperFlag = false
    private var pendingRk: [UInt8]?
    private var pendingRecovery: (sign: P256.Signing.PrivateKey, enc: P256.KeyAgreement.PrivateKey)?
    private var pendingSrk: [UInt8]?
    private var qrSecret: [UInt8]?

    public init(device: AccountSyncDeviceInfo, settings: AccountSyncSettingsStore, keys: AccountSyncDeviceKeyStore,
                relay: AccountSyncTransport, inbox: AccountSyncInbox, stateStore: AccountSyncStateStore? = nil,
                now: @escaping () -> Date = Date.init) {
        self.device = device
        self.settingsStore = settings
        self.settings = settings.load()
        self.keys = keys
        self.relay = relay
        self.inbox = inbox
        self.stateStore = stateStore
        self.now = now
    }

    private var me: String { device.id }
    private var nowMs: Int64 { Int64((now().timeIntervalSince1970 * 1000).rounded(.down)) }

    // MARK: events, drops, tamper

    private func log(_ code: String, _ value: Int64? = nil) {
        events.append(value.map { code + "(\($0))" } ?? code)
        if events.count > Self.maxEvents { events.removeFirst(events.count - Self.maxEvents) }
    }

    private func drop(_ code: String) {
        drops[code, default: 0] += 1
        log("ITEM_DROPPED_" + code)
    }

    private func tamper(_ code: String) {
        if !tamperFlag { log("ROSTER_TAMPER_" + code) }
        tamperFlag = true
        status = .possibleTampering
    }

    // MARK: consent

    /// The consent screen's "Turn on": records consent (current version) and the mode. Creates nothing, touches no relay.
    public func turnOn(_ mode: AccountSyncMode) throws {
        try settings.turnOn(mode, now: now())
        settingsStore.save(settings)
        log("CONSENT_RECORDED")
    }

    /// Stops everything (keys and relay files stay; use `leave()` to remove this device).
    public func turnOff() {
        settings.turnOff()
        settingsStore.save(settings)
        log("SYNC_OFF")
    }

    public func updateSettings(_ change: (inout AccountSyncSettings) -> Void) {
        change(&settings)
        settings.normalize()
        settingsStore.save(settings)
    }

    private func requireConsent() throws {
        guard settings.isOn else { throw AccountSyncError.syncOff }
    }

    private func requireActive() throws {
        try requireConsent()
        if tamperFlag { throw AccountSyncError.possibleTampering }
        guard status == .active, roster?.isActive(me) == true else { throw AccountSyncError.notActive }
    }

    // MARK: keys

    private func srk(_ epoch: UInt32) -> [UInt8]? { keys.secret(me, Self.srkPrefix + String(epoch)) }

    private func storeSrk(_ epoch: UInt32, _ srk: [UInt8]) throws {
        let k = try AccountSyncEpochKeys(epoch: epoch, srk: srk)
        try keys.putSecret(me, Self.srkPrefix + String(epoch), srk)
        epochs[epoch] = k
    }

    private func epochKeys(_ epoch: UInt32) -> AccountSyncEpochKeys? {
        if let k = epochs[epoch] { return k }
        guard let s = srk(epoch), let k = try? AccountSyncEpochKeys(epoch: epoch, srk: s) else { return nil }
        epochs[epoch] = k
        return k
    }

    /// Epochs this device holds keys for, ascending.
    public var heldEpochs: [UInt32] {
        keys.secretNames(me).compactMap { n -> UInt32? in
            guard n.hasPrefix(Self.srkPrefix), let e = UInt32(n.dropFirst(Self.srkPrefix.count)), e > 0 else { return nil }
            return e
        }.sorted()
    }

    private func sign(_ data: [UInt8]) throws -> [UInt8] { try keys.sign(me, data) }

    // MARK: first device and recovery key (spec §10.1)

    /// First device: binds the folder's account (creating it), makes the device keys, the first SRK and the recovery key.
    /// Nothing is written to the roster until `confirmRecoveryKeySaved`.
    public func turnOnAsFirstDevice() throws -> AccountSyncRecoveryKeySetup {
        try requireConsent()
        defer { persist() }
        let account = try relay.ensureAccount(create: true)
        try relay.registerDevice(me)
        guard try relay.roster().isEmpty else { throw AccountSyncError("ACCOUNT_HAS_DEVICES") }
        accountId = account
        _ = try keys.publicKeys(me)
        let rk = AccountSyncRecoveryKey.newKey()
        guard let text = AccountSyncRecoveryKey.format(rk) else { throw AccountSyncError("RECOVERY_KEY_FAILED") }
        pendingRk = rk
        pendingRecovery = (P256.Signing.PrivateKey(), P256.KeyAgreement.PrivateKey())
        pendingSrk = ASBytes.random(32)
        status = .awaitingRecoveryConfirmation
        let groups = AccountSyncRecoveryKey.chars / AccountSyncRecoveryKey.groupSize
        let a = Int.random(in: 0..<groups)
        var b = Int.random(in: 0..<groups)
        while b == a { b = Int.random(in: 0..<groups) }
        log("RECOVERY_KEY_SHOWN")
        return AccountSyncRecoveryKeySetup(recoveryKey: text, confirmGroupA: min(a, b), confirmGroupB: max(a, b))
    }

    /// "I saved my recovery key": two groups typed back. Then genesis and the recovery record go to the relay.
    public func confirmRecoveryKeySaved(groupA: Int, typedA: String?, groupB: Int, typedB: String?) throws {
        try requireConsent()
        defer { persist() }
        guard status == .awaitingRecoveryConfirmation, let rk = pendingRk, let rec = pendingRecovery, let srk1 = pendingSrk,
              let account = accountId, let formatted = AccountSyncRecoveryKey.format(rk) else {
            throw AccountSyncError("NOT_AWAITING_RECOVERY_CONFIRMATION")
        }
        func norm(_ s: String?) -> String { (s ?? "").trimmingCharacters(in: .whitespacesAndNewlines).uppercased() }
        guard norm(typedA) == AccountSyncRecoveryKey.group(formatted, groupA), norm(typedB) == AccountSyncRecoveryKey.group(formatted, groupB) else {
            throw AccountSyncError("RECOVERY_CONFIRMATION_MISMATCH")
        }
        let pub = try keys.publicKeys(me)
        let epoch1 = try AccountSyncEpochKeys(epoch: 1, srk: srk1)
        var e = AccountSyncRosterEntry()
        e.account = account; e.seq = 1; e.prevHash = AccountSyncProtocol.genesisPrevHash; e.type = AccountSyncRosterType.genesis
        e.signer = me; e.deviceId = me; e.dik = pub.dik; e.dek = pub.dek
        e.name = try epoch1.sealMeta(device.name, purpose: "device-name"); e.platform = device.platform; e.epoch = 1
        e.rkSign = AccountSyncP256.publicKey(rec.sign); e.rkEnc = AccountSyncP256.publicKey(rec.enc); e.createdAt = nowMs
        let genesis = try AccountSyncSignedEntry.create(e, sign: sign)
        try relay.appendRoster(genesis)
        try storeSrk(1, srk1)
        var record = AccountSyncRecoveryRecord(box: try AccountSyncRecoveryBox.seal(recoveryKey: rk, accountId: account, sign: rec.sign, enc: rec.enc))
        record.wraps.append(try AccountSyncKeyWrap.create(account: account, from: me, to: AccountSyncKeyWrapBody.toRecovery, epoch: 1, srk: srk1,
                                                          recipientPub: AccountSyncP256.publicKey(rec.enc), createdAtMs: nowMs, sign: sign))
        try relay.putRecovery(record)
        pendingRk = nil
        pendingRecovery = nil
        pendingSrk = nil
        settings.recoveryKeySavedAt = now()
        settingsStore.save(settings)
        try refreshRoster()
        activate()
    }

    private func activate() {
        status = .active
        log("SYNC_ACTIVE")
    }

    // MARK: joining (spec §8)

    /// Another device of the account: posts a join request signed with the new DIK and waits for a trusted device.
    public func requestJoin() throws -> AccountSyncJoinTicket {
        try requireConsent()
        defer { persist() }
        let account = try relay.ensureAccount(create: false)
        try relay.registerDevice(me)
        accountId = account
        let st = try AccountSyncRosterVerifier.verify(try relay.roster(), accountId: account)      // TOFU pin of the genesis
        pinnedGenesis = st.genesisHash
        roster = st
        highSeq = st.headSeq
        highHash = st.headHash
        let pub = try keys.publicKeys(me)
        var r = AccountSyncJoinRequest()
        r.account = account; r.deviceId = me; r.platform = device.platform
        r.name = AccountSyncProtocol.cleanLabel(device.name, SyncLimits.maxDeviceNameChars)
        r.dik = pub.dik; r.dek = pub.dek; r.nonce = ASBytes.random(32); r.createdAt = nowMs
        let req = try AccountSyncSignedJoin.create(r, sign: sign)
        try relay.postJoinRequest(req)
        let secret = ASBytes.random(32)
        guard let qr = AccountSyncQrPayload.create(req, secret: secret) else { throw AccountSyncError("QR_FAILED") }
        qrSecret = secret
        status = .awaitingApproval
        log("JOIN_REQUESTED")
        return AccountSyncJoinTicket(safetyCode: AccountSyncSafetyCode.compute(req, rosterHeadHash: st.headHash), qrPayload: qr)
    }

    public func pendingJoins() throws -> [AccountSyncPendingJoin] {
        try requireActive()
        defer { persist() }
        try refreshRoster()
        guard let st = roster else { return [] }
        var list: [AccountSyncPendingJoin] = []
        for r in try relay.pendingJoins() {
            guard let j = try? r.verify(), j.account == accountId else { log("JOIN_REQUEST_INVALID"); continue }
            list.append(AccountSyncPendingJoin(deviceId: j.deviceId, name: AccountSyncProtocol.cleanLabel(j.name, SyncLimits.maxDeviceNameChars),
                                               platform: AccountSyncProtocol.cleanLabel(j.platform, 32),
                                               safetyCode: AccountSyncSafetyCode.compute(r, rosterHeadHash: st.headHash), createdAtMs: j.createdAt))
        }
        return list
    }

    /// Approve after the user compared the safety code shown on both devices (a wrong code changes nothing).
    public func approve(deviceId: String, safetyCode entered: String) throws {
        try approve(deviceId: deviceId, qr: nil) { req, head in
            AccountSyncSafetyCode.matches(AccountSyncSafetyCode.compute(req, rosterHeadHash: head), entered) ? nil : AccountSyncMessage.safetyCodeMismatch
        }
    }

    /// Approve by the new device's QR payload (hash of its join request + one-time secret).
    public func approve(deviceId: String, qrPayload: [UInt8]) throws {
        try approve(deviceId: deviceId, qr: qrPayload) { req, _ in
            AccountSyncQrPayload.matches(qrPayload, req) ? nil : AccountSyncMessage.qrMismatch
        }
    }

    private func approve(deviceId: String, qr: [UInt8]?, check: (AccountSyncSignedJoin, String) -> String?) throws {
        try requireActive()
        defer { persist() }
        try refreshRoster()
        try requireActive()
        guard let st = roster, let account = accountId else { throw AccountSyncError.notActive }
        guard let req = try relay.pendingJoins().first(where: { (try? $0.verify())?.deviceId == deviceId }) else {
            throw AccountSyncError(AccountSyncMessage.joinExpired)
        }
        let j = try req.verify()
        guard j.account == account else { throw AccountSyncError("JOIN_WRONG_ACCOUNT") }
        if !relay.joinExpiryByTransport && Double(j.createdAt) + AccountSyncLimits.pendingJoinTTL * 1000 <= Double(nowMs) {
            throw AccountSyncError(AccountSyncMessage.joinExpired)
        }
        if let refusal = check(req, st.headHash) {
            log("APPROVAL_REFUSED_" + refusal)
            throw AccountSyncError(refusal)
        }
        guard st.activeCount < min(settings.maxDevices, AccountSyncLimits.hardMaxDevices) else { throw AccountSyncError(AccountSyncMessage.deviceLimit) }
        guard let current = epochKeys(st.epoch) else { throw AccountSyncError("NO_CURRENT_KEY") }
        var e = AccountSyncRosterEntry()
        e.type = AccountSyncRosterType.add; e.deviceId = j.deviceId; e.dik = j.dik; e.dek = j.dek
        e.name = try current.sealMeta(j.name, purpose: "device-name"); e.platform = j.platform; e.epoch = st.epoch
        try append(e)
        let ack = qr.flatMap { AccountSyncQrPayload.ack($0) }
        for ep in heldEpochs {
            guard let s = srk(ep) else { continue }
            try relay.putWrap(to: j.deviceId, try AccountSyncKeyWrap.create(account: account, from: me, to: j.deviceId, epoch: ep, srk: s,
                                                                            recipientPub: j.dek, createdAtMs: nowMs, qrAck: ack, sign: sign))
        }
        try relay.removeJoin(j.deviceId)
        log("DEVICE_APPROVED")
    }

    public func deny(deviceId: String) throws {
        try requireActive()
        defer { persist() }
        try relay.denyJoin(deviceId)
        log("DEVICE_DENIED")
    }

    // MARK: recovery-key join (spec §10.3)

    public func joinWithRecoveryKey(_ text: String) throws {
        guard let rk = AccountSyncRecoveryKey.parse(text) else { throw AccountSyncError(AccountSyncMessage.recoveryKeyWrong) }
        try requireConsent()
        defer { persist() }
        let account = try relay.ensureAccount(create: false)
        try relay.registerDevice(me)
        let st = try AccountSyncRosterVerifier.verify(try relay.roster(), accountId: account)
        guard let record = try relay.recovery() else { throw AccountSyncError("NO_RECOVERY_RECORD") }
        let opened: (sign: P256.Signing.PrivateKey, enc: P256.KeyAgreement.PrivateKey)
        do { opened = try AccountSyncRecoveryBox.open(recoveryKey: rk, accountId: account, box: record.box) } catch {
            throw AccountSyncError(AccountSyncMessage.recoveryKeyWrong)
        }
        guard AccountSyncP256.publicKey(opened.sign) == st.rkSign else { throw AccountSyncError("RECOVERY_KEY_ROTATED") }
        var srks: [UInt32: [UInt8]] = [:]
        for w in record.wraps {
            do {
                let b = try w.parse()
                guard b.account == account, b.to == AccountSyncKeyWrapBody.toRecovery else { continue }
                guard let from = st.devices[b.from], from.isActive, w.verifyFrom(from.dik) else { continue }
                srks[b.epoch] = try AccountSyncKeyWrap.open(b, recipient: opened.enc, account: account, to: AccountSyncKeyWrapBody.toRecovery)
            } catch {
                log("RECOVERY_WRAP_SKIPPED")
            }
        }
        guard let current = srks[st.epoch] else { throw AccountSyncError("RECOVERY_MISSING_CURRENT_EPOCH") }
        let pub = try keys.publicKeys(me)
        var e = AccountSyncRosterEntry()
        e.account = account; e.seq = st.headSeq + 1; e.prevHash = st.headHash; e.type = AccountSyncRosterType.add; e.signer = me
        e.deviceId = me; e.dik = pub.dik; e.dek = pub.dek
        e.name = try AccountSyncEpochKeys(epoch: st.epoch, srk: current).sealMeta(device.name, purpose: "device-name")
        e.platform = device.platform; e.epoch = st.epoch; e.createdAt = nowMs
        let recoverySign = opened.sign
        let entry = try AccountSyncSignedEntry.create(e, sign: sign, coSign: { try AccountSyncP256.sign(recoverySign, $0) })
        try relay.appendRoster(entry)
        for (ep, k) in srks { try storeSrk(ep, k) }
        accountId = account
        pinnedGenesis = st.genesisHash
        try refreshRoster()
        guard roster?.isActive(me) == true, !tamperFlag else { throw AccountSyncError("RECOVERY_JOIN_FAILED") }
        log("JOINED_WITH_RECOVERY_KEY")
        activate()
    }

    // MARK: revocation and rotation (spec §9.3)

    /// Removes a device: revoke entry, rotate (new SRK wrapped only to the remaining devices and the recovery key), and
    /// deletes this device's wraps addressed to it.
    public func revoke(deviceId: String) throws {
        try requireActive()
        defer { persist() }
        try refreshRoster()
        try requireActive()
        guard let st = roster, st.isActive(deviceId) else { throw AccountSyncError("DEVICE_NOT_ACTIVE") }
        guard deviceId != me else { throw AccountSyncError("USE_LEAVE_FOR_THIS_DEVICE") }
        var e = AccountSyncRosterEntry()
        e.type = AccountSyncRosterType.revoke; e.deviceId = deviceId; e.reason = "removed"; e.epoch = st.epoch; e.kept = keptFrom(deviceId)
        try append(e)
        try rotateLocked()
        try? relay.deleteWraps(for: deviceId)
        log("DEVICE_REVOKED")
    }

    public func rotateKeys() throws {
        try requireActive()
        defer { persist() }
        try refreshRoster()
        try requireActive()
        try rotateLocked()
    }

    private func rotateLocked() throws {
        guard let before = roster, let account = accountId else { throw AccountSyncError.notActive }
        guard before.epoch < UInt32.max else { throw AccountSyncError("EPOCH_EXHAUSTED") }
        let next = before.epoch + 1
        let newSrk = ASBytes.random(32)
        var e = AccountSyncRosterEntry()
        e.type = AccountSyncRosterType.rotate; e.epoch = next
        try append(e)
        try storeSrk(next, newSrk)
        guard let st = roster else { throw AccountSyncError.notActive }
        for d in st.devices.values.sorted(by: { $0.addedSeq < $1.addedSeq }) where d.isActive && d.id != me {
            try relay.putWrap(to: d.id, try AccountSyncKeyWrap.create(account: account, from: me, to: d.id, epoch: next, srk: newSrk,
                                                                       recipientPub: d.dek, createdAtMs: nowMs, sign: sign))
        }
        // keep recovery working: a wrap of the new SRK to the recovery encryption key (no recovery key needed)
        if var rec = try relay.recovery() {
            rec.wraps.append(try AccountSyncKeyWrap.create(account: account, from: me, to: AccountSyncKeyWrapBody.toRecovery, epoch: next,
                                                           srk: newSrk, recipientPub: st.rkEnc, createdAtMs: nowMs, sign: sign))
            if rec.wraps.count > AccountSyncRecoveryRecord.maxWraps { rec.wraps.removeFirst(rec.wraps.count - AccountSyncRecoveryRecord.maxWraps) }
            try relay.putRecovery(rec)
        }
        log("KEYS_ROTATED", Int64(next))
    }

    /// "Leave sync on this device": revokes this device (when others remain), deletes its keys, turns sync off.
    public func leave() {
        defer { persist() }
        if status == .active, !tamperFlag, let st = roster, st.isActive(me), st.activeCount > 1 {
            var e = AccountSyncRosterEntry()
            e.type = AccountSyncRosterType.revoke; e.deviceId = me; e.reason = "left"; e.epoch = st.epoch; e.kept = keptFrom(me)
            do { try append(e) } catch { log("LEAVE_REVOKE_FAILED") }
        }
        keys.destroy(me)
        epochs.removeAll()
        roster = nil
        accountId = nil
        stateStore?.clear()
        settings.turnOff()
        settingsStore.save(settings)
        status = .off
        log("LEFT_SYNC")
    }

    private func append(_ entry: AccountSyncRosterEntry, coSign: (([UInt8]) throws -> [UInt8])? = nil) throws {
        guard var st = roster, let account = accountId else { throw AccountSyncError("NO_ROSTER") }
        var e = entry
        e.account = account; e.seq = st.headSeq + 1; e.prevHash = st.headHash; e.signer = me; e.createdAt = nowMs
        let se = try AccountSyncSignedEntry.create(e, sign: sign, coSign: coSign)
        try AccountSyncRosterVerifier.apply(&st, se)            // must be valid for us before anyone else sees it
        try relay.appendRoster(se)
        roster = st
        highSeq = st.headSeq
        highHash = st.headHash
        log("ROSTER_APPENDED", st.headSeq)
    }

    // MARK: status

    public func devices() -> [AccountSyncRosterDeviceInfo] {
        guard let st = roster else { return [] }
        return st.devices.values.sorted { $0.addedSeq < $1.addedSeq }.map { d in
            AccountSyncRosterDeviceInfo(deviceId: d.id, name: epochKeys(d.nameEpoch)?.openMeta(d.nameSealed ?? [], purpose: "device-name") ?? "Device",
                                        platform: d.platform, active: d.isActive, thisDevice: d.id == me, viaRecoveryKey: d.viaRecoveryKey)
        }
    }

    /// This device's key fingerprint (6 × 4 digits) for "This device".
    public func fingerprint() -> String? {
        guard keys.hasKeys(me), let p = try? keys.publicKeys(me) else { return nil }
        return AccountSyncSafetyCode.fingerprint(dik: p.dik, dek: p.dek)
    }

    public func isSensitiveReceived(itemId: String) -> Bool { sensitiveItems.contains(itemId) }

    // MARK: persistence

    public func persistedState() -> AccountSyncPersistedState? {
        guard let account = accountId, status != .off else { return nil }
        return AccountSyncPersistedState(accountId: account, deviceId: me, status: status, tamper: tamperFlag, pinnedGenesis: pinnedGenesis,
                                         headSeq: highSeq, headHash: highHash, cursor: cursor,
                                         processed: Array(processed.prefix(AccountSyncPersistedState.maxIds)),
                                         sensitive: Array(sensitiveItems.prefix(AccountSyncPersistedState.maxIds)),
                                         acceptedFrom: acceptedFrom.mapValues { set in
                                             set.prefix(AccountSyncPersistedState.maxIds).map { AccountSyncIds.guidString($0, uppercase: false) }
                                         })
    }

    private func persist() {
        guard let store = stateStore, let st = persistedState() else { return }
        store.save(st)
    }

    /// Restart path: restores the persisted state and verifies the roster against the persisted head. False when there is
    /// nothing to resume. A roster shorter than, or forked from, the persisted head sets possible tampering.
    @discardableResult
    public func resume() throws -> Bool {
        guard settings.isOn, let p = stateStore?.load(), p.deviceId == me else { return false }
        if p.status == .off || p.status == .awaitingRecoveryConfirmation { return false }
        defer { persist() }
        let account = try relay.ensureAccount(create: false)
        guard account == p.accountId else { log("RESUME_ACCOUNT_CHANGED"); return false }
        try relay.registerDevice(me)
        accountId = account
        pinnedGenesis = p.pinnedGenesis
        highSeq = max(0, p.headSeq)
        highHash = p.headHash
        cursor = p.cursor
        processed.formUnion(p.processed)
        sensitiveItems.formUnion(p.sensitive)
        for (dev, ids) in p.acceptedFrom {
            for g in ids { if let b = AccountSyncIds.guidBytes(g) { acceptedFrom[dev, default: []].insert(b) } }
        }
        status = p.status
        log("STATE_RESUMED", p.headSeq)
        if p.tamper || p.status == .possibleTampering { tamper("PERSISTED"); return true }
        try refreshRoster()
        return true
    }

    // MARK: roster refresh (spec §7.3 pinning and rollback)

    private func refreshRoster() throws {
        guard let account = accountId else { throw AccountSyncError("NOT_SIGNED_IN") }
        let entries: [AccountSyncSignedEntry]
        do { entries = try relay.roster() } catch let e as AccountSyncRelayError where e.code == "ROSTER_FORK" { tamper("ROSTER_FORK"); return }
        let st: AccountSyncRosterState
        do {
            st = try AccountSyncRosterVerifier.verify(entries, accountId: account, pinnedGenesisHash: pinnedGenesis)
        } catch let e as AccountSyncRosterError {
            tamper("ROSTER_INVALID_" + e.code)
            return
        }
        if st.headSeq < highSeq { tamper("ROSTER_ROLLBACK"); return }
        if highSeq > 0 && st.hashAt(highSeq) != highHash { tamper("ROSTER_FORK"); return }
        if pinnedGenesis == nil { pinnedGenesis = st.genesisHash }
        let wasActive = roster?.isActive(me) == true
        roster = st
        if st.headSeq != highSeq { log("ROSTER_APPLIED", st.headSeq) }
        highSeq = st.headSeq
        highHash = st.headHash
        if let d = st.devices[me], !d.isActive {
            status = .removedFromSync
            log("REMOVED_FROM_SYNC")
            return
        }
        if !wasActive && st.isActive(me) && status == .awaitingApproval { activate() }
    }

    // MARK: sync round (spec §16)

    /// One pass: roster, key wraps, incoming items. Never throws; does nothing at all while sync is OFF.
    @discardableResult
    public func syncRound() -> AccountSyncRoundResult {
        var r = AccountSyncRoundResult()
        guard settings.isOn, accountId != nil, status != .off, status != .awaitingRecoveryConfirmation else {
            r.status = status
            return r
        }
        defer { persist() }
        let dropsBefore = droppedTotal
        do {
            if tamperFlag { r.status = status; return r }
            try refreshRoster()
            if tamperFlag || status == .removedFromSync || status == .awaitingApproval { r.status = status; return r }
            try applyWraps()
            try pull(&r)
        } catch {
            log("SYNC_ROUND_FAILED_" + (accountSyncErrorCode(error) ?? "ERROR"))
        }
        r.dropped = droppedTotal - dropsBefore
        r.status = status
        return r
    }

    private func applyWraps() throws {
        guard let st = roster, let account = accountId else { return }
        for w in try relay.wraps() {
            do {
                let b = try w.parse()
                if b.account != account || b.to != me { drop("WRAP_MISROUTED"); continue }
                if srk(b.epoch) != nil { continue }
                guard let from = st.devices[b.from], from.isActive else { drop("WRAP_SIGNER_NOT_TRUSTED"); continue }
                guard w.verifyFrom(from.dik) else { drop("WRAP_SIGNATURE_BAD"); continue }
                if b.epoch > st.epoch || b.epoch == 0 { drop("WRAP_EPOCH_UNKNOWN"); continue }
                let key = try keys.openWrap(me, b, account: account)
                guard key.count == 32 else { drop("WRAP_BAD"); continue }
                try storeSrk(b.epoch, key)
                log("KEY_RECEIVED", Int64(b.epoch))
            } catch is AccountSyncRosterError {
                drop("WRAP_BAD")
            } catch is AccountSyncCryptoError {
                drop("WRAP_BAD")
            }
        }
    }

    private func accepted(_ senderId: String, _ itemId: [UInt8]) { acceptedFrom[senderId, default: []].insert(itemId) }

    /// The newest 5000 item ids accepted from `deviceId`, sorted bytewise, concatenated (nil when none).
    private func keptFrom(_ deviceId: String) -> [UInt8]? {
        guard let set = acceptedFrom[deviceId], !set.isEmpty else { return nil }
        let sorted = set.sorted { $0.lexicographicallyPrecedes($1) }
        return Array(sorted.suffix(AccountSyncRosterEntry.maxKeptItems).joined())
    }

    private func pull(_ r: inout AccountSyncRoundResult) throws {
        var retry: [AccountSyncStoredItem] = []
        peerViews = []
        var pages = 0
        while true {
            let page = try relay.items(cursor: cursor)
            for item in page.items {
                if processItem(item, &r) == .retry { retry.append(item) }
            }
            cursor = page.cursor
            pages += 1
            if tamperFlag || !page.more || pages >= Self.maxPagesPerRound { break }
        }
        if tamperFlag { return }
        guard let before = roster else { return }
        // a peer saw a newer roster than we have: refresh once; if the relay still does not show it, it withholds entries
        let ahead = peerViews.contains { $0.seq > before.headSeq }
        guard ahead || !retry.isEmpty else { return }
        try refreshRoster()
        if tamperFlag { return }
        guard let st = roster else { return }
        for v in peerViews {
            guard let mine = st.hashAt(v.seq) else { tamper("ROSTER_WITHHELD"); return }
            if mine != v.head { tamper("ROSTER_FORK"); return }
        }
        // a trusted sender sealed under an epoch our refreshed roster still does not have: rotate entries are withheld
        for item in retry {
            if let h = try? AccountSyncEnvelope.parseHeader(item.envelope), h.epoch > st.epoch, let snd = st.devices[h.senderId], snd.isActive,
               AccountSyncEnvelope.verifySignature(item.envelope, senderDik: snd.dik) {
                tamper("ROSTER_WITHHELD")
                return
            }
        }
        if !retry.isEmpty {
            try applyWraps()
            for item in retry {
                if processItem(item, &r) == .retry { drop("RETRY_FAILED") }
            }
        }
    }

    private enum Outcome { case done, dropped, retry }

    private func processItem(_ item: AccountSyncStoredItem, _ r: inout AccountSyncRoundResult) -> Outcome {
        let id = item.itemIdString
        if processed.contains(id) { return .done }
        do {
            let h = try AccountSyncEnvelope.parseHeader(item.envelope)
            guard h.itemId == item.itemId else { drop("ITEM_ID_MISMATCH"); return .dropped }
            let senderId = h.senderId
            guard let st = roster else { return .dropped }
            guard let sender = st.devices[senderId] else { drop("SENDER_UNKNOWN"); return .retry }
            guard AccountSyncEnvelope.verifySignature(item.envelope, senderDik: sender.dik) else { drop("SIGNATURE_BAD"); return .dropped }
            // a revoked sender's items stay valid only if the revoke entry kept them (accepted before the revocation)
            if !sender.isActive && !sender.keptItems.contains(item.itemId) { drop("SENDER_REVOKED"); return .dropped }
            if senderId == me { processed.insert(id); accepted(senderId, item.itemId); return .done }
            if h.epoch > st.epoch { drop("EPOCH_AHEAD"); return .retry }
            guard let k = epochKeys(h.epoch) else { drop("EPOCH_UNKNOWN"); return .retry }
            let body = try AccountSyncEnvelope.open(item.envelope, keys: k)
            if body.knownEpoch > h.epoch { drop("EPOCH_DOWNGRADE"); return .dropped }
            // fork / withholding detection from the sender's roster view
            if body.rosterSeq > 0 {
                if let mine = st.hashAt(body.rosterSeq) {
                    if mine != body.rosterHead { tamper("ROSTER_FORK"); return .dropped }
                } else {
                    peerViews.append((body.rosterSeq, body.rosterHead))
                }
            }
            // "send to one device": other devices mark it processed and skip it (routing, not access control)
            if let target = body.target, !target.isEmpty, target.uppercased() != me.uppercased() {
                processed.insert(id)
                accepted(senderId, item.itemId)
                log("ITEM_FOR_OTHER_DEVICE")
                return .done
            }
            switch body.kind {
            case AccountSyncItemBody.kindClip:
                guard mergeClip(id, senderId, body, &r) else { return .dropped }
            case AccountSyncItemBody.kindTombstone:
                applyTombstone(body, &r)
            default:
                drop("KIND_UNKNOWN")
                return .dropped
            }
            processed.insert(id)
            accepted(senderId, item.itemId)
            receivedCount += 1
            r.received += 1
            log("ITEM_RECEIVED", Int64(h.bucket))
            return .done
        } catch let e as AccountSyncCryptoError {
            drop(e.code)
        } catch {
            drop("INVALID_" + (accountSyncErrorCode(error) ?? "ERROR"))
        }
        return .dropped
    }

    private func mergeClip(_ itemId: String, _ senderId: String, _ body: AccountSyncItemBody, _ r: inout AccountSyncRoundResult) -> Bool {
        guard var clip = body.clip else { drop("BODY_NO_CLIP"); return false }
        // receiver-side filter: file references, internal / capture markers, invalid types and oversize formats never come in
        let formats = clip.formats.filter {
            SyncEngine.includes(type: $0.type, size: $0.data.count, SyncOptions()) && !ClipUTI.isInternalMarker($0.type)
                && !PasteboardPolicy.skipMarkers.contains($0.type)
        }
        if formats.isEmpty { drop("NO_SYNCABLE_FORMAT"); return false }
        clip.formats = formats
        // the content hash must describe the formats (it drives dedupe and tombstones)
        guard clip.contentHash == SyncHash.contentHash(formats.map { ($0.type, $0.data) }) else { drop("HASH_MISMATCH"); return false }
        let groupName = body.group.map { AccountSyncProtocol.cleanLabel($0, SyncLimits.maxNameChars) }
        clip.groupUID = (groupName?.isEmpty ?? true) ? nil : "g1"
        let snap = SyncSnapshot(deviceID: senderId, deviceName: "", createdAt: now().timeIntervalSince1970,
                                groups: clip.groupUID == nil ? [] : [SyncGroup(uid: "g1", name: groupName ?? "")], clips: [clip])
        let clean: SyncSnapshot
        do { clean = try SyncValidator.sanitize(snap, now: now()) } catch { drop("SANITIZE_FAILED"); return false }
        guard let c = clean.clips.first else { drop("SANITIZE_EMPTY"); return false }
        let g = c.groupUID.flatMap { uid in clean.groups.first { $0.uid == uid }?.name }
        switch inbox.receive(AccountSyncReceivedClip(itemId: itemId, senderId: senderId, clip: c, groupName: g, sensitive: body.sensitive)) {
        case .tombstoned:
            r.tombstoned += 1
            log("ITEM_TOMBSTONED")
        case .imported:
            if body.sensitive { sensitiveItems.insert(itemId) }
        case .alreadyPresent:
            break
        }
        return true
    }

    private func applyTombstone(_ body: AccountSyncItemBody, _ r: inout AccountSyncRoundResult) {
        if let del = body.deletedItem { processed.insert(del) }          // a replay of the deleted item is ignored
        let hash = body.deletedHash.flatMap { SyncUtil.isHash($0) ? $0 : nil }
        inbox.applyTombstone(deletedItemId: body.deletedItem, deletedHash: hash)
        r.tombstoned += 1
        log("TOMBSTONE_APPLIED")
    }

    // MARK: outbound (selective sharing, spec §13)

    /// "Send to my devices" for one chosen clip (any mode except OFF). The outbound filter runs first: hard exclusions and the
    /// sensitive detector are applied BEFORE anything is sealed. A sensitive match needs `confirmSensitive`.
    /// Returns a filter / result code; never throws for content reasons.
    public func share(_ candidate: AccountSyncOutboundCandidate, confirmSensitive: Bool = false, to targetDeviceId: String? = nil) throws -> String {
        guard settings.isOn else { return AccountSyncFilterCode.modeOff }
        if tamperFlag { return AccountSyncMessage.possibleTampering }
        guard status == .active else { return "NOT_ACTIVE" }
        defer { persist() }
        let d = AccountSyncOutboundFilter.evaluate(candidate, settings: settings, manual: true, confirmSensitive: confirmSensitive, mobile: device.isMobile)
        guard d.allowed else { return d.code }
        return try send(candidate, d, target: targetDeviceId)
    }

    /// Automatic mode (desktop; on iOS only while the app is in the foreground): offers new clips; each passes every filter
    /// stage including selective sync. Returns one code per candidate.
    public func shareAutomatically(_ candidates: [AccountSyncOutboundCandidate]) throws -> [String] {
        guard settings.isOn, settings.mode == .automatic, !tamperFlag, status == .active else {
            return candidates.map { _ in settings.isOn ? AccountSyncFilterCode.modeManualOnly : AccountSyncFilterCode.modeOff }
        }
        defer { persist() }
        var out: [String] = []
        for c in candidates {
            let d = AccountSyncOutboundFilter.evaluate(c, settings: settings, manual: false, mobile: device.isMobile)
            if !d.allowed { out.append(d.code); continue }
            out.append(try send(c, d, target: nil))
        }
        return out
    }

    private func send(_ c: AccountSyncOutboundCandidate, _ d: AccountSyncOutboundDecision, target: String?) throws -> String {
        guard let st = roster else { return "NOT_ACTIVE" }
        guard let k = epochKeys(st.epoch) else { log("SEND_SKIPPED_NO_KEY"); return "NO_CURRENT_KEY" }
        guard let sender = AccountSyncIds.guidBytes(me) else { throw AccountSyncError("DEVICE_ID_BAD") }
        let clip = SyncClip(contentHash: SyncHash.contentHash(d.formats.map { ($0.type, $0.data) }),
                            date: c.date.timeIntervalSince1970.rounded(.down), lastPasteDate: c.lastPasteDate.timeIntervalSince1970.rounded(.down),
                            description: c.description, quickPasteText: c.quickPasteText, neverAutoDelete: c.neverAutoDelete,
                            stickyTop: c.stickyTop, stickyLast: c.stickyLast, formats: d.formats)
        let body = AccountSyncItemBody(kind: AccountSyncItemBody.kindClip, clip: clip, group: c.groupName, sensitive: d.sensitive != .none,
                                       origin: me, target: target, rosterSeq: st.headSeq, rosterHead: st.headHash, knownEpoch: st.epoch)
        let hasImage = d.formats.contains { ClipUTI.imageTypes.contains($0.type) || $0.type == ClipUTI.pdf }
        let cap = min(hasImage ? settings.imageItemMaxBytes : settings.textItemMaxBytes, AccountSyncLimits.hardItemBytes)
        let itemId = AccountSyncIds.newItemId()
        let env: [UInt8]
        do {
            env = try AccountSyncEnvelope.seal(body, keys: k, itemId: itemId, sender: sender, createdAtMs: UInt64(max(0, nowMs)),
                                               maxBucketBytes: cap, sign: sign)
        } catch let e as AccountSyncCryptoError where e.code == "ITEM_TOO_LARGE" {
            log("ITEM_EXCLUDED_ITEM_TOO_LARGE")
            return AccountSyncMessage.itemTooLarge
        }
        let expires = now().addingTimeInterval(TimeInterval(AccountSyncLimits.clampRetention(settings.retentionDays)) * 86_400)
        let res = try relay.putItem(env, itemId: itemId, dedupeTag: k.dedupeTag(clip.contentHash), expiresAt: expires, replace: false)
        if res.trimmedOldest > 0 { log("RELAY_TRIMMED_OLDEST", Int64(res.trimmedOldest)) }
        if res.duplicate { log("ITEM_DUPLICATE_ON_RELAY"); return AccountSyncFilterCode.allowed }
        processed.insert(AccountSyncIds.guidString(itemId, uppercase: false))
        accepted(me, itemId)
        sentCount += 1
        log("ITEM_SENT", Int64(env.count))
        return AccountSyncFilterCode.allowed
    }

    /// "Delete everywhere" for an item this device knows: a signed, encrypted tombstone (the relay cannot see which content)
    /// plus a relay-side delete of the original (own file) or a delete request (another device's file).
    public func deleteEverywhere(itemId: String?, contentHash: String) throws {
        try requireActive()
        defer { persist() }
        guard let st = roster, let k = epochKeys(st.epoch) else { throw AccountSyncError("NO_CURRENT_KEY") }
        guard let sender = AccountSyncIds.guidBytes(me) else { throw AccountSyncError("DEVICE_ID_BAD") }
        let body = AccountSyncItemBody(kind: AccountSyncItemBody.kindTombstone, origin: me, deletedItem: itemId, deletedHash: contentHash,
                                       rosterSeq: st.headSeq, rosterHead: st.headHash, knownEpoch: st.epoch)
        let tombId = AccountSyncIds.newItemId()
        let env = try AccountSyncEnvelope.seal(body, keys: k, itemId: tombId, sender: sender, createdAtMs: UInt64(max(0, nowMs)), sign: sign)
        let expires = now().addingTimeInterval(TimeInterval(AccountSyncLimits.hardMaxRetentionDays) * 86_400)
        _ = try relay.putItem(env, itemId: tombId, dedupeTag: "tomb-" + ASBytes.hex(tombId), expiresAt: expires, replace: false)
        if let orig = itemId, let g = AccountSyncIds.guidBytes(orig) { try relay.deleteItem(g) }
        processed.insert(AccountSyncIds.guidString(tombId, uppercase: false))
        accepted(me, tombId)
        log("DELETED_EVERYWHERE")
    }

    // MARK: test support

    /// Puts a known SRK into the key store (vector harness: the fixture SRKs a device already holds).
    func installSrkForTesting(epoch: UInt32, srk: [UInt8]) throws { try storeSrk(epoch, srk) }
}
