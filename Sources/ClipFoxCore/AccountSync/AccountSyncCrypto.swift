// AccountSyncCrypto.swift — primitives of account sync v1 (spec §5), on CryptoKit only:
//   * P-256 public keys as 65-byte uncompressed SEC1 points; ECDSA P-256 / SHA-256 signatures in IEEE P1363 (r || s)
//   * HKDF-SHA256 (RFC 5869) with the "ClipFox sync v1 <purpose>" labels, written on HMAC<SHA256>
//   * AES-256-GCM (12-byte nonce, 16-byte tag)
//   * HPKE (RFC 9180) mode_base, DHKEM(P-256, HKDF-SHA256), HKDF-SHA256, AES-GCM: clean-room, because CryptoKit's HPKE
//     needs macOS 14 / iOS 17 and ClipFox targets macOS 13 (spec §12, §12.1)
//   * per-epoch keys, recovery key text, recovery box (PKCS#8 keys)
// No network, no logging. Errors carry codes only (AccountSyncErrors.swift).

import Foundation
import CryptoKit

// MARK: - P-256

public enum AccountSyncP256 {
    public static let publicKeyLength = 65
    public static let signatureLength = 64
    public static let scalarLength = 32

    /// Group order n (SEC 2), big-endian.
    static let order: [UInt8] = ASBytes.fromHex("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551") ?? []

    /// Rejects anything that is not 0x04 || X || Y (65 bytes) on the curve with BAD_PUBLIC_KEY (spec §5.1).
    static func checkedPoint(_ pub: [UInt8]) throws -> [UInt8] {
        guard pub.count == publicKeyLength, pub[0] == 4 else { throw AccountSyncCryptoError("BAD_PUBLIC_KEY") }
        return pub
    }

    public static func signingPublicKey(_ pub: [UInt8]) throws -> P256.Signing.PublicKey {
        let p = try checkedPoint(pub)
        do { return try P256.Signing.PublicKey(x963Representation: p) } catch { throw AccountSyncCryptoError("BAD_PUBLIC_KEY") }
    }

    public static func agreementPublicKey(_ pub: [UInt8]) throws -> P256.KeyAgreement.PublicKey {
        let p = try checkedPoint(pub)
        do { return try P256.KeyAgreement.PublicKey(x963Representation: p) } catch { throw AccountSyncCryptoError("BAD_PUBLIC_KEY") }
    }

    /// Throws BAD_PUBLIC_KEY for an invalid encoding or a point that is not on the curve.
    public static func validate(_ pub: [UInt8]) throws { _ = try agreementPublicKey(pub) }

    public static func isValid(_ pub: [UInt8]) -> Bool { (try? validate(pub)) != nil }

    /// Verifies a P1363 signature over `data` (SHA-256 is applied by the verifier). False for any malformed input.
    public static func verify(publicKey: [UInt8], data: [UInt8], signature: [UInt8]) -> Bool {
        guard signature.count == signatureLength, publicKey.count == publicKeyLength,
              let k = try? signingPublicKey(publicKey),
              let sig = try? P256.Signing.ECDSASignature(rawRepresentation: signature) else { return false }
        return k.isValidSignature(sig, for: data)
    }

    /// P1363 signature (64 bytes) with a random nonce (CryptoKit).
    public static func sign(_ key: P256.Signing.PrivateKey, _ data: [UInt8]) throws -> [UInt8] {
        let s: [UInt8]
        do { s = Array(try key.signature(for: data).rawRepresentation) } catch { throw AccountSyncCryptoError("SIGN_FAILED") }
        guard s.count == signatureLength else { throw AccountSyncCryptoError("BAD_SIGNATURE_LENGTH") }
        return s
    }

    /// Raw ECDH shared secret: the 32-byte X coordinate (RFC 9180 DH() for P-256).
    static func ecdh(_ priv: P256.KeyAgreement.PrivateKey, _ peer: P256.KeyAgreement.PublicKey) throws -> [UInt8] {
        do {
            let secret = try priv.sharedSecretFromKeyAgreement(with: peer)
            return secret.withUnsafeBytes { Array($0) }
        } catch {
            throw AccountSyncCryptoError("HPKE_DH_FAIL")
        }
    }

