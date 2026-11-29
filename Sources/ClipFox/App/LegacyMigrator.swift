// LegacyMigrator.swift — launch-time upgrades of data written by earlier versions.
// The file and preference logic is LegacyMigration (ClipFoxCore, unit-tested); this adds the AppKit parts: asking a
// still-running previous version to quit before its folder is moved, telling the user if the move failed, and the
// per-launch database-file / theme / stored-value upgrades.

import AppKit
import ClipFoxCore

@MainActor
enum LegacyMigrator {
    /// Short HUD text to show once after a successful hand-over (read by AppDelegate's first-run checks).
    private(set) static var notice: String?

    /// Runs the one-time hand-over from the previous version if it hasn't run yet, then the idempotent per-launch
    /// upgrades. Returns false when ClipFox should quit instead of starting.
    static func runIfNeeded(defaults: UserDefaults = .standard) -> Bool {
        guard handOver(defaults: defaults) else { return false }
        LegacyMigration.upgradeStoredValues(defaults)
        let themes = LegacyMigration.upgradeThemeFiles(in: AppIdentity.supportDirectory().appendingPathComponent("Themes", isDirectory: true))
        if themes > 0 { NSLog("ClipFox: upgraded %ld saved theme file(s)", themes) }
        return true
    }

    /// The database file to open in `directory`, renaming the file used by earlier versions first (with its -wal/-shm).
    static func databaseURL(in directory: URL) -> URL {
        let outcome = LegacyMigration.upgradeDatabaseFile(in: directory)
        switch outcome {
        case .renamed(let url):
            NSLog("ClipFox: database renamed to %@", url.lastPathComponent)
        case .keptLegacy(let url, let reason):
            NSLog("ClipFox: could not rename the database (%@); still using %@", reason, url.lastPathComponent)
        case .current:
            break
        }
        return outcome.url
    }

    private static func handOver(defaults: UserDefaults) -> Bool {
        guard !LegacyMigration.isDone(defaults) else { return true }
        let base = AppIdentity.applicationSupportBase()
        if LegacyMigration.wouldMoveFolder(base: base, defaults: defaults), !ensurePreviousVersionQuit() { return false }

        let old = defaults.persistentDomain(forName: LegacyNames.preferencesDomain)
        let ownDomain = Bundle.main.bundleIdentifier ?? AppIdentity.bundleID
        let current = defaults.persistentDomain(forName: ownDomain) ?? [:]
        let report = LegacyMigration.run(base: base, oldDefaults: old, newDomain: current, defaults: defaults)
        NSLog("ClipFox: previous-version hand-over: folder %@, %ld preference(s) copied",
              String(describing: report.folder), report.copiedKeys.count)

        switch report.folder {
        case .failed(let reason):
            NSApp.activate(ignoringOtherApps: true)
            let a = NSAlert()
            a.alertStyle = .warning
            a.messageText = "ClipFox couldn’t move the data of the previous version"
            a.informativeText = """
            Your clipboard history, locked notes and themes are untouched in \
            \(LegacyMigration.legacySupportFolder(base: base).path).

            \(reason)

            Quit ClipFox and open it again to retry, or continue with an empty history.
            """
            a.addButton(withTitle: "Quit ClipFox")
            a.addButton(withTitle: "Continue")
            if a.runModal() == .alertFirstButtonReturn { return false }
            defaults.set(true, forKey: LegacyMigration.flagKey)
        case .moved:
            notice = "Your clips and settings from the previous version came along"
        case .keptBoth, .nothingToMove:
            if !report.copiedKeys.isEmpty { notice = "Your settings from the previous version came along" }
        }
        return true
    }

    /// If the previous version is running, asks the user to let ClipFox quit it (its database must not be moved while
    /// open). Returns false when it is still running and ClipFox should quit.
    private static func ensurePreviousVersionQuit() -> Bool {
        let running = NSRunningApplication.runningApplications(withBundleIdentifier: LegacyNames.preferencesDomain)
        guard !running.isEmpty else { return true }
        NSApp.activate(ignoringOtherApps: true)
        let a = NSAlert()
        a.alertStyle = .informational
        a.messageText = "The previous version is still running"
        a.informativeText = """
        ClipFox will move your clipboard history, settings and locked notes from the previous version. \
        The previous version has to quit first.

        Afterwards you can move the old app to the Trash.
        """
        a.addButton(withTitle: "Quit It and Continue")
        a.addButton(withTitle: "Quit ClipFox")
        guard a.runModal() == .alertFirstButtonReturn else { return false }

        running.forEach { $0.terminate() }
        let deadline = Date().addingTimeInterval(10)
        while Date() < deadline, running.contains(where: { !$0.isTerminated }) {
            RunLoop.current.run(until: Date().addingTimeInterval(0.2))
        }
        guard running.contains(where: { !$0.isTerminated }) else { return true }

        let b = NSAlert()
        b.alertStyle = .warning
        b.messageText = "The previous version is still running"
        b.informativeText = "Quit it from its menu-bar icon, then open ClipFox again. Nothing has been moved yet."
        b.addButton(withTitle: "Quit ClipFox")
        b.runModal()
        return false
    }
}
