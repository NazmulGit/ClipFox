// CF-SM1 vector tests: docs/sync-vectors/keys.json and wraps.json (byte-exact, "regenerate-exact" cases).
// Synthetic keys only. Signatures in the vectors are RFC 6979 (deterministic); CryptoKit signs with a random k, so
// signature vectors are verify-only here (the README allows that: "verifiers accept any valid signature").
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncKeysVectorTests {

    @Test func fixtureKeysAreTheRecordedDeriveKeyPairScalars() throws {
        for file in ["keys.json", "wraps.json", "join.json", "roster.json", "rotation.json", "negative.json", "relay-layout.json", "envelopes.json"] {
            let fx = try ASFixtures(try ASV.load(file))
            for d in fx.devices {
                for kind in ["dik", "dek"] {
                    let k = try ASV.obj(d, kind)
                    let scalar = try ASV.hex(k, "scalar")
                    let derived = try AccountSyncHPKE.clipFox.deriveKeyPairScalar(ikm: ASV.utf8(try ASV.str(k, "ikmText")))
                    #expect(derived == scalar, "\(file) \(d["name"] ?? "?") \(kind) scalar")
                    #expect(AccountSyncP256.publicKey(try AccountSyncP256.agreementKey(scalar: scalar)) == (try ASV.hex(k, "publicKey")))
                    #expect(AccountSyncP256.publicKey(try AccountSyncP256.signingKey(scalar: scalar)) == (try ASV.hex(k, "publicKey")))
                }
            }
        }
    }

    @Test func fingerprints() throws {
        let file = try ASV.load("keys.json")
        let fx = try ASFixtures(file)
        let list = try ASV.arr(file, "fingerprints")
        #expect(list.count == 4)
        for f in list {
            let n = try ASV.str(f, "device")
            #expect(AccountSyncSafetyCode.fingerprint(dik: try fx.dikPub(n), dek: try fx.dekPub(n)) == (try ASV.str(f, "fingerprint")))
        }
    }

    @Test func hkdf() throws {
        let list = try ASV.arr(try ASV.load("keys.json"), "hkdf")
        #expect(list.count == 8)
        for h in list {
            let ikm = try ASV.hex(h, "ikm")
            let salt = try ASV.hex(h, "salt")
            let info = try ASV.hex(h, "info")
            #expect(info == ASV.utf8(try ASV.str(h, "infoText")))
            let prk = AccountSyncKDF.extract(salt: salt, ikm: ikm)
            #expect(prk == (try ASV.hex(h, "prk")))
            let okm = AccountSyncKDF.expand(prk: prk, info: info, length: Int(try ASV.int(h, "length")))
            let expectedOkm = try ASV.hex(h, "okm")
            let infoText = try ASV.str(h, "infoText")
            #expect(okm == expectedOkm, "\(infoText)")
            if salt.isEmpty, let purpose = (try ASV.str(h, "infoText")).components(separatedBy: "ClipFox sync v1 ").last {
                #expect(AccountSyncKDF.derive(ikm, purpose: purpose, length: okm.count) == okm)
            }
        }
    }

    @Test func epochKeysAndDedupeTags() throws {
        let file = try ASV.load("keys.json")
        for e in try ASV.arr(file, "epochKeys") {
            let k = try AccountSyncEpochKeys(epoch: UInt32(try ASV.int(e, "epoch")), srk: try ASV.hex(e, "srk"))
            #expect(k.itemWrapKey == (try ASV.hex(e, "itemWrapKey")))
            #expect(k.dedupeKey == (try ASV.hex(e, "dedupeKey")))
            #expect(k.metaKey == (try ASV.hex(e, "metaKey")))
        }
        let fx = try ASFixtures(file)
        for t in try ASV.arr(file, "dedupeTags") {
            let k = try fx.epochKeys(try ASV.int(t, "epoch"))
            #expect(k.dedupeTag(try ASV.str(t, "contentHash")) == (try ASV.str(t, "tag")))
        }
        #expect(throws: AccountSyncCryptoError("BAD_SRK")) { _ = try AccountSyncEpochKeys(epoch: 1, srk: [UInt8](repeating: 1, count: 31)) }
    }

    @Test func metaSeal() throws {
        let file = try ASV.load("keys.json")
        let fx = try ASFixtures(file)
        for m in try ASV.arr(file, "metaSeal") {
            let k = try fx.epochKeys(try ASV.int(m, "epoch"))
            let purpose = try ASV.str(m, "purpose")
            #expect(AccountSyncEpochKeys.metaAAD(purpose) == (try ASV.hex(m, "aad")))
            let sealed = try k.sealMeta(try ASV.str(m, "plaintextText"), purpose: purpose, nonce: try ASV.hex(m, "nonce"))
            #expect(sealed == (try ASV.hex(m, "sealed")))
            #expect(k.openMeta(try ASV.hex(m, "sealed"), purpose: purpose) == (try ASV.str(m, "plaintextText")))
            #expect(k.openMeta(try ASV.hex(m, "sealed"), purpose: purpose + "x") == nil)
        }
    }

    @Test func recoveryKeyText() throws {
        let rk = try ASV.obj(try ASV.load("keys.json"), "recoveryKey")
        let key = try ASV.hex(rk, "key")
        #expect(AccountSyncRecoveryKey.format(key) == (try ASV.str(rk, "text")))
        #expect(AccountSyncRecoveryKey.checksumNibble(key) == Int(try ASV.int(rk, "checksumNibble")))
        #expect(AccountSyncRecoveryKey.kek(key) == (try ASV.hex(rk, "kek")))
        let cases = try ASV.arr(rk, "parse")
        #expect(cases.count == 6)
        for c in cases {
            let input = try ASV.str(c, "input")
            if let expected = ASV.optStr(c, "key") {
                #expect(AccountSyncRecoveryKey.parse(input) == (try ASV.hex(expected)))
            } else {
                #expect(AccountSyncRecoveryKey.parse(input) == nil)
            }
        }
    }

    @Test func contentHashAndWrapAad() throws {
        let file = try ASV.load("keys.json")
        for c in try ASV.arr(file, "contentHash") {
            let formats = try ASV.arr(c, "formats").map { (try ASV.str($0, "type"), Data(try ASV.hex($0, "data"))) }
            #expect(SyncHash.contentHash(formats) == (try ASV.str(c, "contentHash")))
        }
        for w in try ASV.arr(file, "wrapAad") {
            let id = try #require(AccountSyncIds.guidBytes(try ASV.str(w, "itemId")))
            #expect(AccountSyncEnvelope.wrapAAD(itemId: id, epoch: UInt32(try ASV.int(w, "epoch"))) == (try ASV.hex(w, "aad")))
        }
    }

    @Test func signaturesVerifyAndDerMatchesP1363() throws {
        let list = try ASV.arr(try ASV.load("keys.json"), "signatures")
        #expect(list.count == 2)
        for s in list {
            let pub = try ASV.hex(s, "publicKey")
            let msg = try ASV.hex(s, "message")
            let p1363 = try ASV.hex(s, "signatureP1363")
            #expect(msg == ASV.utf8(try ASV.str(s, "messageText")))
            #expect(AccountSyncP256.verify(publicKey: pub, data: msg, signature: p1363))
            #expect(!AccountSyncP256.verify(publicKey: pub, data: msg + [0], signature: p1363))
            let der = try P256.Signing.ECDSASignature(derRepresentation: try ASV.hex(s, "signatureDer"))
            #expect(Array(der.rawRepresentation) == p1363)
        }
    }

    // MARK: wraps.json

    @Test func hpkeKeySchedule() throws {
        let file = try ASV.load("wraps.json")
        let fx = try ASFixtures(file)
        let list = try ASV.arr(file, "hpke")
        #expect(list.count == 2)
        for h in list {
            #expect(try ASV.int(h, "kemId") == 16 && (try ASV.int(h, "kdfId")) == 1 && (try ASV.int(h, "aeadId")) == 2)
            let skE = try AccountSyncP256.agreementKey(scalar: try ASV.hex(try ASV.obj(h, "skE"), "scalar"))
            let pkR = try ASV.hex(h, "pkR")
            let info = try ASV.hex(h, "info")
            let aad = try ASV.hex(h, "aad")
            let plaintext = try ASV.hex(h, "plaintext")
            #expect(info == ASV.utf8(try ASV.str(h, "infoText")))
            let (enc, ctx) = try AccountSyncHPKE.clipFox.setupBaseS(pkR: pkR, ephemeral: skE, info: info)
            #expect(enc == (try ASV.hex(h, "enc")))
            #expect(ctx.sharedSecret == (try ASV.hex(h, "sharedSecret")))
            #expect(ctx.key == (try ASV.hex(h, "key")))
            #expect(ctx.baseNonce == (try ASV.hex(h, "baseNonce")))
            #expect(ctx.exporterSecret == (try ASV.hex(h, "exporterSecret")))
            #expect(ctx.nonce(seq: 0) == (try ASV.hex(h, "nonceSeq0")))
            let sealed = try AccountSyncHPKE.clipFox.seal(pkR: pkR, info: info, aad: aad, plaintext: plaintext, ephemeral: skE)
            #expect(sealed.ct == (try ASV.hex(h, "ct")))
            let recipient = try fx.agreementKey(try ASV.str(h, "recipient"))
            #expect(AccountSyncP256.publicKey(recipient) == pkR)
            #expect(try AccountSyncHPKE.clipFox.open(enc: enc, recipient: recipient, info: info, aad: aad, ct: try ASV.hex(h, "ct")) == plaintext)
            #expect(throws: AccountSyncCryptoError("HPKE_OPEN_FAIL")) {
                _ = try AccountSyncHPKE.clipFox.open(enc: enc, recipient: recipient, info: info + [0x7C], aad: aad, ct: try ASV.hex(h, "ct"))
            }
            // independent check against the platform HPKE where it exists (the clean-room path above runs on macOS 13 too)
            if #available(macOS 14.0, iOS 17.0, *) {
                var r = try HPKE.Recipient(privateKey: recipient, ciphersuite: .P256_SHA256_AES_GCM_256, info: Data(info),
                                           encapsulatedKey: Data(enc))
                #expect(Array(try r.open(Data(try ASV.hex(h, "ct")), authenticating: Data(aad))) == plaintext)
            }
        }
    }

    @Test func keyWrapsParseVerifyOpenAndReserialise() throws {
        let file = try ASV.load("wraps.json")
        let fx = try ASFixtures(file)
        let list = try ASV.arr(file, "keyWraps")
        #expect(list.count == 3)
        for w in list {
            #expect(AccountSyncKeyWrap.sigLabel == ASV.utf8(try ASV.str(w, "signedBytesPrefixText")))
            let body = try ASV.hex(w, "body")
            #expect(body == ASV.utf8(try ASV.str(w, "bodyText")))
            let wrap = AccountSyncKeyWrap(body: body, sig: try ASV.hex(w, "sig"))
            let b = try wrap.parse()
            let e = try ASV.obj(w, "expect")
            #expect(b.account == (try ASV.str(e, "account")))
            #expect(b.to == (try ASV.str(e, "to")))
            #expect(b.from == (try ASV.str(e, "fromDeviceId")))
            #expect(Int64(b.epoch) == (try ASV.int(e, "epoch")))
            #expect(b.createdAt == (try ASV.int(e, "createdAt")))
            #expect(b.qrAck == (try ASV.optStr(e, "qrAck").map { try ASV.hex($0) }))
            #expect(b.canonicalJSON() == body, "byte-exact re-serialisation")
            #expect(AccountSyncKeyWrap.info(account: b.account, to: b.to, epoch: b.epoch) == ASV.utf8(try ASV.str(e, "infoText")))
            #expect(wrap.verifyFrom(try fx.dikPub(try ASV.str(w, "from"))))
            let recipientName = try ASV.str(w, "recipient")
            let srk = try AccountSyncKeyWrap.open(b, recipient: try fx.agreementKey(recipientName), account: b.account, to: b.to)
            #expect(srk == (try ASV.hex(e, "srk")))
            // regenerate enc + ct with the recorded ephemeral key
            let skE = try AccountSyncP256.agreementKey(scalar: try ASV.hex(try ASV.obj(w, "skE"), "scalar"))
            let again = try AccountSyncHPKE.clipFox.seal(pkR: try fx.dekPub(recipientName), info: AccountSyncKeyWrap.info(account: b.account, to: b.to, epoch: b.epoch),
                                                         aad: [], plaintext: srk, ephemeral: skE)
            #expect(again.enc == b.enc && again.ct == b.ct)
            // a fresh wrap (random ephemeral, random-k signature) opens to the same SRK and verifies
            let fresh = try AccountSyncKeyWrap.create(account: b.account, from: b.from, to: b.to, epoch: b.epoch, srk: srk,
                                                      recipientPub: try fx.dekPub(recipientName), createdAtMs: b.createdAt, qrAck: b.qrAck,
                                                      sign: { try AccountSyncP256.sign(try fx.signingKey(try ASV.str(w, "from")), $0) })
            #expect(fresh.verifyFrom(try fx.dikPub(try ASV.str(w, "from"))))
            #expect(try AccountSyncKeyWrap.open(try fresh.parse(), recipient: try fx.agreementKey(recipientName), account: b.account, to: b.to) == srk)
        }
    }

    @Test func recoveryBoxIsByteExact() throws {
        let file = try ASV.load("wraps.json")
        let fx = try ASFixtures(file)
        let r = try ASV.obj(file, "recoveryBox")
        let rk = try ASV.hex(r, "recoveryKey")
        #expect(AccountSyncRecoveryKey.parse(try ASV.str(r, "recoveryKeyText")) == rk)
        #expect(AccountSyncRecoveryKey.kek(rk) == (try ASV.hex(r, "kek")))
        #expect(AccountSyncRecoveryBox.aad(fx.account) == (try ASV.hex(r, "aad")))
        #expect(try ASV.hex(r, "aad") == ASV.utf8(try ASV.str(r, "aadText")))
        let nonce = try ASV.hex(r, "nonce")
        #expect(Array(ASBytes.sha256(ASV.utf8(try ASV.str(r, "nonceLabelText"))).prefix(12)) == nonce)
        let box = try AccountSyncRecoveryBox.seal(recoveryKey: rk, accountId: fx.account, sign: try fx.signingKey("rk1"),
                                                  enc: try fx.agreementKey("rk1"), nonce: nonce)
        #expect(box == (try ASV.hex(r, "box")), "PKCS#8 + JSON + AES-GCM byte-exact")
        let plain = try AccountSyncAEAD.openWithNonce(key: AccountSyncRecoveryKey.kek(rk), blob: try ASV.hex(r, "box"), aad: AccountSyncRecoveryBox.aad(fx.account))
        #expect(plain == (try ASV.hex(r, "plaintext")))
        let opened = try AccountSyncRecoveryBox.open(recoveryKey: rk, accountId: fx.account, box: try ASV.hex(r, "box"))
        #expect(AccountSyncP256.publicKey(opened.sign) == (try ASV.hex(r, "expectSignPub")))
        #expect(AccountSyncP256.publicKey(opened.enc) == (try ASV.hex(r, "expectEncPub")))
    }
}
