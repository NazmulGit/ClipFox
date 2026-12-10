// ClipFox for iPhone - account sync (CF-IOS2) over the shared ClipFoxCore AccountSync engine (CF-SM1).
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Rules this type enforces (covered by AccountSyncMobileTests):
//  - Default OFF. Until the user accepts the consent text (current version) nothing is created: no device id, no key,
//    no folder bookmark, no relay file, no engine.
//  - Transport = a folder the user picked with the system document picker (UIDocumentPickerViewController). Only a
//    security-scoped bookmark of it is stored; access is started for one operation and stopped right after it.
//    There is no ClipFox server and no network code: the user's own file provider (iCloud Drive, a cloud drive app,
//    a file server) moves the encrypted files.
//  - Foreground only. Every operation that touches the folder runs only while the app is in the foreground
//    (`MobileSyncForegroundGate`); otherwise it does nothing and reports FOREGROUND_ONLY. There is no timer, no
//    background task and no background refresh. The clipboard is never read: only clips already saved in ClipFox
//    (Paste button / Share sheet) can be shared.
//  - Not thread-safe: call it from one serial queue (MobileSyncViewModel does).
//
// The public API uses only ClipFoxMobileCore types; ClipFoxSyncCore (the shared macOS/iOS sync sources) stays an
// implementation detail of this framework.

import ClipFoxSyncCore
import Foundation
import Security

// MARK: - Public mobile types

public enum MobileSyncStep: String, Equatable, Sendable, CaseIterable {
    case off
    case needsConsent
    case needsFolder
    case chooseRole
    case confirmRecoveryKey
    case awaitingApproval
    case active
    case possibleTampering
    case removedFromSync
}

public enum MobileSyncText {
    /// The exact test-level label shown in the UI and written in the evidence.
    public static let testLevel = "simulator + CI only, not tested on a physical iPhone"
    public static var consentVersion: Int { AccountSyncSettings.currentConsentVersion }
    public static var consentTitle: String { AccountSyncConsentText.title }
    public static var consentBody: String { AccountSyncConsentText.body }
    public static var syncFolderName: String { AccountSyncFolderNames.directoryName }

    /// iPhone-specific limits, shown on the consent screen and in Settings.
    public static let iPhoneLimits = """
    On iPhone, sync runs only while ClipFox is open in the foreground: when you open ClipFox or tap Sync now. \
    iOS gives apps no background clipboard access, so ClipFox never captures what you copy in the background. \
    ClipFox registers no background refresh or background task: nothing is sent or received while ClipFox is \
    closed, and iOS background refresh, which runs only when the system decides, is not relied on. \
    You can share only clips already saved in ClipFox (Paste button or Share sheet).
    """

    public static let folderHint = """
    Choose a folder in the Files app that your own cloud drive or file server keeps in sync (for example a folder \
    in iCloud Drive). ClipFox keeps its encrypted files in a "ClipFox Account Sync" folder inside it. ClipFox has \
    no server and makes no network connections; your file provider moves the files.
    """

    /// Plain-English text for the stable codes shown in the status line (unknown codes are shown as they are).
    public static func message(for code: String) -> String {
        switch code {
        case MobileSyncCode.foregroundOnly: return "Sync runs only while ClipFox is open."
        case MobileSyncCode.syncOff: return "Account sync is off."
        case MobileSyncCode.notSetUp: return "Choose a folder first."
        case MobileSyncCode.folderUnavailable: return "The sync folder cannot be opened. Choose it again."
        case MobileSyncCode.typeNotShared: return "Files are not shared from iPhone; text, links and images are."
        case MobileSyncCode.shared: return "Sent to your devices."
        case MobileSyncCode.needsConfirmation: return "This clip looks sensitive. Confirm to share it."
        case MobileSyncCode.received: return "Clips received from your devices are not sent again."
        case MobileSyncCode.locked: return "Locked clips are never shared."
        case "SAFETY_CODE_MISMATCH": return "The safety code does not match. Nothing was changed."
        case "JOIN_EXPIRED": return "The join request expired. Ask the other device to try again."
        case "ITEM_TOO_LARGE": return "The clip is larger than the size limit."
        case "RECOVERY_KEY_WRONG": return "The recovery key is not correct."
        case "RECOVERY_CONFIRMATION_MISMATCH": return "The typed groups do not match the recovery key."
        case "DEVICE_LIMIT": return "The device limit is reached."
        case "POSSIBLE_TAMPERING": return "Sync stopped: the folder contents look tampered with."
        case "MODE_MANUAL_ONLY": return "Automatic sharing is off."
        case "TYPE_EXCLUDED": return "This kind of clip is not shared (see Share options)."
        case "DEVICE_APPROVED": return "Device approved."
        case "DEVICE_DENIED": return "Join request denied."
        case "DEVICE_REVOKED": return "Device removed. Keys were rotated."
        case "KEYS_ROTATED": return "Keys rotated."
        case "LEFT_SYNC": return "This iPhone left sync. Its keys were deleted."
        default:
            if code.hasPrefix("FOLDER_") { return "This folder cannot be used (\(code))." }
            return code
        }
    }
}

