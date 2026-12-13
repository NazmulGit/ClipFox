// Roster.swift — signed, hash-chained, append-only device roster (spec §7), join requests, safety code, fingerprint and
// QR payload (spec §8), signed key wraps (spec §9) and the recovery record (spec §10).
//
// Every signed object travels as its exact canonical body bytes plus signature(s): verification never re-serialises.
// Signatures are ECDSA P-256 / SHA-256 (P1363) over a domain label + body.

import Foundation
import CryptoKit

public enum AccountSyncRosterType {
    public static let genesis = "genesis"
    public static let add = "add"
    public static let revoke = "revoke"
    public static let rotate = "rotate"
    public static let recoveryRotate = "recovery-rotate"
}

/// One roster entry body (spec §7.1). Field order of the canonical JSON is the declaration order.
public struct AccountSyncRosterEntry: Equatable, Sendable {
    public static let maxKeptItems = 5000

    public var v: Int32 = 1
    public var account: String = ""
    public var seq: Int64 = 0
    public var prevHash: String = ""
    public var type: String = ""
    public var signer: String = ""
    public var deviceId: String?
    public var dik: [UInt8]?
    public var dek: [UInt8]?
    public var name: [UInt8]?
    public var platform: String?
    public var epoch: UInt32 = 0
    public var reason: String?
    public var rkSign: [UInt8]?
    public var rkEnc: [UInt8]?
    public var kept: [UInt8]?
    public var createdAt: Int64 = 0

    public init() {}

    public func canonicalJSON() -> [UInt8] {
        ASJSONWriter.object([
            ("v", .int(Int64(v))), ("account", .str(account)), ("seq", .int(seq)), ("prevHash", .str(prevHash)),
            ("type", .str(type)), ("signer", .str(signer)), ("deviceId", .s(deviceId)), ("dik", .b(dik)), ("dek", .b(dek)),
            ("name", .b(name)), ("platform", .s(platform)), ("epoch", .int(Int64(epoch))), ("reason", .s(reason)),
            ("rkSign", .b(rkSign)), ("rkEnc", .b(rkEnc)), ("kept", .b(kept)), ("createdAt", .int(createdAt)),
        ])
    }

    static func parse(_ body: [UInt8]) throws -> AccountSyncRosterEntry {
        let bad = AccountSyncRosterError("ENTRY_BAD")
        guard let o = ASJSONParser.parseObject(body, maxDepth: AccountSyncProtocol.maxJSONDepth) else { throw bad }
        let f = ASFields(o, bad: bad)
        var e = AccountSyncRosterEntry()
        e.v = try f.int32("v") ?? 1
        e.account = try f.string("account") ?? ""
        e.seq = try f.int64("seq") ?? 0
        e.prevHash = try f.string("prevHash") ?? ""
        e.type = try f.string("type") ?? ""
        e.signer = try f.string("signer") ?? ""
        e.deviceId = try f.string("deviceId")
        e.dik = try f.bytes("dik")
        e.dek = try f.bytes("dek")
        e.name = try f.bytes("name")
        e.platform = try f.string("platform")
        e.epoch = try f.uint32("epoch") ?? 0
        e.reason = try f.string("reason")
        e.rkSign = try f.bytes("rkSign")
        e.rkEnc = try f.bytes("rkEnc")
        e.kept = try f.bytes("kept")
        e.createdAt = try f.int64("createdAt") ?? 0
        return e
    }
}

public enum AccountSyncProtocol {
    /// Nesting limit of roster / join / wrap / recovery-box JSON (spec §4.3).
    public static let maxJSONDepth = 8
    public static let genesisPrevHash = String(repeating: "0", count: 64)

    /// Control characters removed, single line, at most `max` characters (C# Protocol.CleanLabel).
    public static func cleanLabel(_ s: String?, _ max: Int) -> String { SyncUtil.cleanText(s ?? "", max: max, keepNewlines: false) }
}

public struct AccountSyncSignedEntry: Equatable, Sendable {
    public static let maxBodyBytes = 128 * 1024
    static let sigLabel: [UInt8] = Array("ClipFox roster v1\n".utf8)
    static let coSigLabel: [UInt8] = Array("ClipFox roster recovery co-sign v1\n".utf8)