    public static func publicKey(_ k: P256.Signing.PrivateKey) -> [UInt8] { Array(k.publicKey.x963Representation) }
    public static func publicKey(_ k: P256.KeyAgreement.PrivateKey) -> [UInt8] { Array(k.publicKey.x963Representation) }

    public static func signingKey(scalar: [UInt8]) throws -> P256.Signing.PrivateKey {
        do { return try P256.Signing.PrivateKey(rawRepresentation: scalar) } catch { throw AccountSyncCryptoError("BAD_PRIVATE_KEY") }
    }

    public static func agreementKey(scalar: [UInt8]) throws -> P256.KeyAgreement.PrivateKey {
        do { return try P256.KeyAgreement.PrivateKey(rawRepresentation: scalar) } catch { throw AccountSyncCryptoError("BAD_PRIVATE_KEY") }
    }
}

// MARK: - HKDF-SHA256 (RFC 5869), spec §5.3

public enum AccountSyncKDF {
    public static func extract(salt: [UInt8], ikm: [UInt8]) -> [UInt8] {
        ASBytes.hmacSHA256(key: salt.isEmpty ? [UInt8](repeating: 0, count: 32) : salt, data: ikm)
    }

    public static func expand(prk: [UInt8], info: [UInt8], length: Int) -> [UInt8] {
        var okm = [UInt8]()
        var t = [UInt8]()
        var counter: UInt8 = 1
        while okm.count < length && counter != 0 {
            t = ASBytes.hmacSHA256(key: prk, data: t + info + [counter])
            okm.append(contentsOf: t)
            counter &+= 1
        }
        return Array(okm.prefix(length))
    }

    /// HKDF(ikm, salt = "", info = "ClipFox sync v1 " + purpose).
    public static func derive(_ ikm: [UInt8], purpose: String, length: Int = 32) -> [UInt8] {
        expand(prk: extract(salt: [], ikm: ikm), info: Array(("ClipFox sync v1 " + purpose).utf8), length: length)
    }
}

// MARK: - AES-GCM, spec §5.4

public enum AccountSyncAEAD {
    public static let nonceLength = 12
    public static let tagLength = 16

    /// Returns ct || tag.
    public static func seal(key: [UInt8], nonce: [UInt8], plain: [UInt8], aad: [UInt8]) throws -> [UInt8] {
        do {
            let box = try AES.GCM.seal(plain, using: SymmetricKey(data: key), nonce: try AES.GCM.Nonce(data: nonce), authenticating: aad)
            return Array(box.ciphertext) + Array(box.tag)
        } catch {
            throw AccountSyncCryptoError("AEAD_FAIL")
        }
    }

    /// Opens ct || tag; any failure throws `code`.
    public static func open(key: [UInt8], nonce: [UInt8], sealed: [UInt8], aad: [UInt8], code: String = "AEAD_FAIL") throws -> [UInt8] {
        guard sealed.count >= tagLength, nonce.count == nonceLength, key.count == 16 || key.count == 32 else {
            throw AccountSyncCryptoError(code)
        }
        do {
            let box = try AES.GCM.SealedBox(nonce: try AES.GCM.Nonce(data: nonce),
                                            ciphertext: Array(sealed[0..<(sealed.count - tagLength)]),
                                            tag: Array(sealed[(sealed.count - tagLength)...]))
            return Array(try AES.GCM.open(box, using: SymmetricKey(data: key), authenticating: aad))
        } catch {
            throw AccountSyncCryptoError(code)
        }
    }

    /// nonce(12) || ct || tag. `nonce` is drawn from the CSPRNG unless given (vector tests only).
    public static func sealWithNonce(key: [UInt8], plain: [UInt8], aad: [UInt8], nonce: [UInt8]? = nil) throws -> [UInt8] {
        let n = nonce ?? ASBytes.random(nonceLength)
        return n + (try seal(key: key, nonce: n, plain: plain, aad: aad))
    }

    public static func openWithNonce(key: [UInt8], blob: [UInt8], aad: [UInt8], code: String = "AEAD_FAIL") throws -> [UInt8] {
        guard blob.count >= nonceLength + tagLength else { throw AccountSyncCryptoError(code) }
        return try open(key: key, nonce: Array(blob[0..<nonceLength]), sealed: Array(blob[nonceLength...]), aad: aad, code: code)
    }
}

