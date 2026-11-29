import CryptoKit
import Foundation
import Testing
@testable import ClipFoxCore

// Upgrades of data written by earlier versions: support-folder move, preference copy, database file rename,
// sticky-note marker fix-up, Keychain service upgrade, vault label upgrade, sync folder rename, theme files and stored
// values. Everything runs against throwaway temp folders, UserDefaults suites and an in-memory Keychain backend; the
// old names come only from `LegacyNames`.

private func makeTemp() throws -> URL {
    let d = FileManager.default.temporaryDirectory.appendingPathComponent("cf-upg-\(UUID().uuidString)", isDirectory: true)
    try FileManager.default.createDirectory(at: d, withIntermediateDirectories: true)
    return d
}

private func mode(_ url: URL) -> Int? {
    (try? FileManager.default.attributesOfItem(atPath: url.path))?[.posixPermissions] as? Int
}

private func write(_ s: String, _ url: URL, mode m: Int = 0o600) throws {
    try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
    try Data(s.utf8).write(to: url)
    chmod(url.path, mode_t(m))
}

private func read(_ url: URL) -> String? { try? String(contentsOf: url, encoding: .utf8) }
private func exists(_ url: URL) -> Bool { FileManager.default.fileExists(atPath: url.path) }

private let legacyDB = LegacyNames.databaseFileName
private let legacyFolderFiles = [legacyDB, legacyDB + "-wal", legacyDB + "-shm", "uploads.json", "sync-index.json", "sync-tombstones.json"]

/// The previous app's support folder as it leaves it: DB + WAL set, uploads history, a theme, sync state.
private func makeLegacyFolder(in base: URL) throws -> URL {
    let legacy = base.appendingPathComponent(LegacyNames.supportFolderName, isDirectory: true)
    try FileManager.default.createDirectory(at: legacy, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
    chmod(legacy.path, 0o700)
    for name in legacyFolderFiles { try write("content of \(name)", legacy.appendingPathComponent(name)) }
    try write("{\"format\":\"\(LegacyNames.themeFormatID)\",\"colors\":{\"MainWindowBG\":\"#102030\"}}",
              legacy.appendingPathComponent("Themes/Ocean.json"))
    return legacy
}

private func suite() -> (UserDefaults, String) {
    let name = "cf-upg-test-\(UUID().uuidString)"
    return (UserDefaults(suiteName: name)!, name)
}

private func text(_ s: String) -> [ClipFormat] { [ClipFormat(type: ClipUTI.plainText, data: Data(s.utf8))] }

// MARK: - Support folder and preferences

@Suite struct SupportFolderMigrationTests {
    @Test func planNothingWhenThereIsNoLegacyFolder() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        #expect(LegacyMigration.planFolder(base: base) == .nothingToMove)
        try FileManager.default.createDirectory(at: base.appendingPathComponent("ClipFox"), withIntermediateDirectories: true)
        #expect(LegacyMigration.planFolder(base: base) == .nothingToMove)
        #expect(LegacyMigration.migrateFolder(base: base) == .nothingToMove)
    }

    @Test func movesTheWholeFolderKeepingPermissions() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        let legacy = try makeLegacyFolder(in: base)
        let current = base.appendingPathComponent("ClipFox", isDirectory: true)
        #expect(LegacyMigration.planFolder(base: base) == .move(from: legacy, to: current))
        #expect(LegacyMigration.migrateFolder(base: base) == .moved(from: legacy, to: current))

        #expect(!exists(legacy))
        #expect(mode(current) == 0o700)
        for name in legacyFolderFiles {
            let f = current.appendingPathComponent(name)
            #expect(read(f) == "content of \(name)", "\(name)")
            #expect(mode(f) == 0o600, "\(name)")
        }
        #expect(exists(current.appendingPathComponent("Themes/Ocean.json")))
    }

    @Test func keepsBothWhenClipFoxFolderAlreadyExists() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        let legacy = try makeLegacyFolder(in: base)
        let current = base.appendingPathComponent("ClipFox", isDirectory: true)
        try write("clipfox db", current.appendingPathComponent(AppIdentity.databaseFileName))
        #expect(LegacyMigration.migrateFolder(base: base) == .keptBoth(legacy: legacy, current: current))
        #expect(read(current.appendingPathComponent(AppIdentity.databaseFileName)) == "clipfox db")
        #expect(read(legacy.appendingPathComponent(legacyDB)) == "content of \(legacyDB)")
    }

    @Test func neverOverwritesAClipFoxFileOrFollowsALegacySymlink() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        // A plain file named ClipFox is "something exists": nothing is replaced.
        _ = try makeLegacyFolder(in: base)
        try write("not a folder", base.appendingPathComponent("ClipFox"))
        if case .keptBoth = LegacyMigration.migrateFolder(base: base) {} else { Issue.record("file named ClipFox was not respected") }
        #expect(read(base.appendingPathComponent("ClipFox")) == "not a folder")

        // A symlink with the previous folder name is never followed or moved.
        let base2 = try makeTemp(); defer { try? FileManager.default.removeItem(at: base2) }
        let target = base2.appendingPathComponent("Elsewhere", isDirectory: true)
        try FileManager.default.createDirectory(at: target, withIntermediateDirectories: true)
        try FileManager.default.createSymbolicLink(at: LegacyMigration.legacySupportFolder(base: base2), withDestinationURL: target)
        #expect(LegacyMigration.migrateFolder(base: base2) == .nothingToMove)
        #expect(exists(target))
        #expect(!exists(base2.appendingPathComponent("ClipFox")))
    }

    @Test func failedMoveLeavesDataAndFlagUntouched() throws {
        let base = try makeTemp()
        defer { chmod(base.path, 0o700); try? FileManager.default.removeItem(at: base) }
        let legacy = try makeLegacyFolder(in: base)
        chmod(base.path, 0o500)                        // rename inside `base` now fails with EACCES
        let (d, _) = suite()
        let r = LegacyMigration.run(base: base, oldDefaults: ["maxEntries": 900], newDomain: [:], defaults: d)
        chmod(base.path, 0o700)
        guard case .failed = r.folder else { Issue.record("expected a failed move, got \(r.folder)"); return }
        #expect(!LegacyMigration.isDone(d))                 // retried next launch
        #expect(d.integer(forKey: "maxEntries") == 900)      // preferences are still copied (idempotent)
        #expect(exists(legacy.appendingPathComponent(legacyDB)))
    }
}

