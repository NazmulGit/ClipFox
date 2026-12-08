// ClipboardMonitor.swift — polls NSPasteboard.general and stores new clips in ClipStore.

import AppKit
import ClipFoxCore

@MainActor
final class ClipboardMonitor: ClipboardMonitoring {
    unowned let state: AppState

    /// Markers that mean "don't record this" (password managers, transient / generated content).
    /// Rules (markers, handled types, custom types, change count, privacy) live in ClipFoxCore.PasteboardPolicy.
    static let skipTypes: Set<String> = PasteboardPolicy.skipMarkers

    /// Full-formatting set (Settings.keepFullFormatting): pasteboard type read → type stored. Kept byte for byte.
    static let fullFormattingSources: [(read: String, store: String)] = [
        (ClipUTI.webArchive, ClipUTI.webArchive), (ClipUTI.legacyWebArchive, ClipUTI.webArchive),
        (ClipUTI.flatRTFD, ClipUTI.flatRTFD), (ClipUTI.rtfd, ClipUTI.rtfd),
        (ClipUTI.jpeg, ClipUTI.jpeg), (ClipUTI.gif, ClipUTI.gif), (ClipUTI.heic, ClipUTI.heic), (ClipUTI.pdf, ClipUTI.pdf),
        (ClipUTI.url, ClipUTI.url), (ClipUTI.urlName, ClipUTI.urlName),
    ]
    /// A single full-formatting format larger than this is skipped (the clip's other formats are still stored).
    static let maxRichFormatBytes = 64 * 1024 * 1024
    /// Rich formats larger than this aren't parsed to derive a plain-text description.
    static let maxDeriveTextBytes = 16 * 1024 * 1024

    private var timer: Timer?
    private var gate: PasteboardPolicy.ChangeCountGate
    private var pendingCapture: DispatchWorkItem?
    private var captureGroup: (id: Int64, until: Date)?
    private var accessDeniedNotified = false

    /// Outcome of one read of the pasteboard.
    enum CaptureResult: Equatable {
        case stored
        case nothing(PasteboardPolicy.UnrecordedReason)
        case notStored            // filtered (own write, app include/exclude, rules, size) or store error
        case changedDuringRead    // another copy happened mid-read; the next poll picks it up
    }

    var isConnected: Bool {
        get { state.settings.connectedToClipboard }
        set {
            guard newValue != state.settings.connectedToClipboard else { return }
            state.settings.connectedToClipboard = newValue
            // Don't capture what was copied while disconnected.
            gate.resync(NSPasteboard.general.changeCount)
            NotificationCenter.default.post(name: .connectionChanged, object: nil)
        }
    }

    init(state: AppState) {
        self.state = state
        self.gate = PasteboardPolicy.ChangeCountGate(current: NSPasteboard.general.changeCount)
    }

