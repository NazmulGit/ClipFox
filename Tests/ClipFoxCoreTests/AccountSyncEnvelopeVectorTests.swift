// CF-SM1 vector tests: docs/sync-vectors/envelopes.json, rotation.json items + oldDeviceChecks.
// Byte-exact: header, wrapped IK, AAD, ciphertext, tag, and the whole envelope when the recorded compressed stream, IK,
// nonces and signature are fed in. DEFLATE output itself is not compared (zlib builds may pick other encodings of the
// same data; the spec only requires raw DEFLATE that inflates to the body). Signatures are verify-only (RFC 6979 vectors).
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncEnvelopeVectorTests {

    private func checkEnvelopeRecord(_ v: [String: Any], _ fx: ASFixtures) throws {
        let id = (v["id"] as? String) ?? "?"
        let senderName = try ASV.str(v, "sender")
        let epoch = try ASV.int(v, "epoch")
        let keys = try fx.epochKeys(epoch)
        let env = try ASV.hex(v, "envelope")
        let h = try ASV.obj(v, "header")
        let itemId = try ASV.hex(h, "itemIdBytes")
        let sender = try ASV.hex(h, "senderBytes")
        #expect(AccountSyncIds.guidBytes(try ASV.str(h, "itemId")) == itemId)
        #expect(AccountSyncIds.guidBytes(try ASV.str(h, "senderDeviceId")) == sender)

        // clear header
        let parsed = try AccountSyncEnvelope.parseHeader(env)
        #expect(Int64(parsed.epoch) == epoch, "\(id)")
        #expect(parsed.itemId == itemId && parsed.sender == sender)
        #expect(parsed.senderId == (try ASV.str(h, "senderDeviceId")))
        #expect(Int64(parsed.createdAtMs) == (try ASV.int(h, "createdAtMs")))
        #expect(Int64(parsed.bucket) == (try ASV.int(h, "sizeBucket")))
        #expect(Int64(AccountSyncEnvelope.buckets[parsed.bucket]) == (try ASV.int(h, "bucketBytes")))
        #expect(parsed.length == env.count)
        #expect(Array(env[0..<4]) == (try ASV.hex(h, "magic")))
        #expect(Array(env[50..<62]) == (try ASV.hex(h, "wrapNonce")))
        #expect(Array(env[62..<110]) == (try ASV.hex(h, "wrappedIk")))
        #expect(Array(env[110..<122]) == (try ASV.hex(h, "nonce")))
        #expect(Array(env[0..<122]) == (try ASV.hex(v, "aad")))
        #expect(AccountSyncEnvelope.wrapAAD(itemId: itemId, epoch: UInt32(epoch)) == (try ASV.hex(v, "wrapAad")))
        let size = AccountSyncEnvelope.buckets[parsed.bucket]
        #expect(Array(env[122..<(122 + size)]) == (try ASV.hex(v, "ciphertext")))
        #expect(Array(env[(122 + size)..<(122 + size + 16)]) == (try ASV.hex(v, "tag")))
        let sig = Array(env[(env.count - 64)...])
        #expect(sig == (try ASV.hex(v, "signature")))
        #expect(size == Int(try ASV.int(v, "paddedLength")))

        // signature: verify-only
        #expect(AccountSyncEnvelope.verifySignature(env, senderDik: try fx.dikPub(senderName)), "\(id) signature")

        // open: body bytes, then the canonical re-serialisation of the parsed body is byte-identical
        let bodyJSON = try AccountSyncEnvelope.openJSON(env, keys: keys)
        let body = try ASV.hex(v, "body")
        #expect(body == ASV.utf8(try ASV.str(v, "bodyText")))
        #expect(bodyJSON == body, "\(id) body")
        #expect(try AccountSyncItemBody.parse(body).canonicalJSON() == body, "\(id) canonical body")

        // the recorded compressed stream inflates to the body and has the recorded length / padding
        let compressed = try ASV.hex(v, "compressed")
        #expect(compressed.count == Int(try ASV.int(v, "compressedLength")))
        #expect(size - 4 - compressed.count == Int(try ASV.int(v, "zeroPaddingBytes")))
        #expect(try AccountSyncEnvelope.inflate(compressed, maxOutput: AccountSyncEnvelope.maxInflatedBytes) == body)
        #expect(AccountSyncEnvelope.bucketFor(4 + compressed.count) == parsed.bucket)

        // regenerate: same compressed bytes, IK and nonces, the recorded signature → the whole envelope byte-exact
        let ik = try ASV.hex(v, "ik")
        let det = AccountSyncEnvelope.Deterministic(ik: ik, wrapNonce: try ASV.hex(h, "wrapNonce"), nonce: try ASV.hex(h, "nonce"))
        var signedBytes: [UInt8] = []
        let again = try AccountSyncEnvelope.sealCompressed(compressed, keys: keys, itemId: itemId, sender: sender,
                                                           createdAtMs: UInt64(try ASV.int(h, "createdAtMs")), deterministic: det,
                                                           sign: { signedBytes = $0; return sig })
        #expect(again == env, "\(id) byte-exact regeneration")
        #expect(signedBytes == Array(env[0..<(env.count - 64)]))

        // derivation note of the generator (labelText → ik / nonces) holds
        if let d = v["derivation"] as? [String: Any], let label = d["labelText"] as? String {
            #expect(ASBytes.sha256(ASV.utf8(label + " ik")) == ik)
            #expect(Array(ASBytes.sha256(ASV.utf8(label + " wrapNonce")).prefix(12)) == det.wrapNonce)
            #expect(Array(ASBytes.sha256(ASV.utf8(label + " nonce")).prefix(12)) == det.nonce)
        }

        // a production seal of the same body (random IK, nonces, k) opens to the same body and verifies with CryptoKit
        let signer = try fx.signingKey(senderName)
        let fresh = try AccountSyncEnvelope.seal(try AccountSyncItemBody.parse(body), keys: keys, itemId: itemId, sender: sender,
                                                 createdAtMs: parsed.createdAtMs, sign: { try AccountSyncP256.sign(signer, $0) })
        #expect(AccountSyncEnvelope.verifySignature(fresh, senderDik: try fx.dikPub(senderName)))
        #expect(try AccountSyncEnvelope.openJSON(fresh, keys: keys) == body)
    }

    @Test func envelopesFile() throws {
        let file = try ASV.load("envelopes.json")
        let fx = try ASFixtures(file)
        let c = try ASV.obj(file, "constants")
        #expect(Int(try ASV.int(c, "headerLength")) == AccountSyncEnvelope.headerLength)
        #expect(Int(try ASV.int(c, "tagLength")) == AccountSyncEnvelope.tagLength)
        #expect(Int(try ASV.int(c, "sigLength")) == AccountSyncEnvelope.sigLength)
        #expect(Int(try ASV.int(c, "maxEnvelopeBytes")) == AccountSyncEnvelope.maxEnvelopeBytes)
        #expect(Int(try ASV.int(c, "maxInflatedBytes")) == AccountSyncEnvelope.maxInflatedBytes)
        #expect(((c["buckets"] as? [NSNumber]) ?? []).map { $0.intValue } == AccountSyncEnvelope.buckets)
        let list = try ASV.arr(file, "envelopes")
        #expect(list.count == 6)
        for v in list { try checkEnvelopeRecord(v, fx) }
    }

    @Test func bucketBoundary() throws {
        // boundary-1020 fits bucket 0 (4 + 1020 = 1024), boundary-1021 needs bucket 1
        #expect(AccountSyncEnvelope.bucketFor(1024) == 0)
        #expect(AccountSyncEnvelope.bucketFor(1025) == 1)
        #expect(AccountSyncEnvelope.bucketFor((16 << 20) + 1) == nil)
        #expect(AccountSyncEnvelope.bucketFor(5000, maxBucketBytes: 4096) == nil)
    }

    @Test func rotationItems() throws {
        let file = try ASV.load("rotation.json")
        let fx = try ASFixtures(file)
        let items = try ASV.arr(file, "items")
        #expect(items.count == 3)
        for v in items { try checkEnvelopeRecord(v, fx) }
    }

    @Test func oldDeviceChecks() throws {
        let file = try ASV.load("rotation.json")
        let fx = try ASFixtures(file)
        let n1 = try ASV.hex(try #require(try ASV.arr(file, "items").first { ($0["id"] as? String) == "n1" }), "envelope")
        let checks = try ASV.arr(file, "oldDeviceChecks")
        #expect(checks.count == 4)
        let srk1 = try fx.srk(1)
        #expect(ASV.outcome { _ = try AccountSyncEnvelope.open(n1, keys: try AccountSyncEpochKeys(epoch: 1, srk: srk1)) } == (try ASV.str(checks[0], "expect")))
        #expect(ASV.outcome { _ = try AccountSyncEnvelope.open(n1, keys: try AccountSyncEpochKeys(epoch: 2, srk: srk1)) } == (try ASV.str(checks[1], "expect")))
        let w = try ASV.obj(file, "wrapToB")
        let b = try AccountSyncKeyWrap(body: try ASV.hex(w, "body"), sig: try ASV.hex(w, "sig")).parse()
        let dekC = try fx.agreementKey("C")
        #expect(ASV.outcome { _ = try AccountSyncKeyWrap.open(b, recipient: dekC, account: fx.account, to: try fx.deviceId("B")) } == (try ASV.str(checks[2], "expect")))
        #expect(ASV.outcome { _ = try AccountSyncKeyWrap.open(b, recipient: dekC, account: fx.account, to: try fx.deviceId("C")) } == (try ASV.str(checks[3], "expect")))
        // B itself opens it to SRK_2
        #expect(try AccountSyncKeyWrap.open(b, recipient: try fx.agreementKey("B"), account: fx.account, to: try fx.deviceId("B")) == (try fx.srk(2)))
    }
}
