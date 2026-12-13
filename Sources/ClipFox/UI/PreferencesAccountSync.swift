// PreferencesAccountSync.swift — "Account Sync" tab (preview): device-key trusted, end-to-end encrypted sharing through a
// folder the user chooses. See docs/kb/sync.md, "Account sync on macOS/iOS". The existing Sync tab (ClipFox Sync,
// .dmsync folder sync) is separate and unchanged.
//
// Default OFF. Until the user accepts the consent text AND chooses a folder, no engine, relay, key or file exists: the
// view model only reads and writes the account-sync settings key. All engine work runs on one private serial queue;
// the view gets value snapshots back on the main actor. Status text carries fixed wording and codes only. Nothing here
// logs, and there is no network code: the folder's own cloud app (if any) moves the encrypted files.

import AppKit
import SwiftUI
import Security
import ClipFoxCore

// MARK: - Engine holder (used only on the view model's queue)

/// Values the view shows, copied out of the engine on its queue.
struct AccountSyncEngineSnapshot: Sendable {
    var status: AccountSyncStatus = .off
    var settings = AccountSyncSettings()
    var devices: [AccountSyncRosterDeviceInfo] = []
    var pending: [AccountSyncPendingJoin] = []
    var fingerprint: String?
    var heldEpochs: [UInt32] = []
    var imported = 0
}

/// Confined to the view model's serial queue: the engine is used only inside `queue.async` blocks (the main actor only
/// passes the reference along), hence `@unchecked Sendable`.
final class AccountSyncEngineHolder: @unchecked Sendable {
    let engine: AccountSyncEngine
    let inbox: AccountSyncClipStoreInbox
    let store: ClipStore
    /// Automatic sharing offers clips newer than this (set when the engine is built, moved forward after each offer).
    var autoSince: Date

    init(engine: AccountSyncEngine, inbox: AccountSyncClipStoreInbox, store: ClipStore, autoSince: Date) {
        self.engine = engine; self.inbox = inbox; self.store = store; self.autoSince = autoSince
    }

    func snapshot() -> AccountSyncEngineSnapshot {
        var s = AccountSyncEngineSnapshot()
        s.status = engine.status
        s.settings = engine.settings
        s.devices = engine.devices()
        if engine.status == .active, !engine.isTampered { s.pending = (try? engine.pendingJoins()) ?? [] }
        s.fingerprint = engine.fingerprint()
        s.heldEpochs = engine.heldEpochs
        s.imported = inbox.importedCount
        return s
    }
}

/// What an engine operation hands back to the view.
enum AccountSyncOpResult: Sendable {
    case nothing
    case recovery(AccountSyncRecoveryKeySetup)
    case ticket(AccountSyncJoinTicket)
    case round(AccountSyncRoundResult)
    case shareCode(String)
    /// Result of "Share this clip now" (a sensitive match asks for confirmation, then shares with `confirmSensitive`).
    case shared(code: String, clipID: Int64)
}

// MARK: - View model

@MainActor
final class AccountSyncViewModel: ObservableObject {
    private let state: AppState
    private let settingsStore: UserDefaultsAccountSyncSettingsStore
    private let prefs: AccountSyncLocalPrefs
    private let queue = DispatchQueue(label: "io.github.clipfox.account-sync", qos: .utility)
    private var holder: AccountSyncEngineHolder?

    @Published private(set) var settings: AccountSyncSettings
    @Published private(set) var folderPath: String?
    @Published private(set) var snapshot: AccountSyncEngineSnapshot?
    @Published private(set) var lastRound: AccountSyncRoundResult?
    @Published private(set) var lastCode: String?
    @Published private(set) var busy = false
    @Published private(set) var recoverySetup: AccountSyncRecoveryKeySetup?
    @Published private(set) var joinTicket: AccountSyncJoinTicket?
    @Published private(set) var recentClips: [Clip] = []
    @Published var consentSheetShown = false

    /// One view model per app state, kept while the app runs: switching tabs must not lose a shown recovery key or a
    /// join ticket (both live only in memory).
    private static var instance: AccountSyncViewModel?

    static func shared(state: AppState) -> AccountSyncViewModel {
        if let i = instance, i.state === state { return i }
        let vm = AccountSyncViewModel(state: state)
        instance = vm
        return vm
    }