/// Stable codes produced by the iPhone layer (the engine's own codes pass through unchanged).
public enum MobileSyncCode {
    public static let foregroundOnly = "FOREGROUND_ONLY"
    public static let syncOff = "SYNC_OFF"
    public static let notSetUp = "NOT_SET_UP"
    public static let folderUnavailable = "FOLDER_UNAVAILABLE"
    public static let bookmarkFailed = "FOLDER_BOOKMARK_FAILED"
    public static let typeNotShared = "TYPE_NOT_SHARED_FROM_IPHONE"
    public static var shared: String { AccountSyncFilterCode.allowed }
    public static var needsConfirmation: String { AccountSyncFilterCode.needsConfirmation }
    public static var received: String { AccountSyncFilterCode.hardReceived }
    public static var locked: String { AccountSyncFilterCode.hardLocked }
}

public struct MobileSyncDevice: Identifiable, Equatable, Sendable {
    public let id: String
    public let name: String
    public let platform: String
    public let isActive: Bool
    public let isThisDevice: Bool
    public let viaRecoveryKey: Bool
}

/// A device asking to join. The approver types the safety code shown on that device; the expected code is never
/// shown here, so approving always means comparing the two screens.
public struct MobileSyncPendingJoin: Identifiable, Equatable, Sendable {
    public let id: String
    public let name: String
    public let platform: String
    public let requestedAt: Date
}

public struct MobileSyncRecoverySetup: Equatable, Sendable {
    public let recoveryKey: String
    /// 0-based indexes of the two groups the user types back.
    public let groupA: Int
    public let groupB: Int
}

public struct MobileSyncRound: Equatable, Sendable {
    public var sent = 0
    public var received = 0
    public var dropped = 0
}

/// The settings the iPhone shows. Values are clamped to the shared hard limits when saved.
public struct MobileSyncOptions: Equatable, Sendable {
    public var automatic: Bool
    public var deviceName: String
    public var syncText: Bool
    public var syncLinks: Bool
    public var syncImages: Bool
    public var retentionDays: Int
    public var maxItems: Int
    public var maxDevices: Int
    public var textItemMaxBytes: Int
    public var imageItemMaxBytes: Int
    public var detectPaymentCards: Bool
    public var detectIbans: Bool
    public var detectPrivateKeys: Bool
    public var detectApiTokens: Bool
    public var detectOneTimeCodes: Bool
    public var detectHighEntropy: Bool
}

public enum MobileSyncChoices {
    public static var retentionDays: [Int] { AccountSyncLimits.retentionChoices }
    public static let maxItems = [100, 500, 2_000, 5_000]
    public static let textItemBytes = [64 << 10, 256 << 10, 1 << 20, 4 << 20]
    public static let imageItemBytes = [1 << 20, 4 << 20, 8 << 20, 16 << 20]
    public static var minDevices: Int { 2 }
    public static var hardMaxDevices: Int { AccountSyncLimits.hardMaxDevices }
    public static var hardMaxItems: Int { AccountSyncLimits.hardMaxItems }
    public static var hardItemBytes: Int { AccountSyncLimits.hardItemBytes }
    public static var hardMaxRetentionDays: Int { AccountSyncLimits.hardMaxRetentionDays }
}

/// A clip already saved in ClipFox, offered for sharing (with its decrypted bytes for images).
public struct MobileSyncClip: Sendable {
    public let item: ClipItem
    public let blob: Data?
    public init(item: ClipItem, blob: Data?) {
        self.item = item
        self.blob = blob
    }
}

public struct MobileSyncShareResult: Equatable, Sendable {
    public let code: String
    public var isShared: Bool { code == AccountSyncFilterCode.allowed }
    public var needsConfirmation: Bool { code == AccountSyncFilterCode.needsConfirmation }
}