// MARK: - HPKE (RFC 9180), spec §5.5

public struct AccountSyncHPKE: Sendable {
    public static let kemP256: UInt16 = 0x0010
    public static let kdfSHA256: UInt16 = 0x0001
    public static let aeadAES128GCM: UInt16 = 0x0001
    public static let aeadAES256GCM: UInt16 = 0x0002
    private static let v1: [UInt8] = Array("HPKE-v1".utf8)

    /// The ClipFox suite: DHKEM(P-256, HKDF-SHA256), HKDF-SHA256, AES-256-GCM.
    public static let clipFox = AccountSyncHPKE(aeadId: aeadAES256GCM)

    public let aeadId: UInt16
    let nk: Int
    let kemSuite: [UInt8]
    let suite: [UInt8]

    /// `aeadId` 0x0001 (AES-128-GCM, RFC 9180 Appendix A.3 only) or 0x0002 (AES-256-GCM, ClipFox).
    public init(aeadId: UInt16) {
        self.aeadId = aeadId
        self.nk = aeadId == Self.aeadAES128GCM ? 16 : 32
        self.kemSuite = Array("KEM".utf8) + ASBytes.be16(Self.kemP256)
        self.suite = Array("HPKE".utf8) + ASBytes.be16(Self.kemP256) + ASBytes.be16(Self.kdfSHA256) + ASBytes.be16(aeadId)
    }

    func labeledExtract(_ s: [UInt8], salt: [UInt8], label: String, ikm: [UInt8]) -> [UInt8] {
        AccountSyncKDF.extract(salt: salt, ikm: Self.v1 + s + Array(label.utf8) + ikm)
    }

    func labeledExpand(_ s: [UInt8], prk: [UInt8], label: String, info: [UInt8], length: Int) -> [UInt8] {
        AccountSyncKDF.expand(prk: prk, info: ASBytes.be16(UInt16(length)) + Self.v1 + s + Array(label.utf8) + info, length: length)
    }

    func extractAndExpand(dh: [UInt8], kemContext: [UInt8]) -> [UInt8] {
        let prk = labeledExtract(kemSuite, salt: [], label: "eae_prk", ikm: dh)
        return labeledExpand(kemSuite, prk: prk, label: "shared_secret", info: kemContext, length: 32)
    }

    public struct Context: Sendable {
        public let key: [UInt8]
        public let baseNonce: [UInt8]
        public let exporterSecret: [UInt8]
        public let sharedSecret: [UInt8]

        /// base_nonce XOR I2OSP(seq, 12).
        public func nonce(seq: UInt64) -> [UInt8] {
            var n = baseNonce
            let s = ASBytes.be64(seq)
            for i in 0..<8 { n[4 + i] ^= s[i] }
            return n
        }
    }

    func keySchedule(sharedSecret: [UInt8], info: [UInt8]) -> Context {
        let pskIdHash = labeledExtract(suite, salt: [], label: "psk_id_hash", ikm: [])
        let infoHash = labeledExtract(suite, salt: [], label: "info_hash", ikm: info)
        let ctx: [UInt8] = [0x00] + pskIdHash + infoHash
        let secret = labeledExtract(suite, salt: sharedSecret, label: "secret", ikm: [])
        return Context(key: labeledExpand(suite, prk: secret, label: "key", info: ctx, length: nk),
                       baseNonce: labeledExpand(suite, prk: secret, label: "base_nonce", info: ctx, length: 12),
                       exporterSecret: labeledExpand(suite, prk: secret, label: "exp", info: ctx, length: 32),
                       sharedSecret: sharedSecret)
    }

    /// Encap with a caller-supplied ephemeral key (vector tests pass the recorded skE).
    public func setupBaseS(pkR: [UInt8], ephemeral: P256.KeyAgreement.PrivateKey, info: [UInt8]) throws -> (enc: [UInt8], context: Context) {
        let peer = try AccountSyncP256.agreementPublicKey(pkR)
        let dh = try AccountSyncP256.ecdh(ephemeral, peer)
        let enc = AccountSyncP256.publicKey(ephemeral)
        return (enc, keySchedule(sharedSecret: extractAndExpand(dh: dh, kemContext: enc + pkR), info: info))
    }

