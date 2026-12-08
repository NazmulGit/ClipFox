// AccountSyncPanel.swift — the pure logic behind the macOS Settings view for account sync (CF-SM1 part 2).
//
// Everything a test can check lives here: the versioned consent text, the toggle / consent state machine, the setup step
// shown for a given state, folder validation, code-only status labels, the persisted engine state and device id in
// UserDefaults, the inbox that merges received clips into the local ClipStore, and building a share candidate from a
// stored clip. No AppKit, no network, no logging. While sync is OFF (or consent is missing) nothing here creates an engine,
// a relay, a key or a file: the app only builds those after `AccountSyncPanelLogic.canBuildEngine` is true.

import Foundation

// MARK: - Consent text (versioned with AccountSyncSettings.currentConsentVersion)

public enum AccountSyncConsentText {
    /// The consent text for `AccountSyncSettings.currentConsentVersion`. Changing it means bumping that version.
    public static let version = AccountSyncSettings.currentConsentVersion
    public static let title = "Turn on account sync?"
    public static let body = """
    Account sync shares the clips you choose with your other devices through a folder you pick yourself \
    (for example iCloud Drive, OneDrive, Google Drive, Dropbox or a NAS share). There is no ClipFox server: \
    ClipFox never uploads anything itself, and a hosted sign-in or relay service is not part of this release.

    • Off by default. Nothing is read, written or scanned until you accept this and choose a folder.
    • End-to-end encrypted on this device. The folder and its cloud provider see only encrypted files.
    • Only trusted devices can read your clips. A new device joins only when one of your devices approves it after \
    comparing a safety code, or when you enter your recovery key. An email or cloud sign-in never grants access.
    • You decide what is shared: manual sharing by default, automatic sharing only if you turn it on. Locked clips, \
    copy buffers, file references, clips received from other devices and capture markers are never shared. Clips that \
    look like card numbers, IBANs, private keys, API tokens or one-time codes need your explicit confirmation.
    • You can remove a device at any time; ClipFox then rotates the keys so it cannot read anything shared later.
    • Size, count and retention limits apply. Turn sync off at any time; Leave removes this device's keys.
    """
    /// The text a user accepts, with its version (recorded with the acceptance time in AccountSyncSettings.consent).
    public static var versioned: String { "v\(version)\n" + title + "\n" + body }
}

// MARK: - Setup steps and the toggle / consent state machine

/// What the settings view shows for the current state.
public enum AccountSyncSetupStep: String, Equatable, Sendable, CaseIterable {
    /// Toggle off; nothing exists.
    case off
    /// The user switched the toggle on but has not accepted the (current) consent text yet.
    case needsConsent
    /// Consent recorded, but no folder chosen (or the folder is not usable).
    case needsFolder
    /// Folder chosen: "Set up as first device" or "Join from another device" / "Join with recovery key".
    case chooseRole
    /// First device: the recovery key is shown and two groups must be typed back.
    case confirmRecoveryKey
    /// Join requested: show the safety code and wait for a trusted device.
    case awaitingApproval
    case active
    case possibleTampering
    case removedFromSync
}

public enum AccountSyncToggleAction: Equatable, Sendable {
    /// Show the consent sheet (nothing is recorded yet).
    case showConsent
    /// Consent for the current version exists: turn on with this mode, no sheet.
    case turnOn(AccountSyncMode)
    case turnOff
    /// The toggle already matches the state.
    case unchanged
}

public enum AccountSyncPanelLogic {
    /// The toggle was flipped. Turning on always goes through the consent sheet unless the current consent version was
    /// already accepted; turning off never needs confirmation.
    public static func toggleAction(wantOn: Bool, settings: AccountSyncSettings) -> AccountSyncToggleAction {
        if wantOn {
            if settings.isOn { return .unchanged }
            return settings.hasValidConsent ? .turnOn(.manualOnly) : .showConsent
        }
        return settings.mode == .off ? .unchanged : .turnOff
    }

