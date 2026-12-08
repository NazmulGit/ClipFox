// CF-SM1: default OFF and consent gating. While sync is OFF (or consent is missing / outdated) nothing creates a key,
// touches the relay, writes a file or scans a clip.
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncConsentTests {

    @Test func defaultsAreOff() throws {
        let s = AccountSyncSettings()
        #expect(s.mode == .off)
        #expect(s.consent == nil)
        #expect(!s.isOn)
        #expect(s.syncText && s.syncLinks && !s.syncRichText && !s.syncImages)
        #expect(s.syncedGroups.isEmpty)
        #expect(!s.sensitive.highEntropy)
        #expect(InMemoryAccountSyncSettingsStore().load().mode == .off)
        // turning on needs a real mode
        var t = AccountSyncSettings()
        #expect(throws: AccountSyncError("MODE_REQUIRED")) { try t.turnOn(.off, now: ASV.clock) }
        let modeWithoutConsent = t.setMode(.automatic)
        #expect(!modeWithoutConsent, "no mode without consent")
        #expect(t.mode == .off)
        try t.turnOn(.manualOnly, now: ASV.clock)
        #expect(t.isOn && t.consent?.version == AccountSyncSettings.currentConsentVersion && t.consent?.acceptedAt == ASV.clock)
        let modeWithConsent = t.setMode(.automatic)
        #expect(modeWithConsent)
        t.turnOff()
        #expect(!t.isOn && t.consent != nil, "consent history is kept")
    }

    @Test func outdatedConsentMeansOff() throws {
        var s = AccountSyncSettings()
        s.mode = .automatic
        s.consent = AccountSyncConsent(version: AccountSyncSettings.currentConsentVersion - 1, acceptedAt: ASV.clock)
        #expect(!s.isOn)
        s.normalize()
        #expect(s.mode == .off)
        // a hand-edited "mode on" without any consent also loads as OFF
        var h = AccountSyncSettings()
        h.mode = .manualOnly
        #expect(InMemoryAccountSyncSettingsStore(h).load().mode == .off)
    }

    @Test func nothingHappensWhileOff() throws {
        let clock = ASClock()
        let storage = AccountSyncMemoryRelay.Storage()
        let d = try ASTestDevice("Off", relay: AccountSyncMemoryRelay(storage: storage), clock: clock, consent: false)
        #expect(throws: AccountSyncError.syncOff) { _ = try d.engine.turnOnAsFirstDevice() }
        #expect(throws: AccountSyncError.syncOff) { _ = try d.engine.requestJoin() }
        let validLookingKey = try #require(AccountSyncRecoveryKey.format(ASBytes.random(32)))
        #expect(throws: AccountSyncError.syncOff) { try d.engine.joinWithRecoveryKey(validLookingKey) }
        #expect(throws: AccountSyncError.syncOff) { _ = try d.engine.pendingJoins() }
        #expect(throws: AccountSyncError.syncOff) { try d.engine.revoke(deviceId: AccountSyncIds.newDeviceId()) }
        #expect(throws: AccountSyncError.syncOff) { try d.engine.rotateKeys() }
        #expect(throws: AccountSyncError.syncOff) { try d.engine.deleteEverywhere(itemId: nil, contentHash: String(repeating: "0", count: 64)) }
        #expect(try d.engine.resume() == false)
        #expect(d.engine.syncRound().status == .off)
        #expect(try d.engine.share(asTextCandidate("synthetic while off")) == AccountSyncFilterCode.modeOff)
        #expect(try d.engine.shareAutomatically([asTextCandidate("synthetic a"), asTextCandidate("synthetic b")]) == [AccountSyncFilterCode.modeOff, AccountSyncFilterCode.modeOff])
        #expect(storage.calls == 0, "the relay was never touched")
        #expect(storage.accountId == nil && storage.roster.isEmpty && storage.items.isEmpty)
        #expect(!d.keys.hasKeys(d.id), "no key was created")
        #expect(d.engine.fingerprint() == nil)
        #expect(d.state.state == nil, "no state written")
        #expect(d.inbox.clips.isEmpty)
        // the filter also refuses while off (nothing is scanned or sealed)
        let decision = AccountSyncOutboundFilter.evaluate(asTextCandidate("4111 1111 1111 1111"), settings: AccountSyncSettings(), manual: true)
        #expect(!decision.allowed && decision.code == AccountSyncFilterCode.modeOff && decision.sensitive == .none)
    }

    @Test func folderStaysEmptyWhileOff() throws {
        let tmp = try ASV.tempDir("consent-off")
        defer { try? FileManager.default.removeItem(at: tmp) }
        let clock = ASClock()
        let d = try ASTestDevice("Off", relay: AccountSyncFolderRelay(chosenFolder: tmp, now: { clock.now }), clock: clock, consent: false)
        _ = try? d.engine.turnOnAsFirstDevice()
        _ = try? d.engine.requestJoin()
        d.engine.syncRound()
        _ = try? d.engine.share(asTextCandidate("synthetic while off"))
        #expect(try FileManager.default.contentsOfDirectory(atPath: tmp.path).isEmpty, "nothing created in the chosen folder")
    }

    @Test func turningOffStopsEverythingAndTurningOnResumes() throws {
        let clock = ASClock()
        let storage = AccountSyncMemoryRelay.Storage()
        let a = try ASTestDevice("A", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
        let b = try ASTestDevice("B", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
        try a.startAccount()
        try asPair(approver: a, joiner: b)
        b.engine.turnOff()
        #expect(!b.settings.saved.isOn)
        #expect(try a.engine.share(asTextCandidate("synthetic while B is off")) == AccountSyncFilterCode.allowed)
        let calls = storage.calls
        #expect(b.engine.syncRound().received == 0)
        #expect(try b.engine.share(asTextCandidate("synthetic from B while off")) == AccountSyncFilterCode.modeOff)
        #expect(storage.calls == calls, "B touched nothing while off")
        #expect(b.inbox.clips.isEmpty)
        try b.engine.turnOn(.manualOnly)
        #expect(b.engine.syncRound().received == 1)
        #expect(asTexts(b.inbox) == ["synthetic while B is off"])
    }

    @Test func manualOnlyNeverSharesAutomatically() throws {
        let clock = ASClock()
        let storage = AccountSyncMemoryRelay.Storage()
        let a = try ASTestDevice("A", relay: AccountSyncMemoryRelay(storage: storage), clock: clock, mode: .manualOnly)
        try a.startAccount()
        #expect(try a.engine.shareAutomatically([asTextCandidate("synthetic auto")]) == [AccountSyncFilterCode.modeManualOnly])
        #expect(storage.items.isEmpty)
        // automatic mode: selective-sync filters apply (apps, groups), and only allowed clips are sealed
        let auto = try ASTestDevice("Auto", relay: AccountSyncMemoryRelay(storage: AccountSyncMemoryRelay.Storage()), clock: clock, mode: .automatic)
        try auto.startAccount()
        var grouped = asTextCandidate("synthetic grouped")
        grouped.groupName = "Synthetic group"
        let codes = try auto.engine.shareAutomatically([
            asTextCandidate("synthetic plain"),
            asTextCandidate("synthetic from terminal", sourceApp: "com.apple.Terminal"),
            grouped,
        ])
        #expect(codes == [AccountSyncFilterCode.allowed, AccountSyncFilterCode.appExcluded, AccountSyncFilterCode.groupNotSynced])
    }

    @Test func leaveRemovesKeysStateAndTurnsOff() throws {
        let clock = ASClock()
        let storage = AccountSyncMemoryRelay.Storage()
        let a = try ASTestDevice("A", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
        let b = try ASTestDevice("B", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
        try a.startAccount()
        try asPair(approver: a, joiner: b)
        b.engine.leave()
        #expect(!b.keys.hasKeys(b.id) && b.keys.secretNames(b.id).isEmpty)
        #expect(b.state.state == nil)
        #expect(b.engine.status == .off && !b.settings.saved.isOn)
        a.engine.syncRound()
        #expect(a.engine.devices().first { $0.deviceId == b.id }?.active == false, "B revoked itself")
    }

    @Test func userDefaultsStoreRoundTripsAndFailsClosed() throws {
        let suite = "clipfox.tests.accountsync." + UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = UserDefaultsAccountSyncSettingsStore(defaults: defaults)
        #expect(store.load() == AccountSyncSettings(), "nothing stored = default OFF")
        var s = AccountSyncSettings()
        try s.turnOn(.automatic, now: ASV.clock)
        s.syncedGroups = ["Synthetic group"]
        store.save(s)
        #expect(store.load() == s)
        defaults.set(Data("not json".utf8), forKey: UserDefaultsAccountSyncSettingsStore.key)
        #expect(store.load().mode == .off, "unreadable settings load as OFF")
        defaults.set(Data(repeating: 0x7B, count: (1 << 20) + 1), forKey: UserDefaultsAccountSyncSettingsStore.key)
        #expect(store.load().mode == .off)
    }
}
