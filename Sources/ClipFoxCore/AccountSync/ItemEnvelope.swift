// ItemEnvelope.swift — "CFIT" v1 item envelope and its JSON body (spec §6).
//
//   "CFIT" | ver u8=1 | epoch u32 BE | itemId[16] | sender[16] | createdAt u64 BE (unix ms) | bucket u8 |
//   wrapNonce[12] | wrappedIK[32+16] | nonce[12] | AES-256-GCM(IK, padded, AAD = the 122 header bytes) | tag[16] |
//   sig[64] = ECDSA-P256-SHA256(DIK_sender, every byte above), P1363
//
//   wrappedIK = AES-256-GCM(itemWrapKey_e, IK, wrapNonce, AAD = itemId || epoch u32 BE)
//   padded    = u32 BE len || raw DEFLATE(body JSON) || zeros up to the bucket size
//
// `open` does NOT verify the signature (spec §6.4 step 2): the engine verifies it with the roster DIK of the sender first.

import Foundation

/// Plaintext body of an item (spec §6.2). Field order of the canonical JSON is the declaration order below.
public struct AccountSyncItemBody: Equatable, Sendable {
    public static let kindClip = "clip"
    public static let kindTombstone = "tombstone"

    public var kind: String
    public var clip: SyncClip?
    public var group: String?
    public var sensitive: Bool
    public var origin: String?
    public var target: String?
    public var deletedItem: String?
    public var deletedHash: String?
    public var rosterSeq: Int64
    public var rosterHead: String
    public var knownEpoch: UInt32

    public init(kind: String = AccountSyncItemBody.kindClip, clip: SyncClip? = nil, group: String? = nil, sensitive: Bool = false,
                origin: String? = nil, target: String? = nil, deletedItem: String? = nil, deletedHash: String? = nil,
                rosterSeq: Int64 = 0, rosterHead: String = "", knownEpoch: UInt32 = 0) {
        self.kind = kind; self.clip = clip; self.group = group; self.sensitive = sensitive; self.origin = origin
        self.target = target; self.deletedItem = deletedItem; self.deletedHash = deletedHash; self.rosterSeq = rosterSeq
        self.rosterHead = rosterHead; self.knownEpoch = knownEpoch
    }

    /// Canonical JSON (spec §4.3): declaration order, nulls omitted, no whitespace.
    public func canonicalJSON() -> [UInt8] {
        ASJSONWriter.object([
            ("kind", .str(kind)),
            ("clip", clip.map { ASOut.raw(Self.clipJSON($0)) }),
            ("group", .s(group)),
            ("sensitive", .bool(sensitive)),
            ("origin", .s(origin)),
            ("target", .s(target)),
            ("deletedItem", .s(deletedItem)),
            ("deletedHash", .s(deletedHash)),
            ("rosterSeq", .int(rosterSeq)),
            ("rosterHead", .str(rosterHead)),
            ("knownEpoch", .int(Int64(knownEpoch))),
        ])
    }

    static func clipJSON(_ c: SyncClip) -> [UInt8] {
        let formats = c.formats.map { f in ASJSONWriter.object([("type", .str(f.type)), ("base64", .b64(Array(f.data)))]) }
        return ASJSONWriter.object([
            ("contentHash", .str(c.contentHash)),
            ("date", .dbl(c.date)),
            ("lastPasteDate", .dbl(c.lastPasteDate)),
            ("description", .str(c.description)),
            ("quickPasteText", .str(c.quickPasteText)),
            ("neverAutoDelete", .bool(c.neverAutoDelete)),
            ("stickyTop", .bool(c.stickyTop)),
            ("stickyLast", .bool(c.stickyLast)),
            ("groupUID", .s(c.groupUID)),
            ("formats", .raw(ASJSONWriter.array(formats))),
        ])
    }

    public static let maxJSONDepth = 16