@Suite struct PreferenceMigrationTests {
    @Test func copiesOnlyUnsetKeysAndSkipsIdentityKeys() {
        let old: [String: Any] = ["maxEntries": 900, "linesPerRow": 3, "uploadProvider": "zeroX0",
                                  "screenshotSaveFolder": "~/Pictures/Old Screenshots",
                                  "accessibilityIntroShown": true, "loginItemRegisteredPath": "/Applications/Old.app",
                                  LegacyNames.migrationFlagKey: true, LegacyMigration.flagKey: true]
        let new: [String: Any] = ["linesPerRow": 1]
        let copy = LegacyMigration.preferencesToCopy(old: old, new: new)
        #expect(Set(copy.keys) == ["maxEntries", "uploadProvider", "screenshotSaveFolder"])
        #expect(copy["maxEntries"] as? Int == 900)
    }

    @Test func runIsIdempotentAndNeverDestructive() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        _ = try makeLegacyFolder(in: base)
        let (d, name) = suite()
        d.set(2, forKey: "linesPerRow")                // ClipFox value wins
        let old: [String: Any] = ["linesPerRow": 5, "maxEntries": 750, "screenshotSaveFolder": "/Users/x/Shots",
                                  "copyRules": Data([1, 2, 3]), "accessibilityIntroShown": true]
        let r1 = LegacyMigration.run(base: base, oldDefaults: old, newDomain: d.persistentDomain(forName: name) ?? [:], defaults: d)
        #expect(!r1.alreadyDone && r1.foundLegacyData)
        if case .moved = r1.folder {} else { Issue.record("folder not moved: \(r1.folder)") }
        #expect(r1.copiedKeys == ["copyRules", "maxEntries", "screenshotSaveFolder"])
        #expect(d.integer(forKey: "linesPerRow") == 2 && d.integer(forKey: "maxEntries") == 750)
        #expect(d.data(forKey: "copyRules") == Data([1, 2, 3]))
        #expect(!d.bool(forKey: "accessibilityIntroShown"))
        #expect(d.bool(forKey: LegacyMigration.flagKey))

        // An explicitly stored screenshot folder is kept; the default (nothing stored) is ClipFox Screenshots.
        #expect(Settings(defaults: d).screenshotSaveFolder == "/Users/x/Shots")
        #expect(Settings.defaultScreenshotFolder.hasSuffix("/ClipFox Screenshots"))

