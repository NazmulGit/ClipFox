// LegacyMigration.swift — one-time, non-destructive move from DittoMac (the app's former name) to ClipFox.
// Pure path/plan logic plus the file-system step, testable against temporary folders (no AppKit).
//
//  - Support folder: if ~/Library/Application Support/ClipFox does not exist and …/DittoMac does, the whole folder
//    (Ditto.db + -wal + -shm, uploads.json, Themes, sync index/tombstones, everything else) is moved with one
//    rename(2), so permissions (0700 folder, 0600 files) and the SQLite WAL set stay together. If both exist, both
//    are left alone and ClipFox's is used. Nothing is ever deleted or overwritten.
//  - Preferences: every key of the old domain `io.github.dittomac.DittoMac` is copied into ClipFox's defaults
//    where ClipFox has no value yet (except keys tied to the old app's identity, see `nonMigratedKeys`).
//  - Guarded by the `migratedFromDittoMac` flag, so it runs once; running it again is a no-op.
//  - The Keychain service ("io.github.dittomac"), the .dmsync format ("DMSYNC1") and the Friends protocol are
//    unchanged, so nothing needs migrating there.
import Foundation

public enum AppIdentity {
    public static let name = "ClipFox"
    public static let tagline = "Clipboard & Screenshot"
    public static let bundleID = "io.github.clipfox.ClipFox"
    public static let supportFolderName = "ClipFox"
    public static let databaseFileName = "Ditto.db"   // upstream-compatible file name, kept

    /// The app's former name and identifiers (DittoMac 1.x).
    public static let legacyName = "DittoMac"
    public static let legacyBundleID = "io.github.dittomac.DittoMac"
    public static let legacySupportFolderName = "DittoMac"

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
    /// Set to true in ClipFox's defaults once the migration has run (whatever its outcome).
    public static let flagKey = "migratedFromDittoMac"

    /// Keys that belong to the old app's identity and must not be carried over: the first-run Accessibility notice
    /// (macOS ties the permission to the app, so ClipFox needs it granted again), the old login-item path, and the
    /// flag itself.
    public static let nonMigratedKeys: Set<String> = [flagKey, "accessibilityIntroShown", "loginItemRegisteredPath"]

    // MARK: Support folder

    public enum FolderPlan: Equatable, Sendable {
        /// No DittoMac folder: nothing to move (ClipFox's folder may or may not exist yet).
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

    /// Decides what to do with the support folders under `base` (~/Library/Application Support). A symbolic link
    /// named DittoMac is treated as "no folder" (it is never followed or moved); a ClipFox entry of any kind
    /// (file, folder or link) counts as existing, so it is never overwritten.
    public static func planFolder(base: URL) -> FolderPlan {
        let legacy = base.appendingPathComponent(AppIdentity.legacySupportFolderName, isDirectory: true)
        let current = base.appendingPathComponent(AppIdentity.supportFolderName, isDirectory: true)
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
            // renamex_np with RENAME_EXCL refuses to replace anything that appeared at `to` in the meantime.
            if renamex_np(from.path, to.path, UInt32(RENAME_EXCL)) != 0 {
                let e = errno
                return .failed(String(cString: strerror(e)) + " (errno \(e))")
            }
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

    // MARK: Whole migration

    public struct Report: Equatable, Sendable {
        public var alreadyDone = false
        public var folder: FolderOutcome = .nothingToMove
        public var copiedKeys: [String] = []
        /// True when there was anything from DittoMac (a folder or preferences) to migrate.
        public var foundLegacyData: Bool { folder != .nothingToMove || !copiedKeys.isEmpty }
        public init() {}
    }

    /// Runs the migration once. `oldDefaults` is the persistent domain of `AppIdentity.legacyBundleID` (nil or empty
    /// when DittoMac never ran); `newDomain` is ClipFox's own persistent domain. The flag is set unless the folder move
    /// failed, so a failed move is retried on the next launch (as long as ClipFox's folder has not been created).
    public static func run(base: URL, oldDefaults: [String: Any]?, newDomain: [String: Any], defaults: UserDefaults) -> Report {
        var r = Report()
        if defaults.bool(forKey: flagKey) { r.alreadyDone = true; return r }
        r.folder = migrateFolder(base: base)
        r.copiedKeys = copyPreferences(old: oldDefaults ?? [:], newDomain: newDomain, into: defaults)
        if case .failed = r.folder { return r }
        defaults.set(true, forKey: flagKey)
        return r
    }

    /// True when a migration is still pending and DittoMac's folder would be moved (used to ask the user to quit a
    /// running DittoMac first).
    public static func wouldMoveFolder(base: URL, defaults: UserDefaults) -> Bool {
        guard !defaults.bool(forKey: flagKey) else { return false }
        if case .move = planFolder(base: base) { return true }
        return false
    }

    // MARK: helpers

    static func isRealDirectory(_ url: URL) -> Bool {
        var st = stat()
        guard lstat(url.path, &st) == 0 else { return false }
        return (st.st_mode & S_IFMT) == S_IFDIR
    }

    static func entryExists(_ url: URL) -> Bool {
        var st = stat()
        return lstat(url.path, &st) == 0
    }
}