    private init(state: AppState) {
        self.state = state
        settingsStore = UserDefaultsAccountSyncSettingsStore(defaults: state.settings.defaults)
        prefs = AccountSyncLocalPrefs(defaults: state.settings.defaults)
        settings = settingsStore.load()
        folderPath = prefs.folderPath
    }

    var step: AccountSyncSetupStep {
        AccountSyncPanelLogic.step(settings: settings, folderPath: folderPath, engineStatus: snapshot?.status,
                                   consentSheetRequested: consentSheetShown)
    }

    var statusText: String { AccountSyncPanelLogic.statusLabel(step: step, lastRound: lastRound, lastCode: lastCode) }
    var folderProblem: String? { folderPath.flatMap { AccountSyncFolderCheck.validate($0) } }

    /// Called when the tab appears: builds the engine only when consent and a usable folder exist, then runs one round.
    func appeared() {
        if ensureEngine() { syncNow() }
    }

    // MARK: consent and the toggle

    func setEnabled(_ on: Bool) {
        switch AccountSyncPanelLogic.toggleAction(wantOn: on, settings: settings) {
        case .showConsent:
            consentSheetShown = true
        case .turnOn(let mode):
            mutateSettings { s in _ = s.setMode(mode) }
            if ensureEngine() { syncNow() }
        case .turnOff:
            turnOff()
        case .unchanged:
            break
        }
    }

    func acceptConsent(automatic: Bool) {
        let s = AccountSyncPanelLogic.applyConsent(accepted: true, shownVersion: AccountSyncConsentText.version,
                                                   mode: automatic ? .automatic : .manualOnly, settings: settings, now: Date())
        settingsStore.save(s)
        settings = s
        consentSheetShown = false
        lastCode = "CONSENT_RECORDED"
        if ensureEngine() { syncNow() }
    }

    func declineConsent() {
        consentSheetShown = false
        lastCode = nil
    }

    private func turnOff() {
        if let h = holder {
            holder = nil
            run(h) { e, _ in e.turnOff(); return .nothing }
        }
        var s = settingsStore.load()
        s.turnOff()
        settingsStore.save(s)
        settings = s
        snapshot = nil
        recoverySetup = nil
        joinTicket = nil
        lastCode = "SYNC_OFF"
    }

    /// Selective-share settings. With an engine, the engine owns the settings (it saves them); otherwise the store.
    func mutateSettings(_ change: @escaping (inout AccountSyncSettings) -> Void) {
        if let h = holder {
            var local = settings
            change(&local)
            local.normalize()
            settings = local
            run(h) { e, _ in e.updateSettings(change); return .nothing }
        } else {
            var s = settingsStore.load()
            change(&s)
            s.normalize()
            settingsStore.save(s)
            settings = s
        }
    }

    func setAutomatic(_ on: Bool) {
        guard settings.isOn else { return }
        if on, let h = holder { queue.async { h.autoSince = Date() } }
        mutateSettings { s in _ = s.setMode(on ? .automatic : .manualOnly) }
    }

    // MARK: folder

    func chooseFolder() {
        let p = NSOpenPanel()
        p.title = "Choose a folder for account sync"
        p.message = "Pick a folder in your own cloud drive or NAS (for example iCloud Drive, OneDrive, Google Drive or Dropbox). ClipFox keeps its encrypted files in a “\(AccountSyncFolderNames.directoryName)” folder inside it. There is no ClipFox server."
        p.prompt = "Use Folder"
        p.canChooseFiles = false
        p.canChooseDirectories = true
        p.canCreateDirectories = true
        p.allowsMultipleSelection = false
        guard p.runModal() == .OK, let url = p.url else { return }
        if let problem = AccountSyncFolderCheck.validate(url.path) { lastCode = problem; return }
        if url.path != folderPath, holder != nil {
            holder = nil            // the next engine uses the new folder; keys stay in the Keychain
            snapshot = nil
        }
        prefs.folderPath = url.path
        folderPath = url.path
        lastCode = nil
        if ensureEngine() { syncNow() }
    }

    func revealFolder() {
        guard let p = folderPath else { return }
        let root = AccountSyncFolderNames.resolveRoot(URL(fileURLWithPath: p))
        NSWorkspace.shared.activateFileViewerSelecting([FileManager.default.fileExists(atPath: root.path) ? root : URL(fileURLWithPath: p)])
    }

    // MARK: engine