public struct MobileSyncSnapshot: Equatable, Sendable {
    public var step: MobileSyncStep
    public var isOn: Bool
    public var hasConsentRecord: Bool
    public var hasFolder: Bool
    public var folderName: String?
    public var options: MobileSyncOptions
    public var statusText: String
    public var lastCode: String?
    public var lastRound: MobileSyncRound?
    public var devices: [MobileSyncDevice]
    public var pendingJoins: [MobileSyncPendingJoin]
    public var recovery: MobileSyncRecoverySetup?
    public var joinSafetyCode: String?
    public var fingerprint: String?
    public var thisDeviceId: String?
    /// Automatic mode offers only clips saved after this time.
    public var automaticSince: Date?
}

public enum MobileSyncKeyStorage {
    /// Keychain, this device only, readable after first unlock, never synchronizable.
    case keychain
    /// Unit tests only: keys live in memory.
    case inMemoryForTests
}

/// Whether the app is in the foreground. Set by the app from its scene phase; read by the sync queue.
public final class MobileSyncForegroundGate: @unchecked Sendable {
    private let lock = NSLock()
    private var value: Bool

    /// Starts as NOT foreground: nothing runs until the app reports that its scene is active.
    public init(isForeground: Bool = false) {
        value = isForeground
    }

    public var isForeground: Bool {
        get { lock.lock(); defer { lock.unlock() }; return value }
        set { lock.lock(); value = newValue; lock.unlock() }
    }
}

// MARK: - Folder access (user-chosen folder, security-scoped bookmark)

public protocol MobileSyncFolderAccess: AnyObject {
    /// Bookmark for a folder URL the user picked (called while access to it is started).
    func makeBookmark(for url: URL) throws -> Data
    func resolveBookmark(_ data: Data) throws -> (url: URL, isStale: Bool)
    /// Returns true when access was started and must be balanced by `stopAccessing`.
    func startAccessing(_ url: URL) -> Bool
    func stopAccessing(_ url: URL)
}

/// Production folder access for a folder chosen with UIDocumentPickerViewController: a security-scoped URL, kept as
/// bookmark data (iOS bookmarks of picked URLs carry the security scope implicitly).
public final class SecurityScopedFolderAccess: MobileSyncFolderAccess {
    public init() {}

    public func makeBookmark(for url: URL) throws -> Data {
        try url.bookmarkData(options: .minimalBookmark, includingResourceValuesForKeys: nil, relativeTo: nil)
    }

    public func resolveBookmark(_ data: Data) throws -> (url: URL, isStale: Bool) {
        var stale = false
        let url = try URL(resolvingBookmarkData: data, options: [], relativeTo: nil, bookmarkDataIsStale: &stale)
        return (url, stale)
    }

    public func startAccessing(_ url: URL) -> Bool { url.startAccessingSecurityScopedResource() }

    public func stopAccessing(_ url: URL) { url.stopAccessingSecurityScopedResource() }
}

// MARK: - Keychain backends (internal)

/// SecItem generic passwords: this device only, after first unlock, never synchronizable.
final class MobileSecItemKeychainBackend: KeychainBackend, @unchecked Sendable {
    private func base(_ service: String, _ account: String) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: service,
         kSecAttrAccount as String: account]
    }

    func read(service: String, account: String) -> KeychainReadResult {
        var query = base(service, account)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return .notFound }
        guard status == errSecSuccess, let data = result as? Data else { return .failed(status) }
        return .found(data)
    }

    func write(_ data: Data, service: String, account: String) throws {
        let query = base(service, account)
        let update: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        var status = SecItemUpdate(query as CFDictionary, update as CFDictionary)
        if status == errSecItemNotFound {
            var add = query
            for (key, value) in update { add[key] = value }
            add[kSecAttrSynchronizable as String] = kCFBooleanFalse
            status = SecItemAdd(add as CFDictionary, nil)
        }
        guard status == errSecSuccess else { throw KeychainBackendError(status: status) }
    }

    func exists(service: String, account: String) -> Bool {
        var query = base(service, account)
        query[kSecReturnAttributes as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        return SecItemCopyMatching(query as CFDictionary, nil) == errSecSuccess
    }

    func delete(service: String, account: String) {
        SecItemDelete(base(service, account) as CFDictionary)
    }
}

/// Test backend that can count its items (proves "nothing is created while OFF" and "Leave deletes the keys").
final class MobileCountingKeychainBackend: KeychainBackend, @unchecked Sendable {
    private let lock = NSLock()
    private var items: [String: Data] = [:]

    var count: Int { lock.lock(); defer { lock.unlock() }; return items.count }