    /// The consent sheet's result. Declining (or a version mismatch) keeps sync OFF and records nothing.
    /// Returns the new settings; the caller saves them.
    public static func applyConsent(accepted: Bool, shownVersion: Int, mode: AccountSyncMode, settings: AccountSyncSettings,
                                    now: Date) -> AccountSyncSettings {
        var s = settings
        guard accepted, shownVersion == AccountSyncSettings.currentConsentVersion, mode != .off else {
            if !s.hasValidConsent { s.turnOff() }
            return s
        }
        // turnOn only throws for mode == .off, excluded above
        try? s.turnOn(mode, now: now)
        return s
    }

    /// Engine, relay and key store may only be created when this is true.
    public static func canBuildEngine(settings: AccountSyncSettings, folderPath: String?) -> Bool {
        guard settings.isOn, let p = folderPath else { return false }
        return AccountSyncFolderCheck.validate(p) == nil
    }

    /// The step shown for a state. `engineStatus` is nil while no engine exists.
    public static func step(settings: AccountSyncSettings, folderPath: String?, engineStatus: AccountSyncStatus?,
                            consentSheetRequested: Bool = false) -> AccountSyncSetupStep {
        if !settings.isOn { return consentSheetRequested ? .needsConsent : .off }
        guard let p = folderPath, AccountSyncFolderCheck.validate(p) == nil else { return .needsFolder }
        switch engineStatus {
        case nil, .off?: return .chooseRole
        case .awaitingRecoveryConfirmation?: return .confirmRecoveryKey
        case .awaitingApproval?: return .awaitingApproval
        case .active?: return .active
        case .possibleTampering?: return .possibleTampering
        case .removedFromSync?: return .removedFromSync
        }
    }

    /// Status line: fixed wording plus stable codes. Never clip content, device names, keys or paths.
    public static func statusLabel(step: AccountSyncSetupStep, lastRound: AccountSyncRoundResult?, lastCode: String?) -> String {
        var parts: [String]
        switch step {
        case .off: parts = ["Off"]
        case .needsConsent: parts = ["Off · waiting for consent"]
        case .needsFolder: parts = ["On · choose a folder"]
        case .chooseRole: parts = ["On · set up this device"]
        case .confirmRecoveryKey: parts = ["On · confirm the recovery key"]
        case .awaitingApproval: parts = ["On · waiting for approval"]
        case .active: parts = ["Active"]
        case .possibleTampering: parts = ["Stopped · POSSIBLE_TAMPERING"]
        case .removedFromSync: parts = ["Stopped · REMOVED_FROM_SYNC"]
        }
        if let r = lastRound, step == .active {
            parts.append("last round: sent \(r.sent), received \(r.received), dropped \(r.dropped)")
        }
        if let c = lastCode, isCode(c) { parts.append(c) }
        return parts.joined(separator: " · ")
    }

    /// A stable code: uppercase letters, digits, underscores, optional "(n)" suffix, at most 64 characters.
    public static func isCode(_ s: String) -> Bool {
        guard !s.isEmpty, s.count <= 64 else { return false }
        var body = Substring(s)
        if let open = s.firstIndex(of: "("), s.hasSuffix(")") {
            let inner = s[s.index(after: open)..<s.index(before: s.endIndex)]
            guard !inner.isEmpty, inner.allSatisfy({ $0.isASCII && $0.isNumber }) else { return false }
            body = s[s.startIndex..<open]
        }
        guard let first = body.first, first.isASCII, first.isUppercase else { return false }
        return body.allSatisfy { $0.isASCII && ($0.isUppercase || $0.isNumber || $0 == "_") }
    }

    /// The code of an error for the status line (unknown errors become a generic code, never their description).
    public static func code(of error: Error) -> String { accountSyncErrorCode(error) ?? "ERROR" }
}

// MARK: - Folder validation

public enum AccountSyncFolderCheck {
    public static let empty = "FOLDER_EMPTY"
    public static let notAbsolute = "FOLDER_NOT_ABSOLUTE"
    public static let missing = "FOLDER_MISSING"
    public static let notDirectory = "FOLDER_NOT_DIRECTORY"
    public static let insideAccountData = "FOLDER_INSIDE_SYNC_DATA"