    public let body: [UInt8]
    public let sig: [UInt8]
    public let coSig: [UInt8]?

    public init(body: [UInt8], sig: [UInt8], coSig: [UInt8]? = nil) { self.body = body; self.sig = sig; self.coSig = coSig }

    /// lowercase hex SHA-256(body || sig || coSig).
    public var hash: String { ASBytes.hex(ASBytes.sha256(body + sig + (coSig ?? []))) }

    public static func signedBytes(_ body: [UInt8]) -> [UInt8] { sigLabel + body }
    public static func coSignedBytes(_ body: [UInt8]) -> [UInt8] { coSigLabel + body }

    public func parse() throws -> AccountSyncRosterEntry {
        guard !body.isEmpty, body.count <= Self.maxBodyBytes else { throw AccountSyncRosterError("ENTRY_SIZE") }
        return try AccountSyncRosterEntry.parse(body)
    }

    public static func create(_ e: AccountSyncRosterEntry, sign: ([UInt8]) throws -> [UInt8],
                              coSign: (([UInt8]) throws -> [UInt8])? = nil) throws -> AccountSyncSignedEntry {
        let body = e.canonicalJSON()
        return AccountSyncSignedEntry(body: body, sig: try sign(signedBytes(body)), coSig: try coSign?(coSignedBytes(body)))
    }
}

public struct AccountSyncRosterDevice: Equatable, Sendable {
    public var id: String
    public var dik: [UInt8]
    public var dek: [UInt8]
    public var nameSealed: [UInt8]?
    public var nameEpoch: UInt32
    public var platform: String
    public var addedSeq: Int64
    public var addedBy: String
    public var addedAtMs: Int64
    public var revokedSeq: Int64?
    public var viaRecoveryKey: Bool
    /// Item ids (16 bytes each) of the revoked device that stay valid (from the revoke entry).
    public var keptItems: Set<[UInt8]>
    public var isActive: Bool { revokedSeq == nil }
}

/// Verified view of a roster chain.
public struct AccountSyncRosterState: Equatable, Sendable {
    public var accountId: String
    public var devices: [String: AccountSyncRosterDevice] = [:]
    public var epoch: UInt32 = 0
    public var rkSign: [UInt8] = []
    public var rkEnc: [UInt8] = []
    public var headSeq: Int64 = 0
    public var headHash: String = AccountSyncProtocol.genesisPrevHash
    public var genesisHash: String = ""
    /// Hash of each entry by seq (index 0 = seq 1).
    public var hashes: [String] = []

    public init(accountId: String) { self.accountId = accountId }

    public var activeCount: Int { devices.values.filter(\.isActive).count }
    public func isActive(_ id: String) -> Bool { devices[id]?.isActive == true }
    public func hashAt(_ seq: Int64) -> String? { seq >= 1 && seq <= Int64(hashes.count) ? hashes[Int(seq - 1)] : nil }
}

public enum AccountSyncRosterVerifier {
    public static let hardMaxDevices = 20

    /// Verifies a full chain from genesis (spec §7.3). Throws AccountSyncRosterError on the first violation.
    public static func verify(_ entries: [AccountSyncSignedEntry], accountId: String, pinnedGenesisHash: String? = nil,
                              maxDevices: Int = hardMaxDevices) throws -> AccountSyncRosterState {
        guard !entries.isEmpty else { throw AccountSyncRosterError("ROSTER_EMPTY") }
        var st = AccountSyncRosterState(accountId: accountId)
        for se in entries { try apply(&st, se, pinnedGenesisHash: pinnedGenesisHash, maxDevices: min(maxDevices, hardMaxDevices)) }
        return st
    }