    private static func key(_ s: String, _ a: String) -> String { s + "\u{0}" + a }

    func read(service: String, account: String) -> KeychainReadResult {
        lock.lock(); defer { lock.unlock() }
        return items[Self.key(service, account)].map { .found($0) } ?? .notFound
    }

    func write(_ data: Data, service: String, account: String) throws {
        lock.lock(); defer { lock.unlock() }
        items[Self.key(service, account)] = data
    }

    func exists(service: String, account: String) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return items[Self.key(service, account)] != nil
    }

    func delete(service: String, account: String) {
        lock.lock(); defer { lock.unlock() }
        items[Self.key(service, account)] = nil
    }
}

// MARK: - Inbox and format mapping (internal)

/// Collects verified, decrypted clips during a round; the view model adds them to the history afterwards
/// (source `.accountSync`). A tombstone only stops a later copy of the same content from coming in.
final class MobileSyncInbox: AccountSyncInbox {
    private var pending: [IncomingPayload] = []
    private var tombstoned: Set<String> = []
    private(set) var unsupported = 0

    func receive(_ clip: AccountSyncReceivedClip) -> AccountSyncInboxResult {
        if tombstoned.contains(clip.clip.contentHash) { return .tombstoned }
        guard let payload = MobileSyncMapping.payload(from: clip.clip) else {
            unsupported += 1
            return .alreadyPresent
        }
        pending.append(payload)
        return .imported
    }

    func applyTombstone(deletedItemId: String?, deletedHash: String?) {
        if let hash = deletedHash { tombstoned.insert(hash) }
    }

    func take() -> [IncomingPayload] {
        defer { pending = [] }
        return pending
    }
}

enum MobileSyncMapping {
    /// A received clip as an iPhone history item: web link, else plain text, else an image. Other formats
    /// (rich text only, PDF, files) are not stored on iPhone.
    static func payload(from clip: SyncClip) -> IncomingPayload? {
        func bytes(_ type: String) -> Data? {
            clip.formats.first { $0.type == type && !$0.data.isEmpty }?.data
        }
        if let data = bytes(ClipUTI.url),
           let string = String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines),
           let url = URL(string: string), let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http" {
            return .url(url)
        }
        if let data = bytes(ClipUTI.plainText), let text = String(data: data, encoding: .utf8), !text.isEmpty {
            return .text(text)
        }
        for type in ClipUTI.imageTypes {
            if let data = bytes(type) { return .image(data, typeIdentifier: type) }
        }
        return nil
    }

    /// The outbound candidate for a saved clip. Text, links and images only; files are not shared from iPhone.
    static func candidate(for clip: MobileSyncClip) -> AccountSyncOutboundCandidate? {
        let item = clip.item
        var formats: [SyncFormat] = []
        var description = item.text ?? ""
        switch item.kind {
        case .text:
            guard let text = item.text, !text.isEmpty else { return nil }
            formats = [SyncFormat(type: ClipUTI.plainText, data: Data(text.utf8))]
        case .url:
            guard let text = item.text, !text.isEmpty else { return nil }
            formats = [SyncFormat(type: ClipUTI.url, data: Data(text.utf8)),
                       SyncFormat(type: ClipUTI.plainText, data: Data(text.utf8))]
        case .image:
            guard let blob = clip.blob, !blob.isEmpty, ClipUTI.imageTypes.contains(item.typeIdentifier) else { return nil }
            formats = [SyncFormat(type: item.typeIdentifier, data: blob)]
            description = item.fileName ?? "Image"
        case .file:
            return nil
        }
        return AccountSyncOutboundCandidate(
            formats: formats, description: description, date: item.createdAt, lastPasteDate: item.lastUsedAt,
            neverAutoDelete: item.isPinned, received: item.source == .accountSync)
    }
}

// MARK: - The iPhone account-sync controller

public final class MobileAccountSync {
    public static let folderBookmarkKey = "accountSyncFolderBookmark.v1"
    public static let automaticSinceKey = "accountSyncAutomaticSince.v1"
    public static let defaultDeviceName = "iPhone"
    public static let platform = "ios"

    private let defaults: UserDefaults
    private let settingsStore: UserDefaultsAccountSyncSettingsStore
    private let stateStore: UserDefaultsAccountSyncStateStore
    private let prefs: AccountSyncLocalPrefs
    private let keys: AccountSyncKeychainKeyStore
    private let countingBackend: MobileCountingKeychainBackend?
    private let folderAccess: MobileSyncFolderAccess
    private let foreground: MobileSyncForegroundGate
    private let now: () -> Date