        // Second run: a no-op even if a new legacy folder appeared (e.g. the old app was started again).
        let again = try makeLegacyFolder(in: base)
        d.set(1, forKey: "maxEntries")
        let r2 = LegacyMigration.run(base: base, oldDefaults: ["maxEntries": 999, "newKey": 1],
                                     newDomain: d.persistentDomain(forName: name) ?? [:], defaults: d)
        #expect(r2.alreadyDone && r2.copiedKeys.isEmpty && r2.folder == .nothingToMove)
        #expect(d.integer(forKey: "maxEntries") == 1 && d.object(forKey: "newKey") == nil)
        #expect(exists(again.appendingPathComponent(legacyDB)))
        #expect(!LegacyMigration.wouldMoveFolder(base: base, defaults: d))
    }

    @Test func handOverRecordedByAnEarlierVersionCountsAsDone() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        _ = try makeLegacyFolder(in: base)
        let (d, _) = suite()
        d.set(true, forKey: LegacyNames.migrationFlagKey)   // 2.0.0 recorded the hand-over under the previous key
        #expect(LegacyMigration.isDone(d))
        #expect(!LegacyMigration.wouldMoveFolder(base: base, defaults: d))
        let r = LegacyMigration.run(base: base, oldDefaults: ["maxEntries": 999], newDomain: [:], defaults: d)
        #expect(r.alreadyDone && d.object(forKey: "maxEntries") == nil)
        #expect(exists(LegacyMigration.legacySupportFolder(base: base)))
    }

    @Test func freshInstallWithoutPreviousVersion() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        let (d, _) = suite()
        #expect(!LegacyMigration.wouldMoveFolder(base: base, defaults: d))
        let r = LegacyMigration.run(base: base, oldDefaults: nil, newDomain: [:], defaults: d)
        #expect(!r.foundLegacyData && r.folder == .nothingToMove && d.bool(forKey: LegacyMigration.flagKey))
        #expect(!exists(base.appendingPathComponent("ClipFox")))  // the app creates it later
    }

    @Test func identity() {
        #expect(AppIdentity.bundleID == "io.github.clipfox.ClipFox")
        let base = URL(fileURLWithPath: "/tmp/AS", isDirectory: true)
        #expect(AppIdentity.supportDirectory(base: base).path == "/tmp/AS/ClipFox")
        #expect(AppIdentity.databaseFileName == "ClipFox.db")
    }
}

// MARK: - Database file and sticky-note rows

@Suite struct DatabaseFileUpgradeTests {
    @Test func renamesTheLegacyDatabaseWithItsSidecars() throws {
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        for s in ["", "-wal", "-shm"] { try write("db\(s)", dir.appendingPathComponent(legacyDB + s)) }
        let outcome = LegacyMigration.upgradeDatabaseFile(in: dir)
        let current = dir.appendingPathComponent("ClipFox.db")
        #expect(outcome == .renamed(current) && outcome.url == current)
        for s in ["", "-wal", "-shm"] {
            #expect(read(URL(fileURLWithPath: current.path + s)) == "db\(s)")
            #expect(mode(URL(fileURLWithPath: current.path + s)) == 0o600)
            #expect(!exists(dir.appendingPathComponent(legacyDB + s)))
        }
        // Idempotent: the second launch finds ClipFox.db.
        #expect(LegacyMigration.upgradeDatabaseFile(in: dir) == .current(current))
    }

    @Test func renamedDatabaseKeepsItsClips() throws {
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        do {
            let old = try ClipStore(path: dir.appendingPathComponent(legacyDB).path)
            _ = try old.addClip(formats: text("kept across the rename"), description: "kept across the rename", sourceApp: "t")
        }
        let url = LegacyMigration.upgradeDatabaseFile(in: dir).url
        #expect(url.lastPathComponent == "ClipFox.db")
        let store = try ClipStore(path: url.path)
        #expect(try store.clips(ClipFilter()).map(\.text) == ["kept across the rename"])
    }

    @Test func withoutALegacyDatabaseNothingHappens() throws {
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        let outcome = LegacyMigration.upgradeDatabaseFile(in: dir)
        #expect(outcome == .current(dir.appendingPathComponent("ClipFox.db")))
        #expect(try FileManager.default.contentsOfDirectory(atPath: dir.path).isEmpty)
    }

    @Test func existingClipFoxDatabaseWinsAndTheLegacyOneIsLeftAlone() throws {
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        try write("new", dir.appendingPathComponent("ClipFox.db"))
        try write("old", dir.appendingPathComponent(legacyDB))
        #expect(LegacyMigration.upgradeDatabaseFile(in: dir) == .current(dir.appendingPathComponent("ClipFox.db")))
        #expect(read(dir.appendingPathComponent("ClipFox.db")) == "new")
        #expect(read(dir.appendingPathComponent(legacyDB)) == "old")
    }

    @Test func aStraySidecarIsNeverOverwritten() throws {
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        try write("old", dir.appendingPathComponent(legacyDB))
        try write("old wal", dir.appendingPathComponent(legacyDB + "-wal"))
        try write("stray", dir.appendingPathComponent("ClipFox.db-wal"))
        let outcome = LegacyMigration.upgradeDatabaseFile(in: dir)
        guard case .keptLegacy(let url, _) = outcome else { Issue.record("expected keptLegacy, got \(outcome)"); return }
        #expect(url == dir.appendingPathComponent(legacyDB))
        #expect(read(dir.appendingPathComponent("ClipFox.db-wal")) == "stray")
        #expect(read(dir.appendingPathComponent(legacyDB + "-wal")) == "old wal")
        #expect(!exists(dir.appendingPathComponent("ClipFox.db")))
    }