    /// Builds the engine when allowed. Returns true when an engine exists afterwards.
    @discardableResult
    private func ensureEngine() -> Bool {
        if holder != nil { return true }
        guard AccountSyncPanelLogic.canBuildEngine(settings: settings, folderPath: folderPath), let path = folderPath else { return false }
        let name = state.settings.syncDeviceName.trimmingCharacters(in: .whitespacesAndNewlines)
        let device = AccountSyncDeviceInfo(id: prefs.deviceIdCreatingIfNeeded(), name: name.isEmpty ? "Mac" : name,
                                           platform: "macos", isMobile: false)
        let keys = AccountSyncKeychainKeyStore(backend: SecItemKeychainBackend(
            accessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly as String, label: "ClipFox account sync key"))
        let inbox = AccountSyncClipStoreInbox(store: state.store, deviceId: device.id)
        let engine = AccountSyncEngine(device: device, settings: settingsStore, keys: keys,
                                       relay: AccountSyncFolderRelay(chosenFolder: URL(fileURLWithPath: path)),
                                       inbox: inbox, stateStore: UserDefaultsAccountSyncStateStore(defaults: state.settings.defaults))
        let h = AccountSyncEngineHolder(engine: engine, inbox: inbox, store: state.store, autoSince: Date())
        holder = h
        run(h) { e, _ in _ = try e.resume(); return .nothing }
        return true
    }

    /// Runs one engine operation on the queue; the result and a fresh snapshot come back on the main actor.
    private func run(_ h: AccountSyncEngineHolder, _ work: @escaping (AccountSyncEngine, AccountSyncEngineHolder) throws -> AccountSyncOpResult) {
        busy = true
        queue.async { [weak self] in
            let result: AccountSyncOpResult
            let code: String?
            do {
                result = try work(h.engine, h)
                code = nil
            } catch {
                result = .nothing
                code = AccountSyncPanelLogic.code(of: error)
            }
            let snap = h.snapshot()
            Task { @MainActor [weak self] in self?.finish(h, result, code, snap) }
        }
    }

    private func finish(_ h: AccountSyncEngineHolder, _ result: AccountSyncOpResult, _ code: String?, _ snap: AccountSyncEngineSnapshot) {
        busy = false
        guard holder === h else { return }          // turned off or folder changed meanwhile
        let importedBefore = snapshot?.imported ?? 0
        snapshot = snap
        settings = snap.settings
        lastCode = code
        switch result {
        case .nothing: break
        case .recovery(let r): recoverySetup = r
        case .ticket(let t): joinTicket = t
        case .round(let r): lastRound = r
        case .shareCode(let c): lastCode = c
        case .shared(let c, let clipID):
            lastCode = c
            if c == AccountSyncFilterCode.needsConfirmation, Self.confirmSensitiveShare() { share(clipID: clipID, confirmSensitive: true) }
        }
        if snap.status == .active { joinTicket = nil }
        if snap.status != .awaitingRecoveryConfirmation { recoverySetup = nil }
        if snap.imported > importedBefore { state.clipsChanged() }
    }

    private func withEngine(_ work: @escaping (AccountSyncEngine, AccountSyncEngineHolder) throws -> AccountSyncOpResult) {
        guard let h = holder else { lastCode = "NOT_SET_UP"; return }
        run(h, work)
    }

    // MARK: setup actions

    func setUpFirstDevice() { withEngine { e, _ in .recovery(try e.turnOnAsFirstDevice()) } }

    func confirmRecovery(typedA: String, typedB: String) {
        guard let r = recoverySetup else { return }
        withEngine { e, _ in
            try e.confirmRecoveryKeySaved(groupA: r.confirmGroupA, typedA: typedA, groupB: r.confirmGroupB, typedB: typedB)
            return .nothing
        }
    }

    func requestJoin() { withEngine { e, _ in .ticket(try e.requestJoin()) } }

    func joinWithRecoveryKey(_ text: String) { withEngine { e, _ in try e.joinWithRecoveryKey(text); return .nothing } }

    // MARK: devices

    func approve(deviceId: String, safetyCode: String) {
        withEngine { e, _ in try e.approve(deviceId: deviceId, safetyCode: safetyCode); return .shareCode("DEVICE_APPROVED") }
    }

    func deny(deviceId: String) { withEngine { e, _ in try e.deny(deviceId: deviceId); return .shareCode("DEVICE_DENIED") } }

