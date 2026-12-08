// AccountSyncBytes.swift — byte helpers for the account-sync wire format (spec §4.1, §4.2): lowercase hex, strict
// base64, big-endian integers, RFC 4122 GUID bytes and strings, constant-time comparison, CSPRNG bytes.
// Pure functions over [UInt8]; nothing here logs or keeps data.

import Foundation
import CryptoKit

enum ASBytes {
    private static let hexDigits: [UInt8] = Array("0123456789abcdef".utf8)
    private static let hexDigitsUpper: [UInt8] = Array("0123456789ABCDEF".utf8)

    static func hex(_ b: [UInt8]) -> String {
        var out = [UInt8]()
        out.reserveCapacity(b.count * 2)
        for x in b { out.append(hexDigits[Int(x >> 4)]); out.append(hexDigits[Int(x & 15)]) }
        return String(decoding: out, as: UTF8.self)
    }

    static func hexUpper(_ b: [UInt8]) -> String {
        var out = [UInt8]()
        out.reserveCapacity(b.count * 2)
        for x in b { out.append(hexDigitsUpper[Int(x >> 4)]); out.append(hexDigitsUpper[Int(x & 15)]) }
        return String(decoding: out, as: UTF8.self)
    }

    private static func nibble(_ c: UInt8) -> UInt8? {
        switch c {
        case 48...57: return c - 48
        case 97...102: return c - 87
        case 65...70: return c - 55
        default: return nil
        }
    }

    /// Hex (either case) to bytes; nil for odd length or a non-hex character.
    static func fromHex(_ s: String) -> [UInt8]? {
        let u = Array(s.utf8)
        guard u.count % 2 == 0 else { return nil }
        var out = [UInt8]()
        out.reserveCapacity(u.count / 2)
        var i = 0
        while i < u.count {
            guard let h = nibble(u[i]), let l = nibble(u[i + 1]) else { return nil }
            out.append(h << 4 | l)
            i += 2
        }
        return out
    }

    static func isLowerHex(_ s: String, count: Int) -> Bool {
        let u = Array(s.utf8)
        return u.count == count && u.allSatisfy { ($0 >= 48 && $0 <= 57) || ($0 >= 97 && $0 <= 102) }
    }

    // MARK: integers (unsigned big-endian, spec §4.1)

    static func be16(_ v: UInt16) -> [UInt8] { [UInt8(v >> 8), UInt8(v & 0xFF)] }
    static func be32(_ v: UInt32) -> [UInt8] { [UInt8(v >> 24), UInt8((v >> 16) & 0xFF), UInt8((v >> 8) & 0xFF), UInt8(v & 0xFF)] }
    static func be64(_ v: UInt64) -> [UInt8] { (0..<8).map { UInt8((v >> (56 - 8 * UInt64($0))) & 0xFF) } }

    /// Caller guarantees `o + 4 <= b.count`.
    static func readBE32(_ b: [UInt8], _ o: Int) -> UInt32 {
        UInt32(b[o]) << 24 | UInt32(b[o + 1]) << 16 | UInt32(b[o + 2]) << 8 | UInt32(b[o + 3])
    }

    /// Caller guarantees `o + 8 <= b.count`.
    static func readBE64(_ b: [UInt8], _ o: Int) -> UInt64 {
        var v: UInt64 = 0
        for i in 0..<8 { v = v << 8 | UInt64(b[o + i]) }
        return v
    }

    // MARK: base64 (RFC 4648 §4, padded; spec §4.3)

    private static let b64Alphabet: [UInt8] = Array("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/".utf8)

    static func base64(_ b: [UInt8]) -> String { Data(b).base64EncodedString() }

    /// base64url without padding (QR payload, spec §8.3).
    static func base64URLUnpadded(_ b: [UInt8]) -> String {
        var s = base64(b)
        s = s.replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_")
        while s.hasSuffix("=") { s.removeLast() }
        return s
    }

    private static func b64Value(_ c: UInt8) -> Int? {
        switch c {
        case 65...90: return Int(c) - 65
        case 97...122: return Int(c) - 71
        case 48...57: return Int(c) + 4
        case 43: return 62
        case 47: return 63
        default: return nil
        }
    }

