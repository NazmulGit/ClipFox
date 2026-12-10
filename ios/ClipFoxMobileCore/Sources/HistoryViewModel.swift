// ClipFox for iPhone - view model shared by the SwiftUI screens.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Intake rules (enforced by the shape of this type, covered by PasteControlFlowTests):
//  - `start()` and `sceneBecameActive()` load the encrypted history and import the Share inbox.
//    They never touch the system pasteboard: no read at launch, no polling, no background work.
//  - `receivePasteControl(_:)` is the only pasteboard intake; it is called with the item providers
//    that the system Paste control (SwiftUI PasteButton, backed by UIPasteControl) hands over when the
//    user taps it.
//  - The pasteboard dependency is `PasteboardWriting`, which can only write (Copy).

import Combine
import Foundation
import UIKit
import UniformTypeIdentifiers

public final class HistoryViewModel: ObservableObject {
    /// Content types offered to the system Paste control.
    public static let pasteContentTypes: [UTType] = [.plainText, .url, .image, .data]

    @Published public private(set) var items: [ClipItem] = []
    @Published public var query: String = ""
    @Published public private(set) var statusMessage: String?
    @Published public private(set) var settings: MobileSettings

    public let store: HistoryStore
    public let shareInboxAvailable: Bool

    private let inbox: ShareInbox?
    private let pasteboard: PasteboardWriting
    private let settingsStore: SettingsStore?
    private let loader: ItemProviderLoader
    private let now: () -> Date
    private var started = false

    public init(
        store: HistoryStore,
        inbox: ShareInbox?,
        pasteboard: PasteboardWriting,
        settingsStore: SettingsStore?,
        now: @escaping () -> Date = { Date() }
    ) {
        let loadedSettings = settingsStore?.load() ?? MobileSettings()
        self.store = store
        self.inbox = inbox
        self.pasteboard = pasteboard
        self.settingsStore = settingsStore
        self.now = now
        self.loader = ItemProviderLoader(maxBytes: store.caps.maxItemBytes)
        self.settings = loadedSettings
        self.shareInboxAvailable = inbox != nil
        store.caps.maxItems = loadedSettings.maxItems
    }

    /// Production wiring: app group storage when available, Keychain-held key, the general pasteboard
    /// (write-only use).
    public static func makeDefault() -> HistoryViewModel {
        let root = ClipFoxAppGroup.resolveStorageRoot()
        let keys = ClipFoxAppGroup.makeKeyProvider(for: root)
        let store = HistoryStore(directory: root.historyDirectory, keyProvider: keys)
        let inbox = root.isShared ? ShareInbox(directory: root.inboxDirectory, keyProvider: keys) : nil
        return HistoryViewModel(
            store: store,
            inbox: inbox,
            pasteboard: UIPasteboard.general,
            settingsStore: SettingsStore(defaults: ClipFoxAppGroup.makeDefaults(for: root))
        )
    }

    public var visibleItems: [ClipItem] { HistorySearch.filter(items, query: query) }
    public var totalBytes: Int { store.totalBytes }

    // MARK: - Lifecycle (never reads the pasteboard)

    public func start() {
        guard !started else { return }
        started = true
        do {
            try store.load()
        } catch {
            statusMessage = "History could not be opened: \(Self.describe(error))"
        }
        importShareInbox()
        items = store.items
    }

    public func sceneBecameActive() {
        guard started else {
            start()
            return
        }
        importShareInbox()
    }

    public func importShareInbox() {
        guard let inbox = inbox else { return }
        var added = 0
        do {
            try inbox.drain { share in
                let outcome = try self.store.add(share.payload, source: .shareExtension, at: share.createdAt)
                if case .added(_) = outcome { added += 1 }
            }
        } catch {
            statusMessage = "Shared items could not be imported: \(Self.describe(error))"
        }
        items = store.items
        if added > 0 {
            statusMessage = added == 1 ? "Added 1 shared item" : "Added \(added) shared items"
        }
    }

    // MARK: - Paste control intake

    /// Called only from the system Paste control's payload action, after the user tapped Paste.
    @MainActor
    public func receivePasteControl(_ providers: [NSItemProvider]) async {
        guard !providers.isEmpty else { return }
        var added = 0
        var duplicates = 0
        var problems: [String] = []
        for provider in providers {
            do {
                let payload = try await loader.load(provider)
                switch try store.add(payload, source: .pasteControl) {
                case .added:
                    added += 1
                case .duplicate:
                    duplicates += 1
                case .rejected(let violation):
                    problems.append(Self.describe(violation))
                }
            } catch {
                problems.append(Self.describe(error))
            }
        }
        items = store.items
        statusMessage = Self.pasteSummary(added: added, duplicates: duplicates, problems: problems)
    }

    static func pasteSummary(added: Int, duplicates: Int, problems: [String]) -> String {
        var parts: [String] = []
        if added > 0 { parts.append(added == 1 ? "Saved 1 item" : "Saved \(added) items") }
        if duplicates > 0 { parts.append(duplicates == 1 ? "1 already saved" : "\(duplicates) already saved") }
        if let first = problems.first { parts.append("Not saved: \(first)") }
        return parts.isEmpty ? "Nothing to save" : parts.joined(separator: " \u{00B7} ")
    }

    // MARK: - Actions

    @discardableResult
    public func ingest(_ payload: IncomingPayload, source: ClipSource = .manual) -> HistoryStore.AddOutcome? {
        do {
            let outcome = try store.add(payload, source: source)
            items = store.items
            return outcome
        } catch {
            statusMessage = Self.describe(error)
            return nil
        }
    }

    public func blob(for item: ClipItem) -> Data? {
        guard item.kind.storesBlob else { return nil }
        return (try? store.blobData(for: item)) ?? nil
    }

    /// Copies a clip to the system pasteboard with the given options (default: Settings).
    @discardableResult
    public func copy(_ item: ClipItem, options: CopyOptions? = nil) -> Bool {
        let effective = options ?? settings.copyOptions
        let ok = ClipboardCopier.copy(item, blob: blob(for: item), options: effective, to: pasteboard, now: now())
        if ok {
            try? store.markUsed(item.id)
            items = store.items
            var message = "Copied"
            if let interval = effective.expiration.interval, interval > 0 {
                message += ", clears in \(effective.expiration.label)"
            }
            if effective.localOnly { message += ", this iPhone only" }
            statusMessage = message
        } else {
            statusMessage = "This item could not be copied."
        }
        return ok
    }

    public func togglePin(_ item: ClipItem) {
        perform { try store.setPinned(item.id, !item.isPinned) }
    }

    public func delete(_ item: ClipItem) {
        perform { try store.delete(item.id) }
    }

    public func deleteAll() {
        perform { try store.deleteAll() }
        statusMessage = "History deleted"
    }

    public func updateSettings(_ change: (inout MobileSettings) -> Void) {
        var next = settings
        change(&next)
        next = next.normalized()
        guard next != settings else { return }
        settings = next
        settingsStore?.save(next)
        store.caps.maxItems = next.maxItems
        perform { _ = try store.enforceCaps() }
    }

    public func clearStatus(ifEqual message: String? = nil) {
        if message == nil || statusMessage == message {
            statusMessage = nil
        }
    }

    // MARK: - Helpers

    private func perform(_ action: () throws -> Void) {
        do {
            try action()
        } catch {
            statusMessage = Self.describe(error)
        }
        items = store.items
    }

    static func describe(_ error: Error) -> String {
        if let localized = error as? LocalizedError, let description = localized.errorDescription {
            return description
        }
        return String(describing: error)
    }
}
