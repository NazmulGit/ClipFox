// ClipFox for iPhone - encrypted local history.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Layout inside `directory`:
//   history.cfx         sealed JSON index of all ClipItems (text and URL bodies included)
//   blobs/<uuid>.cfx    sealed bytes of image and file clips
// Nothing leaves the device: this store has no network, sync or export code.

import Foundation

public final class HistoryStore {
    public enum AddOutcome: Equatable {
        case added(ClipItem)
        /// Same content already saved: it was moved to the top instead of being stored twice.
        case duplicate(ClipItem)
        case rejected(CapViolation)
    }

    struct Index: Codable {
        var version: Int
        var items: [ClipItem]
    }

    public static let indexVersion = 1

    public let directory: URL
    public var caps: HistoryCaps
    public private(set) var items: [ClipItem] = []

    private let keyProvider: KeyProviding
    private let now: () -> Date

    public init(
        directory: URL,
        keyProvider: KeyProviding,
        caps: HistoryCaps = .standard,
        now: @escaping () -> Date = { Date() }
    ) {
        self.directory = directory
        self.keyProvider = keyProvider
        self.caps = caps
        self.now = now
    }

    public var indexURL: URL { directory.appendingPathComponent("history.cfx") }
    public var blobsDirectory: URL { directory.appendingPathComponent("blobs", isDirectory: true) }

    public func blobURL(for id: UUID) -> URL {
        blobsDirectory.appendingPathComponent(id.uuidString + ".cfx")
    }

    public var totalBytes: Int { items.reduce(0) { $0 + $1.byteCount } }

    /// Pinned first, then most recently used.
    public static func sorted(_ items: [ClipItem]) -> [ClipItem] {
        items.sorted { lhs, rhs in
            if lhs.isPinned != rhs.isPinned { return lhs.isPinned }
            if lhs.lastUsedAt != rhs.lastUsedAt { return lhs.lastUsedAt > rhs.lastUsedAt }
            return lhs.createdAt > rhs.createdAt
        }
    }

    public func load() throws {
        guard FileManager.default.fileExists(atPath: indexURL.path) else {
            items = []
            return
        }
        let sealed = try Data(contentsOf: indexURL)
        let plain = try SealedCodec.open(sealed, key: keyProvider.symmetricKey())
        let index = try JSONDecoder().decode(Index.self, from: plain)
        items = Self.sorted(index.items)
    }

    @discardableResult
    public func add(_ payload: IncomingPayload, source: ClipSource, at date: Date? = nil) throws -> AddOutcome {
        if let violation = CapsPolicy.validate(payload, caps: caps) {
            return .rejected(violation)
        }
        let stamp = date ?? now()
        let hash = payload.contentHash
        if let existing = items.firstIndex(where: { $0.contentHash == hash }) {
            items[existing].lastUsedAt = max(items[existing].lastUsedAt, stamp)
            let updated = items[existing]
            items = Self.sorted(items)
            try save()
            return .duplicate(updated)
        }

        let item = ClipItem(payload: payload, source: source, at: stamp)
        if let blob = payload.blobData {
            try ProtectedFileIO.ensureDirectory(blobsDirectory)
            try ProtectedFileIO.write(SealedCodec.seal(blob, key: keyProvider.symmetricKey()), to: blobURL(for: item.id))
        }
        items.append(item)
        let evicted = removeEvicted()
        items = Self.sorted(items)
        try save()
        if evicted.contains(item.id) {
            return .rejected(.noRoom)
        }
        return .added(item)
    }

    public func blobData(for item: ClipItem) throws -> Data? {
        guard item.kind.storesBlob else { return nil }
        let url = blobURL(for: item.id)
        guard FileManager.default.fileExists(atPath: url.path) else { return nil }
        return try SealedCodec.open(Data(contentsOf: url), key: keyProvider.symmetricKey())
    }

    public func setPinned(_ id: UUID, _ pinned: Bool) throws {
        guard let index = items.firstIndex(where: { $0.id == id }) else { return }
        items[index].isPinned = pinned
        if !pinned { _ = removeEvicted() }
        items = Self.sorted(items)
        try save()
    }

    public func markUsed(_ id: UUID, at date: Date? = nil) throws {
        guard let index = items.firstIndex(where: { $0.id == id }) else { return }
        items[index].lastUsedAt = date ?? now()
        items = Self.sorted(items)
        try save()
    }

    public func delete(_ id: UUID) throws {
        guard let index = items.firstIndex(where: { $0.id == id }) else { return }
        let removed = items.remove(at: index)
        removeBlob(of: removed)
        try save()
    }

    /// Deletes every clip, pinned ones included, and their blobs.
    public func deleteAll() throws {
        let removed = items
        items = []
        for item in removed { removeBlob(of: item) }
        try save()
    }

    /// Applies the current caps (e.g. after the user lowered "Keep at most").
    @discardableResult
    public func enforceCaps() throws -> [UUID] {
        let evicted = removeEvicted()
        if !evicted.isEmpty {
            items = Self.sorted(items)
            try save()
        }
        return evicted
    }

    public func search(_ query: String) -> [ClipItem] {
        HistorySearch.filter(items, query: query)
    }

    // MARK: - Private

    private func removeEvicted() -> [UUID] {
        let ids = CapsPolicy.evictionIDs(items, caps: caps)
        guard !ids.isEmpty else { return [] }
        let idSet = Set(ids)
        for item in items where idSet.contains(item.id) {
            removeBlob(of: item)
        }
        items.removeAll { idSet.contains($0.id) }
        return ids
    }

    private func removeBlob(of item: ClipItem) {
        guard item.kind.storesBlob else { return }
        try? FileManager.default.removeItem(at: blobURL(for: item.id))
    }

    private func save() throws {
        try ProtectedFileIO.ensureDirectory(directory)
        let plain = try JSONEncoder().encode(Index(version: Self.indexVersion, items: items))
        try ProtectedFileIO.write(SealedCodec.seal(plain, key: keyProvider.symmetricKey()), to: indexURL)
    }
}
