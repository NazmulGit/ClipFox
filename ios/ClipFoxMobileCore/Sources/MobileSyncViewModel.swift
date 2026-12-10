// ClipFox for iPhone - account sync view model (CF-IOS2).
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Runs every MobileAccountSync operation on one serial queue and publishes a snapshot on the main thread.
// Received clips are saved into the history with source `.accountSync`. Operations run only while the app reports
// that its scene is active (`sceneBecameActive` / `sceneLeftForeground`); there is no timer and no background work.

import Combine
import Foundation

public final class MobileSyncViewModel: ObservableObject {
    @Published public private(set) var snapshot: MobileSyncSnapshot
    @Published public private(set) var busy = false
    @Published public var consentSheetShown = false
    /// A clip the on-device detector flagged: the UI asks for a second, explicit confirmation.
    @Published public var sensitiveShareCandidate: ClipItem?
    @Published public private(set) var message: String?

    public let foreground: MobileSyncForegroundGate
    private let core: MobileAccountSync
    private let queue: DispatchQueue?
    private weak var history: HistoryViewModel?

    /// `runInline` = run operations on the calling thread (unit tests).
    public init(core: MobileAccountSync, foreground: MobileSyncForegroundGate, runInline: Bool = false) {
        self.core = core
        self.foreground = foreground
        self.queue = runInline ? nil : DispatchQueue(label: "com.clipfox.ios.account-sync", qos: .userInitiated)
        self.snapshot = core.snapshot()
    }

    /// Production wiring: settings in the app's (app group) defaults, keys in the Keychain, folder via
    /// security-scoped bookmark. Creates nothing until the user turns sync on.
    public static func makeDefault() -> MobileSyncViewModel {
        let root = ClipFoxAppGroup.resolveStorageRoot()
        let gate = MobileSyncForegroundGate()
        let core = MobileAccountSync(defaults: ClipFoxAppGroup.makeDefaults(for: root), keyStorage: .keychain,
                                     folderAccess: SecurityScopedFolderAccess(), foreground: gate)
        return MobileSyncViewModel(core: core, foreground: gate)
    }

    public func attach(history: HistoryViewModel) {
        self.history = history
    }

    public var isActive: Bool { snapshot.step == .active }

    // MARK: lifecycle (foreground only)

    public func sceneBecameActive() {
        foreground.isForeground = true
        switch snapshot.step {
        case .active, .awaitingApproval: syncNow()
        default: break
        }
    }

    public func sceneLeftForeground() {
        foreground.isForeground = false
    }

    // MARK: toggle and consent

    public func setEnabled(_ on: Bool) {
        if on {
            run({ $0.requestTurnOn() }) { [weak self] needsConsent in
                if needsConsent { self?.consentSheetShown = true }
            }
        } else {
            run { $0.turnOff() }
        }
    }

    public func answerConsent(accepted: Bool, automatic: Bool) {
        consentSheetShown = false
        let version = MobileSyncText.consentVersion
        run { $0.answerConsent(accepted: accepted, shownVersion: version, automatic: automatic) }
    }

    public func updateOptions(_ change: @escaping (inout MobileSyncOptions) -> Void) {
        run { $0.updateOptions(change) }
    }

    // MARK: folder

    public func folderPicked(_ url: URL) {
        run({ $0.setFolder(url) }) { [weak self] problem in
            guard let self, problem == nil else { return }
            self.runFolderOperation { $0.syncNow() }
        }
    }

    public func forgetFolder() {
        run { $0.forgetFolder() }
    }

    // MARK: setup and devices

    public func setUpFirstDevice() { runFolderOperation { $0.setUpFirstDevice() } }

    public func confirmRecoveryKey(typedA: String, typedB: String) {
        runFolderOperation { $0.confirmRecoveryKey(typedA: typedA, typedB: typedB) }
    }

    public func requestJoin() { runFolderOperation { $0.requestJoin() } }

    public func joinWithRecoveryKey(_ text: String) { runFolderOperation { $0.joinWithRecoveryKey(text) } }

    public func approve(deviceId: String, safetyCode: String) {
        runFolderOperation { $0.approve(deviceId: deviceId, safetyCode: safetyCode) }
    }

    public func deny(deviceId: String) { runFolderOperation { $0.deny(deviceId: deviceId) } }

    public func revoke(deviceId: String) { runFolderOperation { $0.revoke(deviceId: deviceId) } }

    public func rotateKeys() { runFolderOperation { $0.rotateKeys() } }

    public func leave() { run { $0.leave() } }

    // MARK: sync and share

    /// "Sync now" (and the round when the app opens). In automatic mode the clips saved since automatic sharing was
    /// turned on are offered; each one passes every filter.
    public func syncNow() {
        let clips = automaticCandidates()
        runFolderOperation { $0.syncNow(newClips: clips) }
    }

    /// "Send to my devices" for one saved clip.
    public func share(_ item: ClipItem, confirmSensitive: Bool = false) {
        let clip = MobileSyncClip(item: item, blob: history?.blob(for: item))
        run({ $0.share(clip, confirmSensitive: confirmSensitive) }) { [weak self] result in
            guard let self else { return }
            if result.needsConfirmation && !confirmSensitive {
                self.sensitiveShareCandidate = item
            }
            self.message = MobileSyncText.message(for: result.code)
        }
    }

    public func confirmSensitiveShare() {
        guard let item = sensitiveShareCandidate else { return }
        sensitiveShareCandidate = nil
        share(item, confirmSensitive: true)
    }

    public func clearMessage() { message = nil }

    // MARK: internals

    private func automaticCandidates() -> [MobileSyncClip] {
        guard snapshot.options.automatic, let since = snapshot.automaticSince, let history = history else { return [] }
        return history.items
            .filter { $0.createdAt > since && $0.source != .accountSync }
            .sorted { $0.createdAt > $1.createdAt }
            .prefix(50)
            .map { MobileSyncClip(item: $0, blob: history.blob(for: $0)) }
    }

    private func runFolderOperation(_ work: @escaping (MobileAccountSync) -> String?) {
        run(work) { [weak self] code in
            if let code = code { self?.message = MobileSyncText.message(for: code) }
        }
    }

    private func run<T>(_ work: @escaping (MobileAccountSync) -> T, completion: ((T) -> Void)? = nil) {
        busy = true
        let core = self.core
        let job = { () -> (T, MobileSyncSnapshot, [IncomingPayload]) in
            let result = work(core)
            return (result, core.snapshot(), core.takeReceived())
        }
        guard let queue = queue else {
            let output = job()
            apply(output.1, output.2)
            completion?(output.0)
            return
        }
        queue.async {
            let output = job()
            DispatchQueue.main.async { [weak self] in
                self?.apply(output.1, output.2)
                completion?(output.0)
            }
        }
    }

    private func apply(_ snap: MobileSyncSnapshot, _ received: [IncomingPayload]) {
        busy = false
        snapshot = snap
        guard !received.isEmpty, let history = history else { return }
        var added = 0
        for payload in received {
            if case .added(_)? = history.ingest(payload, source: .accountSync) { added += 1 }
        }
        if added > 0 { message = added == 1 ? "Received 1 clip from your devices" : "Received \(added) clips from your devices" }
    }
}