    /// Parses a body. Any syntax, depth or type error, or a missing required clip field, throws BODY_BAD.
    /// Stricter than C# (documented): a format without `type` or `base64`, or a null required clip string, is BODY_BAD.
    public static func parse(_ json: [UInt8]) throws -> AccountSyncItemBody {
        let bad = AccountSyncCryptoError("BODY_BAD")
        guard let o = ASJSONParser.parseObject(json, maxDepth: maxJSONDepth) else { throw bad }
        let f = ASFields(o, bad: bad)
        var b = AccountSyncItemBody()
        if let v = o["kind"] {
            switch v {
            case .null: b.kind = ""                       // C#: Kind = null, dropped later as KIND_UNKNOWN
            case .string(let s): b.kind = s
            default: throw bad
            }
        }
        if let c = try f.object("clip") { b.clip = try parseClip(c, bad) }
        b.group = try f.string("group")
        b.sensitive = try f.bool("sensitive") ?? false
        b.origin = try f.string("origin")
        b.target = try f.string("target")
        b.deletedItem = try f.string("deletedItem")
        b.deletedHash = try f.string("deletedHash")
        b.rosterSeq = try f.int64("rosterSeq") ?? 0
        b.rosterHead = try f.string("rosterHead") ?? ""
        b.knownEpoch = try f.uint32("knownEpoch") ?? 0
        return b
    }

    static func parseClip(_ f: ASFields, _ bad: Error) throws -> SyncClip {
        guard let contentHash = try f.string("contentHash"), let date = try f.double("date"),
              let lastPasteDate = try f.double("lastPasteDate"), let description = try f.string("description"),
              let quickPasteText = try f.string("quickPasteText"), let neverAutoDelete = try f.bool("neverAutoDelete"),
              let stickyTop = try f.bool("stickyTop"), let stickyLast = try f.bool("stickyLast"),
              let formatsJSON = try f.array("formats") else { throw bad }
        var formats: [SyncFormat] = []
        formats.reserveCapacity(formatsJSON.count)
        for item in formatsJSON {
            guard case .object(let m) = item else { throw bad }
            let ff = ASFields(m, bad: bad)
            guard let type = try ff.string("type"), let data = try ff.bytes("base64") else { throw bad }
            formats.append(SyncFormat(type: type, data: Data(data)))
        }
        return SyncClip(contentHash: contentHash, date: date, lastPasteDate: lastPasteDate, description: description,
                        quickPasteText: quickPasteText, neverAutoDelete: neverAutoDelete, stickyTop: stickyTop,
                        stickyLast: stickyLast, groupUID: try f.string("groupUID"), formats: formats)
    }
}

public enum AccountSyncEnvelope {
    public static let magic: [UInt8] = Array("CFIT".utf8)
    public static let version: UInt8 = 1
    public static let headerLength = 122
    public static let tagLength = 16
    public static let sigLength = 64
    public static let maxBucketIndex = 7
    public static let buckets: [Int] = [1 << 10, 4 << 10, 16 << 10, 64 << 10, 256 << 10, 1 << 20, 4 << 20, 16 << 20]
    public static let maxEnvelopeBytes = headerLength + (16 << 20) + tagLength + sigLength      // 16 777 418
    public static let minEnvelopeBytes = headerLength + (1 << 10) + tagLength + sigLength       // 1 226
    public static let maxInflatedBytes = 24 << 20

    public struct Header: Equatable, Sendable {
        public let epoch: UInt32
        public let itemId: [UInt8]
        public let sender: [UInt8]
        public let createdAtMs: UInt64
        public let bucket: Int
        public var senderId: String { AccountSyncIds.deviceId(sender) }
        public var itemIdString: String { AccountSyncIds.guidString(itemId, uppercase: false) }
        public var length: Int { AccountSyncEnvelope.headerLength + AccountSyncEnvelope.buckets[bucket] + AccountSyncEnvelope.tagLength + AccountSyncEnvelope.sigLength }
    }