    @Test func failedRenameKeepsUsingTheLegacyFile() throws {
        let dir = try makeTemp()
        defer { chmod(dir.path, 0o700); try? FileManager.default.removeItem(at: dir) }
        try write("old", dir.appendingPathComponent(legacyDB))
        try write("old wal", dir.appendingPathComponent(legacyDB + "-wal"))
        chmod(dir.path, 0o500)
        let outcome = LegacyMigration.upgradeDatabaseFile(in: dir)
        chmod(dir.path, 0o700)
        guard case .keptLegacy(let url, let reason) = outcome else { Issue.record("expected keptLegacy, got \(outcome)"); return }
        #expect(url.lastPathComponent == legacyDB && !reason.isEmpty)
        #expect(read(dir.appendingPathComponent(legacyDB)) == "old")
        #expect(read(dir.appendingPathComponent(legacyDB + "-wal")) == "old wal")
        #expect(!exists(dir.appendingPathComponent("ClipFox.db")) && !exists(dir.appendingPathComponent("ClipFox.db-wal")))
    }

    @Test func aLegacySymlinkIsNotRenamed() throws {
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        let target = dir.appendingPathComponent("elsewhere.db")
        try write("x", target)
        try FileManager.default.createSymbolicLink(at: dir.appendingPathComponent(legacyDB), withDestinationURL: target)
        #expect(LegacyMigration.upgradeDatabaseFile(in: dir) == .current(dir.appendingPathComponent("ClipFox.db")))
        #expect(!exists(dir.appendingPathComponent("ClipFox.db")))
    }
}

@Suite struct StickyNoteMarkerUpgradeTests {
    @Test func legacyNoteRowsGetTheCurrentMarkerOnOpen() throws {
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        let path = dir.appendingPathComponent("ClipFox.db").path
        var noteID: Int64 = 0, otherID: Int64 = 0
        do {
            let s = try ClipStore(path: path)
            guard case .inserted(let n) = try s.addClip(formats: text("a note"), description: "a note",
                                                        sourceApp: LegacyNames.stickyNoteSourceApp),
                  case .inserted(let o) = try s.addClip(formats: text("copied"), description: "copied", sourceApp: "com.apple.Safari")
            else { Issue.record("insert"); return }
            noteID = n; otherID = o
        }
        let s = try ClipStore(path: path)      // opening runs the fix-up
        #expect(try s.clip(id: noteID)?.sourceApp == StickyNoteMarker.sourceApp)
        #expect(try s.clip(id: otherID)?.sourceApp == "com.apple.Safari")
        #expect(try s.upgradeLegacyNoteMarkers() == 0)   // idempotent
        #expect(StickyNoteMarker.sourceApp == "io.github.clipfox.note")
    }

    @Test func fixUpCountsChangedRows() throws {
        let s = try ClipStore.inMemory()
        for i in 0..<3 {
            _ = try s.addClip(formats: text("note \(i)"), description: "note \(i)", sourceApp: LegacyNames.stickyNoteSourceApp)
        }
        #expect(try s.upgradeLegacyNoteMarkers() == 3)
        #expect(try s.upgradeLegacyNoteMarkers() == 0)
        #expect(try s.clips(ClipFilter()).allSatisfy { $0.sourceApp == StickyNoteMarker.sourceApp })
    }
}

// MARK: - Keychain

@Suite struct KeychainUpgradeTests {
    static let service = "io.github.clipfox"
    static let legacy = LegacyNames.keychainService

    final class UpgradeLog: @unchecked Sendable {
        private let lock = NSLock()
        private var items: [String] = []
        func add(_ s: String) { lock.lock(); items.append(s); lock.unlock() }
        var all: [String] { lock.lock(); defer { lock.unlock() }; return items }
    }

    private func make(_ backend: InMemoryKeychainBackend, _ log: UpgradeLog? = nil) -> (UpgradingKeychain, UserDefaults) {
        let (d, _) = suite()
        var onUpgrade: (@Sendable (String) -> Void)?
        if let log { onUpgrade = { account in log.add(account) } }
        let kc = UpgradingKeychain(service: Self.service, legacyService: Self.legacy, backend: backend,
                                   markers: DefaultsKeychainUpgradeMarkers(defaults: d), onUpgrade: onUpgrade)
        return (kc, d)
    }