    /// Decap with the recipient's private key.
    public func setupBaseR(enc: [UInt8], recipient: P256.KeyAgreement.PrivateKey, info: [UInt8]) throws -> Context {
        guard enc.count == AccountSyncP256.publicKeyLength else { throw AccountSyncCryptoError("HPKE_BAD_ENC") }
        let peer = try AccountSyncP256.agreementPublicKey(enc)
        let dh = try AccountSyncP256.ecdh(recipient, peer)
        let pkR = AccountSyncP256.publicKey(recipient)
        return keySchedule(sharedSecret: extractAndExpand(dh: dh, kemContext: enc + pkR), info: info)
    }

    /// Single-shot seal, sequence 0. A fresh ephemeral key unless one is given (vector tests only).
    public func seal(pkR: [UInt8], info: [UInt8], aad: [UInt8], plaintext: [UInt8],
                     ephemeral: P256.KeyAgreement.PrivateKey? = nil) throws -> (enc: [UInt8], ct: [UInt8]) {
        let eph = ephemeral ?? P256.KeyAgreement.PrivateKey()
        let (enc, ctx) = try setupBaseS(pkR: pkR, ephemeral: eph, info: info)
        return (enc, try AccountSyncAEAD.seal(key: ctx.key, nonce: ctx.nonce(seq: 0), plain: plaintext, aad: aad))
    }

    public func open(enc: [UInt8], recipient: P256.KeyAgreement.PrivateKey, info: [UInt8], aad: [UInt8], ct: [UInt8]) throws -> [UInt8] {
        let ctx = try setupBaseR(enc: enc, recipient: recipient, info: info)
        return try AccountSyncAEAD.open(key: ctx.key, nonce: ctx.nonce(seq: 0), sealed: ct, aad: aad, code: "HPKE_OPEN_FAIL")
    }

    /// RFC 9180 §7.1.3 DeriveKeyPair for P-256 (bitmask 0xFF): the 32-byte private scalar. Used to check the fixture keys.
    public func deriveKeyPairScalar(ikm: [UInt8]) throws -> [UInt8] {
        let prk = labeledExtract(kemSuite, salt: [], label: "dkp_prk", ikm: ikm)
        for counter in 0..<256 {
            let bytes = labeledExpand(kemSuite, prk: prk, label: "candidate", info: [UInt8(counter)], length: 32)
            if bytes.contains(where: { $0 != 0 }) && bytes.lexicographicallyPrecedes(AccountSyncP256.order) { return bytes }
        }
        throw AccountSyncCryptoError("DERIVE_KEY_PAIR_ERROR")
    }
}

// MARK: - Epoch keys, spec §3.2

public struct AccountSyncEpochKeys: Sendable {
    public let epoch: UInt32
    public let itemWrapKey: [UInt8]
    public let dedupeKey: [UInt8]
    public let metaKey: [UInt8]

    public init(epoch: UInt32, srk: [UInt8]) throws {
        guard srk.count == 32 else { throw AccountSyncCryptoError("BAD_SRK") }
        self.epoch = epoch
        itemWrapKey = AccountSyncKDF.derive(srk, purpose: "item-wrap")
        dedupeKey = AccountSyncKDF.derive(srk, purpose: "dedupe")
        metaKey = AccountSyncKDF.derive(srk, purpose: "meta")
    }

    /// HMAC(dedupeKey, contentHash) as lowercase hex.
    public func dedupeTag(_ contentHash: String) -> String {
        ASBytes.hex(ASBytes.hmacSHA256(key: dedupeKey, data: Array(contentHash.utf8)))
    }

    static func metaAAD(_ purpose: String) -> [UInt8] { Array(("ClipFox sync v1 meta " + purpose).utf8) }

    /// Seals a device / group name with metaKey (random nonce unless given: vector tests only).
    public func sealMeta(_ value: String, purpose: String, nonce: [UInt8]? = nil) throws -> [UInt8] {
        try AccountSyncAEAD.sealWithNonce(key: metaKey, plain: Array(value.utf8), aad: Self.metaAAD(purpose), nonce: nonce)
    }

