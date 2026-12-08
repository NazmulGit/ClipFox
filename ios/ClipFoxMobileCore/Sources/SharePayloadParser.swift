// ClipFox for iPhone - turning NSItemProviders (Share extension, Paste control) into payloads.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Providers come only from a user action: the system Paste control hands ClipFox the pasted
// items, and the Share sheet hands the Share extension the shared items. ClipFox never reads
// UIPasteboard.general on its own.

import Foundation
import UniformTypeIdentifiers

public enum ShareParseError: Error, Equatable {
    case unsupported
    case empty
    case tooLarge(limit: Int)
    case unreadable
}

extension ShareParseError: LocalizedError {
    public var errorDescription: String? {
        switch self {
        case .unsupported: return "This kind of item is not supported."
        case .empty: return "The item is empty."
        case .tooLarge(let limit):
            return "The item is larger than \(ByteCountFormatter.string(fromByteCount: Int64(limit), countStyle: .file))."
        case .unreadable: return "The item could not be read."
        }
    }
}

/// Which representation of a provider ClipFox loads.
public enum ShareRepresentation: Equatable, Sendable {
    case image(typeIdentifier: String)
    case webURL(typeIdentifier: String)
    case text(typeIdentifier: String)
    case file(typeIdentifier: String)
}

/// Value delivered by `NSItemProvider.loadItem`, reduced to Sendable cases.
public enum LoadedValue: Equatable, Sendable {
    case string(String)
    case url(URL)
    case data(Data)
    case none

    public static func from(_ item: Any?) -> LoadedValue {
        switch item {
        case let attributed as NSAttributedString:
            return .string(attributed.string)
        case let string as String:
            return .string(string)
        case let url as URL:
            return .url(url)
        case let data as Data:
            return .data(data)
        default:
            return .none
        }
    }
}

public enum SharePayloadParser {
    public static let maxFileNameLength = 120

    /// Picks the representation to load. Order: image, web URL, plain text, other file data, file URL.
    public static func classify(_ typeIdentifiers: [String]) -> ShareRepresentation? {
        let types = typeIdentifiers.compactMap { UTType($0) }
        if let image = types.first(where: { $0.conforms(to: .image) }) {
            return .image(typeIdentifier: image.identifier)
        }
        if let web = types.first(where: { $0.conforms(to: .url) && !$0.conforms(to: .fileURL) }) {
            return .webURL(typeIdentifier: web.identifier)
        }
        if let text = types.first(where: { $0.conforms(to: .plainText) }) {
            return .text(typeIdentifier: text.identifier)
        }
        if let file = types.first(where: {
            !$0.conforms(to: .url) && ($0.conforms(to: .data) || $0.conforms(to: .content))
        }) {
            return .file(typeIdentifier: file.identifier)
        }
        if types.contains(where: { $0.conforms(to: .fileURL) }) {
            return .file(typeIdentifier: UTType.fileURL.identifier)
        }
        return nil
    }

    public static func textPayload(from loaded: LoadedValue) throws -> IncomingPayload {
        let string: String
        switch loaded {
        case .string(let value):
            string = value
        case .data(let data):
            guard let decoded = String(data: data, encoding: .utf8) else { throw ShareParseError.unreadable }
            string = decoded
        case .url(let url):
            guard !url.isFileURL else { throw ShareParseError.unsupported }
            string = url.absoluteString
        case .none:
            throw ShareParseError.empty
        }
        guard !string.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { throw ShareParseError.empty }
        return .text(string)
    }