    /// Strict standard base64 with `=` padding. Rejects base64url, missing padding, whitespace and any other character.
    static func fromBase64Strict(_ s: String) -> [UInt8]? {
        let u = Array(s.utf8)
        guard u.count % 4 == 0 else { return nil }
        var out = [UInt8]()
        out.reserveCapacity(u.count / 4 * 3)
        var i = 0
        while i < u.count {
            var vals = [0, 0, 0, 0]
            var pad = 0
            for j in 0..<4 {
                let c = u[i + j]
                if c == 61 {                                   // '=' only in the last group, positions 2 and 3
                    guard i + 4 == u.count, j >= 2 else { return nil }
                    pad += 1
                } else {
                    guard pad == 0, let v = b64Value(c) else { return nil }
                    vals[j] = v
                }
            }
            let n = vals[0] << 18 | vals[1] << 12 | vals[2] << 6 | vals[3]
            out.append(UInt8((n >> 16) & 0xFF))
            if pad < 2 { out.append(UInt8((n >> 8) & 0xFF)) }
            if pad < 1 { out.append(UInt8(n & 0xFF)) }
            i += 4
        }
        return out
    }

    // MARK: crypto helpers

    static func sha256(_ data: [UInt8]) -> [UInt8] { Array(SHA256.hash(data: data)) }

    static func hmacSHA256(key: [UInt8], data: [UInt8]) -> [UInt8] {
        Array(HMAC<SHA256>.authenticationCode(for: data, using: SymmetricKey(data: key)))
    }

    static func constantTimeEqual(_ a: [UInt8], _ b: [UInt8]) -> Bool {
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<a.count { diff |= a[i] ^ b[i] }
        return diff == 0
    }

    /// CSPRNG bytes (SystemRandomNumberGenerator = arc4random_buf / SecRandom on Apple platforms).
    static func random(_ n: Int) -> [UInt8] {
        var g = SystemRandomNumberGenerator()
        return (0..<n).map { _ in UInt8.random(in: 0...255, using: &g) }
    }
}

/// RFC 4122 GUIDs in network byte order (spec §4.2): never the little-endian Microsoft layout.
public enum AccountSyncIds {
    private static let dashes: Set<Int> = [8, 13, 18, 23]

    /// Parses the 36-character "D" format (either case) to 16 bytes. Braces, missing dashes, other lengths: nil.
    public static func guidBytes(_ s: String) -> [UInt8]? {
        let u = Array(s.utf8)
        guard u.count == 36 else { return nil }
        var hexChars = [UInt8]()
        hexChars.reserveCapacity(32)
        for (i, c) in u.enumerated() {
            if dashes.contains(i) { guard c == 45 else { return nil }; continue }
            hexChars.append(c)
        }
        return ASBytes.fromHex(String(decoding: hexChars, as: UTF8.self))
    }

    /// "D" format string of 16 GUID bytes (uppercase for device ids, lowercase for item ids in JSON).
    public static func guidString(_ b: [UInt8], uppercase: Bool) -> String {
        let h = uppercase ? ASBytes.hexUpper(b) : ASBytes.hex(b)
        let c = Array(h)
        guard c.count == 32 else { return h }
        return String(c[0..<8]) + "-" + String(c[8..<12]) + "-" + String(c[12..<16]) + "-" + String(c[16..<20]) + "-" + String(c[20..<32])
    }

    /// Device ids MUST be uppercase "D" format (spec §3.1).
    public static func isCanonicalDeviceId(_ s: String) -> Bool {
        let u = Array(s.utf8)
        guard u.count == 36 else { return false }
        for (i, c) in u.enumerated() {
            if dashes.contains(i) { if c != 45 { return false }; continue }
            if !((c >= 48 && c <= 57) || (c >= 65 && c <= 70)) { return false }
        }
        return true
    }

    /// Canonical uppercase device id of 16 GUID bytes.
    public static func deviceId(_ b: [UInt8]) -> String { guidString(b, uppercase: true) }

    /// A new random device id (RFC 4122 version 4), uppercase "D" format.
    public static func newDeviceId() -> String {
        var b = ASBytes.random(16)
        b[6] = (b[6] & 0x0F) | 0x40
        b[8] = (b[8] & 0x3F) | 0x80
        return guidString(b, uppercase: true)
    }

    /// A new random item id (16 bytes, version 4).
    public static func newItemId() -> [UInt8] {
        var b = ASBytes.random(16)
        b[6] = (b[6] & 0x0F) | 0x40
        b[8] = (b[8] & 0x3F) | 0x80
        return b
    }

    /// Account id: "fr-" + 32 lowercase hex (spec §3.1).
    public static func isAccountId(_ s: String) -> Bool {
        s.hasPrefix("fr-") && ASBytes.isLowerHex(String(s.dropFirst(3)), count: 32)
    }

    public static func newAccountId() -> String { "fr-" + ASBytes.hex(ASBytes.random(16)) }
}
