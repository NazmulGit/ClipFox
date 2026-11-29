import Testing
import Foundation
@testable import ClipFoxCore

// DittoMac -> ClipFox: support-folder move, preference copy, idempotence, sync sub-folder choice, file formats that
// must stay compatible. Everything runs against throwaway temp folders and UserDefaults suites.

private func makeTemp() throws -> URL {
    let d = FileManager.default.temporaryDirectory.appendingPathComponent("cf-mig-\(UUID().uuidString)", isDirectory: true)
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

/// A DittoMac support folder as 1.2 leaves it: DB + WAL set, uploads history, a theme, sync state.
private func makeLegacyFolder(in base: URL) throws -> URL {
    let legacy = base.appendingPathComponent("DittoMac", isDirectory: true)
    try FileManager.default.createDirectory(at: legacy, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
    chmod(legacy.path, 0o700)
    for name in ["Ditto.db", "Ditto.db-wal", "Ditto.db-shm", "uploads.json", "sync-index.json", "sync-tombstones.json"] {
        try write("content of \(name)", legacy.appendingPathComponent(name))
    }
    try write("{\"format\":\"dittomac-theme\"}", legacy.appendingPathComponent("Themes/Ocean.json"))
    return legacy
}

private func suite() -> (UserDefaults, String) {
    let name = "cf-mig-test-\(UUID().uuidString)"
    return (UserDefaults(suiteName: name)!, name)
}

@Suite struct SupportFolderMigrationTests {
    @Test func planNothingWhenThereIsNoDittoMacFolder() throws {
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

        #expect(!FileManager.default.fileExists(atPath: legacy.path))
        #expect(mode(current) == 0o700)
        for name in ["Ditto.db", "Ditto.db-wal", "Ditto.db-shm", "uploads.json", "sync-index.json", "sync-tombstones.json"] {
            let f = current.appendingPathComponent(name)
            #expect(try String(contentsOf: f, encoding: .utf8) == "content of \(name)", "\(name)")
            #expect(mode(f) == 0o600, "\(name)")
        }
        #expect(FileManager.default.fileExists(atPath: current.appendingPathComponent("Themes/Ocean.json").path))
    }

    @Test func keepsBothWhenClipFoxFolderAlreadyExists() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        let legacy = try makeLegacyFolder(in: base)
        let current = base.appendingPathComponent("ClipFox", isDirectory: true)
        try write("clipfox db", current.appendingPathComponent("Ditto.db"))
        #expect(LegacyMigration.migrateFolder(base: base) == .keptBoth(legacy: legacy, current: current))
        #expect(try String(contentsOf: current.appendingPathComponent("Ditto.db"), encoding: .utf8) == "clipfox db")
        #expect(try String(contentsOf: legacy.appendingPathComponent("Ditto.db"), encoding: .utf8) == "content of Ditto.db")
    }

    @Test func neverOverwritesAClipFoxFileOrFollowsALegacySymlink() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        // A plain file named ClipFox is "something exists": nothing is replaced.
        _ = try makeLegacyFolder(in: base)
        try write("not a folder", base.appendingPathComponent("ClipFox"))
        if case .keptBoth = LegacyMigration.migrateFolder(base: base) {} else { Issue.record("file named ClipFox was not respected") }
        #expect(try String(contentsOf: base.appendingPathComponent("ClipFox"), encoding: .utf8) == "not a folder")

        // A symlink named DittoMac is never followed or moved.
        let base2 = try makeTemp(); defer { try? FileManager.default.removeItem(at: base2) }
        let target = base2.appendingPathComponent("Elsewhere", isDirectory: true)
        try FileManager.default.createDirectory(at: target, withIntermediateDirectories: true)
        try FileManager.default.createSymbolicLink(at: base2.appendingPathComponent("DittoMac"), withDestinationURL: target)
        #expect(LegacyMigration.migrateFolder(base: base2) == .nothingToMove)
        #expect(FileManager.default.fileExists(atPath: target.path))
        #expect(!FileManager.default.fileExists(atPath: base2.appendingPathComponent("ClipFox").path))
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
        #expect(!d.bool(forKey: LegacyMigration.flagKey))   // retried next launch
        #expect(d.integer(forKey: "maxEntries") == 900)      // preferences are still copied (idempotent)
        #expect(FileManager.default.fileExists(atPath: legacy.appendingPathComponent("Ditto.db").path))
    }
}