    /// macOS 15.4+ pasteboard privacy setting for ClipFox (`NSPasteboard.accessBehavior`). Reading it shows no
    /// alert. ClipFox never works around it: "Deny" means no capture; "Ask" means macOS asks the user.
    static func access(_ pb: NSPasteboard = .general) -> PasteboardPolicy.Access {
        #if compiler(>=6.1)   // Xcode 16.3+ = macOS 15.4 SDK, where accessBehavior exists
        if #available(macOS 15.4, *) {
            switch pb.accessBehavior {
            case .default: return .systemDefault
            case .ask: return .ask
            case .alwaysAllow: return .alwaysAllow
            case .alwaysDeny: return .alwaysDeny
            @unknown default: return .systemDefault
            }
        }
        #endif
        return .unavailable
    }

    func start() {
        guard timer == nil else { return }
        let t = Timer(timeInterval: 0.5, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.poll() }
        }
        t.tolerance = 0.1
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    func stop() {
        timer?.invalidate()
        timer = nil
    }

    // MARK: ClipboardMonitoring

    func captureNextClip(intoGroup groupID: Int64, until: Date) {
        captureGroup = (groupID, until)
    }

    func saveCurrentClipboard() {
        pendingCapture?.cancel()
        let app = NSWorkspace.shared.frontmostApplication
        gate.resync(NSPasteboard.general.changeCount)
        switch capture(force: true, app: app) {
        case .stored: state.message("Saved current clipboard")
        case .nothing(.accessDenied): reportUnrecorded(.accessDenied)
        default: state.message("Nothing to save from the clipboard")
        }
    }

    func ignoreChangeCount(_ count: Int) {
        gate.ignore(upTo: count)
    }

    // MARK: Polling

    private func poll() {
        let cc = NSPasteboard.general.changeCount
        guard gate.observe(cc) == .capture, isConnected else { return }
        let app = NSWorkspace.shared.frontmostApplication
        pendingCapture?.cancel()
        // Wait briefly so the source app finishes writing every format.
        scheduleCapture(cc: cc, app: app, afterMS: state.settings.saveClipDelayMS, readsDone: 0)
    }

    private func scheduleCapture(cc: Int, app: NSRunningApplication?, afterMS delay: Int, readsDone: Int) {
        if delay <= 0 {
            runCapture(cc: cc, app: app, readsDone: readsDone)
            return
        }
        let work = DispatchWorkItem { [weak self] in
            MainActor.assumeIsolated { self?.runCapture(cc: cc, app: app, readsDone: readsDone) }
        }
        pendingCapture = work
        DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(min(delay, 2000)), execute: work)
    }

    /// One capture attempt for change count `cc`. Lazily provided data gets up to two re-reads, but only when a
    /// read cannot show the macOS paste alert (PasteboardPolicy.retryDelayMS).
    private func runCapture(cc: Int, app: NSRunningApplication?, readsDone: Int) {
        guard NSPasteboard.general.changeCount == cc else { return }
        guard case .nothing(let reason) = capture(force: false, app: app) else { return }
        if let next = PasteboardPolicy.retryDelayMS(readsDone: readsDone + 1, reason: reason, access: Self.access()) {
            scheduleCapture(cc: cc, app: app, afterMS: next, readsDone: readsDone + 1)
        } else {
            reportUnrecorded(reason)
        }
    }

    /// Diagnostics only: the reason, never clipboard content.
    private func reportUnrecorded(_ reason: PasteboardPolicy.UnrecordedReason) {
        switch reason {
        case .accessDenied:
            guard !accessDeniedNotified else { return }
            accessDeniedNotified = true
            state.message("macOS denies ClipFox clipboard access. Change it in System Settings › Privacy & Security.")
        case .filePromiseOnly, .noReadableData:
            NSLog("ClipFox: copy not recorded (%@)", reason.rawValue)
        case .empty, .marker:
            break
        }
    }

    // MARK: Capture

    /// Reads the pasteboard and stores a clip (`.stored` also covers a bumped duplicate).
    @discardableResult
    private func capture(force: Bool, app: NSRunningApplication?) -> CaptureResult {
        let settings = state.settings
        let pb = NSPasteboard.general
        guard PasteboardPolicy.mayRead(Self.access(pb)) else { return .nothing(.accessDenied) }
        let changeCountBefore = pb.changeCount
        guard let types = pb.types, !types.isEmpty else { return .nothing(.empty) }
        let typeList = types.map(\.rawValue)
        let itemTypes = (pb.pasteboardItems ?? []).map { $0.types.map(\.rawValue) }
        if PasteboardPolicy.shouldSkip(types: typeList, itemTypes: itemTypes) { return .nothing(.marker) }
        let typeNames = Set(typeList)
        if !force, typeNames.contains(where: ClipUTI.isInternalMarker) { return .notStored }

        let bundleID = app?.bundleIdentifier ?? ""
        let appName = app?.localizedName ?? ""
        if !force {
            let include = settings.copyAppInclude.trimmingCharacters(in: .whitespaces)
            if !include.isEmpty, include != "*",
               !(CopyRuleEngine.wildcardMatch(include, bundleID) || CopyRuleEngine.wildcardMatch(include, appName)) {
                return .notStored
            }
            let exclude = settings.copyAppExclude.trimmingCharacters(in: .whitespaces)
            if !exclude.isEmpty,
               CopyRuleEngine.wildcardMatch(exclude, bundleID) || CopyRuleEngine.wildcardMatch(exclude, appName) {
                return .notStored
            }
        }

        let enabled = Set(settings.enabledTypes)
        let all = settings.supportAllTypes
        func wants(_ t: String) -> Bool { all || enabled.contains(t) }

        var formats: [ClipFormat] = []
        var text: String?
        var fileNames: [String] = []
        var imageSize: NSSize?

        if wants(ClipUTI.plainText), let s = pb.string(forType: .string), !s.isEmpty {
            text = s
            formats.append(ClipFormat(type: ClipUTI.plainText, data: Data(s.utf8)))
        }
        if wants(ClipUTI.rtf), let d = pb.data(forType: .rtf), !d.isEmpty {
            formats.append(ClipFormat(type: ClipUTI.rtf, data: d))
        }
        if wants(ClipUTI.html), let d = pb.data(forType: .html), !d.isEmpty {
            formats.append(ClipFormat(type: ClipUTI.html, data: d))
        }
        if wants(ClipUTI.png) || wants(ClipUTI.tiff) {
            if let d = pb.data(forType: .png), !d.isEmpty {
                formats.append(ClipFormat(type: ClipUTI.png, data: d))
                // Pixel size from the header (no decode); NSBitmapImageRep.size would be points, not pixels.
                imageSize = ImageProbe.pixelSize(d).map { NSSize(width: $0.width, height: $0.height) }
            } else if let d = pb.data(forType: .tiff), !d.isEmpty {
                let px = ImageProbe.pixelSize(d)
                switch PasteboardPolicy.tiffAction(pixelSize: px, byteCount: d.count, maxRawBytes: Self.maxRichFormatBytes) {
                case .convertToPNG:
                    if let rep = NSBitmapImageRep(data: d), let png = rep.representation(using: .png, properties: [:]) {
                        formats.append(ClipFormat(type: ClipUTI.png, data: png))
                        imageSize = NSSize(width: rep.pixelsWide, height: rep.pixelsHigh)
                    }
                case .storeRaw:   // too large to decode safely here: keep the original bytes
                    formats.append(ClipFormat(type: ClipUTI.tiff, data: d))
                    imageSize = px.map { NSSize(width: $0.width, height: $0.height) }
                case .skip:
                    break
                }
            }
        }
        // Full formatting: web archives (HTML + embedded images), RTFD (text with inline images), JPEG/GIF/HEIC,
        // PDF and links, independent of the enabled-types list.
        var richTypes = Set<String>()
        if settings.keepFullFormatting {
            for (read, storeAs) in Self.fullFormattingSources where typeNames.contains(read) && !richTypes.contains(storeAs) {
                guard let d = pb.data(forType: NSPasteboard.PasteboardType(read)), !d.isEmpty,
                      d.count <= Self.maxRichFormatBytes else { continue }
                formats.append(ClipFormat(type: storeAs, data: d))
                richTypes.insert(storeAs)
            }
            if imageSize == nil, let img = formats.first(where: { [ClipUTI.jpeg, ClipUTI.gif, ClipUTI.heic].contains($0.type) }),
               let px = ImageProbe.pixelSize(img.data) {
                imageSize = NSSize(width: px.width, height: px.height)
            }
        }
        if wants(ClipUTI.fileURL),
           let urls = pb.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL],
           !urls.isEmpty {
            formats.append(ClipFormat(type: ClipUTI.fileURL, data: Data(urls.map(\.absoluteString).joined(separator: "\n").utf8)))
            fileNames = urls.map(\.lastPathComponent)
        }
        // Extra / custom types.
        for t in types where PasteboardPolicy.shouldStoreExtra(t.rawValue, supportAllTypes: all, enabledTypes: enabled,
                                                                alreadyStored: richTypes) {
            if let d = pb.data(forType: t), !d.isEmpty { formats.append(ClipFormat(type: t.rawValue, data: d)) }
        }
        // No lock exists on NSPasteboard: if another copy landed while reading, the formats may mix two copies.
        guard PasteboardPolicy.isConsistentSnapshot(changeCountBefore: changeCountBefore,
                                                    changeCountAfter: pb.changeCount) else { return .changedDuringRead }
        guard !formats.isEmpty else {
            return .nothing(PasteboardPolicy.unrecordedReason(types: typeList, itemTypes: itemTypes))
        }

        // Rich-only sources (RTFD from Notes, HTML-only web content): derive plain text for the description and
        // full-text search. RTF/RTFD are parsed by AppKit locally; HTML/web archives by ClipFoxCore (no WebKit).
        if text == nil, fileNames.isEmpty,
           formats.contains(where: { ClipUTI.richTextTypes.contains($0.type) && $0.data.count <= Self.maxDeriveTextBytes }) {
            let parseable = formats.filter { $0.data.count <= Self.maxDeriveTextBytes }
            if let derived = PasteContent.derivedPlainText(from: parseable) {
                text = derived
                formats.insert(ClipFormat(type: ClipUTI.plainText, data: Data(derived.utf8)), at: 0)
            }
        }

        let maxBytes = settings.maxClipSizeBytes
        if maxBytes > 0 {
            // Over the total cap: drop full-formatting extras (largest first) before rejecting the clip.
            var total = formats.reduce(0) { $0 + $1.data.count }
            while total > maxBytes,
                  let idx = formats.indices.filter({ richTypes.contains(formats[$0].type) }).max(by: { formats[$0].data.count < formats[$1].data.count }) {
                total -= formats[idx].data.count
                formats.remove(at: idx)
            }
            if total > maxBytes { return .notStored }
        }

        // Copy rules.
        let outcome = CopyRuleEngine.evaluate(rules: settings.copyRules, text: text, appBundleID: bundleID, appName: appName)
        if outcome.ignore && !force { return .notStored }
        if let newText = outcome.text, newText != text, text != nil {
            text = newText
            // Rich formats no longer match the rewritten text.
            formats.removeAll { $0.type == ClipUTI.plainText || ClipUTI.richTextTypes.contains($0.type) }
            formats.insert(ClipFormat(type: ClipUTI.plainText, data: Data(newText.utf8)), at: 0)
        }
        if outcome.stripToPlain, text != nil {
            formats.removeAll { $0.type != ClipUTI.plainText }
        }

        let description = Self.makeDescription(text: text, fileNames: fileNames, imageSize: imageSize,
                                               formats: formats, maxChars: settings.descTextSize)

        // Destination group.
        var parentID = ClipConstants.topLevelParent
        if let cg = captureGroup {
            captureGroup = nil
            if cg.until > Date() { parentID = cg.id }
        }
        if parentID == ClipConstants.topLevelParent, let name = outcome.groupName {
            parentID = groupID(named: name)
        }

        var opts = ClipStore.AddOptions()
        opts.allowDuplicates = settings.allowDuplicates
        opts.allowBackToBackDuplicates = settings.allowBackToBackDuplicates
        opts.makeTopSticky = outcome.makeTopSticky
        opts.makeLastSticky = outcome.makeLastSticky
        opts.replaceTopSticky = outcome.replaceTopSticky

        let result: AddResult
        do {
            result = try state.store.addClip(formats: formats, description: description, sourceApp: bundleID.isEmpty ? appName : bundleID,
                                             parentID: parentID, options: opts)
        } catch {
            NSLog("ClipFox: failed to store clip: \(error)")
            return .notStored
        }

        let clipID: Int64
        switch result {
        case .inserted(let id): clipID = id
        case .duplicateBumped(let id): clipID = id
        case .rejected: return .notStored
        }
        if outcome.neverAutoDelete, var clip = try? state.store.clip(id: clipID), !clip.dontAutoDelete {
            clip.dontAutoDelete = true
            try? state.store.update(clip)
        }
        playSound()
        settings.recordCopy()
        if case .inserted = result { state.friends?.sendToAutoPeers(clipID: clipID) }
        state.clipsChanged()
        state.scheduleRetention?()
        return .stored
    }

    private func groupID(named name: String) -> Int64 {
        let trimmed = name.trimmingCharacters(in: .whitespaces)
        guard !trimmed.isEmpty else { return ClipConstants.topLevelParent }
        if let g = (try? state.store.groups())?.first(where: { $0.text.caseInsensitiveCompare(trimmed) == .orderedSame }) {
            return g.id
        }
        return (try? state.store.createGroup(name: trimmed, parentID: ClipConstants.topLevelParent)) ?? ClipConstants.topLevelParent
    }

    private func playSound() {
        let s = state.settings.playSoundOnCopy.trimmingCharacters(in: .whitespaces)
        guard !s.isEmpty else { return }
        if s.hasPrefix("/") {
            NSSound(contentsOfFile: s, byReference: true)?.play()
        } else {
            NSSound(named: NSSound.Name(s))?.play()
        }
    }

    /// Upstream: description = first N chars of text with leading whitespace stripped; files → "Copied File(s) - …".
    static func makeDescription(text: String?, fileNames: [String], imageSize: NSSize?, formats: [ClipFormat], maxChars: Int) -> String {
        // Finder also puts the file names on the pasteboard as text; files win (as upstream CF_HDROP).
        if !fileNames.isEmpty {
            return String(("Copied File(s) - " + fileNames.joined(separator: ", ")).prefix(max(maxChars, 20)))
        }
        if let t = text {
            let stripped = t.drop(while: { $0.isWhitespace || $0.isNewline })
            if !stripped.isEmpty { return String(stripped.prefix(maxChars)) }
        }
        if let sz = imageSize {
            return "Image (\(Int(sz.width)) × \(Int(sz.height)))"
        }
        return formats.first?.type ?? "Clip"
    }
}