    /// Applies one more entry to an already verified state (same rules). The state is unchanged when it throws.
    public static func apply(_ st: inout AccountSyncRosterState, _ se: AccountSyncSignedEntry, pinnedGenesisHash: String? = nil,
                             maxDevices: Int = hardMaxDevices) throws {
        let e = try se.parse()
        guard e.v == 1 else { throw AccountSyncRosterError("ENTRY_VERSION") }
        guard e.account == st.accountId else { throw AccountSyncRosterError("ENTRY_ACCOUNT") }
        guard e.seq == st.headSeq + 1 else { throw AccountSyncRosterError("ENTRY_SEQ") }
        guard e.prevHash == st.headHash else { throw AccountSyncRosterError("ENTRY_PREV_HASH") }
        let signed = AccountSyncSignedEntry.signedBytes(se.body)
        var next = st

        if e.seq == 1 {
            guard e.type == AccountSyncRosterType.genesis else { throw AccountSyncRosterError("GENESIS_MISSING") }
            guard let id = e.deviceId, e.signer == id, let dik = e.dik, let dek = e.dek, e.epoch == 1,
                  let rkSign = e.rkSign, let rkEnc = e.rkEnc else { throw AccountSyncRosterError("GENESIS_BAD") }
            try checkKey(dik); try checkKey(dek); try checkKey(rkSign); try checkKey(rkEnc)
            guard AccountSyncP256.verify(publicKey: dik, data: signed, signature: se.sig) else { throw AccountSyncRosterError("SIGNATURE_BAD") }
            let gh = se.hash
            if let pin = pinnedGenesisHash, pin != gh { throw AccountSyncRosterError("GENESIS_PIN_MISMATCH") }
            next.devices[id] = newDevice(e, id: id, dik: dik, dek: dek, seq: 1, addedBy: id, viaRecovery: false)
            next.epoch = 1
            next.rkSign = rkSign
            next.rkEnc = rkEnc
            next.genesisHash = gh
            advance(&next, e.seq, gh)
            st = next
            return
        }

        switch e.type {
        case AccountSyncRosterType.add:
            guard let id = e.deviceId, let dik = e.dik, let dek = e.dek else { throw AccountSyncRosterError("ADD_BAD") }
            try checkKey(dik); try checkKey(dek)
            guard next.devices[id] == nil else { throw AccountSyncRosterError("ADD_DUPLICATE") }
            guard e.epoch == next.epoch else { throw AccountSyncRosterError("ADD_EPOCH") }
            guard next.activeCount < maxDevices else { throw AccountSyncRosterError("DEVICE_LIMIT") }
            let viaRecovery: Bool
            if e.signer == id {
                // recovery-key path: self-signed by the new device AND co-signed by the current recovery signing key
                guard AccountSyncP256.verify(publicKey: dik, data: signed, signature: se.sig) else { throw AccountSyncRosterError("SIGNATURE_BAD") }
                guard let co = se.coSig, AccountSyncP256.verify(publicKey: next.rkSign, data: AccountSyncSignedEntry.coSignedBytes(se.body), signature: co) else {
                    throw AccountSyncRosterError("COSIGNATURE_BAD")
                }
                viaRecovery = true
            } else {
                try requireActiveSigner(next, e, signed, se.sig)
                viaRecovery = false
            }
            next.devices[id] = newDevice(e, id: id, dik: dik, dek: dek, seq: e.seq, addedBy: e.signer, viaRecovery: viaRecovery)
        case AccountSyncRosterType.revoke:
            try requireActiveSigner(next, e, signed, se.sig)
            guard let id = e.deviceId, next.isActive(id), var dev = next.devices[id] else { throw AccountSyncRosterError("REVOKE_UNKNOWN") }
            let kept = e.kept ?? []
            guard kept.count % 16 == 0, kept.count / 16 <= AccountSyncRosterEntry.maxKeptItems else { throw AccountSyncRosterError("REVOKE_KEPT_BAD") }
            dev.revokedSeq = e.seq
            var i = 0
            while i < kept.count { dev.keptItems.insert(Array(kept[i..<(i + 16)])); i += 16 }
            next.devices[id] = dev
        case AccountSyncRosterType.rotate:
            try requireActiveSigner(next, e, signed, se.sig)
            guard next.epoch < UInt32.max, e.epoch == next.epoch + 1 else { throw AccountSyncRosterError("ROTATE_EPOCH") }
            next.epoch = e.epoch
        case AccountSyncRosterType.recoveryRotate:
            try requireActiveSigner(next, e, signed, se.sig)
            guard let rkSign = e.rkSign, let rkEnc = e.rkEnc else { throw AccountSyncRosterError("RECOVERY_ROTATE_BAD") }
            try checkKey(rkSign); try checkKey(rkEnc)
            next.rkSign = rkSign
            next.rkEnc = rkEnc
        case AccountSyncRosterType.genesis:
            throw AccountSyncRosterError("GENESIS_REPEATED")
        default:
            throw AccountSyncRosterError("ENTRY_TYPE")
        }
        advance(&next, e.seq, se.hash)
        st = next
    }