@Suite struct PreferenceMigrationTests {
    @Test func copiesOnlyUnsetKeysAndSkipsIdentityKeys() {
        let old: [String: Any] = ["maxEntries": 900, "linesPerRow": 3, "uploadProvider": "zeroX0",
                                  "screenshotSaveFolder": "~/Pictures/DittoMac Screenshots",
                                  "accessibilityIntroShown": true, "loginItemRegisteredPath": "/Applications/DittoMac.app",
                                  "migratedFromDittoMac": true]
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

        // Second run: a no-op even if a new DittoMac folder appeared (e.g. the old app was started again).
        let again = try makeLegacyFolder(in: base)
        d.set(1, forKey: "maxEntries")
        let r2 = LegacyMigration.run(base: base, oldDefaults: ["maxEntries": 999, "newKey": 1],
                                     newDomain: d.persistentDomain(forName: name) ?? [:], defaults: d)
        #expect(r2.alreadyDone && r2.copiedKeys.isEmpty && r2.folder == .nothingToMove)
        #expect(d.integer(forKey: "maxEntries") == 1 && d.object(forKey: "newKey") == nil)
        #expect(FileManager.default.fileExists(atPath: again.appendingPathComponent("Ditto.db").path))
        #expect(!LegacyMigration.wouldMoveFolder(base: base, defaults: d))
    }

    @Test func freshInstallWithoutDittoMac() throws {
        let base = try makeTemp(); defer { try? FileManager.default.removeItem(at: base) }
        let (d, _) = suite()
        #expect(!LegacyMigration.wouldMoveFolder(base: base, defaults: d))
        let r = LegacyMigration.run(base: base, oldDefaults: nil, newDomain: [:], defaults: d)
        #expect(!r.foundLegacyData && r.folder == .nothingToMove && d.bool(forKey: LegacyMigration.flagKey))
        #expect(!FileManager.default.fileExists(atPath: base.appendingPathComponent("ClipFox").path))  // the app creates it later
    }

    @Test func identity() {
        #expect(AppIdentity.bundleID == "io.github.clipfox.ClipFox" && AppIdentity.legacyBundleID == "io.github.dittomac.DittoMac")
        let base = URL(fileURLWithPath: "/tmp/AS", isDirectory: true)
        #expect(AppIdentity.supportDirectory(base: base).path == "/tmp/AS/ClipFox")
        #expect(AppIdentity.databaseFileName == "Ditto.db")
    }
}

@Suite struct SyncSubfolderRuleTests {
    @Test func usesExistingDittoMacSyncElseCreatesClipFoxSync() throws {
        let cloud = try makeTemp(); defer { try? FileManager.default.removeItem(at: cloud) }
        #expect(SyncFolder.syncDirectory(inBase: cloud).lastPathComponent == "ClipFox Sync")
        let created = try SyncFolder.open(baseFolder: cloud)
        #expect(created.url.lastPathComponent == "ClipFox Sync" && mode(created.url) == 0o700)

        let cloud2 = try makeTemp(); defer { try? FileManager.default.removeItem(at: cloud2) }
        let legacy = cloud2.appendingPathComponent("DittoMac Sync", isDirectory: true)
        try FileManager.default.createDirectory(at: legacy, withIntermediateDirectories: true)
        try write("x", legacy.appendingPathComponent(SyncFolder.deviceFileName(UUID().uuidString)))
        let opened = try SyncFolder.open(baseFolder: cloud2)
        #expect(opened.url.lastPathComponent == "DittoMac Sync" && opened.deviceFiles().count == 1)
        #expect(!FileManager.default.fileExists(atPath: cloud2.appendingPathComponent("ClipFox Sync").path))

        // Both present: the shared DittoMac Sync folder wins (the Windows app follows the same rule).
        try FileManager.default.createDirectory(at: cloud2.appendingPathComponent("ClipFox Sync"), withIntermediateDirectories: true)
        #expect(try SyncFolder.open(baseFolder: cloud2).url.lastPathComponent == "DittoMac Sync")

        // Picking the sync folder itself works for either name.
        #expect(try SyncFolder.open(baseFolder: legacy).url == legacy)
    }

