// CF-SM1 part 2: the Swift folder relay reads a folder-relay tree written by the Windows (C#) client
// (Tests/Fixtures/csharp-folder-relay, made by the TEST-ONLY ClipFox.SyncPeer at commit 619be8c; see its README).
// Synthetic account, device and clip. The fixture is copied to a temporary folder first, so the test never writes into
// the repository. Decryption is not possible here (no private key or recovery key in the fixture); byte-exact crypto
// interop is covered by the CF-X1 vectors.
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncCSharpFolderFixtureTests {
    static let fixtureDir: URL = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()        // ClipFoxCoreTests
        .deletingLastPathComponent()        // Tests
        .appendingPathComponent("Fixtures/csharp-folder-relay/chosen", isDirectory: true)

    static let account = "fr-7b58b4be323b6e2a9d9f1db204686986"
    static let deviceA = "72F36BA8-5443-4799-B551-9841828E7AAE"
    static let itemFile = "devices/72F36BA8-5443-4799-B551-9841828E7AAE/items/0000000001-d9c1047c1e3c46e59a5fc7dc85e42c09-01799236860.cfit"
    static let itemSha256 = "c380f8764e37244cf72446e08e8d798294f4c259fefc348d730411d04a2fe470"
    /// Shortly after the fixture was written (2026-12-07T12:01:40Z); the item expires 30 days later.
    static let clock = Date(timeIntervalSince1970: 1_796_644_900)

    /// A private copy of the fixture's chosen folder.
    private func copyFixture() throws -> URL {
        let tmp = try ASV.tempDir("csharp-folder")
        let src = Self.fixtureDir.appendingPathComponent(AccountSyncFolderNames.directoryName, isDirectory: true)
        try FileManager.default.copyItem(at: src, to: tmp.appendingPathComponent(AccountSyncFolderNames.directoryName, isDirectory: true))
        return tmp
    }

    @Test func fixtureBytesAreIntact() throws {
        let root = Self.fixtureDir.appendingPathComponent(AccountSyncFolderNames.directoryName, isDirectory: true)
        let data = try Data(contentsOf: root.appendingPathComponent(Self.itemFile))
        #expect(ASBytes.hex(ASBytes.sha256(Array(data))) == Self.itemSha256, "git must keep the fixture binary (no line-ending conversion)")
    }

    @Test func swiftReadsAndVerifiesTheCSharpFolder() throws {
        let chosen = try copyFixture()
        defer { try? FileManager.default.removeItem(at: chosen) }
        let relay = AccountSyncFolderRelay(chosenFolder: chosen, now: { Self.clock })

        // account file: read, never re-created
        let account = try relay.ensureAccount(create: false)
        #expect(account == Self.account)
        let reader = AccountSyncIds.newDeviceId()
        try relay.registerDevice(reader)

        // roster: the C#-signed genesis verifies; device A is the only, active device at epoch 1
        let entries = try relay.roster()
        #expect(entries.count == 1)
        let st = try AccountSyncRosterVerifier.verify(entries, accountId: account)
        #expect(st.headSeq == 1)
        #expect(st.epoch == 1)
        #expect(st.activeCount == 1)
        #expect(st.isActive(Self.deviceA))
        let a = try #require(st.devices[Self.deviceA])
        #expect(a.dik.count == 65)
        #expect(a.dek.count == 65)
        #expect(st.rkSign.count == 65)
        #expect(st.rkEnc.count == 65)

        // recovery record: the epoch-1 wrap to the recovery key is signed by device A
        let rec = try #require(try relay.recovery())
        #expect(!rec.box.isEmpty)
        #expect(rec.wraps.count == 1)
        let wrap = try #require(rec.wraps.first)
        #expect(wrap.verifyFrom(a.dik))
        let body = try wrap.parse()
        #expect(body.account == account)
        #expect(body.from == Self.deviceA)
        #expect(body.to == AccountSyncKeyWrapBody.toRecovery)
        #expect(body.epoch == 1)

        // item: listed by the Swift relay, header matches, signature verifies with the roster DIK
        let page = try relay.items(cursor: nil)
        #expect(page.items.count == 1)
        let item = try #require(page.items.first)
        let h = try AccountSyncEnvelope.parseHeader(item.envelope)
        #expect(h.senderId == Self.deviceA)
        #expect(h.epoch == 1)
        #expect(h.itemId == item.itemId)
        #expect(h.itemIdString == "d9c1047c-1e3c-46e5-9a5f-c7dc85e42c09")
        #expect(h.length == item.envelope.count)
        #expect(AccountSyncEnvelope.verifySignature(item.envelope, senderDik: a.dik))
        // a single flipped byte (ciphertext area) breaks the signature
        var tampered = item.envelope
        tampered[AccountSyncEnvelope.headerLength + 1] ^= 0x01
        #expect(!AccountSyncEnvelope.verifySignature(tampered, senderDik: a.dik))
        // and a different device key does not verify it
        let otherKey = try AccountSyncP256.signingKey(scalar: [UInt8](repeating: 7, count: 32))
        let other = AccountSyncP256.publicKey(otherKey)
        #expect(!AccountSyncEnvelope.verifySignature(item.envelope, senderDik: other))
    }

    @Test func anEngineWithoutKeysRefusesToReadTheCSharpItem() throws {
        // A Swift device that was never approved: it can join-request, but it holds no epoch key, so nothing is imported.
        let chosen = try copyFixture()
        defer { try? FileManager.default.removeItem(at: chosen) }
        var s = AccountSyncSettings()
        try s.turnOn(.manualOnly, now: Self.clock)
        let inbox = InMemoryAccountSyncInbox()
        let engine = AccountSyncEngine(device: AccountSyncDeviceInfo(id: AccountSyncIds.newDeviceId(), name: "Synthetic device Swift",
                                                                     platform: "macos", isMobile: false),
                                       settings: InMemoryAccountSyncSettingsStore(s), keys: AccountSyncKeychainKeyStore.inMemory(),
                                       relay: AccountSyncFolderRelay(chosenFolder: chosen, now: { Self.clock }), inbox: inbox,
                                       stateStore: InMemoryAccountSyncStateStore(), now: { Self.clock })
        let ticket = try engine.requestJoin()
        #expect(!ticket.safetyCode.isEmpty)
        #expect(engine.status == .awaitingApproval)
        let r = engine.syncRound()
        #expect(r.status == .awaitingApproval)
        #expect(r.received == 0)
        #expect(inbox.clips.isEmpty)
    }
}
