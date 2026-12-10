// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import CryptoKit
import Security
import XCTest

final class LocalEncryptionTests: XCTestCase {
    func testSealOpenRoundTrip() throws {
        let key = SymmetricKey(size: .bits256)
        let plain = Data("SYNTHETIC-PLAINTEXT-MARKER".utf8)
        let sealed = try SealedCodec.seal(plain, key: key)
        XCTAssertEqual(sealed.prefix(4), SealedCodec.magic)
        XCTAssertFalse(sealed.containsBytes(plain), "ciphertext must not contain the plaintext")
        XCTAssertEqual(try SealedCodec.open(sealed, key: key), plain)
    }

    func testSealUsesFreshNonceEachTime() throws {
        let key = SymmetricKey(size: .bits256)
        let plain = Data("same input".utf8)
        XCTAssertNotEqual(try SealedCodec.seal(plain, key: key), try SealedCodec.seal(plain, key: key))
    }

    func testWrongKeyAndTamperingFail() throws {
        let key = SymmetricKey(size: .bits256)
        var sealed = try SealedCodec.seal(Data("synthetic".utf8), key: key)
        XCTAssertThrowsError(try SealedCodec.open(sealed, key: SymmetricKey(size: .bits256)))
        sealed[sealed.count - 1] ^= 0xFF
        XCTAssertThrowsError(try SealedCodec.open(sealed, key: key))
    }

    func testBadMagicAndTruncatedInputAreRejected() {
        let key = SymmetricKey(size: .bits256)
        XCTAssertThrowsError(try SealedCodec.open(Data("nope".utf8), key: key)) { error in
            XCTAssertEqual(error as? SealedCodecError, .badFormat)
        }
        XCTAssertThrowsError(try SealedCodec.open(Data(repeating: 0, count: 64), key: key)) { error in
            XCTAssertEqual(error as? SealedCodecError, .badFormat)
        }
    }

    func testInMemoryKeyProviderReturnsSameKey() throws {
        let provider = InMemoryKeyProvider()
        let a = try provider.symmetricKey().withUnsafeBytes { Data($0) }
        let b = try provider.symmetricKey().withUnsafeBytes { Data($0) }
        XCTAssertEqual(a, b)
        XCTAssertEqual(a.count, 32)
    }

    /// Exercises the real Keychain path. An unsigned, unhosted test bundle may have no keychain
    /// entitlement on the simulator (errSecMissingEntitlement); the test is then skipped, not passed.
    func testKeychainKeyProviderCreatesAndReusesKey() throws {
        let service = "com.clipfox.ios.tests.\(UUID().uuidString)"
        let first = KeychainKeyProvider(service: service, account: "synthetic", accessGroup: nil)
        defer { first.removeKey() }
        let keyA: SymmetricKey
        do {
            keyA = try first.symmetricKey()
        } catch KeychainError.unexpectedStatus(let status)
            where [errSecMissingEntitlement, errSecNotAvailable, errSecInteractionNotAllowed].contains(status) {
            throw XCTSkip("Keychain unavailable to this unsigned test bundle (OSStatus \(status))")
        }
        let second = KeychainKeyProvider(service: service, account: "synthetic", accessGroup: nil)
        let keyB = try second.symmetricKey()
        XCTAssertEqual(keyA.withUnsafeBytes { Data($0) }, keyB.withUnsafeBytes { Data($0) })
        XCTAssertEqual(first.removeKey(), errSecSuccess)
    }
}