    private var settings: AccountSyncSettings
    private var consentRequested = false
    private var engine: AccountSyncEngine?
    private var relay: AccountSyncFolderRelay?
    private var inbox: MobileSyncInbox?
    private var engineFolderPath: String?
    private var recovery: AccountSyncRecoveryKeySetup?
    private var ticket: AccountSyncJoinTicket?
    private var pending: [AccountSyncPendingJoin] = []
    private var lastRound: AccountSyncRoundResult?
    private var folderName: String?
    public private(set) var lastCode: String?

    /// Creates nothing: it only reads the (default OFF) settings.
    public init(defaults: UserDefaults, keyStorage: MobileSyncKeyStorage = .keychain,
                folderAccess: MobileSyncFolderAccess = SecurityScopedFolderAccess(),
                foreground: MobileSyncForegroundGate, now: @escaping () -> Date = { Date() }) {
        let store = UserDefaultsAccountSyncSettingsStore(defaults: defaults)
        self.defaults = defaults
        self.settingsStore = store
        self.stateStore = UserDefaultsAccountSyncStateStore(defaults: defaults)
        self.prefs = AccountSyncLocalPrefs(defaults: defaults)
        switch keyStorage {
        case .keychain:
            countingBackend = nil
            keys = AccountSyncKeychainKeyStore(backend: MobileSecItemKeychainBackend())
        case .inMemoryForTests:
            let backend = MobileCountingKeychainBackend()
            countingBackend = backend
            keys = AccountSyncKeychainKeyStore(backend: backend)
        }
        self.folderAccess = folderAccess
        self.foreground = foreground
        self.now = now
        self.settings = store.load()
    }

    /// Test support: number of key items (nil with the real Keychain).
    public var keyItemCountForTests: Int? { countingBackend?.count }

    public var isOn: Bool { settings.isOn }

    private var automaticSince: Date? {
        get { defaults.object(forKey: Self.automaticSinceKey) as? Date }
        set {
            if let value = newValue { defaults.set(value, forKey: Self.automaticSinceKey) }
            else { defaults.removeObject(forKey: Self.automaticSinceKey) }
        }
    }

    // MARK: consent

    /// The toggle was switched on. Returns true when the consent screen must be shown (nothing is recorded yet).
    @discardableResult
    public func requestTurnOn() -> Bool {
        switch AccountSyncPanelLogic.toggleAction(wantOn: true, settings: settings) {
        case .showConsent:
            consentRequested = true
            return true
        case .turnOn(let mode):
            var next = settings
            _ = next.setMode(mode)
            save(next)
            return false
        case .turnOff, .unchanged:
            return false
        }
    }

    /// The consent screen's answer. Declining (or a stale consent version) keeps sync OFF and records nothing.
    public func answerConsent(accepted: Bool, shownVersion: Int, automatic: Bool) {
        consentRequested = false
        let next = AccountSyncPanelLogic.applyConsent(
            accepted: accepted, shownVersion: shownVersion, mode: automatic ? .automatic : .manualOnly,
            settings: settings, now: now())
        save(next)
        if next.isOn && next.mode == .automatic { automaticSince = now() }
        lastCode = next.isOn ? nil : (accepted ? "CONSENT_VERSION_MISMATCH" : nil)
    }

    /// Stops everything. Keys, the folder choice and the relay files stay; "Leave" removes this device.
    public func turnOff() {
        consentRequested = false
        if let e = engine {
            e.turnOff()
            settings = e.settings
        } else {
            var next = settings
            next.turnOff()
            save(next)
        }
        dropEngine()
        lastCode = nil
    }

    // MARK: options

    public func updateOptions(_ change: (inout MobileSyncOptions) -> Void) {
        var options = Self.options(from: settings)
        let before = options
        change(&options)
        guard options != before else { return }
        var next = settings
        if options.automatic != before.automatic, next.isOn {
            _ = next.setMode(options.automatic ? .automatic : .manualOnly)
            if options.automatic { automaticSince = now() }
        }
        next.deviceName = options.deviceName
        next.syncText = options.syncText
        next.syncLinks = options.syncLinks
        next.syncImages = options.syncImages
        next.retentionDays = options.retentionDays
        next.maxItems = options.maxItems
        next.maxDevices = options.maxDevices
        next.textItemMaxBytes = options.textItemMaxBytes
        next.imageItemMaxBytes = options.imageItemMaxBytes
        next.sensitive.paymentCards = options.detectPaymentCards
        next.sensitive.ibans = options.detectIbans
        next.sensitive.privateKeys = options.detectPrivateKeys
        next.sensitive.apiTokens = options.detectApiTokens
        next.sensitive.oneTimeCodes = options.detectOneTimeCodes
        next.sensitive.highEntropy = options.detectHighEntropy
        let nameChanged = options.deviceName != before.deviceName
        save(next)
        relay?.maxItems = settings.maxItems
        // the device name is sealed into the roster at setup / join: the next engine uses the new one
        if nameChanged, engine?.status == .off { dropEngine() }
    }