    @Test func newServiceIsReadFirst() throws {
        let b = InMemoryKeychainBackend()
        try b.write(Data("new".utf8), service: Self.service, account: "sync.passphrase")
        try b.write(Data("old".utf8), service: Self.legacy, account: "sync.passphrase")
        let (kc, _) = make(b)
        #expect(kc.read(account: "sync.passphrase") == .found(Data("new".utf8)))
        #expect(b.read(service: Self.legacy, account: "sync.passphrase") == .found(Data("old".utf8)))
    }

    @Test func legacyItemIsCopiedVerifiedAndKept() throws {
        let b = InMemoryKeychainBackend()
        try b.write(Data("secret".utf8), service: Self.legacy, account: "friends.passphrase")
        let log = UpgradeLog()
        let (kc, _) = make(b, log)
        #expect(kc.exists(account: "friends.passphrase"))
        #expect(kc.read(account: "friends.passphrase") == .found(Data("secret".utf8)))
        #expect(b.read(service: Self.service, account: "friends.passphrase") == .found(Data("secret".utf8)))
        #expect(b.read(service: Self.legacy, account: "friends.passphrase") == .found(Data("secret".utf8)))  // never deleted
        #expect(log.all == ["friends.passphrase"])

        // From now on only the new service is read, even if the legacy item changes.
        try b.write(Data("changed elsewhere".utf8), service: Self.legacy, account: "friends.passphrase")
        #expect(kc.get(account: "friends.passphrase") == Data("secret".utf8))
        #expect(log.all.count == 1)
    }

    @Test func missingEverywhereIsNotFound() {
        let (kc, _) = make(InMemoryKeychainBackend())
        #expect(kc.read(account: "nothing") == .notFound)
        #expect(!kc.exists(account: "nothing"))
        #expect(kc.get(account: "nothing") == nil)
    }

    @Test func failedCopyStillReturnsTheLegacyValueAndRetries() throws {
        let b = InMemoryKeychainBackend()
        try b.write(Data("k".utf8), service: Self.legacy, account: "dataKey")
        b.failWrites = true
        let (kc, d) = make(b)
        #expect(kc.read(account: "dataKey") == .found(Data("k".utf8)))
        #expect(b.read(service: Self.service, account: "dataKey") == .notFound)
        #expect(!DefaultsKeychainUpgradeMarkers(defaults: d).isUpgraded(service: Self.service, account: "dataKey"))
        b.failWrites = false
        #expect(kc.read(account: "dataKey") == .found(Data("k".utf8)))
        #expect(b.read(service: Self.service, account: "dataKey") == .found(Data("k".utf8)))
        #expect(DefaultsKeychainUpgradeMarkers(defaults: d).isUpgraded(service: Self.service, account: "dataKey"))
    }

    @Test func unverifiedCopyIsDroppedAndRetried() throws {
        let b = InMemoryKeychainBackend()
        try b.write(Data("wrapped".utf8), service: Self.legacy, account: "wrappedKey")
        b.corruptWrites = true
        let (kc, d) = make(b)
        #expect(kc.read(account: "wrappedKey") == .found(Data("wrapped".utf8)))
        #expect(b.read(service: Self.service, account: "wrappedKey") == .notFound)
        #expect(!DefaultsKeychainUpgradeMarkers(defaults: d).isUpgraded(service: Self.service, account: "wrappedKey"))
        b.corruptWrites = false
        _ = kc.read(account: "wrappedKey")
        #expect(b.read(service: Self.service, account: "wrappedKey") == .found(Data("wrapped".utf8)))
    }

    @Test func deniedLegacyReadIsTransientAndCopiesNothing() throws {
        let b = InMemoryKeychainBackend()
        try b.write(Data("k".utf8), service: Self.legacy, account: "dataKey")
        b.setFailingRead(-25293, service: Self.legacy, account: "dataKey")
        let (kc, _) = make(b)
        #expect(kc.read(account: "dataKey") == .failed(-25293))
        #expect(b.read(service: Self.service, account: "dataKey") == .notFound)
        b.setFailingRead(nil, service: Self.legacy, account: "dataKey")
        #expect(kc.read(account: "dataKey") == .found(Data("k".utf8)))
    }

    @Test func deletedOrReplacedValuesNeverComeBackFromTheLegacyItem() throws {
        let b = InMemoryKeychainBackend()
        try b.write(Data("old header".utf8), service: Self.legacy, account: "upload.header")
        try b.write(Data("old id".utf8), service: Self.legacy, account: "upload.clientID")
        let (kc, _) = make(b)

        kc.delete(account: "upload.header")              // user removed it before it was ever read
        #expect(!kc.exists(account: "upload.header"))
        #expect(kc.read(account: "upload.header") == .notFound)
        #expect(b.read(service: Self.legacy, account: "upload.header") == .found(Data("old header".utf8)))

        try kc.write(Data("new id".utf8), account: "upload.clientID")
        #expect(kc.get(account: "upload.clientID") == Data("new id".utf8))
        kc.delete(account: "upload.clientID")
        #expect(kc.read(account: "upload.clientID") == .notFound)
        #expect(b.read(service: Self.legacy, account: "upload.clientID") == .found(Data("old id".utf8)))
    }

