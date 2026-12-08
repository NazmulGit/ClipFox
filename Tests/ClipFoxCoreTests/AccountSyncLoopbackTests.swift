// CF-SM1: synthetic two-device loopback through a folder relay in a temporary directory (NSTemporaryDirectory()).
// Devices A and B use in-memory keys; A starts the account, B joins with the safety code, A shares, B decrypts;
// A revokes B, rotates, and B can no longer read anything new. No real clipboard, no real account, no network.
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncLoopbackTests {

    private struct Env {
        let tmp: URL
        let chosen: URL
        let clock = ASClock()
        init() throws {
            tmp = try ASV.tempDir("loopback")
            chosen = tmp.appendingPathComponent("Synthetic Cloud Folder", isDirectory: true)
            try FileManager.default.createDirectory(at: chosen, withIntermediateDirectories: false)
        }
        func relay() -> AccountSyncFolderRelay { AccountSyncFolderRelay(chosenFolder: chosen, now: { [clock] in clock.now }) }
        func cleanup() { try? FileManager.default.removeItem(at: tmp) }
    }

    @Test func twoDevicesShareThenRevoke() throws {
        let env = try Env()
        defer { env.cleanup() }
        let a = try ASTestDevice("A", relay: env.relay(), clock: env.clock)
        let b = try ASTestDevice("B", relay: env.relay(), clock: env.clock, platform: "ios", isMobile: true)

        // A: first device (recovery key confirmed), B: join + approval by safety code
        try a.startAccount()
        #expect(a.engine.status == .active)
        try asPair(approver: a, joiner: b)
        #expect(b.engine.status == .active)
        #expect(b.engine.heldEpochs == [1])
        #expect(b.srk(1) == a.srk(1))
        #expect(a.engine.devices().count == 2)
        #expect(b.engine.devices().first { $0.thisDevice }?.name == "Synthetic device B")

        // A shares a chosen clip, B receives and decrypts it
        #expect(try a.engine.share(asTextCandidate("synthetic shared clip one")) == AccountSyncFilterCode.allowed)
        let r1 = b.engine.syncRound()
        #expect(r1.received == 1)
        #expect(asTexts(b.inbox) == ["synthetic shared clip one"])
        #expect(b.inbox.clips.first?.senderId == a.id)

        // and the other way round
        #expect(try b.engine.share(asTextCandidate("synthetic reply from B")) == AccountSyncFilterCode.allowed)
        a.engine.syncRound()
        #expect(asTexts(a.inbox) == ["synthetic reply from B"])

        // nothing in the folder carries content or a device name
        let files = AccountSyncRelayLayoutTests.listFiles(env.chosen)
        #expect(!files.isEmpty)
        for f in files {
            let data = try Data(contentsOf: env.chosen.appendingPathComponent(f))
            for secret in ["synthetic shared clip one", "synthetic reply from B", "Synthetic device"] {
                #expect(data.range(of: Data(secret.utf8)) == nil, "\(f) must not contain plaintext")
                #expect(!f.contains(secret))
            }
        }

        // A revokes B: revoke entry, rotation to epoch 2, wraps only to the remaining devices
        try a.engine.revoke(deviceId: b.id)
        #expect(a.engine.heldEpochs == [1, 2])
        #expect(a.engine.devices().first { $0.deviceId == b.id }?.active == false)
        #expect(try a.engine.share(asTextCandidate("synthetic secret after revocation")) == AccountSyncFilterCode.allowed)

        // B learns it was removed and reads nothing more
        let r2 = b.engine.syncRound()
        #expect(b.engine.status == .removedFromSync)
        #expect(r2.received == 0)
        #expect(asTexts(b.inbox) == ["synthetic shared clip one"])
        #expect(b.engine.heldEpochs == [1], "no epoch-2 key ever reached B")
        #expect(try b.engine.share(asTextCandidate("synthetic attempt by B")) == "NOT_ACTIVE")

        // even with direct folder access and its old key, B cannot open the new item
        let bRelay = env.relay()
        try bRelay.registerDevice(b.id)
        let page = try bRelay.items(cursor: nil)
        let newest = try #require(page.items.compactMap { item -> [UInt8]? in
            guard let h = try? AccountSyncEnvelope.parseHeader(item.envelope), h.epoch == 2 else { return nil }
            return item.envelope
        }.first)
        let srk1 = try #require(b.srk(1))
        #expect(ASV.outcome { _ = try AccountSyncEnvelope.open(newest, keys: try AccountSyncEpochKeys(epoch: 1, srk: srk1)) }
                == "AccountSyncCryptoException:EPOCH_MISMATCH")
        #expect(ASV.outcome { _ = try AccountSyncEnvelope.open(newest, keys: try AccountSyncEpochKeys(epoch: 2, srk: srk1)) }
                == "AccountSyncCryptoException:UNWRAP_FAIL")
        // and its wraps folder holds no wrap to B any more
        let wrapsOfA = env.chosen.appendingPathComponent("ClipFox Account Sync/devices/\(a.id)/wraps")
        let wrapNames = (try? FileManager.default.contentsOfDirectory(atPath: wrapsOfA.path)) ?? []
        #expect(!wrapNames.contains { $0.hasPrefix(b.id) })
    }

    @Test func thirdDeviceAfterRotationGetsOnlyCurrentAndHeldKeys() throws {
        let env = try Env()
        defer { env.cleanup() }
        let a = try ASTestDevice("A", relay: env.relay(), clock: env.clock)
        let b = try ASTestDevice("B", relay: env.relay(), clock: env.clock)
        let c = try ASTestDevice("C", relay: env.relay(), clock: env.clock)
        try a.startAccount()
        try asPair(approver: a, joiner: b)
        try a.engine.rotateKeys()
        b.engine.syncRound()
        #expect(b.engine.heldEpochs == [1, 2], "B received SRK_2 by wrap")
        #expect(try a.engine.share(asTextCandidate("synthetic epoch two clip")) == AccountSyncFilterCode.allowed)
        b.engine.syncRound()
        #expect(asTexts(b.inbox) == ["synthetic epoch two clip"])
        // B approves C (any trusted device may approve)
        try asPair(approver: b, joiner: c)
        #expect(c.engine.status == .active)
        c.engine.syncRound()
        #expect(asTexts(c.inbox) == ["synthetic epoch two clip"])
    }

    @Test func recoveryKeyJoinOnANewDevice() throws {
        let env = try Env()
        defer { env.cleanup() }
        let a = try ASTestDevice("A", relay: env.relay(), clock: env.clock)
        let rkText = try a.startAccount()
        #expect(try a.engine.share(asTextCandidate("synthetic clip before recovery")) == AccountSyncFilterCode.allowed)
        let n = try ASTestDevice("N", relay: env.relay(), clock: env.clock)
        // a wrong key changes nothing
        #expect(ASV.outcome { try n.engine.joinWithRecoveryKey(String(rkText.reversed())) } == "AccountSyncException:RECOVERY_KEY_WRONG")
        try n.engine.joinWithRecoveryKey(rkText.lowercased())
        #expect(n.engine.status == .active)
        #expect(n.engine.devices().first { $0.thisDevice }?.viaRecoveryKey == true)
        n.engine.syncRound()
        #expect(asTexts(n.inbox) == ["synthetic clip before recovery"])
        a.engine.syncRound()
        #expect(a.engine.devices().count == 2)
    }

    @Test func persistedStateResumesAfterRestart() throws {
        let env = try Env()
        defer { env.cleanup() }
        let a = try ASTestDevice("A", relay: env.relay(), clock: env.clock)
        let b = try ASTestDevice("B", relay: env.relay(), clock: env.clock)
        try a.startAccount()
        try asPair(approver: a, joiner: b)
        #expect(try a.engine.share(asTextCandidate("synthetic before restart")) == AccountSyncFilterCode.allowed)
        b.engine.syncRound()
        // restart B: new engine, same key store and state store, new relay session
        let restarted = AccountSyncEngine(device: b.engine.device, settings: b.settings, keys: b.keys, relay: env.relay(), inbox: b.inbox,
                                          stateStore: b.state, now: { [clock = env.clock] in clock.now })
        #expect(try restarted.resume())
        #expect(restarted.status == .active)
        restarted.syncRound()
        #expect(asTexts(b.inbox) == ["synthetic before restart"], "no duplicate after restart (processed ids persisted)")
        #expect(try a.engine.share(asTextCandidate("synthetic after restart")) == AccountSyncFilterCode.allowed)
        restarted.syncRound()
        #expect(asTexts(b.inbox) == ["synthetic before restart", "synthetic after restart"])
    }
}

