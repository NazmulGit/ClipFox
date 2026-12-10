// Account sync on iPhone (CF-IOS2): default OFF, consent, user-chosen folder via bookmark, foreground-only rounds,
// device approve / revoke, selective + manual sharing, caps, sensitive confirmation, Leave.
// Two simulated devices share one temporary folder (the "user's cloud folder"); keys live in memory; all clip content
// is synthetic. Nothing here reads the system pasteboard or opens a network connection.
// Test level: simulator + CI only, not tested on a physical iPhone.
// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import UniformTypeIdentifiers
import XCTest

/// Stands in for the security-scoped document-picker URL: the "bookmark" is the path, and every start/stop is counted.
final class CountingFolderAccess: MobileSyncFolderAccess {
    private(set) var started = 0
    private(set) var stopped = 0
    private(set) var bookmarksMade = 0

    func makeBookmark(for url: URL) throws -> Data {
        bookmarksMade += 1
        return Data(url.standardizedFileURL.path.utf8)
    }

    func resolveBookmark(_ data: Data) throws -> (url: URL, isStale: Bool) {
        (URL(fileURLWithPath: String(decoding: data, as: UTF8.self), isDirectory: true), false)
    }

    func startAccessing(_ url: URL) -> Bool {
        started += 1
        return true
    }

    func stopAccessing(_ url: URL) {
        stopped += 1
    }
}

final class AccountSyncMobileTests: TempDirectoryTestCase {
    private final class Device {
        let core: MobileAccountSync
        let gate: MobileSyncForegroundGate
        let access: CountingFolderAccess
        let defaults: UserDefaults

        init(core: MobileAccountSync, gate: MobileSyncForegroundGate, access: CountingFolderAccess, defaults: UserDefaults) {
            self.core = core
            self.gate = gate
            self.access = access
            self.defaults = defaults
        }

        var snapshot: MobileSyncSnapshot { core.snapshot() }
    }

    private var suiteNames: [String] = []
    private let clock = TestClock()

    override func tearDownWithError() throws {
        for name in suiteNames {
            UserDefaults().removePersistentDomain(forName: name)
        }
        try super.tearDownWithError()
    }

    private var sharedFolder: URL { directory("UserCloudFolder") }

    private func makeDevice(foreground: Bool = true) throws -> Device {
        let suite = "com.clipfox.ios.synctests.\(UUID().uuidString)"
        suiteNames.append(suite)
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        let gate = MobileSyncForegroundGate(isForeground: foreground)
        let access = CountingFolderAccess()
        let clock = self.clock
        let core = MobileAccountSync(defaults: defaults, keyStorage: .inMemoryForTests, folderAccess: access,
                                     foreground: gate, now: { clock.now })
        try FileManager.default.createDirectory(at: sharedFolder, withIntermediateDirectories: true)
        return Device(core: core, gate: gate, access: access, defaults: defaults)
    }

    private func clip(_ text: String, source: ClipSource = .manual, createdAt: Date? = nil) -> MobileSyncClip {
        MobileSyncClip(item: ClipItem(payload: .text(text), source: source, at: createdAt ?? clock.now), blob: nil)
    }

    private func turnOn(_ d: Device, automatic: Bool = false, name: String) {
        XCTAssertTrue(d.core.requestTurnOn(), "turning on must show the consent screen first")
        d.core.answerConsent(accepted: true, shownVersion: MobileSyncText.consentVersion, automatic: automatic)
        d.core.updateOptions { $0.deviceName = name }
        XCTAssertNil(d.core.setFolder(sharedFolder))
    }

    private func groups(_ recoveryKey: String) -> [String] {
        recoveryKey.split(separator: "-").map(String.init)
    }