    @Test func withoutALegacyServiceOnlyTheCurrentOneIsUsed() throws {
        let b = InMemoryKeychainBackend()
        try b.write(Data("x".utf8), service: Self.legacy, account: "a")
        let (d, _) = suite()
        let kc = UpgradingKeychain(service: Self.service, legacyService: nil, backend: b,
                                   markers: DefaultsKeychainUpgradeMarkers(defaults: d))
        #expect(kc.read(account: "a") == .notFound && !kc.exists(account: "a"))
    }
}

// MARK: - Vault labels

@Suite struct VaultLabelUpgradeTests {
    static let iterations = 1_000

    /// A wrapped key exactly as earlier versions stored it (previous AAD and verifier label).
    private func legacyWrapped(_ dataKey: SymmetricKey, password: String) throws -> Vault.WrappedKey {
        let salt = Vault.randomBytes(Vault.saltByteCount)
        let kek = try Vault.deriveKey(password: password, salt: salt, iterations: Self.iterations, minimumIterations: Self.iterations)
        return Vault.WrappedKey(salt: salt, iterations: Self.iterations,
                                wrapped: try Vault.seal(Vault.keyData(dataKey), key: kek, aad: Vault.legacyWrapAAD),
                                verifier: Vault.passwordVerifier(kek: kek, label: Vault.legacyVerifierLabel))
    }

    @Test func newKeysUseClipFoxLabels() throws {
        #expect(Vault.wrapAAD == Data("ClipFox vault wrap v1".utf8))
        #expect(Vault.verifierLabel == Data("ClipFox vault verifier v1".utf8))
        let dk = Vault.newDataKey()
        let w = try Vault.wrap(dataKey: dk, password: "correct horse", iterations: Self.iterations, minimumIterations: Self.iterations)
        let u = try Vault.unlock(w, password: "correct horse", minimumIterations: Self.iterations)
        #expect(u.upgraded == nil && Vault.keyData(u.key) == Vault.keyData(dk))
    }

    @Test func legacyWrappedKeyStillUnlocksAndIsUpgraded() throws {
        let dk = Vault.newDataKey()
        let old = try legacyWrapped(dk, password: "correct horse")
        let u = try Vault.unlock(old, password: "correct horse", minimumIterations: Self.iterations)
        #expect(Vault.keyData(u.key) == Vault.keyData(dk))
        let up = try #require(u.upgraded)
        #expect(up.salt == old.salt && up.iterations == old.iterations && up.version == old.version)
        #expect(up.wrapped != old.wrapped && up.verifier != old.verifier)

        // The upgraded record uses the current labels: it unlocks without a further upgrade and survives encoding.
        let decoded = try Vault.WrappedKey.decode(try up.encoded())
        let again = try Vault.unlock(decoded, password: "correct horse", minimumIterations: Self.iterations)
        #expect(again.upgraded == nil && Vault.keyData(again.key) == Vault.keyData(dk))
        let kek = try Vault.deriveKey(password: "correct horse", salt: up.salt, iterations: up.iterations, minimumIterations: Self.iterations)
        #expect(up.verifier == Vault.passwordVerifier(kek: kek))
        #expect(try Vault.open(up.wrapped, key: kek, aad: Vault.wrapAAD) == Vault.keyData(dk))
    }

    @Test func wrongPasswordIsRejectedForEitherLabelSet() throws {
        let dk = Vault.newDataKey()
        let old = try legacyWrapped(dk, password: "correct horse")
        #expect(throws: VaultError.wrongPassword) { _ = try Vault.unlock(old, password: "wrong horse", minimumIterations: Self.iterations) }
        let new = try Vault.wrap(dataKey: dk, password: "correct horse", iterations: Self.iterations, minimumIterations: Self.iterations)
        #expect(throws: VaultError.wrongPassword) { _ = try Vault.unlock(new, password: "wrong horse", minimumIterations: Self.iterations) }
    }

    @Test func mixedLabelsAreRejected() throws {
        // A current verifier over a blob wrapped with the previous AAD is damaged data, not something to accept.
        let dk = Vault.newDataKey()
        var w = try legacyWrapped(dk, password: "correct horse")
        let kek = try Vault.deriveKey(password: "correct horse", salt: w.salt, iterations: w.iterations, minimumIterations: Self.iterations)
        w.verifier = Vault.passwordVerifier(kek: kek)
        #expect(throws: VaultError.wrongPassword) { _ = try Vault.unlock(w, password: "correct horse", minimumIterations: Self.iterations) }
    }
}