    /// Revoke = a signed revoke entry plus a key rotation (the removed device cannot open anything shared afterwards).
    func revoke(deviceId: String) { withEngine { e, _ in try e.revoke(deviceId: deviceId); return .shareCode("DEVICE_REVOKED") } }

    func rotateKeys() { withEngine { e, _ in try e.rotateKeys(); return .shareCode("KEYS_ROTATED") } }

    /// Leave: revokes this device (when others remain), deletes its keys, turns sync off. The folder choice is kept.
    func leave() {
        guard let h = holder else { turnOff(); return }
        holder = nil
        snapshot = nil
        recoverySetup = nil
        joinTicket = nil
        busy = true
        let prefs = self.prefs
        queue.async { [weak self] in
            h.engine.leave()
            prefs.forgetDeviceId()
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.busy = false
                self.settings = self.settingsStore.load()
                self.lastCode = "LEFT_SYNC"
            }
        }
    }

    // MARK: sharing and sync

    /// One sync round (roster, keys, incoming items). In automatic mode, new local clips are offered afterwards; each
    /// passes every filter (selective sharing, sensitive detection). No timer: rounds run on "Sync now" and when the
    /// tab opens.
    func syncNow() {
        withEngine { e, h in
            let r = e.syncRound()
            if e.settings.mode == .automatic, e.status == .active {
                let ids = try AccountSyncCandidateBuilder.newClipIDs(h.store, since: h.autoSince)
                var candidates: [AccountSyncOutboundCandidate] = []
                for id in ids {
                    if let c = try AccountSyncCandidateBuilder.fromStore(h.store, clipID: id, inbox: h.inbox) { candidates.append(c) }
                }
                if let newest = candidates.map(\.date).max() { h.autoSince = newest }
                _ = try e.shareAutomatically(candidates)
            }
            return .round(r)
        }
    }

    func loadRecentClips() {
        let store = state.store
        queue.async { [weak self] in
            let clips = ((try? store.clips(ClipFilter(limit: 25))) ?? []).filter { !$0.isGroup }
            Task { @MainActor [weak self] in self?.recentClips = clips }
        }
    }

    /// "Share this clip now". A sensitive match needs a second, explicit confirmation.
    func share(clipID: Int64, confirmSensitive: Bool = false) {
        withEngine { e, h in
            guard let c = try AccountSyncCandidateBuilder.fromStore(h.store, clipID: clipID, inbox: h.inbox) else {
                return .shareCode(AccountSyncFilterCode.notAClip)
            }
            return .shared(code: try e.share(c, confirmSensitive: confirmSensitive), clipID: clipID)
        }
    }

    /// Second, explicit confirmation for a clip the on-device detector flagged (the clip text is not shown again).
    private static func confirmSensitiveShare() -> Bool {
        let a = NSAlert()
        a.alertStyle = .warning
        a.messageText = "This clip looks sensitive"
        a.informativeText = "It looks like a card number, IBAN, private key, API token or one-time code. Share it with your other devices anyway? It is end-to-end encrypted, but every trusted device will be able to read it."
        a.addButton(withTitle: "Share Anyway")
        a.addButton(withTitle: "Cancel")
        return a.runModal() == .alertFirstButtonReturn
    }
}

// MARK: - View

struct AccountSyncPrefs: View {
    @ObservedObject var m: PrefsModel
    @StateObject private var vm: AccountSyncViewModel
    @LState private var typedA = ""
    @LState private var typedB = ""
    @LState private var recoveryText = ""
    @LState private var enteredCodes: [String: String] = [:]
    @LState private var shareClipID: Int64 = 0
    @LState private var consentAutomatic = false

    init(m: PrefsModel) {
        self.m = m
        _vm = StateObject(wrappedValue: AccountSyncViewModel.shared(state: m.state))
    }

    var body: some View {
        Form {
            overviewSection
            folderSection
            setupSection
            shareSection
            selectiveSection
            devicesSection
            notesSection
        }
        .formStyle(.grouped)
        .onAppear { vm.appeared() }
        .sheet(isPresented: $vm.consentSheetShown) { consentSheet }
    }

    private var enabledBinding: Binding<Bool> {
        Binding(get: { vm.settings.isOn }, set: { vm.setEnabled($0) })
    }

    // MARK: sections

