// ClipFox for iPhone - copying a clip back out to the system pasteboard.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// ClipFox only WRITES to UIPasteboard.general, and only when the user taps Copy. It never reads it:
// clips come in through the system Paste control or the Share extension.
// Options map to UIPasteboard.OptionsKey.expirationDate and UIPasteboard.OptionsKey.localOnly.

import Foundation
import UIKit
import UniformTypeIdentifiers

/// The only pasteboard capability ClipFox has: writing items. There is deliberately no read method.
public protocol PasteboardWriting: AnyObject {
    func setItems(_ items: [[String: Any]], options: [UIPasteboard.OptionsKey: Any])
}

extension UIPasteboard: PasteboardWriting {}

public enum CopyExpiration: String, Codable, CaseIterable, Identifiable, Sendable {
    case never
    case oneMinute
    case fiveMinutes
    case oneHour
    case oneDay

    public var id: String { rawValue }

    public var interval: TimeInterval? {
        switch self {
        case .never: return nil
        case .oneMinute: return 60
        case .fiveMinutes: return 5 * 60
        case .oneHour: return 60 * 60
        case .oneDay: return 24 * 60 * 60
        }
    }

    public var label: String {
        switch self {
        case .never: return "Never"
        case .oneMinute: return "1 minute"
        case .fiveMinutes: return "5 minutes"
        case .oneHour: return "1 hour"
        case .oneDay: return "1 day"
        }
    }
}

public struct CopyOptions: Equatable, Codable, Sendable {
    /// When set, the system removes the copied item from the pasteboard after this interval.
    public var expiration: CopyExpiration
    /// When true, the item is not offered to other devices through Universal Clipboard (Handoff).
    public var localOnly: Bool

    public init(expiration: CopyExpiration = .never, localOnly: Bool = true) {
        self.expiration = expiration
        self.localOnly = localOnly
    }

    public static let `default` = CopyOptions()

    public func pasteboardOptions(now: Date) -> [UIPasteboard.OptionsKey: Any] {
        var options: [UIPasteboard.OptionsKey: Any] = [:]
        if localOnly {
            options[.localOnly] = true
        }
        if let interval = expiration.interval {
            options[.expirationDate] = now.addingTimeInterval(interval)
        }
        return options
    }
}

public enum ClipboardCopier {
    /// Pasteboard item for a clip, or nil when the clip has no usable content (e.g. a missing blob).
    public static func pasteboardItem(for item: ClipItem, blob: Data?) -> [String: Any]? {
        switch item.kind {
        case .text:
            guard let text = item.text else { return nil }
            return [UTType.utf8PlainText.identifier: text]
        case .url:
            guard let string = item.text, let url = URL(string: string) else { return nil }
            return [UTType.url.identifier: url, UTType.utf8PlainText.identifier: string]
        case .image, .file:
            guard let data = blob, !data.isEmpty else { return nil }
            return [item.typeIdentifier: data]
        }
    }

    @discardableResult
    public static func copy(
        _ item: ClipItem,
        blob: Data?,
        options: CopyOptions,
        to pasteboard: PasteboardWriting,
        now: Date
    ) -> Bool {
        guard let entry = pasteboardItem(for: item, blob: blob) else { return false }
        pasteboard.setItems([entry], options: options.pasteboardOptions(now: now))
        return true
    }
}