@Suite struct AccountSyncKeyStoreTests {

    @Test func inMemoryKeychainStoreKeepsKeysAndSecrets() throws {
        let backend = InMemoryKeychainBackend()
        let store = AccountSyncKeychainKeyStore(backend: backend, service: "test.clipfox.account-sync")
        let id = AccountSyncIds.newDeviceId()
        #expect(!store.hasKeys(id))
        let pub = try store.publicKeys(id)
        #expect(store.hasKeys(id))
        #expect(try store.publicKeys(id) == pub, "keys are created once")
        // a second store over the same backend sees the same keys (restart)
        let again = AccountSyncKeychainKeyStore(backend: backend, service: "test.clipfox.account-sync")
        #expect(try again.publicKeys(id) == pub)
        let sig = try store.sign(id, Array("synthetic data".utf8))
        #expect(AccountSyncP256.verify(publicKey: pub.dik, data: Array("synthetic data".utf8), signature: sig))
        try store.putSecret(id, "srk-1", [UInt8](repeating: 7, count: 32))
        try store.putSecret(id, "srk-2", [UInt8](repeating: 8, count: 32))
        #expect(store.secretNames(id) == ["srk-1", "srk-2"])
        #expect(store.secret(id, "srk-2") == [UInt8](repeating: 8, count: 32))
        #expect(throws: AccountSyncError("SECRET_NAME_BAD")) { try store.putSecret(id, "bad\nname", [1]) }
        store.destroy(id)
        #expect(!store.hasKeys(id))
        #expect(store.secret(id, "srk-1") == nil)
        #expect(store.secretNames(id).isEmpty)
    }

    @Test func lockedOrCorruptKeychainFailsClosed() throws {
        let backend = InMemoryKeychainBackend()
        let store = AccountSyncKeychainKeyStore(backend: backend)
        let id = AccountSyncIds.newDeviceId()
        backend.failWrites = true
        #expect(throws: AccountSyncError("KEYSTORE_WRITE_FAILED")) { _ = try store.publicKeys(id) }
        backend.failWrites = false
        backend.corruptWrites = true
        #expect(throws: AccountSyncError("KEYSTORE_VERIFY_FAILED")) { _ = try store.publicKeys(id) }
        #expect(!store.hasKeys(id))
        #expect(throws: AccountSyncError("NO_DEVICE_KEY")) { _ = try store.sign(id, [1, 2, 3]) }
    }

    @Test(.disabled("The SecItem (login Keychain) backend lives in the app target (Sources/ClipFox/Services/Keychain.swift, SecItemKeychainBackend) and is not importable from ClipFoxCoreTests; a headless CI Keychain may also be locked. Covered here through the KeychainBackend protocol with InMemoryKeychainBackend; a real-Keychain check needs an app-target test on a Mac."))
    func realLoginKeychain() throws {}
}