    @Test func legacySymlinkIsIgnoredAndCurrentSymlinkRefused() throws {
        let cloud = try makeTemp(); defer { try? FileManager.default.removeItem(at: cloud) }
        let elsewhere = try makeTemp(); defer { try? FileManager.default.removeItem(at: elsewhere) }
        try FileManager.default.createSymbolicLink(at: cloud.appendingPathComponent("DittoMac Sync"), withDestinationURL: elsewhere)
        let f = try SyncFolder.open(baseFolder: cloud)
        #expect(f.url.lastPathComponent == "ClipFox Sync")
        try FileManager.default.removeItem(at: f.url)
        try FileManager.default.createSymbolicLink(at: cloud.appendingPathComponent("ClipFox Sync"), withDestinationURL: elsewhere)
        #expect(throws: SyncError.self) { try SyncFolder.open(baseFolder: cloud) }
    }

    @Test func formatMagicIsUnchanged() {
        #expect(SyncLimits.magic == Data("DMSYNC1".utf8) && SyncFolder.fileExtension == "dmsync")
        #expect(Vault.wrapAAD == Data("DittoMac vault wrap v1".utf8))
    }
}

@Suite struct RebrandFormatTests {
    @Test func exportUsesClipfoxAndImportStillTakesDittoclips() throws {
        #expect(ImportExport.fileExtension == "clipfox" && ImportExport.importFileExtensions == ["clipfox", "dittoclips"])
        let dir = try makeTemp(); defer { try? FileManager.default.removeItem(at: dir) }
        let src = try ClipStore(path: dir.appendingPathComponent("a.db").path)
        guard case .inserted(let id) = try src.addClip(formats: [ClipFormat(type: ClipUTI.plainText, data: Data("hello".utf8))],
                                                      description: "hello", sourceApp: "t") else { Issue.record("insert"); return }
        let legacyFile = dir.appendingPathComponent("old.dittoclips")
        try ImportExport.exportClips(ids: [id], from: src, to: legacyFile)
        let dst = try ClipStore.inMemory()
        #expect(try ImportExport.importClips(from: legacyFile, into: dst).clipsImported == 1)
    }

    @Test func internalMarkers() {
        #expect(ClipUTI.internalMarker == "org.clipfox.internal")
        #expect(ClipUTI.isInternalMarker("org.clipfox.internal") && ClipUTI.isInternalMarker("org.dittomac.internal"))
        #expect(!ClipUTI.isInternalMarker("public.utf8-plain-text"))
    }

    @Test func themeFilesStayInterchangeable() throws {
        let t = ThemeFile(name: "Ocean", colors: ["MainWindowBG": "#102030"])
        #expect(t.format == "dittomac-theme")
        #expect(try ThemeFile.parse(Data(##"{"format":"clipfox-theme","colors":{"MainWindowBG":"#fff"}}"##.utf8)).colors.count == 1)
        #expect(try ThemeFile.parse(Data(##"{"format":"dittomac-theme","colors":{"MainWindowBG":"#fff"}}"##.utf8)).colors.count == 1)
        #expect(StickyNoteMarker.sourceApp == "io.github.dittomac.note")
    }
}