    // MARK: folder (UIDocumentPicker result)

    /// Stores a security-scoped bookmark of the folder the user picked. Refused while sync is OFF.
    @discardableResult
    public func setFolder(_ url: URL) -> String? {
        guard settings.isOn else { return fail(MobileSyncCode.syncOff) }
        let started = folderAccess.startAccessing(url)
        defer { if started { folderAccess.stopAccessing(url) } }
        if let problem = AccountSyncFolderCheck.validate(url.path) { return fail(problem) }
        let bookmark: Data
        do { bookmark = try folderAccess.makeBookmark(for: url) } catch { return fail(MobileSyncCode.bookmarkFailed) }
        if engine != nil { dropEngine() }
        defaults.set(bookmark, forKey: Self.folderBookmarkKey)
        folderName = url.lastPathComponent
        lastCode = nil
        return nil
    }

    /// Forgets the folder choice (the files in it stay).
    public func forgetFolder() {
        dropEngine()
        defaults.removeObject(forKey: Self.folderBookmarkKey)
        folderName = nil
        lastCode = nil
    }

    // MARK: setup and devices

    @discardableResult
    public func setUpFirstDevice() -> String? {
        run { e in
            self.recovery = try e.turnOnAsFirstDevice()
            return nil
        }
    }

    @discardableResult
    public func confirmRecoveryKey(typedA: String, typedB: String) -> String? {
        guard let r = recovery else { return fail("NOT_AWAITING_RECOVERY_CONFIRMATION") }
        return run { e in
            try e.confirmRecoveryKeySaved(groupA: r.confirmGroupA, typedA: typedA, groupB: r.confirmGroupB, typedB: typedB)
            self.recovery = nil
            return nil
        }
    }

    @discardableResult
    public func requestJoin() -> String? {
        run { e in
            self.ticket = try e.requestJoin()
            return nil
        }
    }

    @discardableResult
    public func joinWithRecoveryKey(_ text: String) -> String? {
        run { e in
            try e.joinWithRecoveryKey(text)
            return nil
        }
    }

    @discardableResult
    public func approve(deviceId: String, safetyCode: String) -> String? {
        run { e in
            try e.approve(deviceId: deviceId, safetyCode: safetyCode)
            self.pending = (try? e.pendingJoins()) ?? []
            return "DEVICE_APPROVED"
        }
    }

    @discardableResult
    public func deny(deviceId: String) -> String? {
        run { e in
            try e.deny(deviceId: deviceId)
            self.pending = (try? e.pendingJoins()) ?? []
            return "DEVICE_DENIED"
        }
    }

    /// Removes a device: a signed revoke entry plus a key rotation, so it cannot read anything shared later.
    @discardableResult
    public func revoke(deviceId: String) -> String? {
        run { e in
            try e.revoke(deviceId: deviceId)
            return "DEVICE_REVOKED"
        }
    }

    @discardableResult
    public func rotateKeys() -> String? {
        run { e in
            try e.rotateKeys()
            return "KEYS_ROTATED"
        }
    }

    /// Leave sync on this iPhone: revokes it (when the folder is reachable and others remain), deletes its keys and
    /// state, turns sync off. Works offline too (then only the local part happens).
    public func leave() {
        var left = false
        if foreground.isForeground, settings.isOn {
            _ = try? withFolder { url in
                let e = try self.ensureEngine(url)
                e.leave()
                left = true
            }
        }
        if !left {
            if let id = defaults.string(forKey: AccountSyncLocalPrefs.deviceIdKey) { keys.destroy(id) }
            stateStore.clear()
            var next = settings
            next.turnOff()
            settingsStore.save(next)
        }
        prefs.forgetDeviceId()
        dropEngine()
        settings = settingsStore.load()
        lastCode = "LEFT_SYNC"
    }

    // MARK: sync and sharing (foreground only)