    /// Values a test pins to reproduce the vector envelopes; production leaves them nil (random).
    public struct Deterministic: Sendable {
        public var ik: [UInt8]
        public var wrapNonce: [UInt8]
        public var nonce: [UInt8]
        public init(ik: [UInt8], wrapNonce: [UInt8], nonce: [UInt8]) { self.ik = ik; self.wrapNonce = wrapNonce; self.nonce = nonce }
    }

    public static func wrapAAD(itemId: [UInt8], epoch: UInt32) -> [UInt8] { itemId + ASBytes.be32(epoch) }

    /// Smallest bucket holding `length` bytes within `maxBucketBytes`, or nil.
    public static func bucketFor(_ length: Int, maxBucketBytes: Int = 16 << 20) -> Int? {
        buckets.indices.first { buckets[$0] >= length && buckets[$0] <= maxBucketBytes }
    }

    static func deflate(_ input: [UInt8]) throws -> [UInt8] {
        do { return Array(try SyncZlib.compress(Data(input))) } catch { throw AccountSyncCryptoError("DEFLATE_FAIL") }
    }

    /// Raw DEFLATE with an output cap: INFLATE_CAP over the cap, INFLATE_BAD for an invalid or truncated stream.
    static func inflate(_ input: [UInt8], maxOutput: Int) throws -> [UInt8] {
        do {
            return Array(try SyncZlib.decompress(Data(input), maxOutput: maxOutput))
        } catch SyncError.tooLarge {
            throw AccountSyncCryptoError("INFLATE_CAP")
        } catch {
            throw AccountSyncCryptoError("INFLATE_BAD")
        }
    }

    /// Seals and signs one body. ITEM_TOO_LARGE when it does not fit `maxBucketBytes`.
    public static func seal(_ body: AccountSyncItemBody, keys: AccountSyncEpochKeys, itemId: [UInt8], sender: [UInt8],
                            createdAtMs: UInt64, maxBucketBytes: Int = 16 << 20,
                            sign: ([UInt8]) throws -> [UInt8]) throws -> [UInt8] {
        try sealCompressed(try deflate(body.canonicalJSON()), keys: keys, itemId: itemId, sender: sender, createdAtMs: createdAtMs,
                           maxBucketBytes: maxBucketBytes, deterministic: nil, sign: sign)
    }

    /// Seals already-compressed body bytes (the vector tests feed the recorded DEFLATE stream and pinned IK / nonces).
    public static func sealCompressed(_ compressed: [UInt8], keys: AccountSyncEpochKeys, itemId: [UInt8], sender: [UInt8],
                                      createdAtMs: UInt64, maxBucketBytes: Int = 16 << 20, deterministic: Deterministic?,
                                      sign: ([UInt8]) throws -> [UInt8]) throws -> [UInt8] {
        guard itemId.count == 16, sender.count == 16 else { throw AccountSyncCryptoError("ENVELOPE_ID_BAD") }
        guard let bucket = bucketFor(4 + compressed.count, maxBucketBytes: maxBucketBytes) else {
            throw AccountSyncCryptoError("ITEM_TOO_LARGE")
        }
        var padded = [UInt8](repeating: 0, count: buckets[bucket])
        padded.replaceSubrange(0..<4, with: ASBytes.be32(UInt32(compressed.count)))
        padded.replaceSubrange(4..<(4 + compressed.count), with: compressed)

        let ik = deterministic?.ik ?? ASBytes.random(32)
        let wrapNonce = deterministic?.wrapNonce ?? ASBytes.random(12)
        let nonce = deterministic?.nonce ?? ASBytes.random(12)
        guard ik.count == 32, wrapNonce.count == 12, nonce.count == 12 else { throw AccountSyncCryptoError("AEAD_FAIL") }

        var header = magic
        header.append(version)
        header += ASBytes.be32(keys.epoch)
        header += itemId
        header += sender
        header += ASBytes.be64(createdAtMs)
        header.append(UInt8(bucket))
        header += wrapNonce
        header += try AccountSyncAEAD.seal(key: keys.itemWrapKey, nonce: wrapNonce, plain: ik, aad: wrapAAD(itemId: itemId, epoch: keys.epoch))
        header += nonce
        guard header.count == headerLength else { throw AccountSyncCryptoError("AEAD_FAIL") }

        var out = header
        out += try AccountSyncAEAD.seal(key: ik, nonce: nonce, plain: padded, aad: header)
        let sig = try sign(out)
        guard sig.count == sigLength else { throw AccountSyncCryptoError("BAD_SIGNATURE_LENGTH") }
        return out + sig
    }