    /// nil = usable. The folder must be an existing directory chosen by the user; the relay keeps its files in a
    /// "ClipFox Account Sync" folder inside it. Choosing a folder inside that data folder (or its sub-folders) is refused.
    public static func validate(_ path: String, fileManager: FileManager = .default) -> String? {
        let trimmed = path.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty { return empty }
        guard trimmed.hasPrefix("/") else { return notAbsolute }
        let url = URL(fileURLWithPath: trimmed).standardizedFileURL
        let comps = url.pathComponents
        if let i = comps.firstIndex(of: AccountSyncFolderNames.directoryName), i < comps.count - 1 { return insideAccountData }
        var isDir: ObjCBool = false
        guard fileManager.fileExists(atPath: url.path, isDirectory: &isDir) else { return missing }
        return isDir.boolValue ? nil : notDirectory
    }
}

// MARK: - UserDefaults stores (separate keys; never the existing ClipFox Sync settings)

/// Persisted engine state (ids, hashes, counters only; see AccountSyncPersistedState) as JSON in one UserDefaults key.
public final class UserDefaultsAccountSyncStateStore: AccountSyncStateStore {
    public static let key = "accountSyncState.v1"
    private let defaults: UserDefaults
    public init(defaults: UserDefaults) { self.defaults = defaults }

    public func load() -> AccountSyncPersistedState? {
        guard let d = defaults.data(forKey: Self.key), d.count <= 4 << 20 else { return nil }
        return try? JSONDecoder().decode(AccountSyncPersistedState.self, from: d)
    }

    public func save(_ state: AccountSyncPersistedState) {
        if let d = try? JSONEncoder().encode(state) { defaults.set(d, forKey: Self.key) }
    }

    public func clear() { defaults.removeObject(forKey: Self.key) }
}

/// The account-sync folder path and this device's account-sync id (separate from the ClipFox Sync device id).
/// Holds only a UserDefaults reference (thread-safe), hence `@unchecked Sendable`.
public final class AccountSyncLocalPrefs: @unchecked Sendable {
    public static let folderKey = "accountSyncFolderPath.v1"
    public static let deviceIdKey = "accountSyncDeviceId.v1"
    private let defaults: UserDefaults
    public init(defaults: UserDefaults) { self.defaults = defaults }

    public var folderPath: String? {
        get { defaults.string(forKey: Self.folderKey).flatMap { $0.isEmpty ? nil : $0 } }
        set {
            if let v = newValue, !v.isEmpty { defaults.set(v, forKey: Self.folderKey) } else { defaults.removeObject(forKey: Self.folderKey) }
        }
    }

    /// The stored id when it is canonical; otherwise a new one is created and stored. Call only after consent.
    public func deviceIdCreatingIfNeeded() -> String {
        if let v = defaults.string(forKey: Self.deviceIdKey), AccountSyncIds.isCanonicalDeviceId(v) { return v }
        let id = AccountSyncIds.newDeviceId()
        defaults.set(id, forKey: Self.deviceIdKey)
        return id
    }

    /// "Leave": the next setup starts with a fresh device id.
    public func forgetDeviceId() { defaults.removeObject(forKey: Self.deviceIdKey) }
}

// MARK: - Inbox: received clips go into the local ClipStore

/// Merges received clips into a ClipStore through a private SyncEngine instance (no state directory, so the ClipFox Sync
/// folder state is never touched). A tombstone only stops a later copy of the same content from being imported here; it
/// does not delete a local clip in this release. Content hashes of received clips are remembered (in memory) so the
/// settings view never offers them for sharing again.
public final class AccountSyncClipStoreInbox: AccountSyncInbox {
    private let merger: SyncEngine
    private let lock = NSLock()
    private var tombstonedHashes: Set<String> = []
    private var receivedHashes: Set<String> = []
    public private(set) var importedCount = 0

    public init(store: ClipStore, deviceId: String) {
        merger = SyncEngine(store: store, stateDirectory: nil, deviceID: deviceId)
    }

