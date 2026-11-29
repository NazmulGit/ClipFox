// LegacyMigration.swift — one-time, non-destructive upgrades of data written by earlier versions of the app.
// Pure path/plan logic plus the file-system steps, testable against temporary folders (no AppKit). The old names
// themselves live only in `LegacyNames`.
//
//  - Support folder (previous app → ClipFox): if ~/Library/Application Support/ClipFox does not exist and the
//    previous app's folder does, the whole folder (database + -wal + -shm, uploads.json, Themes, sync state,
//    everything else) is moved with one rename(2), so permissions (0700 folder, 0600 files) and the SQLite WAL set
//    stay together. If both exist, both are left alone and ClipFox's is used. Nothing is ever deleted or overwritten.
//  - Preferences: every key of the previous app's preferences domain is copied into ClipFox's defaults where ClipFox
//    has no value yet (except keys tied to the old app's identity, see `nonMigratedKeys`). Guarded by `flagKey`.
//  - Database file: the database file name used up to 2.0.0 is renamed to `ClipFox.db` together with its -wal/-shm
//    (`upgradeDatabaseFile`). Never overwrites; on failure the old file keeps being used.
//  - Saved theme files and stored preference values that use old identifiers are rewritten (`upgradeThemeFiles`,
//    `upgradeStoredValues`). Both are idempotent.
//  Keychain items (`UpgradingKeychain`), vault wrap labels (`Vault.unlock`), the sync folder (`SyncFolder`) and
//  sticky-note rows (`ClipStore.upgradeLegacyNoteMarkers`) are upgraded where they are read.
import Foundation

public enum AppIdentity {
    public static let name = "ClipFox"
    public static let tagline = "Clipboard & Screenshot"
    public static let bundleID = "io.github.clipfox.ClipFox"
    public static let supportFolderName = "ClipFox"
    public static let databaseFileName = "ClipFox.db"

    /// ~/Library/Application Support (or the equivalent under NSHomeDirectory when the lookup fails).
    public static func applicationSupportBase() -> URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support", isDirectory: true)
    }

    /// ~/Library/Application Support/ClipFox (not created).
    public static func supportDirectory(base: URL = applicationSupportBase()) -> URL {
        base.appendingPathComponent(supportFolderName, isDirectory: true)
    }
}

public enum LegacyMigration {
    /// Set to true in ClipFox's defaults once the folder/preferences hand-over has run (whatever its outcome).
    public static let flagKey = "previousVersionDataMigrated"

    /// True when the hand-over has already run (recorded under the current or the previous flag name).
    public static func isDone(_ defaults: UserDefaults) -> Bool {
        defaults.bool(forKey: flagKey) || defaults.bool(forKey: LegacyNames.migrationFlagKey)
    }

    /// Keys that belong to the old app's identity and must not be carried over: the first-run Accessibility notice
    /// (macOS ties the permission to the app, so ClipFox needs it granted again), the old login-item path, and the
    /// flags themselves.
    public static let nonMigratedKeys: Set<String> = [flagKey, LegacyNames.migrationFlagKey,
                                                      "accessibilityIntroShown", "loginItemRegisteredPath"]

    // MARK: Support folder

    public enum FolderPlan: Equatable, Sendable {
        /// No folder from the previous app: nothing to move (ClipFox's folder may or may not exist yet).
        case nothingToMove
        /// Move `from` → `to` with one rename.
        case move(from: URL, to: URL)
        /// Both folders exist: leave both, use ClipFox's.
        case keepBoth(legacy: URL, current: URL)
    }

    public enum FolderOutcome: Equatable, Sendable {
        case nothingToMove
        case moved(from: URL, to: URL)
        case keptBoth(legacy: URL, current: URL)
        case failed(String)
    }

    /// The previous app's support folder under `base` (not checked for existence).
    public static func legacySupportFolder(base: URL) -> URL {
        base.appendingPathComponent(LegacyNames.supportFolderName, isDirectory: true)
    }

