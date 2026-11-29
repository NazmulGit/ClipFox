// DittoMacMigrator.swift — first-launch hand-over from DittoMac (the app's former name) to ClipFox.
// The file and preference logic is LegacyMigration (ClipFoxCore, unit-tested); this adds the AppKit parts: asking a
// still-running DittoMac to quit before its folder is moved, and telling the user if the move failed.

import AppKit
import ClipFoxCore

@MainActor
enum DittoMacMigrator {
    /// Short HUD text to show once after a successful migration (read by AppDelegate's first-run checks).
    private(set) static var notice: String?

    /// Runs the one-time migration if it hasn't run yet. Returns false when ClipFox should quit instead of starting.
    static func runIfNeeded(defaults: UserDefaults = .standard) -> Bool {
        guard !defaults.bool(forKey: LegacyMigration.flagKey) else { return true }
        let base = AppIdentity.applicationSupportBase()
        if LegacyMigration.wouldMoveFolder(base: base, defaults: defaults), !ensureDittoMacQuit() { return false }

        let old = defaults.persistentDomain(forName: AppIdentity.legacyBundleID)
        let ownDomain = Bundle.main.bundleIdentifier ?? AppIdentity.bundleID
        let current = defaults.persistentDomain(forName: ownDomain) ?? [:]
        let report = LegacyMigration.run(base: base, oldDefaults: old, newDomain: current, defaults: defaults)
        NSLog("ClipFox: DittoMac migration: folder %@, %ld preference(s) copied",
              String(describing: report.folder), report.copiedKeys.count)

        switch report.folder {
        case .failed(let reason):
            NSApp.activate(ignoringOtherApps: true)
            let a = NSAlert()
            a.alertStyle = .warning
            a.messageText = "ClipFox couldn’t move your DittoMac data"
            a.informativeText = """
            Your clipboard history, locked notes and themes are untouched in \
            ~/Library/Application Support/\(AppIdentity.legacySupportFolderName).

            \(reason)

            Quit ClipFox and open it again to retry, or continue with an empty history.
            """
            a.addButton(withTitle: "Quit ClipFox")
            a.addButton(withTitle: "Continue")
            if a.runModal() == .alertFirstButtonReturn { return false }
            defaults.set(true, forKey: LegacyMigration.flagKey)
        case .moved:
            notice = "DittoMac is now ClipFox — your clips and settings came along"
        case .keptBoth, .nothingToMove:
            if !report.copiedKeys.isEmpty { notice = "DittoMac is now ClipFox — your settings came along" }
        }
        return true
    }

    /// If DittoMac is running, asks the user to let ClipFox quit it (its database must not be moved while open).
    /// Returns false when DittoMac is still running and ClipFox should quit.
    private static func ensureDittoMacQuit() -> Bool {
        let running = NSRunningApplication.runningApplications(withBundleIdentifier: AppIdentity.legacyBundleID)
        guard !running.isEmpty else { return true }
        NSApp.activate(ignoringOtherApps: true)
        let a = NSAlert()
        a.alertStyle = .informational
        a.messageText = "DittoMac is now ClipFox"
        a.informativeText = """
        ClipFox will move your DittoMac clipboard history, settings and locked notes. DittoMac has to quit first.

        Afterwards you can move the old DittoMac app to the Trash.
        """
        a.addButton(withTitle: "Quit DittoMac and Continue")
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
        b.messageText = "DittoMac is still running"
        b.informativeText = "Quit DittoMac from its menu-bar icon, then open ClipFox again. Nothing has been moved yet."
        b.addButton(withTitle: "Quit ClipFox")
        b.runModal()
        return false
    }
}