    /// One round: roster, keys, incoming clips; then, in automatic mode, the clips saved since automatic sharing was
    /// turned on (each passes every filter). Received clips are collected for `takeReceived()`.
    @discardableResult
    public func syncNow(newClips: [MobileSyncClip] = []) -> String? {
        run { e in
            var round = e.syncRound()
            if e.settings.mode == .automatic, e.status == .active {
                let since = self.automaticSince ?? .distantFuture
                let fresh = newClips.filter { $0.item.createdAt > since && $0.item.source != .accountSync }
                let candidates = fresh.compactMap(MobileSyncMapping.candidate(for:))
                if !candidates.isEmpty {
                    let codes = try e.shareAutomatically(candidates)
                    round.sent += codes.filter { $0 == AccountSyncFilterCode.allowed }.count
                }
                if let newest = fresh.map(\.item.createdAt).max() { self.automaticSince = newest }
            }
            self.lastRound = round
            self.pending = e.status == .active ? ((try? e.pendingJoins()) ?? []) : []
            return nil
        }
    }

    /// "Send to my devices" for one saved clip. A sensitive match needs a second, explicit confirmation.
    public func share(_ clip: MobileSyncClip, confirmSensitive: Bool = false) -> MobileSyncShareResult {
        guard let candidate = MobileSyncMapping.candidate(for: clip) else {
            return MobileSyncShareResult(code: fail(MobileSyncCode.typeNotShared) ?? MobileSyncCode.typeNotShared)
        }
        var shareCode = MobileSyncCode.notSetUp
        let failure = run { e in
            shareCode = try e.share(candidate, confirmSensitive: confirmSensitive)
            return shareCode
        }
        return MobileSyncShareResult(code: failure ?? shareCode)
    }

    /// Clips received in the last operations (to be saved into the history with source `.accountSync`).
    public func takeReceived() -> [IncomingPayload] {
        inbox?.take() ?? []
    }

    // MARK: snapshot

    public func snapshot() -> MobileSyncSnapshot {
        let hasFolder = defaults.data(forKey: Self.folderBookmarkKey) != nil
        let thisId = defaults.string(forKey: AccountSyncLocalPrefs.deviceIdKey)
        var status = engine?.status
        if status == nil, let saved = stateStore.load(), saved.deviceId == thisId { status = saved.status }
        let step = Self.step(isOn: settings.isOn, consentRequested: consentRequested, hasFolder: hasFolder,
                             status: status, hasRecovery: recovery != nil)
        let panelStep = AccountSyncSetupStep(rawValue: step.rawValue) ?? .off
        let round = lastRound.map { MobileSyncRound(sent: $0.sent, received: $0.received, dropped: $0.dropped) }
        let devices = (engine?.devices() ?? []).map {
            MobileSyncDevice(id: $0.deviceId, name: $0.name, platform: $0.platform, isActive: $0.active,
                             isThisDevice: $0.thisDevice, viaRecoveryKey: $0.viaRecoveryKey)
        }
        return MobileSyncSnapshot(
            step: step,
            isOn: settings.isOn,
            hasConsentRecord: settings.consent != nil,
            hasFolder: hasFolder,
            folderName: hasFolder ? folderName : nil,
            options: Self.options(from: settings),
            statusText: AccountSyncPanelLogic.statusLabel(step: panelStep, lastRound: lastRound, lastCode: lastCode),
            lastCode: lastCode,
            lastRound: step == .active ? round : nil,
            devices: devices,
            pendingJoins: step == .active ? pending.map {
                MobileSyncPendingJoin(id: $0.deviceId, name: $0.name, platform: $0.platform,
                                      requestedAt: Date(timeIntervalSince1970: TimeInterval($0.createdAtMs) / 1000))
            } : [],
            recovery: recovery.map {
                MobileSyncRecoverySetup(recoveryKey: $0.recoveryKey, groupA: $0.confirmGroupA, groupB: $0.confirmGroupB)
            },
            joinSafetyCode: step == .awaitingApproval ? ticket?.safetyCode : nil,
            fingerprint: engine?.fingerprint(),
            thisDeviceId: thisId,
            automaticSince: settings.mode == .automatic ? automaticSince : nil)
    }

    static func step(isOn: Bool, consentRequested: Bool, hasFolder: Bool, status: AccountSyncStatus?,
                     hasRecovery: Bool) -> MobileSyncStep {
        if !isOn { return consentRequested ? .needsConsent : .off }
        if !hasFolder { return .needsFolder }
        switch status {
        case .awaitingRecoveryConfirmation?: return hasRecovery ? .confirmRecoveryKey : .chooseRole
        case .awaitingApproval?: return .awaitingApproval
        case .active?: return .active
        case .possibleTampering?: return .possibleTampering
        case .removedFromSync?: return .removedFromSync
        case nil, .off?: return .chooseRole
        }
    }