// MARK: - Sync folder

@Suite struct SyncFolderUpgradeTests {
    @Test func freshCloudFolderGetsClipFoxSync() throws {
        let cloud = try makeTemp(); defer { try? FileManager.default.removeItem(at: cloud) }
        #expect(SyncFolder.syncDirectory(inBase: cloud).lastPathComponent == "ClipFox Sync")
        let created = try SyncFolder.open(baseFolder: cloud)
        #expect(created.url.lastPathComponent == "ClipFox Sync" && mode(created.url) == 0o700)
    }

    @Test func legacySyncFolderIsRenamedOnce() throws {
        let cloud = try makeTemp(); defer { try? FileManager.default.removeItem(at: cloud) }
        let legacy = cloud.appendingPathComponent(LegacyNames.syncFolderName, isDirectory: true)
        try FileManager.default.createDirectory(at: legacy, withIntermediateDirectories: true)
        let device = SyncFolder.deviceFileName(UUID().uuidString)
        try write("x", legacy.appendingPathComponent(device))
        #expect(SyncFolder.syncDirectory(inBase: cloud) == legacy)          // before the upgrade (pure)

        let opened = try SyncFolder.open(baseFolder: cloud)
        #expect(opened.url.lastPathComponent == "ClipFox Sync" && opened.deviceFiles().map(\.name) == [device])
        #expect(!exists(legacy))
        #expect(SyncFolder.upgradeLegacyDirectory(inBase: cloud) == .nothingToDo)
        #expect(try SyncFolder.open(baseFolder: cloud).url == opened.url)
    }

    @Test func whenBothExistClipFoxSyncIsUsedAndTheOtherLeftAlone() throws {
        let cloud = try makeTemp(); defer { try? FileManager.default.removeItem(at: cloud) }
        let legacy = cloud.appendingPathComponent(LegacyNames.syncFolderName, isDirectory: true)
        try FileManager.default.createDirectory(at: legacy, withIntermediateDirectories: true)
        try write("old", legacy.appendingPathComponent(SyncFolder.deviceFileName(UUID().uuidString)))
        try FileManager.default.createDirectory(at: cloud.appendingPathComponent("ClipFox Sync"), withIntermediateDirectories: true)
        #expect(SyncFolder.upgradeLegacyDirectory(inBase: cloud) == .nothingToDo)
        let f = try SyncFolder.open(baseFolder: cloud)
        #expect(f.url.lastPathComponent == "ClipFox Sync" && f.deviceFiles().isEmpty)
        #expect(try FileManager.default.contentsOfDirectory(atPath: legacy.path).count == 1)
    }

    @Test func pickingASyncFolderDirectlyUsesIt() throws {
        let cloud = try makeTemp(); defer { try? FileManager.default.removeItem(at: cloud) }
        let legacy = cloud.appendingPathComponent(LegacyNames.syncFolderName, isDirectory: true)
        try FileManager.default.createDirectory(at: legacy, withIntermediateDirectories: true)
        #expect(try SyncFolder.open(baseFolder: legacy).url == legacy)
        #expect(exists(legacy))
        let current = try SyncFolder.open(baseFolder: cloud)                  // the parent still gets upgraded
        #expect(current.url.lastPathComponent == "ClipFox Sync")
        #expect(try SyncFolder.open(baseFolder: current.url).url == current.url)
    }

    @Test func failedRenameKeepsUsingTheLegacyFolder() throws {
        let cloud = try makeTemp()
        defer { chmod(cloud.path, 0o700); try? FileManager.default.removeItem(at: cloud) }
        let legacy = cloud.appendingPathComponent(LegacyNames.syncFolderName, isDirectory: true)
        try FileManager.default.createDirectory(at: legacy, withIntermediateDirectories: true)
        chmod(cloud.path, 0o500)
        guard case .failed = SyncFolder.upgradeLegacyDirectory(inBase: cloud) else {
            chmod(cloud.path, 0o700); Issue.record("expected a failed rename"); return
        }
        let f = try SyncFolder.open(baseFolder: cloud)
        chmod(cloud.path, 0o700)
        #expect(f.url == legacy)
    }