    /// Parses and size-checks the clear header (no key needed). Spec §6.4 step 1, checks in order.
    public static func parseHeader(_ blob: [UInt8]) throws -> Header {
        guard blob.count >= minEnvelopeBytes, blob.count <= maxEnvelopeBytes else { throw AccountSyncCryptoError("ENVELOPE_SIZE") }
        guard Array(blob[0..<4]) == magic else { throw AccountSyncCryptoError("ENVELOPE_MAGIC") }
        guard blob[4] == version else { throw AccountSyncCryptoError("ENVELOPE_VERSION") }
        let bucket = Int(blob[49])
        guard bucket <= maxBucketIndex else { throw AccountSyncCryptoError("ENVELOPE_BUCKET") }
        let h = Header(epoch: ASBytes.readBE32(blob, 5), itemId: Array(blob[9..<25]), sender: Array(blob[25..<41]),
                       createdAtMs: ASBytes.readBE64(blob, 41), bucket: bucket)
        guard blob.count == h.length else { throw AccountSyncCryptoError("ENVELOPE_SIZE") }
        return h
    }

    public static func verifySignature(_ blob: [UInt8], senderDik: [UInt8]) -> Bool {
        guard blob.count > sigLength else { return false }
        return AccountSyncP256.verify(publicKey: senderDik, data: Array(blob[0..<(blob.count - sigLength)]),
                                      signature: Array(blob[(blob.count - sigLength)...]))
    }

    /// Steps 3–8 of spec §6.4 (call after parseHeader + verifySignature + the engine's epoch checks).
    /// Returns the inflated body JSON; `open` parses it.
    public static func openJSON(_ blob: [UInt8], keys: AccountSyncEpochKeys, maxInflate: Int = maxInflatedBytes) throws -> [UInt8] {
        let h = try parseHeader(blob)
        guard h.epoch == keys.epoch else { throw AccountSyncCryptoError("EPOCH_MISMATCH") }
        let ik = try AccountSyncAEAD.open(key: keys.itemWrapKey, nonce: Array(blob[50..<62]), sealed: Array(blob[62..<110]),
                                          aad: wrapAAD(itemId: h.itemId, epoch: h.epoch), code: "UNWRAP_FAIL")
        let size = buckets[h.bucket]
        let padded = try AccountSyncAEAD.open(key: ik, nonce: Array(blob[110..<122]),
                                              sealed: Array(blob[headerLength..<(headerLength + size + tagLength)]),
                                              aad: Array(blob[0..<headerLength]), code: "OPEN_FAIL")
        guard padded.count == size else { throw AccountSyncCryptoError("OPEN_FAIL") }
        let len = Int(ASBytes.readBE32(padded, 0))
        guard len <= size - 4 else { throw AccountSyncCryptoError("PADDING_BAD") }
        var i = 4 + len
        while i < size { guard padded[i] == 0 else { throw AccountSyncCryptoError("PADDING_BAD") }; i += 1 }
        return try inflate(Array(padded[4..<(4 + len)]), maxOutput: maxInflate)
    }

    public static func open(_ blob: [UInt8], keys: AccountSyncEpochKeys, maxInflate: Int = maxInflatedBytes) throws -> AccountSyncItemBody {
        try AccountSyncItemBody.parse(try openJSON(blob, keys: keys, maxInflate: maxInflate))
    }
}