    public func wasReceived(contentHash: String) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return receivedHashes.contains(contentHash)
    }

    public func receive(_ clip: AccountSyncReceivedClip) -> AccountSyncInboxResult {
        lock.lock()
        let hash = clip.clip.contentHash
        if tombstonedHashes.contains(hash) { lock.unlock(); return .tombstoned }
        receivedHashes.insert(hash)
        lock.unlock()
        var c = clip.clip
        var groups: [SyncGroup] = []
        if let g = clip.groupName, !g.isEmpty {
            groups = [SyncGroup(uid: "g1", name: g)]
            c.groupUID = "g1"
        } else {
            c.groupUID = nil
        }
        let snap = SyncSnapshot(deviceID: clip.senderId, deviceName: "", createdAt: Date().timeIntervalSince1970, groups: groups, clips: [c])
        guard let summary = try? merger.merge(snap, honourTombstones: false) else { return .alreadyPresent }
        if summary.imported > 0 {
            lock.lock(); importedCount += summary.imported; lock.unlock()
            return .imported
        }
        return .alreadyPresent
    }

    public func applyTombstone(deletedItemId: String?, deletedHash: String?) {
        guard let h = deletedHash else { return }
        lock.lock(); tombstonedHashes.insert(h); lock.unlock()
    }
}

// MARK: - Share candidate from a stored clip

public enum AccountSyncCandidateBuilder {
    /// Builds the candidate for "Share this clip now". `formats` nil means the clip is locked (no plaintext available).
    public static func candidate(clip: Clip, formats: [ClipFormat]?, groupName: String?, groupLocked: Bool,
                                 received: Bool) -> AccountSyncOutboundCandidate {
        let syncFormats = (formats ?? []).map { SyncFormat(type: $0.type, data: $0.data) }
        return AccountSyncOutboundCandidate(
            formats: syncFormats, description: clip.text, quickPasteText: clip.quickPasteText, date: clip.date,
            lastPasteDate: clip.lastPasteDate, neverAutoDelete: clip.dontAutoDelete, groupName: groupName,
            isLocked: clip.isLocked || formats == nil, groupLocked: groupLocked,
            sourceApp: clip.sourceApp.isEmpty ? nil : clip.sourceApp, received: received)
    }

    /// Reads one clip from the store and builds its candidate: locked clips (or clips in a locked group) carry no formats
    /// and are refused by the outbound filter; clips that arrived through account sync are marked `received`.
    public static func fromStore(_ store: ClipStore, clipID: Int64, inbox: AccountSyncClipStoreInbox?) throws -> AccountSyncOutboundCandidate? {
        guard let clip = try store.clip(id: clipID), !clip.isGroup else { return nil }
        var groupName: String?
        var groupLocked = false
        if clip.parentID != ClipConstants.topLevelParent, let g = try store.clip(id: clip.parentID) {
            groupName = g.text
            groupLocked = g.isLocked
        }
        let formats = (clip.isLocked || groupLocked) ? nil : try store.unlockedFormats(clipID: clipID)
        var received = false
        if let f = formats, let inbox {
            received = inbox.wasReceived(contentHash: SyncHash.contentHash(f.map { ($0.type, $0.data) }))
        }
        return candidate(clip: clip, formats: formats, groupName: groupName, groupLocked: groupLocked, received: received)
    }

    /// Clips newer than `since` (newest first, at most `limit`), for automatic sharing on "Sync now".
    public static func newClipIDs(_ store: ClipStore, since: Date, limit: Int = 50) throws -> [Int64] {
        try store.clips(ClipFilter(limit: max(1, limit))).filter { !$0.isGroup && $0.date > since }.map(\.id)
    }

    /// A short, single-line title for the clip picker (the user's own clip, shown only in their own Settings window).
    public static func pickerTitle(_ clip: Clip, maxChars: Int = 60) -> String {
        if clip.isLocked { return "Locked clip" }
        let flat = clip.text.split(whereSeparator: { $0.isNewline }).joined(separator: " ").trimmingCharacters(in: .whitespaces)
        if flat.isEmpty { return "Clip without text" }
        return flat.count <= maxChars ? flat : String(flat.prefix(maxChars)) + "…"
    }
}