    @Test func legacySymlinkIsIgnoredAndCurrentSymlinkRefused() throws {
        let cloud = try makeTemp(); defer { try? FileManager.default.removeItem(at: cloud) }
        let elsewhere = try makeTemp(); defer { try? FileManager.default.removeItem(at: elsewhere) }
        try FileManager.default.createSymbolicLink(at: cloud.appendingPathComponent(LegacyNames.syncFolderName), withDestinationURL: elsewhere)
        #expect(SyncFolder.upgradeLegacyDirectory(inBase: cloud) == .nothingToDo)
        let f = try SyncFolder.open(baseFolder: cloud)
        #expect(f.url.lastPathComponent == "ClipFox Sync")
        try FileManager.default.removeItem(at: f.url)
        try FileManager.default.createSymbolicLink(at: cloud.appendingPathComponent("ClipFox Sync"), withDestinationURL: elsewhere)
        #expect(throws: SyncError.self) { try SyncFolder.open(baseFolder: cloud) }
    }

    @Test func fileFormatIsUnchanged() {
        #expect(SyncLimits.magic == Data("DMSYNC1".utf8) && SyncFolder.fileExtension == "dmsync")
    }
}

// MARK: - Formats, themes, stored values

@Suite struct FormatAndThemeUpgradeTests {
    @Test func exportAndImportUseClipfoxFilesOnly() throws {
        #expect(ImportExport.fileExtension == "clipfox" && ImportExport.importFileExtensions == ["clipfox"])
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        let src = try ClipStore(path: dir.appendingPathComponent("a.db").path)
        guard case .inserted(let id) = try src.addClip(formats: text("hello"), description: "hello", sourceApp: "t")
        else { Issue.record("insert"); return }
        let file = dir.appendingPathComponent("clips.clipfox")
        try ImportExport.exportClips(ids: [id], from: src, to: file)
        #expect(try ImportExport.importClips(from: file, into: try ClipStore.inMemory()).clipsImported == 1)
    }

    @Test func onlyTheClipFoxInternalMarkerIsRecognised() {
        #expect(ClipUTI.internalMarker == "org.clipfox.internal")
        #expect(ClipUTI.isInternalMarker("org.clipfox.internal"))
        #expect(!ClipUTI.isInternalMarker("public.utf8-plain-text"))
    }

    @Test func themeFilesUseTheClipFoxFormatOnly() throws {
        let t = ThemeFile(name: "Ocean", colors: ["MainWindowBG": "#102030"])
        #expect(t.format == "clipfox-theme" && ThemeFile.acceptedFormatIDs == ["clipfox-theme"])
        #expect(try ThemeFile.parse(Data(##"{"format":"clipfox-theme","colors":{"MainWindowBG":"#fff"}}"##.utf8)).colors.count == 1)
        let old = Data("{\"format\":\"\(LegacyNames.themeFormatID)\",\"colors\":{\"MainWindowBG\":\"#fff\"}}".utf8)
        #expect(throws: ThemeFile.ValidationError.wrongFormat) { try ThemeFile.parse(old) }
    }

    @Test func savedLegacyThemeFilesAreRewritten() throws {
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        try write("{\"format\":\"\(LegacyNames.themeFormatID)\",\"version\":1,\"name\":\"Ocean\",\"colors\":{\"MainWindowBG\":\"#102030\"}}",
                  dir.appendingPathComponent("Ocean.json"), mode: 0o644)
        let current = try ThemeFile(name: "Forest", colors: ["MainWindowBG": "#204020"]).encoded()
        try current.write(to: dir.appendingPathComponent("Forest.json"))
        try write("not json", dir.appendingPathComponent("notes.txt"))

        #expect(LegacyMigration.upgradeThemeFiles(in: dir) == 1)
        let ocean = try ThemeFile.parse(Data(contentsOf: dir.appendingPathComponent("Ocean.json")))
        #expect(ocean.name == "Ocean" && ocean.colors["MainWindowBG"] == "#102030")
        #expect(mode(dir.appendingPathComponent("Ocean.json")) == 0o600)
        #expect(try Data(contentsOf: dir.appendingPathComponent("Forest.json")) == current)
        #expect(read(dir.appendingPathComponent("notes.txt")) == "not json")
        #expect(LegacyMigration.upgradeThemeFiles(in: dir) == 0)                       // idempotent
        #expect(LegacyMigration.upgradeThemeFiles(in: dir.appendingPathComponent("missing")) == 0)
    }

    @Test func storedThemeSelectionIsUpgraded() {
        let (d, _) = suite()
        d.set(LegacyNames.darkerThemeName, forKey: "themeName")
        #expect(LegacyMigration.upgradeStoredValues(d) == ["themeName"])
        #expect(Settings(defaults: d).themeName == "Darker")
        #expect(ThemeData.all.contains { $0.name == "Darker" } && ThemeData.all.count == 12)
        #expect(LegacyMigration.upgradeStoredValues(d).isEmpty)
        d.set("Nord", forKey: "themeName")
        #expect(LegacyMigration.upgradeStoredValues(d).isEmpty && Settings(defaults: d).themeName == "Nord")
    }
}