    public func openMeta(_ blob: [UInt8], purpose: String) -> String? {
        guard let p = try? AccountSyncAEAD.openWithNonce(key: metaKey, blob: blob, aad: Self.metaAAD(purpose)) else { return nil }
        return String(bytes: p, encoding: .utf8)
    }
}

// MARK: - Recovery key text, spec §5.7

public enum AccountSyncRecoveryKey {
    private static let alphabet: [UInt8] = Array("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".utf8)
    public static let chars = 52
    public static let groupSize = 4

    public static func newKey() -> [UInt8] { ASBytes.random(32) }

    /// The 4-bit checksum nibble (top 4 bits of SHA-256(key)[0]), as a value 0…15.
    public static func checksumNibble(_ key: [UInt8]) -> Int { Int(ASBytes.sha256(key)[0] >> 4) }

    /// 52 base32 characters in 13 groups of 4, joined by "-". nil unless `key` is 32 bytes.
    public static func format(_ key: [UInt8]) -> String? {
        guard key.count == 32 else { return nil }
        let bits = key + [ASBytes.sha256(key)[0] & 0xF0]
        var out = [UInt8]()
        for i in 0..<chars {
            let bit = i * 5
            var v = 0
            for b in 0..<5 { v = (v << 1) | Int((bits[(bit + b) / 8] >> UInt8(7 - (bit + b) % 8)) & 1) }
            if i > 0 && i % groupSize == 0 { out.append(45) }
            out.append(alphabet[v])
        }
        return String(decoding: out, as: UTF8.self)
    }

    /// Case-insensitive; ignores space, "-", tab, CR and LF; needs exactly 52 alphabet characters and a valid checksum.
    public static func parse(_ text: String?) -> [UInt8]? {
        guard let text else { return nil }
        var clean = [UInt8]()
        for c in text.utf8 {
            if c == 32 || c == 45 || c == 9 || c == 13 || c == 10 { continue }
            clean.append(c >= 97 && c <= 122 ? c - 32 : c)
            if clean.count > chars { return nil }
        }
        guard clean.count == chars else { return nil }
        var bits = [UInt8](repeating: 0, count: 33)
        for i in 0..<chars {
            guard let v = alphabet.firstIndex(of: clean[i]) else { return nil }
            for b in 0..<5 where (v >> (4 - b)) & 1 == 1 {
                let bit = i * 5 + b
                bits[bit / 8] |= UInt8(1 << (7 - bit % 8))
            }
        }
        let key = Array(bits[0..<32])
        guard ASBytes.sha256(key)[0] & 0xF0 == bits[32] & 0xF0 else { return nil }
        return key
    }

    /// The group at a 0-based index of the formatted key ("type groups 3 and 9 back").
    public static func group(_ formatted: String, _ index: Int) -> String? {
        let parts = formatted.split(separator: "-").map(String.init)
        return index >= 0 && index < parts.count ? parts[index] : nil
    }

    /// KEK of the recovery box: HKDF(RK, "recovery-kek").
    public static func kek(_ key: [UInt8]) -> [UInt8] { AccountSyncKDF.derive(key, purpose: "recovery-kek") }
}

// MARK: - PKCS#8 (recovery box contents, spec §10.2)

enum AccountSyncPKCS8 {
    /// AlgorithmIdentifier { id-ecPublicKey, prime256v1 } as DER content bytes.
    static let algorithm: [UInt8] = [0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01,
                                     0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07]

    /// PKCS#8 PrivateKeyInfo wrapping an RFC 5915 ECPrivateKey with the public key, the layout .NET's
    /// ExportPkcs8PrivateKey writes for a named-curve P-256 key (138 bytes).
    static func encode(scalar: [UInt8], publicKey: [UInt8]) -> [UInt8]? {
        guard scalar.count == 32, publicKey.count == 65 else { return nil }
        let ecPrivateKey: [UInt8] = [0x30, 0x6B, 0x02, 0x01, 0x01, 0x04, 0x20] + scalar + [0xA1, 0x44, 0x03, 0x42, 0x00] + publicKey
        let body: [UInt8] = [0x02, 0x01, 0x00, 0x30, 0x13] + algorithm + [0x04, 0x6D] + ecPrivateKey
        return [0x30, 0x81, UInt8(body.count)] + body
    }

