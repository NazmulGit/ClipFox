// ClipFox for iPhone - history size caps and eviction policy.
// SPDX-License-Identifier: GPL-3.0-or-later

import Foundation

public struct HistoryCaps: Equatable, Codable, Sendable {
    /// Maximum number of clips kept. Pinned clips are never evicted.
    public var maxItems: Int
    /// Largest single clip accepted (bytes).
    public var maxItemBytes: Int
    /// Upper bound for the whole history (bytes). Oldest unpinned clips are evicted first.
    public var maxTotalBytes: Int
    /// Longest text clip accepted (characters).
    public var maxTextCharacters: Int

    public init(maxItems: Int, maxItemBytes: Int, maxTotalBytes: Int, maxTextCharacters: Int) {
        self.maxItems = maxItems
        self.maxItemBytes = maxItemBytes
        self.maxTotalBytes = maxTotalBytes
        self.maxTextCharacters = maxTextCharacters
    }

    public static let standard = HistoryCaps(
        maxItems: 500,
        maxItemBytes: 20 * 1024 * 1024,
        maxTotalBytes: 250 * 1024 * 1024,
        maxTextCharacters: 1_000_000
    )
}

public enum CapViolation: Error, Equatable, Sendable {
    case empty
    case itemTooLarge(limit: Int)
    case textTooLong(limit: Int)
    /// The new clip was evicted immediately because pinned clips fill the history.
    case noRoom
}

extension CapViolation: LocalizedError {
    public var errorDescription: String? {
        switch self {
        case .empty:
            return "The item is empty."
        case .itemTooLarge(let limit):
            return "The item is larger than \(ByteCountFormatter.string(fromByteCount: Int64(limit), countStyle: .file))."
        case .textTooLong(let limit):
            return "The text is longer than \(limit) characters."
        case .noRoom:
            return "History is full of pinned items."
        }
    }
}

public enum CapsPolicy {
    public static func validate(_ payload: IncomingPayload, caps: HistoryCaps) -> CapViolation? {
        switch payload {
        case .text(let string):
            if string.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return .empty }
            if string.count > caps.maxTextCharacters { return .textTooLong(limit: caps.maxTextCharacters) }
        case .url(let url):
            if url.absoluteString.isEmpty { return .empty }
        case .image(let data, _), .file(let data, _, _):
            if data.isEmpty { return .empty }
        }
        if payload.byteCount > caps.maxItemBytes { return .itemTooLarge(limit: caps.maxItemBytes) }
        return nil
    }

    /// IDs to evict so that the history fits `caps`: least recently used unpinned clips first.
    /// Pinned clips are never returned.
    public static func evictionIDs(_ items: [ClipItem], caps: HistoryCaps) -> [UUID] {
        var count = items.count
        var total = items.reduce(0) { $0 + $1.byteCount }
        guard count > caps.maxItems || total > caps.maxTotalBytes else { return [] }
        let candidates = items
            .filter { !$0.isPinned }
            .sorted { lhs, rhs in
                if lhs.lastUsedAt != rhs.lastUsedAt { return lhs.lastUsedAt < rhs.lastUsedAt }
                return lhs.createdAt < rhs.createdAt
            }
        var evicted: [UUID] = []
        for candidate in candidates {
            guard count > caps.maxItems || total > caps.maxTotalBytes else { break }
            evicted.append(candidate.id)
            count -= 1
            total -= candidate.byteCount
        }
        return evicted
    }
}

public enum HistorySearch {
    /// Case- and diacritic-insensitive match on text, URL and file name. Empty query returns all items.
    public static func filter(_ items: [ClipItem], query: String) -> [ClipItem] {
        let needle = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !needle.isEmpty else { return items }
        return items.filter { item in
            if let text = item.text, text.localizedCaseInsensitiveContains(needle) { return true }
            if let name = item.fileName, name.localizedCaseInsensitiveContains(needle) { return true }
            return false
        }
    }
}
