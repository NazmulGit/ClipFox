// CF-SM1 part 2: the pure logic behind the macOS "Account Sync" settings tab (AccountSyncPanel.swift): consent state
// machine, setup steps, folder validation, code-only status labels, UserDefaults stores, the ClipStore inbox and share
// candidates built from stored clips. Synthetic data only; temporary folders and suites are removed afterwards.
import Foundation
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncPanelTests {

    private func onSettings(_ mode: AccountSyncMode = .manualOnly) throws -> AccountSyncSettings {
        var s = AccountSyncSettings()
        try s.turnOn(mode, now: ASV.clock)
        return s
    }

    // MARK: consent text and toggle

    @Test func consentTextIsVersionedAndStatesTheLimits() {
        #expect(AccountSyncConsentText.version == AccountSyncSettings.currentConsentVersion)
        #expect(AccountSyncConsentText.versioned.hasPrefix("v\(AccountSyncSettings.currentConsentVersion)\n"))
        let body = AccountSyncConsentText.body
        #expect(body.contains("no ClipFox server"))
        #expect(body.contains("not part of this release"))
        #expect(body.contains("End-to-end encrypted"))
        #expect(body.contains("never grants access"))
        #expect(body.contains("Off by default"))
    }

    @Test func turningOnWithoutConsentShowsTheSheetAndRecordsNothing() throws {
        let s = AccountSyncSettings()
        #expect(AccountSyncPanelLogic.toggleAction(wantOn: true, settings: s) == .showConsent)
        #expect(AccountSyncPanelLogic.toggleAction(wantOn: false, settings: s) == AccountSyncToggleAction.unchanged)
        // declining keeps everything off and records no consent
        let declined = AccountSyncPanelLogic.applyConsent(accepted: false, shownVersion: AccountSyncConsentText.version, mode: .manualOnly,
                                                          settings: s, now: ASV.clock)
        #expect(declined.consent == nil)
        #expect(!declined.isOn)
        // a sheet showing an outdated consent version records nothing either
        let stale = AccountSyncPanelLogic.applyConsent(accepted: true, shownVersion: AccountSyncConsentText.version - 1, mode: .manualOnly,
                                                       settings: s, now: ASV.clock)
        #expect(stale.consent == nil)
        #expect(!stale.isOn)
        // accepting records the current version and time, manual-only by default
        let accepted = AccountSyncPanelLogic.applyConsent(accepted: true, shownVersion: AccountSyncConsentText.version, mode: .manualOnly,
                                                          settings: s, now: ASV.clock)
        #expect(accepted.consent == AccountSyncConsent(version: AccountSyncSettings.currentConsentVersion, acceptedAt: ASV.clock))
        #expect(accepted.mode == .manualOnly)
        #expect(accepted.isOn)
        // mode .off can never be "accepted" into an on state
        let offMode = AccountSyncPanelLogic.applyConsent(accepted: true, shownVersion: AccountSyncConsentText.version, mode: .off,
                                                         settings: s, now: ASV.clock)
        #expect(!offMode.isOn)
    }

    @Test func toggleAfterConsentAndTurningOff() throws {
        let on = try onSettings()
        #expect(AccountSyncPanelLogic.toggleAction(wantOn: true, settings: on) == AccountSyncToggleAction.unchanged)
        #expect(AccountSyncPanelLogic.toggleAction(wantOn: false, settings: on) == .turnOff)
        var off = on
        off.turnOff()
        // consent was given before (same version): turning on again needs no second sheet
        #expect(AccountSyncPanelLogic.toggleAction(wantOn: true, settings: off) == .turnOn(.manualOnly))
        // an outdated consent record shows the sheet again
        var outdated = off
        outdated.consent = AccountSyncConsent(version: AccountSyncSettings.currentConsentVersion + 1, acceptedAt: ASV.clock)
        #expect(AccountSyncPanelLogic.toggleAction(wantOn: true, settings: outdated) == .showConsent)
    }

    // MARK: engine gating and setup steps

    @Test func noEngineWithoutConsentAndAUsableFolder() throws {
        let tmp = try ASV.tempDir("panel-gate")
        defer { try? FileManager.default.removeItem(at: tmp) }
        let off = AccountSyncSettings()
        let on = try onSettings()
        #expect(!AccountSyncPanelLogic.canBuildEngine(settings: off, folderPath: tmp.path))
        #expect(!AccountSyncPanelLogic.canBuildEngine(settings: on, folderPath: nil))
        #expect(!AccountSyncPanelLogic.canBuildEngine(settings: on, folderPath: tmp.appendingPathComponent("missing").path))
        #expect(AccountSyncPanelLogic.canBuildEngine(settings: on, folderPath: tmp.path))
        // outdated consent = off, even with a folder
        var outdated = on
        outdated.consent = AccountSyncConsent(version: 0, acceptedAt: ASV.clock)
        #expect(!AccountSyncPanelLogic.canBuildEngine(settings: outdated, folderPath: tmp.path))
        // gating alone created nothing in the folder
        #expect(try FileManager.default.contentsOfDirectory(atPath: tmp.path).isEmpty)
    }

    @Test func setupStepsFollowTheState() throws {
        let tmp = try ASV.tempDir("panel-steps")
        defer { try? FileManager.default.removeItem(at: tmp) }
        let off = AccountSyncSettings()
        let on = try onSettings()
        let p = tmp.path
        #expect(AccountSyncPanelLogic.step(settings: off, folderPath: p, engineStatus: nil) == .off)
        #expect(AccountSyncPanelLogic.step(settings: off, folderPath: p, engineStatus: nil, consentSheetRequested: true) == .needsConsent)
        // an engine status never overrides OFF
        #expect(AccountSyncPanelLogic.step(settings: off, folderPath: p, engineStatus: .active) == .off)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: nil, engineStatus: nil) == .needsFolder)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: "relative/path", engineStatus: nil) == .needsFolder)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: p, engineStatus: nil) == .chooseRole)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: p, engineStatus: .off) == .chooseRole)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: p, engineStatus: .awaitingRecoveryConfirmation) == .confirmRecoveryKey)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: p, engineStatus: .awaitingApproval) == .awaitingApproval)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: p, engineStatus: .active) == .active)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: p, engineStatus: .possibleTampering) == .possibleTampering)
        #expect(AccountSyncPanelLogic.step(settings: on, folderPath: p, engineStatus: .removedFromSync) == .removedFromSync)
    }

    // MARK: folder validation

    @Test func folderValidation() throws {
        let tmp = try ASV.tempDir("panel-folder")
        defer { try? FileManager.default.removeItem(at: tmp) }
        let file = tmp.appendingPathComponent("plain.txt")
        try Data("synthetic".utf8).write(to: file)
        let data = tmp.appendingPathComponent(AccountSyncFolderNames.directoryName, isDirectory: true)
        let inside = data.appendingPathComponent("roster", isDirectory: true)
        try FileManager.default.createDirectory(at: inside, withIntermediateDirectories: true)

        #expect(AccountSyncFolderCheck.validate(tmp.path) == nil)
        #expect(AccountSyncFolderCheck.validate("") == AccountSyncFolderCheck.empty)
        #expect(AccountSyncFolderCheck.validate("   ") == AccountSyncFolderCheck.empty)
        #expect(AccountSyncFolderCheck.validate("relative/folder") == AccountSyncFolderCheck.notAbsolute)
        #expect(AccountSyncFolderCheck.validate(tmp.appendingPathComponent("missing").path) == AccountSyncFolderCheck.missing)
        #expect(AccountSyncFolderCheck.validate(file.path) == AccountSyncFolderCheck.notDirectory)
        // the data folder itself is accepted (the relay uses it as its root); folders inside it are not
        #expect(AccountSyncFolderCheck.validate(data.path) == nil)
        #expect(AccountSyncFolderCheck.validate(inside.path) == AccountSyncFolderCheck.insideAccountData)
    }

    // MARK: status labels carry codes only

    @Test func statusLabelsAreCodesOnly() {
        var r = AccountSyncRoundResult()
        r.sent = 2; r.received = 3; r.dropped = 1; r.status = .active
        #expect(AccountSyncPanelLogic.statusLabel(step: .off, lastRound: nil, lastCode: nil) == "Off")
        #expect(AccountSyncPanelLogic.statusLabel(step: .active, lastRound: r, lastCode: nil) == "Active · last round: sent 2, received 3, dropped 1")
        #expect(AccountSyncPanelLogic.statusLabel(step: .active, lastRound: r, lastCode: "ITEM_SENT(42)")
                == "Active · last round: sent 2, received 3, dropped 1 · ITEM_SENT(42)")
        #expect(AccountSyncPanelLogic.statusLabel(step: .possibleTampering, lastRound: r, lastCode: nil) == "Stopped · POSSIBLE_TAMPERING")
        // anything that is not a code (clip text, a path, a key) is never shown
        let marker = "synthetic clip text 7f3a"
        #expect(!AccountSyncPanelLogic.statusLabel(step: .active, lastRound: nil, lastCode: marker).contains(marker))
        #expect(!AccountSyncPanelLogic.statusLabel(step: .active, lastRound: nil, lastCode: "/Users/synthetic/Folder").contains("/Users"))
        for step in AccountSyncSetupStep.allCases {
            let label = AccountSyncPanelLogic.statusLabel(step: step, lastRound: nil, lastCode: nil)
            #expect(!label.isEmpty)
        }
    }

    @Test func codeRecognition() {
        #expect(AccountSyncPanelLogic.isCode("SYNC_OFF"))
        #expect(AccountSyncPanelLogic.isCode("KEYS_ROTATED(3)"))
        #expect(AccountSyncPanelLogic.isCode("A1"))
        #expect(!AccountSyncPanelLogic.isCode(""))
        #expect(!AccountSyncPanelLogic.isCode("sync off"))
        #expect(!AccountSyncPanelLogic.isCode("Mixed_Case"))
        #expect(!AccountSyncPanelLogic.isCode("CODE()"))
        #expect(!AccountSyncPanelLogic.isCode("CODE(x)"))
        #expect(!AccountSyncPanelLogic.isCode("_LEADING"))
        #expect(!AccountSyncPanelLogic.isCode(String(repeating: "A", count: 65)))
        #expect(AccountSyncPanelLogic.code(of: AccountSyncError("NOT_ACTIVE")) == "NOT_ACTIVE")
        struct Other: Error {}
        #expect(AccountSyncPanelLogic.code(of: Other()) == "ERROR")
    }

    // MARK: UserDefaults stores

    @Test func stateStoreAndLocalPrefsRoundTrip() throws {
        let suite = "clipfox-accountsync-panel-\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }

        let store = UserDefaultsAccountSyncStateStore(defaults: defaults)
        #expect(store.load() == nil)
        let st = AccountSyncPersistedState(accountId: "acct-synthetic", deviceId: AccountSyncIds.newDeviceId(), status: .active,
                                           pinnedGenesis: "00", headSeq: 3, headHash: "ab", processed: ["x"])
        store.save(st)
        #expect(store.load() == st)
        store.clear()
        #expect(store.load() == nil)
        // garbage fails closed (nothing to resume)
        defaults.set(Data("not json".utf8), forKey: UserDefaultsAccountSyncStateStore.key)
        #expect(store.load() == nil)

        let prefs = AccountSyncLocalPrefs(defaults: defaults)
        #expect(prefs.folderPath == nil)
        prefs.folderPath = "/Users/synthetic/Cloud"
        #expect(prefs.folderPath == "/Users/synthetic/Cloud")
        prefs.folderPath = ""
        #expect(prefs.folderPath == nil)
        // the device id is created once, canonical, and replaced when not canonical
        let id = prefs.deviceIdCreatingIfNeeded()
        #expect(AccountSyncIds.isCanonicalDeviceId(id))
        #expect(prefs.deviceIdCreatingIfNeeded() == id)
        defaults.set(id.lowercased(), forKey: AccountSyncLocalPrefs.deviceIdKey)
        let replaced = prefs.deviceIdCreatingIfNeeded()
        #expect(AccountSyncIds.isCanonicalDeviceId(replaced))
        #expect(replaced != id.lowercased())
        prefs.forgetDeviceId()
        #expect(defaults.string(forKey: AccountSyncLocalPrefs.deviceIdKey) == nil)
        // these keys never touch the existing ClipFox Sync settings
        #expect(defaults.object(forKey: "syncDeviceID") == nil)
        #expect(defaults.object(forKey: "syncFolderPath") == nil)
    }

    // MARK: share candidates from stored clips

    @Test func candidatesFromTheStore() throws {
        let store = try ClipStore.inMemory()
        let s = try onSettings()
        let text = "synthetic shopping list: milk, eggs"
        guard case .inserted(let id) = try store.addClip(formats: [ClipFormat(type: ClipUTI.plainText, data: Data(text.utf8))],
                                                          description: text, sourceApp: "com.example.notes") else {
            Issue.record("clip not inserted"); return
        }
        let c = try #require(try AccountSyncCandidateBuilder.fromStore(store, clipID: id, inbox: nil))
        #expect(c.description == text)
        #expect(c.sourceApp == "com.example.notes")
        #expect(!c.isLocked && !c.groupLocked && !c.received)
        #expect(AccountSyncOutboundFilter.evaluate(c, settings: s, manual: true).code == AccountSyncFilterCode.allowed)
        // a group carries its name (selective sharing by group)
        let gid = try store.createGroup(name: "Synthetic group")
        try store.move(ids: [id], toGroup: gid)
        let inGroup = try #require(try AccountSyncCandidateBuilder.fromStore(store, clipID: id, inbox: nil))
        #expect(inGroup.groupName == "Synthetic group")
        var automatic = s
        automatic.mode = .automatic
        let groupCode = AccountSyncOutboundFilter.evaluate(inGroup, settings: automatic, manual: false).code
        #expect(groupCode == AccountSyncFilterCode.groupNotSynced)
        // a group is not a clip; unknown ids give nil
        let groupIsNil = try AccountSyncCandidateBuilder.fromStore(store, clipID: gid, inbox: nil) == nil
        let unknownIsNil = try AccountSyncCandidateBuilder.fromStore(store, clipID: 999_999, inbox: nil) == nil
        #expect(groupIsNil)
        #expect(unknownIsNil)
        // new-clip listing for automatic sharing
        #expect(try AccountSyncCandidateBuilder.newClipIDs(store, since: Date.distantPast).contains(id))
        #expect(try AccountSyncCandidateBuilder.newClipIDs(store, since: Date.distantFuture).isEmpty)
    }

    @Test func lockedClipsCarryNoFormatsAndAreRefused() throws {
        let s = try onSettings()
        let locked = Clip(id: 7, text: "Locked", isLocked: true)
        let c = AccountSyncCandidateBuilder.candidate(clip: locked, formats: nil, groupName: nil, groupLocked: false, received: false)
        #expect(c.formats.isEmpty)
        #expect(c.isLocked)
        #expect(AccountSyncOutboundFilter.evaluate(c, settings: s, manual: true, confirmSensitive: true).code == AccountSyncFilterCode.hardLocked)
        // formats unavailable (nil) count as locked even when the row flag is not set
        let unreadable = AccountSyncCandidateBuilder.candidate(clip: Clip(id: 8, text: "x"), formats: nil, groupName: nil, groupLocked: false,
                                                               received: false)
        #expect(unreadable.isLocked)
        let inLockedGroup = AccountSyncCandidateBuilder.candidate(clip: Clip(id: 9, text: "y"), formats: [ClipFormat(type: ClipUTI.plainText, data: Data("y".utf8))],
                                                                  groupName: "G", groupLocked: true, received: false)
        #expect(AccountSyncOutboundFilter.evaluate(inLockedGroup, settings: s, manual: true).code == AccountSyncFilterCode.hardLocked)
        #expect(AccountSyncCandidateBuilder.pickerTitle(locked) == "Locked clip")
        #expect(AccountSyncCandidateBuilder.pickerTitle(Clip(text: "line one\nline two")) == "line one line two")
        #expect(AccountSyncCandidateBuilder.pickerTitle(Clip(text: String(repeating: "a", count: 80))).count == 61)
    }

    // MARK: two devices, folder relay, real ClipStore inbox

    @Test func folderLoopbackIntoAClipStoreAndReceivedClipsAreNeverReshared() throws {
        let tmp = try ASV.tempDir("panel-loop")
        defer { try? FileManager.default.removeItem(at: tmp) }
        let clock = ASClock()
        let a = try ASTestDevice("A", relay: AccountSyncFolderRelay(chosenFolder: tmp, now: { clock.now }), clock: clock)
        try a.startAccount()

        // device B uses the app's inbox over an in-memory ClipStore
        let storeB = try ClipStore.inMemory()
        let idB = AccountSyncIds.newDeviceId()
        let inboxB = AccountSyncClipStoreInbox(store: storeB, deviceId: idB)
        let engineB = AccountSyncEngine(device: AccountSyncDeviceInfo(id: idB, name: "Synthetic device B", platform: "macos", isMobile: false),
                                        settings: InMemoryAccountSyncSettingsStore(try onSettings()), keys: AccountSyncKeychainKeyStore.inMemory(),
                                        relay: AccountSyncFolderRelay(chosenFolder: tmp, now: { clock.now }), inbox: inboxB,
                                        stateStore: InMemoryAccountSyncStateStore(), now: { clock.now })
        let ticket = try engineB.requestJoin()
        let pending = try a.engine.pendingJoins()
        let join = try #require(pending.first { $0.deviceId == idB })
        #expect(join.safetyCode == ticket.safetyCode)
        try a.engine.approve(deviceId: idB, safetyCode: ticket.safetyCode)
        engineB.syncRound()
        #expect(engineB.status == .active)

        // A shares a clip read from its own store
        let storeA = try ClipStore.inMemory()
        let text = "synthetic note for device B"
        guard case .inserted(let clipA) = try storeA.addClip(formats: [ClipFormat(type: ClipUTI.plainText, data: Data(text.utf8))],
                                                              description: text, sourceApp: "") else {
            Issue.record("clip not inserted"); return
        }
        let cand = try #require(try AccountSyncCandidateBuilder.fromStore(storeA, clipID: clipA, inbox: nil))
        #expect(try a.engine.share(cand) == AccountSyncFilterCode.allowed)
        let r = engineB.syncRound()
        #expect(r.received == 1)
        #expect(inboxB.importedCount == 1)
        let inB = try storeB.clips(ClipFilter()).filter { !$0.isGroup }
        #expect(inB.map(\.text) == [text])
        // the received clip is marked received on B and is never offered back
        let receivedClip = try #require(inB.first)
        let back = try #require(try AccountSyncCandidateBuilder.fromStore(storeB, clipID: receivedClip.id, inbox: inboxB))
        #expect(back.received)
        #expect(try engineB.share(back) == AccountSyncFilterCode.hardReceived)
        // a replay of the same round imports nothing twice
        #expect(engineB.syncRound().received == 0)
        #expect(try storeB.clips(ClipFilter()).filter { !$0.isGroup }.count == 1)
        // a tombstoned hash is not imported again on this device
        let hash = SyncHash.contentHash([(ClipUTI.plainText, Data(text.utf8))])
        inboxB.applyTombstone(deletedItemId: nil, deletedHash: hash)
        let again = AccountSyncReceivedClip(itemId: "x", senderId: a.id,
                                            clip: SyncClip(contentHash: hash, date: 0, lastPasteDate: 0, description: text,
                                                           formats: [SyncFormat(type: ClipUTI.plainText, data: Data(text.utf8))]),
                                            groupName: nil, sensitive: false)
        #expect(inboxB.receive(again) == .tombstoned)
    }
}