    private var overviewSection: some View {
        Section("Account sync (preview)") {
            Toggle("Share clips with my other devices (end-to-end encrypted)", isOn: enabledBinding)
            Text("Off by default. Uses a folder you choose in your own cloud drive or NAS. There is no ClipFox server, and a hosted sign-in or relay is not part of this release. This is separate from the Sync tab, which keeps working as before.")
                .font(.caption).foregroundStyle(.secondary)
            LabeledContent("Status") {
                Text(vm.statusText).foregroundStyle(vm.step == .possibleTampering ? Color.red : Color.secondary).textSelection(.enabled)
            }
            if vm.settings.isOn {
                HStack {
                    Button("Sync now") { vm.syncNow() }.disabled(vm.busy || vm.step != .active)
                    if vm.busy { ProgressView().controlSize(.small) }
                    Spacer()
                }
            }
        }
    }

    private var folderSection: some View {
        Section("Folder") {
            HStack {
                Button(vm.folderPath == nil ? "Choose folder…" : "Change folder…") { vm.chooseFolder() }.disabled(!vm.settings.isOn)
                if vm.folderPath != nil { Button("Reveal in Finder") { vm.revealFolder() } }
                Spacer()
            }
            if let p = vm.folderPath {
                LabeledContent("Folder") {
                    Text((p as NSString).abbreviatingWithTildeInPath)
                        .lineLimit(1).truncationMode(.middle).textSelection(.enabled).foregroundStyle(.secondary)
                }
                if let problem = vm.folderProblem { Text(problem).font(.caption).foregroundStyle(.orange) }
            }
            Text("Pick a folder that your cloud app (iCloud Drive, OneDrive, Google Drive, Dropbox) or NAS already syncs. Only encrypted files are written there. ClipFox does not upload anything itself.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    private var setupSection: some View {
        switch vm.step {
        case .chooseRole:
            Section("Set up this Mac") {
                Button("Start account sync on this Mac (first device)") { vm.setUpFirstDevice() }.disabled(vm.busy)
                Button("Join from another device…") { vm.requestJoin() }.disabled(vm.busy)
                SecureField("Or enter your recovery key", text: $recoveryText)
                Button("Join with recovery key") { vm.joinWithRecoveryKey(recoveryText); recoveryText = "" }
                    .disabled(vm.busy || recoveryText.isEmpty)
                Text("A device joins only when one of your trusted devices approves it after comparing a safety code, or with your recovery key. A cloud or email sign-in never grants access.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        case .confirmRecoveryKey:
            Section("Save your recovery key") {
                if let r = vm.recoverySetup {
                    Text(r.recoveryKey).font(.system(size: 13, design: .monospaced)).textSelection(.enabled)
                    Text("Write this key down and keep it somewhere safe. It is shown only now and lets you add a device when no other device is at hand.")
                        .font(.caption).foregroundStyle(.secondary)
                    TextField("Type group \(r.confirmGroupA + 1)", text: $typedA)
                    TextField("Type group \(r.confirmGroupB + 1)", text: $typedB)
                    Button("I saved my recovery key") { vm.confirmRecovery(typedA: typedA, typedB: typedB); typedA = ""; typedB = "" }
                        .disabled(vm.busy || typedA.isEmpty || typedB.isEmpty)
                } else {
                    Text("Start again: choose “Start account sync on this Mac”.").font(.caption).foregroundStyle(.secondary)
                }
            }
        case .awaitingApproval:
            Section("Waiting for approval") {
                if let t = vm.joinTicket {
                    LabeledContent("Safety code") { Text(t.safetyCode).font(.system(size: 15, design: .monospaced)).textSelection(.enabled) }
                }
                Text("On one of your trusted devices, open Account sync, check that it shows the same safety code, and approve this Mac. Then press Sync now here.")
                    .font(.caption).foregroundStyle(.secondary)
                Button("Check again") { vm.syncNow() }.disabled(vm.busy)
            }
        case .possibleTampering:
            Section("Sync stopped") {
                Text("The device list in the folder does not match what this Mac trusted before (POSSIBLE_TAMPERING). Nothing is sent or received. Check the folder, or leave sync on this Mac and join again.")
                    .font(.caption).foregroundStyle(.red)
            }
        case .removedFromSync:
            Section("Removed") {
                Text("This Mac was removed from account sync by another device (REMOVED_FROM_SYNC). Leave sync on this Mac to start over.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        case .off, .needsConsent, .needsFolder, .active:
            EmptyView()
        }
    }

    private var shareSection: some View {
        Section("Share") {
            Toggle("Share new clips automatically", isOn: Binding(get: { vm.settings.mode == .automatic }, set: { vm.setAutomatic($0) }))
                .disabled(!vm.settings.isOn)
            Text("Off by default: only clips you share yourself leave this Mac. Automatic sharing offers new clips when you press Sync now; each one passes the filters below.")
                .font(.caption).foregroundStyle(.secondary)
            HStack {
                Picker("Clip", selection: $shareClipID) {
                    Text("Choose a recent clip…").tag(Int64(0))
                    ForEach(vm.recentClips) { c in Text(AccountSyncCandidateBuilder.pickerTitle(c)).tag(c.id) }
                }
                Button("Share this clip now") { share(shareClipID) }.disabled(vm.step != .active || shareClipID == 0 || vm.busy)
            }
            .onAppear { vm.loadRecentClips() }
            Text("Never shared: locked clips and clips in locked groups, copy buffers, file references, clips that came from another device, and capture markers. Clips that look like card numbers, IBANs, private keys, API tokens or one-time codes are never shared automatically and need your confirmation when shared by hand.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    private var selectiveSection: some View {
        Section("What may be shared automatically") {
            Toggle("Text", isOn: settingBinding(\.syncText))
            Toggle("Links", isOn: settingBinding(\.syncLinks))
            Toggle("Rich text", isOn: settingBinding(\.syncRichText))
            Toggle("Images", isOn: settingBinding(\.syncImages))
            CommitTextField(title: "Never share from these apps", value: vm.settings.neverSyncApps) { v in vm.mutateSettings { $0.neverSyncApps = v } }
            CommitTextField(title: "Only share from these apps (empty = all)", value: vm.settings.onlySyncApps) { v in vm.mutateSettings { $0.onlySyncApps = v } }
            CommitTextField(title: "Groups to share (names separated by ;)", value: vm.settings.syncedGroups.joined(separator: ";")) { v in
                let names = v.split(separator: ";").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
                vm.mutateSettings { $0.syncedGroups = names }
            }
            Picker("Keep shared clips in the folder for", selection: Binding(get: { vm.settings.retentionDays },
                                                                           set: { d in vm.mutateSettings { $0.retentionDays = d } })) {
                ForEach(AccountSyncLimits.retentionChoices, id: \.self) { d in Text("\(d) day\(d == 1 ? "" : "s")").tag(d) }
            }
            Stepper("At most \(vm.settings.maxItems) shared clips", value: Binding(get: { vm.settings.maxItems },
                                                                               set: { n in vm.mutateSettings { $0.maxItems = n } }),
                    in: 100...AccountSyncLimits.hardMaxItems, step: 100)
            Toggle("Detect card numbers", isOn: sensitiveBinding(\.paymentCards))
            Toggle("Detect IBANs", isOn: sensitiveBinding(\.ibans))
            Toggle("Detect private keys", isOn: sensitiveBinding(\.privateKeys))
            Toggle("Detect API tokens", isOn: sensitiveBinding(\.apiTokens))
            Toggle("Detect one-time codes", isOn: sensitiveBinding(\.oneTimeCodes))
            Toggle("Detect other high-entropy secrets (more false positives)", isOn: sensitiveBinding(\.highEntropy))
            Text("Bundle IDs or app names separated by ; (wildcards * and ?). Text up to \(AccountSyncLimits.defaultTextItemBytes >> 20) MB and images up to \(AccountSyncLimits.defaultImageItemBytes >> 20) MB per clip.")
                .font(.caption).foregroundStyle(.secondary)
        }
        .disabled(!vm.settings.isOn)
    }

    private var devicesSection: some View {
        Section("Devices") {
            if let snap = vm.snapshot, !snap.devices.isEmpty {
                if let f = snap.fingerprint { LabeledContent("This Mac’s key") { Text(f).font(.system(size: 11, design: .monospaced)).textSelection(.enabled) } }
                ForEach(snap.devices, id: \.deviceId) { d in deviceRow(d) }
                if !snap.pending.isEmpty {
                    Text("Waiting to join").font(.headline)
                    ForEach(snap.pending, id: \.deviceId) { j in pendingRow(j) }
                }
                HStack {
                    Button("Rotate keys") { vm.rotateKeys() }.disabled(vm.busy || vm.step != .active)
                    Spacer()
                }
            } else {
                Text(vm.step == .active ? "No devices yet." : "Devices appear after this Mac is set up.").foregroundStyle(.secondary)
            }
            HStack {
                Button("Leave account sync on this Mac…") { confirmLeave() }.disabled(vm.busy || vm.snapshot == nil)
                Spacer()
            }
        }
    }

    private func deviceRow(_ d: AccountSyncRosterDeviceInfo) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Image(systemName: d.thisDevice ? "laptopcomputer" : "desktopcomputer").foregroundStyle(.secondary)
            VStack(alignment: .leading, spacing: 2) {
                Text(d.name + (d.thisDevice ? " (this Mac)" : ""))
                Text(d.platform + (d.active ? "" : " · removed") + (d.viaRecoveryKey ? " · joined with recovery key" : ""))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            if d.active && !d.thisDevice {
                Button("Remove…") { confirmRevoke(d) }.disabled(vm.busy || vm.step != .active)
            }
        }
    }

    private func pendingRow(_ j: AccountSyncPendingJoin) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(j.name + " · " + j.platform)
            LabeledContent("Safety code here") { Text(j.safetyCode).font(.system(size: 13, design: .monospaced)).textSelection(.enabled) }
            HStack {
                TextField("Code shown on the new device", text: Binding(get: { enteredCodes[j.deviceId] ?? "" },
                                                                       set: { enteredCodes[j.deviceId] = $0 }))
                Button("Approve") { vm.approve(deviceId: j.deviceId, safetyCode: enteredCodes[j.deviceId] ?? ""); enteredCodes[j.deviceId] = nil }
                    .disabled(vm.busy || (enteredCodes[j.deviceId] ?? "").isEmpty)
                Button("Deny") { vm.deny(deviceId: j.deviceId) }.disabled(vm.busy)
            }
        }
    }

    private var notesSection: some View {
        Section("Good to know") {
            Text("• End-to-end encrypted: each device has its own keys in this Mac’s Keychain; the folder holds only encrypted files.\n• Removing a device rotates the keys, so it cannot read anything shared afterwards. What it already received stays on it.\n• Leave removes this Mac’s keys and turns account sync off. Your local clip history is not changed.\n• Status messages show codes only, never clip content or keys.\n• macOS 15.4 and later may ask before ClipFox reads the clipboard; account sync does not change or bypass that.\n• Preview: not tested on a physical Mac or iPhone yet.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    // MARK: consent sheet

    private var consentSheet: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(AccountSyncConsentText.title).font(.headline)
            ScrollView { Text(AccountSyncConsentText.body).font(.callout).frame(maxWidth: .infinity, alignment: .leading) }
                .frame(minHeight: 220)
            Toggle("Also share new clips automatically (you can change this later)", isOn: $consentAutomatic)
            Text("Consent text version \(AccountSyncConsentText.version). Your acceptance and its time are stored on this Mac.")
                .font(.caption).foregroundStyle(.secondary)
            HStack {
                Spacer()
                Button("Cancel") { vm.declineConsent() }.keyboardShortcut(.cancelAction)
                Button("Turn On") { vm.acceptConsent(automatic: consentAutomatic); consentAutomatic = false }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 520)
    }

    // MARK: helpers

    private func settingBinding(_ kp: WritableKeyPath<AccountSyncSettings, Bool>) -> Binding<Bool> {
        Binding(get: { vm.settings[keyPath: kp] }, set: { v in vm.mutateSettings { $0[keyPath: kp] = v } })
    }

    private func sensitiveBinding(_ kp: WritableKeyPath<AccountSyncSensitiveOptions, Bool>) -> Binding<Bool> {
        Binding(get: { vm.settings.sensitive[keyPath: kp] }, set: { v in vm.mutateSettings { $0.sensitive[keyPath: kp] = v } })
    }

    private func share(_ id: Int64) {
        vm.share(clipID: id)
    }

    private func confirmRevoke(_ d: AccountSyncRosterDeviceInfo) {
        if m.confirm("Remove “\(d.name)” from account sync?",
                     "ClipFox removes the device and rotates the keys, so it cannot read anything shared from now on. Clips it already received stay on it.",
                     button: "Remove") {
            vm.revoke(deviceId: d.deviceId)
        }
    }

    private func confirmLeave() {
        if m.confirm("Leave account sync on this Mac?",
                     "This Mac is removed from your devices (when others remain), its account-sync keys are deleted and account sync turns off. Your clip history is not changed.",
                     button: "Leave") {
            vm.leave()
        }
    }
}