    private static func advance(_ st: inout AccountSyncRosterState, _ seq: Int64, _ hash: String) {
        st.headSeq = seq
        st.headHash = hash
        st.hashes.append(hash)
    }

    private static func requireActiveSigner(_ st: AccountSyncRosterState, _ e: AccountSyncRosterEntry, _ signed: [UInt8], _ sig: [UInt8]) throws {
        guard let signer = st.devices[e.signer], signer.isActive else { throw AccountSyncRosterError("SIGNER_NOT_TRUSTED") }
        guard AccountSyncP256.verify(publicKey: signer.dik, data: signed, signature: sig) else { throw AccountSyncRosterError("SIGNATURE_BAD") }
    }

    private static func newDevice(_ e: AccountSyncRosterEntry, id: String, dik: [UInt8], dek: [UInt8], seq: Int64, addedBy: String,
                                  viaRecovery: Bool) -> AccountSyncRosterDevice {
        AccountSyncRosterDevice(id: id, dik: dik, dek: dek, nameSealed: e.name, nameEpoch: e.epoch,
                                platform: AccountSyncProtocol.cleanLabel(e.platform, 32), addedSeq: seq, addedBy: addedBy,
                                addedAtMs: e.createdAt, revokedSeq: nil, viaRecoveryKey: viaRecovery, keptItems: [])
    }

    static func checkKey(_ k: [UInt8]) throws {
        guard AccountSyncP256.isValid(k) else { throw AccountSyncRosterError("KEY_BAD") }
    }
}

// MARK: - Join requests (spec §8.1)

public struct AccountSyncJoinRequest: Equatable, Sendable {
    public var v: Int32 = 1
    public var account: String = ""
    public var deviceId: String = ""
    public var platform: String = ""
    public var name: String = ""
    public var dik: [UInt8] = []
    public var dek: [UInt8] = []
    public var nonce: [UInt8] = []
    public var createdAt: Int64 = 0

    public init() {}

    public func canonicalJSON() -> [UInt8] {
        ASJSONWriter.object([
            ("v", .int(Int64(v))), ("account", .str(account)), ("deviceId", .str(deviceId)), ("platform", .str(platform)),
            ("name", .str(name)), ("dik", .b64(dik)), ("dek", .b64(dek)), ("nonce", .b64(nonce)), ("createdAt", .int(createdAt)),
        ])
    }
}

public struct AccountSyncSignedJoin: Equatable, Sendable {
    static let sigLabel: [UInt8] = Array("ClipFox join request v1\n".utf8)
    public static let maxBodyBytes = 8 * 1024

    public let body: [UInt8]
    public let sig: [UInt8]
    public init(body: [UInt8], sig: [UInt8]) { self.body = body; self.sig = sig }

    public static func create(_ r: AccountSyncJoinRequest, sign: ([UInt8]) throws -> [UInt8]) throws -> AccountSyncSignedJoin {
        let body = r.canonicalJSON()
        return AccountSyncSignedJoin(body: body, sig: try sign(sigLabel + body))
    }

