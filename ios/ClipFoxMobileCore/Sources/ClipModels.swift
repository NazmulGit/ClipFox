// ClipFox for iPhone - clip models.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// An item enters the history only through a user action: the system Paste control (PasteButton /
// UIPasteControl), the ClipFox Share extension, or - only after the user turned account sync on and
// tapped Sync now / opened the app - a clip received from one of the user's own trusted devices.
// The clipboard is never read for sync.

import CryptoKit
import Foundation
import UniformTypeIdentifiers

public enum ClipKind: String, Codable, CaseIterable, Sendable {
    case text
    case url
    case image
    case file

    /// Image and file payloads are stored as separate encrypted blobs; text and URLs live in the index.
    public var storesBlob: Bool { self == .image || self == .file }
}

public enum ClipSource: String, Codable, Sendable {
    case pasteControl
    case shareExtension
    case manual
    /// Received from one of the user's own devices through account sync (opt-in, end-to-end encrypted).
    /// Such clips are never sent out again.
    case accountSync
}

/// One saved clip. Text and URL bodies are kept here (inside the encrypted index); image and file
/// bytes are kept in an encrypted blob file named after `id`.
public struct ClipItem: Codable, Identifiable, Equatable, Sendable {
    public let id: UUID
    public var kind: ClipKind
    public var createdAt: Date
    public var lastUsedAt: Date
    public var source: ClipSource
    public var isPinned: Bool
    /// Text body for `.text`, absolute string for `.url`, nil for blob kinds.
    public var text: String?
    public var fileName: String?
    public var typeIdentifier: String
    public var byteCount: Int
    public var contentHash: String

    public init(
        id: UUID = UUID(),
        kind: ClipKind,
        createdAt: Date,
        lastUsedAt: Date? = nil,
        source: ClipSource,
        isPinned: Bool = false,
        text: String? = nil,
        fileName: String? = nil,
        typeIdentifier: String,
        byteCount: Int,
        contentHash: String
    ) {
        self.id = id
        self.kind = kind
        self.createdAt = createdAt
        self.lastUsedAt = lastUsedAt ?? createdAt
        self.source = source
        self.isPinned = isPinned
        self.text = text
        self.fileName = fileName
        self.typeIdentifier = typeIdentifier
        self.byteCount = byteCount
        self.contentHash = contentHash
    }

    public init(payload: IncomingPayload, source: ClipSource, at date: Date) {
        var text: String?
        var fileName: String?
        let typeIdentifier: String
        switch payload {
        case .text(let string):
            text = string
            typeIdentifier = UTType.utf8PlainText.identifier
        case .url(let url):
            text = url.absoluteString
            typeIdentifier = UTType.url.identifier
        case .image(_, let type):
            typeIdentifier = type
        case .file(_, let name, let type):
            fileName = name
            typeIdentifier = type
        }
        self.init(
            kind: payload.kind,
            createdAt: date,
            source: source,
            text: text,
            fileName: fileName,
            typeIdentifier: typeIdentifier,
            byteCount: payload.byteCount,
            contentHash: payload.contentHash
        )
    }

    public static let titleLimit = 120

    /// Single-line label for lists: first non-empty line of text/URL, or the file name.
    public var title: String {
        switch kind {
        case .text, .url:
            let trimmed = (text ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let firstLine = trimmed.split(whereSeparator: { $0.isNewline }).first
                .map { String($0).trimmingCharacters(in: .whitespaces) } ?? ""
            if firstLine.count > Self.titleLimit {
                return String(firstLine.prefix(Self.titleLimit)) + "\u{2026}"
            }
            return firstLine
        case .image:
            return fileName ?? "Image"
        case .file:
            return fileName ?? "File"
        }
    }
}

/// Content handed to ClipFox by the Paste control or the Share extension.
public enum IncomingPayload: Equatable, Sendable {
    case text(String)
    case url(URL)
    case image(Data, typeIdentifier: String)
    case file(Data, fileName: String, typeIdentifier: String)

    public var kind: ClipKind {
        switch self {
        case .text: return .text
        case .url: return .url
        case .image: return .image
        case .file: return .file
        }
    }

    /// Bytes that define the clip's content (used for size caps and duplicate detection).
    public var contentBytes: Data {
        switch self {
        case .text(let string): return Data(string.utf8)
        case .url(let url): return Data(url.absoluteString.utf8)
        case .image(let data, _): return data
        case .file(let data, _, _): return data
        }
    }

    public var blobData: Data? {
        switch self {
        case .image(let data, _), .file(let data, _, _): return data
        case .text, .url: return nil
        }
    }

    public var byteCount: Int { contentBytes.count }

    /// SHA-256 over kind + content (+ file name for files). Stored only inside the encrypted index.
    public var contentHash: String {
        var hasher = SHA256()
        hasher.update(data: Data(kind.rawValue.utf8))
        hasher.update(data: Data([0]))
        if case .file(_, let name, _) = self {
            hasher.update(data: Data(name.utf8))
            hasher.update(data: Data([0]))
        }
        hasher.update(data: contentBytes)
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }
}

public enum PayloadEnvelopeError: Error, Equatable {
    case malformed
    case unsupportedVersion(Int)
}

/// Serialisable form of an `IncomingPayload`, used by the Share extension inbox.
public struct PayloadEnvelope: Codable, Equatable {
    public static let currentVersion = 1

    public var version: Int
    public var kind: ClipKind
    public var text: String?
    public var data: Data?
    public var fileName: String?
    public var typeIdentifier: String?
    public var createdAt: Date

    public init(payload: IncomingPayload, createdAt: Date) {
        version = Self.currentVersion
        kind = payload.kind
        self.createdAt = createdAt
        text = nil
        data = nil
        fileName = nil
        typeIdentifier = nil
        switch payload {
        case .text(let string):
            text = string
        case .url(let url):
            text = url.absoluteString
        case .image(let bytes, let type):
            data = bytes
            typeIdentifier = type
        case .file(let bytes, let name, let type):
            data = bytes
            fileName = name
            typeIdentifier = type
        }
    }

    public func payload() throws -> IncomingPayload {
        guard version == Self.currentVersion else { throw PayloadEnvelopeError.unsupportedVersion(version) }
        switch kind {
        case .text:
            guard let string = text else { throw PayloadEnvelopeError.malformed }
            return .text(string)
        case .url:
            guard let string = text, let url = URL(string: string) else { throw PayloadEnvelopeError.malformed }
            return .url(url)
        case .image:
            guard let bytes = data, let type = typeIdentifier else { throw PayloadEnvelopeError.malformed }
            return .image(bytes, typeIdentifier: type)
        case .file:
            guard let bytes = data, let name = fileName, let type = typeIdentifier else {
                throw PayloadEnvelopeError.malformed
            }
            return .file(bytes, fileName: name, typeIdentifier: type)
        }
    }
}