    public static func urlPayload(from loaded: LoadedValue) throws -> IncomingPayload {
        var url: URL?
        switch loaded {
        case .url(let value):
            url = value
        case .string(let value):
            url = URL(string: value.trimmingCharacters(in: .whitespacesAndNewlines))
        case .data(let data):
            url = URL(dataRepresentation: data, relativeTo: nil)
            if url?.scheme == nil, let string = String(data: data, encoding: .utf8) {
                url = URL(string: string.trimmingCharacters(in: .whitespacesAndNewlines))
            }
        case .none:
            throw ShareParseError.empty
        }
        guard let resolved = url, let scheme = resolved.scheme, !scheme.isEmpty else {
            throw ShareParseError.unreadable
        }
        guard !resolved.isFileURL else { throw ShareParseError.unsupported }
        return .url(resolved)
    }

    /// Strips directories, control characters and leading dots; keeps the extension; never empty.
    public static func sanitizedFileName(_ raw: String?, typeIdentifier: String) -> String {
        let generic = typeIdentifier == UTType.data.identifier || typeIdentifier == UTType.item.identifier
        let preferredExtension = generic ? nil : UTType(typeIdentifier)?.preferredFilenameExtension
        let lastComponent = (raw ?? "")
            .components(separatedBy: CharacterSet(charactersIn: "/\\:"))
            .last ?? ""
        var scalars = String.UnicodeScalarView()
        scalars.append(contentsOf: lastComponent.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) })
        var name = String(scalars).trimmingCharacters(in: .whitespacesAndNewlines)
        while name.hasPrefix(".") { name.removeFirst() }
        name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        if name.isEmpty {
            name = "Shared file"
        }
        let currentExtension = (name as NSString).pathExtension
        if currentExtension.isEmpty, let ext = preferredExtension, !ext.isEmpty {
            name += "." + ext
        }
        if name.count > maxFileNameLength {
            let ext = (name as NSString).pathExtension
            let base = (name as NSString).deletingPathExtension
            let keep = max(1, maxFileNameLength - (ext.isEmpty ? 0 : ext.count + 1))
            name = String(base.prefix(keep)) + (ext.isEmpty ? "" : "." + ext)
            name = String(name.prefix(maxFileNameLength))
        }
        return name
    }

    public static func filePayload(data: Data, suggestedName: String?, typeIdentifier: String) throws -> IncomingPayload {
        guard !data.isEmpty else { throw ShareParseError.empty }
        return .file(data, fileName: sanitizedFileName(suggestedName, typeIdentifier: typeIdentifier), typeIdentifier: typeIdentifier)
    }
}

/// Loads payloads from item providers with a byte limit, so oversized files are refused before
/// they are fully read into memory.
public struct ItemProviderLoader: Sendable {
    public var maxBytes: Int

    public init(maxBytes: Int = HistoryCaps.standard.maxItemBytes) {
        self.maxBytes = maxBytes
    }

    public func load(_ provider: NSItemProvider) async throws -> IncomingPayload {
        guard let representation = SharePayloadParser.classify(provider.registeredTypeIdentifiers) else {
            throw ShareParseError.unsupported
        }
        switch representation {
        case .text(let type):
            if let string = await Self.loadString(provider) {
                return try SharePayloadParser.textPayload(from: .string(string))
            }
            let loaded = try await Self.loadItem(provider, type)
            return try SharePayloadParser.textPayload(from: loaded)
        case .webURL(let type):
            if let url = await Self.loadURL(provider) {
                return try SharePayloadParser.urlPayload(from: .url(url))
            }
            let loaded = try await Self.loadItem(provider, type)
            return try SharePayloadParser.urlPayload(from: loaded)
        case .image(let type):
            let data = try await Self.loadData(provider, type, maxBytes: maxBytes)
            return .image(data, typeIdentifier: type)
        case .file(let type):
            if type == UTType.fileURL.identifier {
                let loaded = try await Self.loadItem(provider, type)
                guard case .url(let url) = loaded, url.isFileURL else { throw ShareParseError.unreadable }
                let data = try Self.readFile(url, maxBytes: maxBytes)
                let inferred = UTType(filenameExtension: url.pathExtension)?.identifier ?? UTType.data.identifier
                return try SharePayloadParser.filePayload(data: data, suggestedName: url.lastPathComponent, typeIdentifier: inferred)
            }
            let loaded = try await Self.loadFile(provider, type, maxBytes: maxBytes)
            return try SharePayloadParser.filePayload(
                data: loaded.data,
                suggestedName: provider.suggestedName ?? loaded.name,
                typeIdentifier: type
            )
        }
    }