    /// Decides what to do with the support folders under `base` (~/Library/Application Support). A symbolic link
    /// with the previous folder name is treated as "no folder" (it is never followed or moved); a ClipFox entry of
    /// any kind (file, folder or link) counts as existing, so it is never overwritten.
    public static func planFolder(base: URL) -> FolderPlan {
        let legacy = legacySupportFolder(base: base)
        let current = AppIdentity.supportDirectory(base: base)
        guard isRealDirectory(legacy) else { return .nothingToMove }
        if entryExists(current) { return .keepBoth(legacy: legacy, current: current) }
        return .move(from: legacy, to: current)
    }

    /// Carries out `planFolder`. The move is a single rename(2) (same volume), so it either fully happens or not at
    /// all; the folder keeps its permissions and is then tightened to 0700 (files inside keep their own modes).
    public static func migrateFolder(base: URL) -> FolderOutcome {
        switch planFolder(base: base) {
        case .nothingToMove: return .nothingToMove
        case .keepBoth(let legacy, let current): return .keptBoth(legacy: legacy, current: current)
        case .move(let from, let to):
            if let error = renameExclusive(from, to) { return .failed(error) }
            chmod(to.path, 0o700)
            return .moved(from: from, to: to)
        }
    }

    // MARK: Preferences

    /// Keys/values from the old domain that should be written into the new one: every key the new domain does not
    /// have yet, minus `nonMigratedKeys`. Pure.
    public static func preferencesToCopy(old: [String: Any], new: [String: Any]) -> [String: Any] {
        var out: [String: Any] = [:]
        for (k, v) in old where new[k] == nil && !nonMigratedKeys.contains(k) { out[k] = v }
        return out
    }

    /// Copies `preferencesToCopy` into `defaults`. `newDomain` is what the new app has stored itself (its persistent
    /// domain, not including registered or global defaults). Returns the copied keys, sorted.
    @discardableResult
    public static func copyPreferences(old: [String: Any], newDomain: [String: Any], into defaults: UserDefaults) -> [String] {
        let copy = preferencesToCopy(old: old, new: newDomain)
        for (k, v) in copy { defaults.set(v, forKey: k) }
        return copy.keys.sorted()
    }

    // MARK: Whole hand-over

    public struct Report: Equatable, Sendable {
        public var alreadyDone = false
        public var folder: FolderOutcome = .nothingToMove
        public var copiedKeys: [String] = []
        /// True when there was anything from the previous app (a folder or preferences) to migrate.
        public var foundLegacyData: Bool { folder != .nothingToMove || !copiedKeys.isEmpty }
        public init() {}
    }

    /// Runs the hand-over once. `oldDefaults` is the persistent domain `LegacyNames.preferencesDomain` (nil or empty
    /// when the previous app never ran); `newDomain` is ClipFox's own persistent domain. The flag is set unless the
    /// folder move failed, so a failed move is retried on the next launch (as long as ClipFox's folder has not been
    /// created).
    public static func run(base: URL, oldDefaults: [String: Any]?, newDomain: [String: Any], defaults: UserDefaults) -> Report {
        var r = Report()
        if isDone(defaults) { r.alreadyDone = true; return r }
        r.folder = migrateFolder(base: base)
        r.copiedKeys = copyPreferences(old: oldDefaults ?? [:], newDomain: newDomain, into: defaults)
        if case .failed = r.folder { return r }
        defaults.set(true, forKey: flagKey)
        return r
    }

    /// True when the hand-over is still pending and the previous app's folder would be moved (used to ask the user
    /// to quit a still-running previous version first).
    public static func wouldMoveFolder(base: URL, defaults: UserDefaults) -> Bool {
        guard !isDone(defaults) else { return false }
        if case .move = planFolder(base: base) { return true }
        return false
    }

    // MARK: Database file

    public enum DatabaseFileOutcome: Equatable, Sendable {
        /// `ClipFox.db` exists (or there is no database yet): nothing renamed.
        case current(URL)
        /// The old database (and its -wal/-shm when present) was renamed to `ClipFox.db`.
        case renamed(URL)
        /// Renaming was not possible; the old file keeps being used. `reason` is for the log.
        case keptLegacy(URL, reason: String)

        /// The database file to open.
        public var url: URL {
            switch self {
            case .current(let u), .renamed(let u), .keptLegacy(let u, _): return u
            }
        }
    }