    /// A first device, fully active.
    private func makeActiveFirstDevice(automatic: Bool = false) throws -> Device {
        let a = try makeDevice()
        turnOn(a, automatic: automatic, name: "Synthetic iPhone A")
        XCTAssertEqual(a.snapshot.step, .chooseRole)
        XCTAssertNil(a.core.setUpFirstDevice())
        let setup = try XCTUnwrap(a.snapshot.recovery)
        XCTAssertEqual(a.snapshot.step, .confirmRecoveryKey)
        let g = groups(setup.recoveryKey)
        XCTAssertEqual(g.count, 13)
        XCTAssertNil(a.core.confirmRecoveryKey(typedA: g[setup.groupA].lowercased(), typedB: g[setup.groupB]))
        XCTAssertEqual(a.snapshot.step, .active)
        XCTAssertNil(a.snapshot.recovery, "the recovery key is not kept after confirmation")
        return a
    }

    /// A second device joined after the first one approved it by safety code.
    private func join(_ b: Device, approvedBy a: Device) throws {
        turnOn(b, name: "Synthetic iPhone B")
        XCTAssertNil(b.core.requestJoin())
        XCTAssertEqual(b.snapshot.step, .awaitingApproval)
        let code = try XCTUnwrap(b.snapshot.joinSafetyCode)
        let bId = try XCTUnwrap(b.snapshot.thisDeviceId)

        XCTAssertNil(a.core.syncNow())
        XCTAssertEqual(a.snapshot.pendingJoins.map(\.id), [bId])
        XCTAssertEqual(a.core.approve(deviceId: bId, safetyCode: "0000 0000 0000"), "SAFETY_CODE_MISMATCH",
                       "a wrong safety code changes nothing")
        XCTAssertEqual(a.snapshot.devices.filter(\.isActive).count, 1)
        XCTAssertEqual(a.core.approve(deviceId: bId, safetyCode: code), "DEVICE_APPROVED")
        XCTAssertEqual(a.snapshot.devices.filter(\.isActive).count, 2)

        XCTAssertNil(b.core.syncNow())
        XCTAssertEqual(b.snapshot.step, .active)
    }

    private func relayFiles() -> [String] {
        let root = sharedFolder.appendingPathComponent(MobileSyncText.syncFolderName, isDirectory: true)
        let enumerator = FileManager.default.enumerator(atPath: root.path)
        return (enumerator?.allObjects as? [String] ?? []).sorted()
    }

    // MARK: default OFF and consent