    /// Parses and checks the self-signature (spec §8.1). Stricter than C# (documented): duplicate keys and a device id that is
    /// not the canonical uppercase "D" format are JOIN_BAD.
    public func verify() throws -> AccountSyncJoinRequest {
        guard !body.isEmpty, body.count <= Self.maxBodyBytes else { throw AccountSyncRosterError("JOIN_SIZE") }
        let bad = AccountSyncRosterError("JOIN_BAD")
        guard let o = ASJSONParser.parseObject(body, maxDepth: AccountSyncProtocol.maxJSONDepth) else { throw bad }
        let f = ASFields(o, bad: bad)
        var r = AccountSyncJoinRequest()
        r.v = try f.int32("v") ?? 1
        r.account = try f.string("account") ?? ""
        r.deviceId = try f.string("deviceId") ?? ""
        r.platform = try f.string("platform") ?? ""
        r.name = try f.string("name") ?? ""
        r.dik = try f.bytes("dik") ?? []
        r.dek = try f.bytes("dek") ?? []
        r.nonce = try f.bytes("nonce") ?? []
        r.createdAt = try f.int64("createdAt") ?? 0
        guard r.v == 1, r.nonce.count == 32, AccountSyncIds.isCanonicalDeviceId(r.deviceId) else { throw bad }
        guard AccountSyncP256.isValid(r.dik), AccountSyncP256.isValid(r.dek) else { throw AccountSyncRosterError("KEY_BAD") }
        guard AccountSyncP256.verify(publicKey: r.dik, data: Self.sigLabel + body, signature: sig) else {
            throw AccountSyncRosterError("JOIN_SIGNATURE_BAD")
        }
        return r
    }

    public var hash: [UInt8] { ASBytes.sha256(body) }
}

// MARK: - Safety code, fingerprint, QR (spec §8.2, §8.3)

public enum AccountSyncSafetyCode {
    static func digits(_ h: [UInt8]) -> String {
        (0..<6).map { i in
            let v = ASBytes.readBE32(h, i * 4) % 10_000
            let s = String(v)
            return String(repeating: "0", count: 4 - s.count) + s
        }.joined(separator: " ")
    }

    /// 6 groups of 4 digits of SHA-256("ClipFox join v1" || body || sig || ASCII(approverRosterHeadHash)).
    public static func compute(_ request: AccountSyncSignedJoin, rosterHeadHash: String) -> String {
        digits(ASBytes.sha256(Array("ClipFox join v1".utf8) + request.body + request.sig + Array(rosterHeadHash.utf8)))
    }

    /// Keeps only ASCII digits of both; both must have exactly 24; constant-time comparison.
    public static func matches(_ expected: String, _ entered: String?) -> Bool {
        guard let entered else { return false }
        let a = Array(expected.utf8.filter { $0 >= 48 && $0 <= 57 })
        let b = Array(entered.utf8.filter { $0 >= 48 && $0 <= 57 })
        return a.count == 24 && b.count == 24 && ASBytes.constantTimeEqual(a, b)
    }

    /// "This device" fingerprint: the same digit scheme over SHA-256("ClipFox device v1" || dik || dek).
    public static func fingerprint(dik: [UInt8], dek: [UInt8]) -> String {
        digits(ASBytes.sha256(Array("ClipFox device v1".utf8) + dik + dek))
    }
}

public enum AccountSyncQrPayload {
    public static let length = 64

    public static func create(_ request: AccountSyncSignedJoin, secret: [UInt8]) -> [UInt8]? {
        secret.count == 32 ? request.hash + secret : nil
    }

    public static func matches(_ payload: [UInt8]?, _ request: AccountSyncSignedJoin) -> Bool {
        guard let payload, payload.count == length else { return false }
        return ASBytes.constantTimeEqual(Array(payload[0..<32]), request.hash)
    }

    /// HMAC-SHA256(key = secret, "ClipFox join ack v1" || SHA-256(body)); nil unless the payload is 64 bytes.
    public static func ack(_ payload: [UInt8]) -> [UInt8]? {
        guard payload.count == length else { return nil }
        return ASBytes.hmacSHA256(key: Array(payload[32..<64]), data: Array("ClipFox join ack v1".utf8) + Array(payload[0..<32]))
    }
}

// MARK: - Key wraps (spec §9.1)

public struct AccountSyncKeyWrapBody: Equatable, Sendable {
    public static let toRecovery = "recovery"
    public var v: Int32 = 1
    public var account: String = ""
    public var to: String = ""
    public var from: String = ""
    public var epoch: UInt32 = 0
    public var enc: [UInt8] = []
    public var ct: [UInt8] = []
    public var qrAck: [UInt8]?
    public var createdAt: Int64 = 0

    public init() {}