    static let sqliteSidecars = ["-wal", "-shm"]

    /// Renames the database file used by earlier versions in `directory` to `AppIdentity.databaseFileName`, together
    /// with its -wal/-shm files, when `ClipFox.db` does not exist yet. Must run before the database is opened. Never
    /// overwrites anything: if `ClipFox.db` or one of its sidecars already exists, or a rename fails (already renamed
    /// files are put back), the old file keeps being used.
    public static func upgradeDatabaseFile(in directory: URL) -> DatabaseFileOutcome {
        let current = directory.appendingPathComponent(AppIdentity.databaseFileName)
        let legacy = directory.appendingPathComponent(LegacyNames.databaseFileName)
        if entryExists(current) { return .current(current) }
        guard isRegularFile(legacy) else { return .current(current) }

        for s in sqliteSidecars where entryExists(URL(fileURLWithPath: current.path + s)) {
            return .keptLegacy(legacy, reason: "\(AppIdentity.databaseFileName + s) already exists")
        }
        // Main file first, then the sidecars that exist; on any failure undo in reverse order.
        var pairs: [(URL, URL)] = [(legacy, current)]
        for s in sqliteSidecars {
            let from = URL(fileURLWithPath: legacy.path + s)
            if entryExists(from) { pairs.append((from, URL(fileURLWithPath: current.path + s))) }
        }
        var done: [(URL, URL)] = []
        for (from, to) in pairs {
            if let error = renameExclusive(from, to) {
                for (f, t) in done.reversed() { _ = renameExclusive(t, f) }
                return .keptLegacy(legacy, reason: "\(from.lastPathComponent): \(error)")
            }
            done.append((from, to))
        }
        return .renamed(current)
    }

    // MARK: Theme files and stored values

    /// Rewrites saved theme files in `directory` whose `format` is the previous format id to `ThemeFile.formatID`
    /// (other fields untouched, mode 0600). Returns the number of files rewritten. Idempotent.
    @discardableResult
    public static func upgradeThemeFiles(in directory: URL) -> Int {
        let fm = FileManager.default
        guard let files = try? fm.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil) else { return 0 }
        var n = 0
        for url in files where url.pathExtension.lowercased() == "json" && isRegularFile(url) {
            guard let data = try? Data(contentsOf: url), data.count <= ThemeFile.maxFileBytes,
                  var dict = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
                  dict["format"] as? String == LegacyNames.themeFormatID else { continue }
            dict["format"] = ThemeFile.formatID
            guard let out = try? JSONSerialization.data(withJSONObject: dict, options: [.prettyPrinted, .sortedKeys]),
                  (try? out.write(to: url, options: .atomic)) != nil else { continue }
            chmod(url.path, 0o600)
            n += 1
        }
        return n
    }

    /// Rewrites stored preference values that name something by its previous identifier (the selected built-in
    /// theme). Idempotent; returns the keys changed.
    @discardableResult
    public static func upgradeStoredValues(_ defaults: UserDefaults) -> [String] {
        var changed: [String] = []
        if defaults.string(forKey: "themeName") == LegacyNames.darkerThemeName {
            defaults.set(ThemeData.darkerName, forKey: "themeName")
            changed.append("themeName")
        }
        return changed
    }

    // MARK: helpers

    /// rename(2) that refuses to replace anything at `to` (RENAME_EXCL). Returns an error description, or nil.
    static func renameExclusive(_ from: URL, _ to: URL) -> String? {
        guard renamex_np(from.path, to.path, UInt32(RENAME_EXCL)) != 0 else { return nil }
        let e = errno
        return String(cString: strerror(e)) + " (errno \(e))"
    }

    static func isRealDirectory(_ url: URL) -> Bool {
        var st = stat()
        guard lstat(url.path, &st) == 0 else { return false }
        return (st.st_mode & S_IFMT) == S_IFDIR
    }

    static func isRegularFile(_ url: URL) -> Bool {
        var st = stat()
        guard lstat(url.path, &st) == 0 else { return false }
        return (st.st_mode & S_IFMT) == S_IFREG
    }

    static func entryExists(_ url: URL) -> Bool {
        var st = stat()
        return lstat(url.path, &st) == 0
    }
}