    public func loadAll(_ providers: [NSItemProvider]) async -> [Result<IncomingPayload, Error>] {
        var results: [Result<IncomingPayload, Error>] = []
        for provider in providers {
            do {
                let payload = try await load(provider)
                results.append(.success(payload))
            } catch {
                results.append(.failure(error))
            }
        }
        return results
    }

    // MARK: - NSItemProvider bridges

    /// Typed load (NSString bridging); nil when the provider cannot produce a String.
    static func loadString(_ provider: NSItemProvider) async -> String? {
        guard provider.canLoadObject(ofClass: String.self) else { return nil }
        return await withCheckedContinuation { (continuation: CheckedContinuation<String?, Never>) in
            _ = provider.loadObject(ofClass: String.self) { value, _ in
                continuation.resume(returning: value)
            }
        }
    }

    /// Typed load (NSURL bridging); nil when the provider cannot produce a URL.
    static func loadURL(_ provider: NSItemProvider) async -> URL? {
        guard provider.canLoadObject(ofClass: URL.self) else { return nil }
        return await withCheckedContinuation { (continuation: CheckedContinuation<URL?, Never>) in
            _ = provider.loadObject(ofClass: URL.self) { value, _ in
                continuation.resume(returning: value)
            }
        }
    }

    static func loadItem(_ provider: NSItemProvider, _ type: String) async throws -> LoadedValue {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<LoadedValue, Error>) in
            provider.loadItem(forTypeIdentifier: type, options: nil) { item, error in
                if let error = error {
                    continuation.resume(throwing: error)
                } else {
                    continuation.resume(returning: LoadedValue.from(item))
                }
            }
        }
    }

    static func loadData(_ provider: NSItemProvider, _ type: String, maxBytes: Int) async throws -> Data {
        let data = try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Data, Error>) in
            _ = provider.loadDataRepresentation(forTypeIdentifier: type) { data, error in
                if let data = data {
                    continuation.resume(returning: data)
                } else {
                    continuation.resume(throwing: error ?? ShareParseError.unreadable)
                }
            }
        }
        guard !data.isEmpty else { throw ShareParseError.empty }
        guard data.count <= maxBytes else { throw ShareParseError.tooLarge(limit: maxBytes) }
        return data
    }

    struct LoadedFile: Sendable {
        let data: Data
        let name: String
    }

    static func loadFile(_ provider: NSItemProvider, _ type: String, maxBytes: Int) async throws -> LoadedFile {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<LoadedFile, Error>) in
            _ = provider.loadFileRepresentation(forTypeIdentifier: type) { url, error in
                guard let url = url else {
                    continuation.resume(throwing: error ?? ShareParseError.unreadable)
                    return
                }
                // The file at `url` is deleted when this handler returns: read it now.
                do {
                    let data = try ItemProviderLoader.readFile(url, maxBytes: maxBytes)
                    continuation.resume(returning: LoadedFile(data: data, name: url.lastPathComponent))
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }

    /// Reads at most `maxBytes + 1` bytes; refuses larger files without loading them whole.
    static func readFile(_ url: URL, maxBytes: Int) throws -> Data {
        let scoped = url.startAccessingSecurityScopedResource()
        defer {
            if scoped { url.stopAccessingSecurityScopedResource() }
        }
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        let data = try handle.read(upToCount: maxBytes + 1) ?? Data()
        guard data.count <= maxBytes else { throw ShareParseError.tooLarge(limit: maxBytes) }
        guard !data.isEmpty else { throw ShareParseError.empty }
        return data
    }
}
