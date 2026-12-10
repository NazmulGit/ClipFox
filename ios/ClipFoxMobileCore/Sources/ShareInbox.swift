// ClipFox for iPhone - Share extension inbox (app group container).
// SPDX-License-Identifier: GPL-3.0-or-later
//
// The Share extension cannot open the app's history directly, so it drops each shared item as a
// sealed envelope into `Inbox/` inside the app group container. The app imports the inbox when it
// comes to the foreground. Envelopes that cannot be decrypted or decoded are moved to
// `Inbox/quarantine/` (never silently imported, never left to block the queue).

import Foundation

public struct PendingShare: Equatable {
    public let payload: IncomingPayload
    public let createdAt: Date

    public init(payload: IncomingPayload, createdAt: Date) {
        self.payload = payload
        self.createdAt = createdAt
    }
}

public enum ShareInboxError: Error, Equatable {
    case full(limit: Int)
}

extension ShareInboxError: LocalizedError {
    public var errorDescription: String? {
        switch self {
        case .full(let limit):
            return "ClipFox already has \(limit) shared items waiting. Open ClipFox to import them first."
        }
    }
}

public final class ShareInbox {
    public static let defaultMaxPending = 50
    public static let maxAttachmentsPerShare = 10
    public static let fileExtension = "cfx"

    public let directory: URL
    public var maxPending: Int
    private let keyProvider: KeyProviding

    public init(directory: URL, keyProvider: KeyProviding, maxPending: Int = ShareInbox.defaultMaxPending) {
        self.directory = directory
        self.keyProvider = keyProvider
        self.maxPending = maxPending
    }

    public var quarantineDirectory: URL { directory.appendingPathComponent("quarantine", isDirectory: true) }

    /// Pending envelope files, oldest first (file names start with a zero-padded millisecond timestamp).
    public func pendingFiles() -> [URL] {
        let urls = (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? []
        return urls
            .filter { $0.pathExtension == Self.fileExtension }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
    }

    public var pendingCount: Int { pendingFiles().count }

    public var quarantinedCount: Int {
        let urls = (try? FileManager.default.contentsOfDirectory(at: quarantineDirectory, includingPropertiesForKeys: nil)) ?? []
        return urls.filter { $0.pathExtension == Self.fileExtension }.count
    }

    public func enqueue(_ payload: IncomingPayload, at date: Date = Date()) throws {
        guard pendingCount < maxPending else { throw ShareInboxError.full(limit: maxPending) }
        try ProtectedFileIO.ensureDirectory(directory)
        let plain = try JSONEncoder().encode(PayloadEnvelope(payload: payload, createdAt: date))
        let millis = max(0, date.timeIntervalSince1970 * 1000)
        let name = String(format: "%015.0f", millis) + "-" + UUID().uuidString + "." + Self.fileExtension
        try ProtectedFileIO.write(SealedCodec.seal(plain, key: keyProvider.symmetricKey()), to: directory.appendingPathComponent(name))
    }

    /// Hands each pending share to `consume`, oldest first. An envelope is removed only after
    /// `consume` returns; if `consume` throws, draining stops and the remaining envelopes stay queued.
    @discardableResult
    public func drain(_ consume: (PendingShare) throws -> Void) throws -> Int {
        let files = pendingFiles()
        guard !files.isEmpty else { return 0 }
        let key = try keyProvider.symmetricKey()
        var consumed = 0
        for url in files {
            let share: PendingShare
            do {
                let plain = try SealedCodec.open(Data(contentsOf: url), key: key)
                let envelope = try JSONDecoder().decode(PayloadEnvelope.self, from: plain)
                share = PendingShare(payload: try envelope.payload(), createdAt: envelope.createdAt)
            } catch {
                quarantine(url)
                continue
            }
            try consume(share)
            try? FileManager.default.removeItem(at: url)
            consumed += 1
        }
        return consumed
    }

    private func quarantine(_ url: URL) {
        do {
            try ProtectedFileIO.ensureDirectory(quarantineDirectory)
            try FileManager.default.moveItem(at: url, to: quarantineDirectory.appendingPathComponent(url.lastPathComponent))
        } catch {
            // Leave the file in place; it will be retried on the next import.
        }
    }
}