    public func canonicalJSON() -> [UInt8] {
        ASJSONWriter.object([
            ("v", .int(Int64(v))), ("account", .str(account)), ("to", .str(to)), ("from", .str(from)),
            ("epoch", .int(Int64(epoch))), ("enc", .b64(enc)), ("ct", .b64(ct)), ("qrAck", .b(qrAck)), ("createdAt", .int(createdAt)),
        ])
    }
}

public struct AccountSyncKeyWrap: Equatable, Sendable {
    static let sigLabel: [UInt8] = Array("ClipFox key wrap v1\n".utf8)
    public static let maxBodyBytes = 4 * 1024

    public let body: [UInt8]
    public let sig: [UInt8]
    public init(body: [UInt8], sig: [UInt8]) { self.body = body; self.sig = sig }

    public static func info(account: String, to: String, epoch: UInt32) -> [UInt8] {
        Array("ClipFox sync v1 srk-wrap|\(account)|\(to)|\(epoch)".utf8)
    }

    public static func create(account: String, from: String, to: String, epoch: UInt32, srk: [UInt8], recipientPub: [UInt8],
                              createdAtMs: Int64, qrAck: [UInt8]? = nil, sign: ([UInt8]) throws -> [UInt8]) throws -> AccountSyncKeyWrap {
        let sealed = try AccountSyncHPKE.clipFox.seal(pkR: recipientPub, info: info(account: account, to: to, epoch: epoch), aad: [], plaintext: srk)
        var b = AccountSyncKeyWrapBody()
        b.account = account; b.to = to; b.from = from; b.epoch = epoch; b.enc = sealed.enc; b.ct = sealed.ct
        b.qrAck = qrAck; b.createdAt = createdAtMs
        let body = b.canonicalJSON()
        return AccountSyncKeyWrap(body: body, sig: try sign(sigLabel + body))
    }

    /// WRAP_SIZE for an empty or over-4-KiB body, WRAP_BAD for a parse error. Stricter than C# (documented): v != 1 is WRAP_BAD.
    public func parse() throws -> AccountSyncKeyWrapBody {
        guard !body.isEmpty, body.count <= Self.maxBodyBytes else { throw AccountSyncRosterError("WRAP_SIZE") }
        let bad = AccountSyncRosterError("WRAP_BAD")
        guard let o = ASJSONParser.parseObject(body, maxDepth: AccountSyncProtocol.maxJSONDepth) else { throw bad }
        let f = ASFields(o, bad: bad)
        var b = AccountSyncKeyWrapBody()
        b.v = try f.int32("v") ?? 1
        b.account = try f.string("account") ?? ""
        b.to = try f.string("to") ?? ""
        b.from = try f.string("from") ?? ""
        b.epoch = try f.uint32("epoch") ?? 0
        b.enc = try f.bytes("enc") ?? []
        b.ct = try f.bytes("ct") ?? []
        b.qrAck = try f.bytes("qrAck")
        b.createdAt = try f.int64("createdAt") ?? 0
        guard b.v == 1 else { throw bad }
        return b
    }

    public func verifyFrom(_ signerDik: [UInt8]) -> Bool {
        AccountSyncP256.verify(publicKey: signerDik, data: Self.sigLabel + body, signature: sig)
    }

    /// HPKE-opens the SRK for (`account`, `to`, `epoch`) with the recipient's DEK.
    public static func open(_ b: AccountSyncKeyWrapBody, recipient: P256.KeyAgreement.PrivateKey, account: String, to: String) throws -> [UInt8] {
        try AccountSyncHPKE.clipFox.open(enc: b.enc, recipient: recipient, info: info(account: account, to: to, epoch: b.epoch), aad: [], ct: b.ct)
    }
}

// MARK: - Recovery record (spec §10.2)

/// What the relay stores for recovery: the RK-sealed box plus SRK wraps to the recovery encryption key.
public struct AccountSyncRecoveryRecord: Equatable, Sendable {
    public static let maxWraps = 64
    public var box: [UInt8]
    public var wraps: [AccountSyncKeyWrap]
    public init(box: [UInt8], wraps: [AccountSyncKeyWrap] = []) { self.box = box; self.wraps = wraps }
}