    func testDefaultOffCreatesNothingAndDoesNothing() throws {
        let d = try makeDevice()
        let s = d.snapshot
        XCTAssertEqual(s.step, .off)
        XCTAssertFalse(s.isOn)
        XCTAssertFalse(s.hasConsentRecord)
        XCTAssertFalse(s.options.automatic)
        XCTAssertNil(s.thisDeviceId)

        XCTAssertEqual(d.core.syncNow(newClips: [clip("Synthetic default-off clip")]), MobileSyncCode.syncOff)
        XCTAssertEqual(d.core.setFolder(sharedFolder), MobileSyncCode.syncOff, "no folder is stored while OFF")
        XCTAssertEqual(d.core.share(clip("Synthetic default-off clip")).code, MobileSyncCode.syncOff)
        XCTAssertEqual(d.core.setUpFirstDevice(), MobileSyncCode.syncOff)

        XCTAssertEqual(d.access.started, 0, "the folder is never opened while OFF")
        XCTAssertEqual(d.access.bookmarksMade, 0)
        XCTAssertNil(d.defaults.data(forKey: MobileAccountSync.folderBookmarkKey))
        XCTAssertNil(d.defaults.string(forKey: "accountSyncDeviceId.v1"), "no device id before consent")
        XCTAssertEqual(d.core.keyItemCountForTests, 0, "no key before consent")
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: sharedFolder.path), [])
        XCTAssertTrue(d.core.takeReceived().isEmpty)
    }

    func testConsentDeclineKeepsOffAndAcceptRecordsCurrentVersion() throws {
        let d = try makeDevice()
        XCTAssertTrue(d.core.requestTurnOn())
        XCTAssertEqual(d.snapshot.step, .needsConsent)
        d.core.answerConsent(accepted: false, shownVersion: MobileSyncText.consentVersion, automatic: false)
        XCTAssertEqual(d.snapshot.step, .off)
        XCTAssertFalse(d.snapshot.hasConsentRecord, "declining records nothing")

        XCTAssertTrue(d.core.requestTurnOn())
        d.core.answerConsent(accepted: true, shownVersion: MobileSyncText.consentVersion + 1, automatic: false)
        XCTAssertFalse(d.snapshot.isOn, "a consent text of another version does not turn sync on")

        XCTAssertTrue(d.core.requestTurnOn())
        d.core.answerConsent(accepted: true, shownVersion: MobileSyncText.consentVersion, automatic: false)
        XCTAssertTrue(d.snapshot.isOn)
        XCTAssertTrue(d.snapshot.hasConsentRecord)
        XCTAssertFalse(d.snapshot.options.automatic, "manual sharing is the default")
        XCTAssertEqual(d.snapshot.step, .needsFolder)
        XCTAssertEqual(d.access.started, 0)

        d.core.turnOff()
        XCTAssertEqual(d.snapshot.step, .off)
        XCTAssertFalse(d.core.requestTurnOn(), "the accepted consent version is remembered")
        XCTAssertTrue(d.snapshot.isOn)
    }

    func testConsentAndLimitTextsAreExplicit() {
        XCTAssertEqual(MobileSyncText.testLevel, "simulator + CI only, not tested on a physical iPhone")
        XCTAssertTrue(MobileSyncText.consentBody.contains("Off by default"))
        XCTAssertTrue(MobileSyncText.consentBody.contains("There is no ClipFox server"))
        XCTAssertTrue(MobileSyncText.iPhoneLimits.contains("only while ClipFox is open in the foreground"))
        XCTAssertTrue(MobileSyncText.iPhoneLimits.contains("no background clipboard access"))
        XCTAssertTrue(MobileSyncText.iPhoneLimits.contains("not relied on"))
        XCTAssertFalse(MobileSyncText.message(for: MobileSyncCode.foregroundOnly).isEmpty)
    }

    // MARK: folder

    func testFolderIsStoredAsBookmarkAndAccessIsAlwaysBalanced() throws {
        let a = try makeActiveFirstDevice()
        XCTAssertNotNil(a.defaults.data(forKey: MobileAccountSync.folderBookmarkKey))
        XCTAssertNil(a.defaults.string(forKey: "accountSyncFolderPath.v1"), "the folder is kept as a bookmark, not a path")
        XCTAssertEqual(a.snapshot.folderName, "UserCloudFolder")
        XCTAssertNil(a.core.syncNow())
        XCTAssertGreaterThan(a.access.started, 0)
        XCTAssertEqual(a.access.started, a.access.stopped, "security-scoped access is stopped after every operation")
        XCTAssertTrue(relayFiles().contains { $0.hasPrefix("roster/") })

        let inside = sharedFolder.appendingPathComponent(MobileSyncText.syncFolderName, isDirectory: true)
            .appendingPathComponent("roster", isDirectory: true)
        XCTAssertEqual(a.core.setFolder(inside), "FOLDER_INSIDE_SYNC_DATA")
        XCTAssertEqual(a.core.setFolder(directory("does-not-exist")), "FOLDER_MISSING")
        XCTAssertEqual(a.access.started, a.access.stopped)

        a.core.forgetFolder()
        XCTAssertEqual(a.snapshot.step, .needsFolder)
        XCTAssertEqual(a.core.syncNow(), MobileSyncCode.notSetUp)
    }

    func testSecurityScopedBookmarkRoundTripsForAFolder() throws {
        let folder = directory("PickedFolder")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let access = SecurityScopedFolderAccess()
        let started = access.startAccessing(folder) // false for a non-scoped test URL; must be balanced when true
        defer { if started { access.stopAccessing(folder) } }
        let bookmark = try access.makeBookmark(for: folder)
        XCTAssertFalse(bookmark.isEmpty)
        let resolved = try access.resolveBookmark(bookmark)
        XCTAssertEqual(resolved.url.resolvingSymlinksInPath().standardizedFileURL.path,
                       folder.resolvingSymlinksInPath().standardizedFileURL.path)
    }

    // MARK: foreground only

    func testSyncRunsOnlyInTheForeground() throws {
        let a = try makeActiveFirstDevice()
        let filesBefore = relayFiles()
        let startedBefore = a.access.started
        a.gate.isForeground = false

        XCTAssertEqual(a.core.syncNow(newClips: [clip("Synthetic background clip")]), MobileSyncCode.foregroundOnly)
        XCTAssertEqual(a.core.share(clip("Synthetic background clip")).code, MobileSyncCode.foregroundOnly)
        XCTAssertEqual(a.core.rotateKeys(), MobileSyncCode.foregroundOnly)
        XCTAssertEqual(a.access.started, startedBefore, "the folder is not touched in the background")
        XCTAssertEqual(relayFiles(), filesBefore)

        a.gate.isForeground = true
        XCTAssertNil(a.core.syncNow())
        XCTAssertEqual(a.snapshot.step, .active)
    }

    func testViewModelRunsOnlyAfterTheSceneIsActive() throws {
        let suite = "com.clipfox.ios.synctests.\(UUID().uuidString)"
        suiteNames.append(suite)
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        let gate = MobileSyncForegroundGate()
        XCTAssertFalse(gate.isForeground, "the gate starts closed")
        let core = MobileAccountSync(defaults: defaults, keyStorage: .inMemoryForTests, folderAccess: CountingFolderAccess(),
                                     foreground: gate)
        let vm = MobileSyncViewModel(core: core, foreground: gate, runInline: true)
        vm.setEnabled(true)
        XCTAssertTrue(vm.consentSheetShown)
        vm.answerConsent(accepted: true, automatic: false)
        XCTAssertTrue(vm.snapshot.isOn)
        try FileManager.default.createDirectory(at: sharedFolder, withIntermediateDirectories: true)
        vm.folderPicked(sharedFolder)
        vm.setUpFirstDevice()
        XCTAssertEqual(vm.snapshot.lastCode, MobileSyncCode.foregroundOnly)
        vm.sceneBecameActive()
        vm.setUpFirstDevice()
        XCTAssertEqual(vm.snapshot.step, .confirmRecoveryKey)
        vm.sceneLeftForeground()
        XCTAssertFalse(gate.isForeground)
    }

    // MARK: two devices: approve, share, receive, revoke

    func testTwoDevicesApproveShareReceiveAndRevoke() throws {
        let a = try makeActiveFirstDevice()
        let b = try makeDevice()
        try join(b, approvedBy: a)
        XCTAssertEqual(Set(b.snapshot.devices.map(\.name)), ["Synthetic iPhone A", "Synthetic iPhone B"])
        XCTAssertEqual(b.snapshot.devices.filter(\.isThisDevice).count, 1)
        XCTAssertNotNil(b.snapshot.fingerprint)

        XCTAssertTrue(a.core.share(clip("Synthetic note from A")).isShared)
        let link = MobileSyncClip(item: ClipItem(payload: .url(Synthetic.webURL), source: .manual, at: clock.now), blob: nil)
        XCTAssertTrue(a.core.share(link).isShared)
        let image = MobileSyncClip(
            item: ClipItem(payload: .image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier), source: .manual, at: clock.now),
            blob: Synthetic.pngBytes)
        XCTAssertTrue(a.core.share(image).isShared)
        let file = MobileSyncClip(
            item: ClipItem(payload: .file(Synthetic.pdfBytes, fileName: "Synthetic.pdf", typeIdentifier: UTType.pdf.identifier),
                           source: .manual, at: clock.now),
            blob: Synthetic.pdfBytes)
        XCTAssertEqual(a.core.share(file).code, MobileSyncCode.typeNotShared)

        XCTAssertNil(b.core.syncNow())
        let received = b.core.takeReceived()
        XCTAssertEqual(received.count, 3)
        XCTAssertTrue(received.contains(.text("Synthetic note from A")))
        XCTAssertTrue(received.contains(.url(Synthetic.webURL)))
        XCTAssertTrue(received.contains(.image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier)))
        XCTAssertEqual(b.snapshot.lastRound?.received, 3)
        XCTAssertTrue(b.core.takeReceived().isEmpty, "received clips are handed over once")

        // a clip received from another device is never sent out again
        XCTAssertEqual(b.core.share(clip("Synthetic note from A", source: .accountSync)).code, MobileSyncCode.received)

        // revoke B: signed revoke entry + key rotation; B stops and receives nothing shared afterwards
        let bId = try XCTUnwrap(b.snapshot.thisDeviceId)
        XCTAssertEqual(a.core.revoke(deviceId: bId), "DEVICE_REVOKED")
        XCTAssertEqual(a.snapshot.devices.filter(\.isActive).count, 1)
        XCTAssertTrue(a.core.share(clip("Synthetic note after revoke")).isShared)
        XCTAssertNil(b.core.syncNow())
        XCTAssertEqual(b.snapshot.step, .removedFromSync)
        XCTAssertFalse(b.core.takeReceived().contains(.text("Synthetic note after revoke")))
        XCTAssertNotEqual(b.core.share(clip("Synthetic note from removed B")).code, MobileSyncCode.shared)
    }

    func testDenyRemovesTheJoinRequest() throws {
        let a = try makeActiveFirstDevice()
        let b = try makeDevice()
        turnOn(b, name: "Synthetic iPhone B")
        XCTAssertNil(b.core.requestJoin())
        let bId = try XCTUnwrap(b.snapshot.thisDeviceId)
        XCTAssertNil(a.core.syncNow())
        XCTAssertEqual(a.snapshot.pendingJoins.map(\.id), [bId])
        XCTAssertEqual(a.core.deny(deviceId: bId), "DEVICE_DENIED")
        XCTAssertTrue(a.snapshot.pendingJoins.isEmpty)
        XCTAssertNil(b.core.syncNow())
        XCTAssertNotEqual(b.snapshot.step, .active)
    }

    // MARK: sharing rules

    func testSensitiveClipNeedsExplicitConfirmation() throws {
        let a = try makeActiveFirstDevice()
        let card = clip("Synthetic card 4111 1111 1111 1111")
        let first = a.core.share(card)
        XCTAssertTrue(first.needsConfirmation)
        XCTAssertFalse(first.isShared)
        XCTAssertTrue(a.core.share(card, confirmSensitive: true).isShared)
    }

    func testCapsAreClampedToHardLimitsAndEnforced() throws {
        let a = try makeActiveFirstDevice()
        a.core.updateOptions {
            $0.maxItems = 99_999
            $0.retentionDays = 365
            $0.maxDevices = 500
            $0.textItemMaxBytes = 10
            $0.imageItemMaxBytes = Int.max / 2
        }
        let o = a.snapshot.options
        XCTAssertEqual(o.maxItems, MobileSyncChoices.hardMaxItems)
        XCTAssertEqual(o.retentionDays, MobileSyncChoices.hardMaxRetentionDays)
        XCTAssertEqual(o.maxDevices, MobileSyncChoices.hardMaxDevices)
        XCTAssertEqual(o.textItemMaxBytes, 1024)
        XCTAssertEqual(o.imageItemMaxBytes, MobileSyncChoices.hardItemBytes)
        XCTAssertTrue(MobileSyncChoices.retentionDays.allSatisfy { $0 <= MobileSyncChoices.hardMaxRetentionDays })

        // incompressible synthetic letters (the envelope DEFLATEs the body before padding to a size bucket)
        var seed: UInt32 = 20_261_210
        let letters = Array("abcdefghijklmnopqrstuvwxyz")
        let noise = String((0..<4_000).map { _ -> Character in
            seed = seed &* 1_664_525 &+ 1_013_904_223
            return letters[Int(seed >> 24) % letters.count]
        })
        let big = clip("Synthetic " + noise)
        XCTAssertEqual(a.core.share(big).code, "ITEM_TOO_LARGE")
        XCTAssertTrue(a.core.share(clip("Synthetic small clip")).isShared)
    }

    func testAutomaticModeIsSelectiveAndOnlyOffersNewClips() throws {
        let a = try makeActiveFirstDevice()
        // manual-only: Sync now offers nothing
        clock.advance(10)
        XCTAssertNil(a.core.syncNow(newClips: [clip("Synthetic manual-mode clip")]))
        XCTAssertEqual(a.snapshot.lastRound?.sent, 0)

        a.core.updateOptions {
            $0.automatic = true
            $0.syncLinks = false
        }
        XCTAssertTrue(a.snapshot.options.automatic)
        let since = try XCTUnwrap(a.snapshot.automaticSince)
        let old = clip("Synthetic clip saved before automatic", createdAt: since.addingTimeInterval(-60))
        clock.advance(10)
        let text = clip("Synthetic automatic text")
        let received = clip("Synthetic clip from another device", source: .accountSync)
        let link = MobileSyncClip(item: ClipItem(payload: .url(Synthetic.webURL), source: .manual, at: clock.now), blob: nil)
        XCTAssertNil(a.core.syncNow(newClips: [old, text, received, link]))
        XCTAssertEqual(a.snapshot.lastRound?.sent, 1, "only the new text clip passes: links are off, old and received clips are skipped")

        XCTAssertNil(a.core.syncNow(newClips: [old, text, received, link]))
        XCTAssertEqual(a.snapshot.lastRound?.sent, 0, "a clip is offered automatically once")
    }

    // MARK: Leave

    func testLeaveDeletesKeysAndTurnsOff() throws {
        let a = try makeActiveFirstDevice()
        XCTAssertGreaterThan(a.core.keyItemCountForTests ?? 0, 0)
        a.core.leave()
        XCTAssertEqual(a.core.keyItemCountForTests, 0)
        XCTAssertFalse(a.snapshot.isOn)
        XCTAssertEqual(a.snapshot.step, .off)
        XCTAssertNil(a.snapshot.thisDeviceId)
        XCTAssertEqual(a.access.started, a.access.stopped)
    }

    // MARK: view model + history

    func testReceivedClipsAreSavedToHistoryAsAccountSync() throws {
        let a = try makeActiveFirstDevice()
        let b = try makeDevice()
        try join(b, approvedBy: a)
        XCTAssertTrue(a.core.share(clip("Synthetic clip for the history")).isShared)

        let store = HistoryStore(directory: directory("HistoryB"), keyProvider: InMemoryKeyProvider(), now: { self.clock.now })
        let history = HistoryViewModel(store: store, inbox: nil, pasteboard: FakePasteboard(), settingsStore: nil)
        history.start()
        let vm = MobileSyncViewModel(core: b.core, foreground: b.gate, runInline: true)
        vm.attach(history: history)
        vm.syncNow()
        let saved = try XCTUnwrap(history.items.first { $0.text == "Synthetic clip for the history" })
        XCTAssertEqual(saved.source, .accountSync)
        XCTAssertEqual(vm.message, "Received 1 clip from your devices")

        vm.share(saved)
        XCTAssertEqual(vm.message, MobileSyncText.message(for: MobileSyncCode.received))
    }
}