    static func options(from s: AccountSyncSettings) -> MobileSyncOptions {
        MobileSyncOptions(
            automatic: s.mode == .automatic,
            deviceName: s.deviceName,
            syncText: s.syncText,
            syncLinks: s.syncLinks,
            syncImages: s.syncImages,
            retentionDays: s.retentionDays,
            maxItems: s.maxItems,
            maxDevices: s.maxDevices,
            textItemMaxBytes: s.textItemMaxBytes,
            imageItemMaxBytes: s.imageItemMaxBytes,
            detectPaymentCards: s.sensitive.paymentCards,
            detectIbans: s.sensitive.ibans,
            detectPrivateKeys: s.sensitive.privateKeys,
            detectApiTokens: s.sensitive.apiTokens,
            detectOneTimeCodes: s.sensitive.oneTimeCodes,
            detectHighEntropy: s.sensitive.highEntropy)
    }

    // MARK: internals

    private func save(_ next: AccountSyncSettings) {
        if let e = engine {
            e.updateSettings { $0 = next }
            settings = e.settings
        } else {
            var normalized = next
            normalized.normalize()
            settingsStore.save(normalized)
            settings = normalized
        }
    }

    @discardableResult
    private func fail(_ code: String) -> String? {
        lastCode = code
        return code
    }

    private func dropEngine() {
        engine = nil
        relay = nil
        inbox = nil
        engineFolderPath = nil
        recovery = nil
        ticket = nil
        pending = []
        lastRound = nil
    }

    /// Resolves the bookmark, starts security-scoped access for the duration of `body` only, then stops it.
    private func withFolder<T>(_ body: (URL) throws -> T) throws -> T {
        guard let data = defaults.data(forKey: Self.folderBookmarkKey) else { throw AccountSyncError(MobileSyncCode.notSetUp) }
        let resolved: (url: URL, isStale: Bool)
        do { resolved = try folderAccess.resolveBookmark(data) } catch { throw AccountSyncError(MobileSyncCode.folderUnavailable) }
        let started = folderAccess.startAccessing(resolved.url)
        defer { if started { folderAccess.stopAccessing(resolved.url) } }
        if resolved.isStale, let fresh = try? folderAccess.makeBookmark(for: resolved.url) {
            defaults.set(fresh, forKey: Self.folderBookmarkKey)
        }
        if let problem = AccountSyncFolderCheck.validate(resolved.url.path) { throw AccountSyncError(problem) }
        folderName = resolved.url.lastPathComponent
        return try body(resolved.url)
    }

    private func ensureEngine(_ folder: URL) throws -> AccountSyncEngine {
        let path = folder.standardizedFileURL.path
        if let e = engine, engineFolderPath == path { return e }
        dropEngine()
        guard settings.isOn else { throw AccountSyncError.syncOff }
        let name = settings.deviceName.isEmpty ? Self.defaultDeviceName : settings.deviceName
        let device = AccountSyncDeviceInfo(id: prefs.deviceIdCreatingIfNeeded(), name: name,
                                           platform: Self.platform, isMobile: true)
        let relay = AccountSyncFolderRelay(chosenFolder: folder, now: now)
        relay.maxItems = settings.maxItems
        let inbox = MobileSyncInbox()
        let e = AccountSyncEngine(device: device, settings: settingsStore, keys: keys, relay: relay, inbox: inbox,
                                  stateStore: stateStore, now: now)
        engine = e
        self.relay = relay
        self.inbox = inbox
        engineFolderPath = path
        do { _ = try e.resume() } catch { lastCode = AccountSyncPanelLogic.code(of: error) }
        settings = e.settings
        return e
    }

    /// Runs one engine operation: foreground only, sync ON only, inside the folder's access scope.
    /// Returns the failure / result code (nil = done, nothing to report).
    private func run(_ body: (AccountSyncEngine) throws -> String?) -> String? {
        guard foreground.isForeground else { return fail(MobileSyncCode.foregroundOnly) }
        guard settings.isOn else { return fail(MobileSyncCode.syncOff) }
        do {
            let code = try withFolder { url -> String? in
                let e = try self.ensureEngine(url)
                defer { self.settings = e.settings }
                return try body(e)
            }
            lastCode = code
            return code
        } catch {
            return fail(AccountSyncPanelLogic.code(of: error))
        }
    }
}