    private struct Reader {
        let b: [UInt8]
        var i = 0
        init(_ b: [UInt8]) { self.b = b }
        var atEnd: Bool { i == b.count }

        mutating func read(tag: UInt8) -> [UInt8]? {
            guard i + 2 <= b.count, b[i] == tag else { return nil }
            var len = Int(b[i + 1])
            var o = i + 2
            if len & 0x80 != 0 {
                let n = len & 0x7F
                guard n >= 1, n <= 2, o + n <= b.count else { return nil }
                len = 0
                for k in 0..<n { len = len << 8 | Int(b[o + k]) }
                o += n
            }
            guard len <= b.count - o else { return nil }
            let v = Array(b[o..<(o + len)])
            i = o + len
            return v
        }
    }

    /// The 32-byte private scalar of a PKCS#8 P-256 key (RFC 5208 + RFC 5915), or nil.
    static func scalar(_ der: [UInt8]) -> [UInt8]? {
        var r = Reader(der)
        guard let pki = r.read(tag: 0x30), r.atEnd else { return nil }
        var p = Reader(pki)
        guard let version = p.read(tag: 0x02), version == [0],
              let alg = p.read(tag: 0x30), alg == algorithm,
              let octets = p.read(tag: 0x04) else { return nil }
        var e = Reader(octets)
        guard let ecpk = e.read(tag: 0x30) else { return nil }
        var k = Reader(ecpk)
        guard let v1 = k.read(tag: 0x02), v1 == [1], let priv = k.read(tag: 0x04), !priv.isEmpty, priv.count <= 32 else { return nil }
        return [UInt8](repeating: 0, count: 32 - priv.count) + priv
    }
}

/// The recovery box: AES-GCM under HKDF(RK, "recovery-kek") of {"sign": PKCS#8, "enc": PKCS#8}, AAD
/// "ClipFox recovery box v1|" + account (spec §10.2).
public enum AccountSyncRecoveryBox {
    public static func aad(_ accountId: String) -> [UInt8] { Array(("ClipFox recovery box v1|" + accountId).utf8) }

    public static func seal(recoveryKey: [UInt8], accountId: String, sign: P256.Signing.PrivateKey,
                            enc: P256.KeyAgreement.PrivateKey, nonce: [UInt8]? = nil) throws -> [UInt8] {
        guard let s = AccountSyncPKCS8.encode(scalar: Array(sign.rawRepresentation), publicKey: AccountSyncP256.publicKey(sign)),
              let e = AccountSyncPKCS8.encode(scalar: Array(enc.rawRepresentation), publicKey: AccountSyncP256.publicKey(enc)) else {
            throw AccountSyncCryptoError("RECOVERY_BAD")
        }
        let json = ASJSONWriter.object([("sign", ASOut.b64(s)), ("enc", ASOut.b64(e))])
        return try AccountSyncAEAD.sealWithNonce(key: AccountSyncRecoveryKey.kek(recoveryKey), plain: json, aad: aad(accountId), nonce: nonce)
    }

    /// RECOVERY_KEY_WRONG when the box does not open (wrong key OR wrong account, spec §10.3); RECOVERY_BAD for bad content.
    public static func open(recoveryKey: [UInt8], accountId: String, box: [UInt8]) throws
        -> (sign: P256.Signing.PrivateKey, enc: P256.KeyAgreement.PrivateKey) {
        let json = try AccountSyncAEAD.openWithNonce(key: AccountSyncRecoveryKey.kek(recoveryKey), blob: box, aad: aad(accountId),
                                                     code: "RECOVERY_KEY_WRONG")
        let bad = AccountSyncCryptoError("RECOVERY_BAD")
        guard let o = ASJSONParser.parseObject(json, maxDepth: 8) else { throw bad }
        let f = ASFields(o, bad: bad)
        guard let s = try f.bytes("sign"), let e = try f.bytes("enc"),
              let ss = AccountSyncPKCS8.scalar(s), let es = AccountSyncPKCS8.scalar(e),
              let sk = try? P256.Signing.PrivateKey(rawRepresentation: ss),
              let ek = try? P256.KeyAgreement.PrivateKey(rawRepresentation: es) else { throw bad }
        return (sk, ek)
    }
}
