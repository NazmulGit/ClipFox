// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import CryptoKit
import UniformTypeIdentifiers
import XCTest

final class ShareInboxTests: TempDirectoryTestCase {
    private func makeInbox(keys: KeyProviding, maxPending: Int = ShareInbox.defaultMaxPending) -> ShareInbox {
        ShareInbox(directory: directory("Inbox"), keyProvider: keys, maxPending: maxPending)
    }

    func testEnqueueThenDrainOldestFirstAndEmptiesInbox() throws {
        let keys = InMemoryKeyProvider()
        let inbox = makeInbox(keys: keys)
        let t0 = Date(timeIntervalSince1970: 1_800_000_000)
        try inbox.enqueue(.text("Synthetic first"), at: t0)
        try inbox.enqueue(.url(Synthetic.webURL), at: t0.addingTimeInterval(1))
        try inbox.enqueue(.image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier), at: t0.addingTimeInterval(2))
        XCTAssertEqual(inbox.pendingCount, 3)

        var received: [PendingShare] = []
        let count = try inbox.drain { received.append($0) }
        XCTAssertEqual(count, 3)
        XCTAssertEqual(received.map(\.payload), [
            .text("Synthetic first"),
            .url(Synthetic.webURL),
            .image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier),
        ])
        XCTAssertEqual(received.first?.createdAt, t0)
        XCTAssertEqual(inbox.pendingCount, 0)
    }

    func testEnvelopesAreEncrypted() throws {
        let inbox = makeInbox(keys: InMemoryKeyProvider())
        let marker = "SYNTHETIC-SHARE-MARKER-4410"
        try inbox.enqueue(.text(marker))
        let file = try XCTUnwrap(inbox.pendingFiles().first)
        let bytes = try Data(contentsOf: file)
        XCTAssertEqual(bytes.prefix(4), SealedCodec.magic)
        XCTAssertFalse(bytes.containsBytes(Data(marker.utf8)))
    }

    func testFullInboxRefusesNewItems() throws {
        let inbox = makeInbox(keys: InMemoryKeyProvider(), maxPending: 2)
        try inbox.enqueue(.text("Synthetic 1"))
        try inbox.enqueue(.text("Synthetic 2"))
        XCTAssertThrowsError(try inbox.enqueue(.text("Synthetic 3"))) { error in
            XCTAssertEqual(error as? ShareInboxError, .full(limit: 2))
        }
        XCTAssertEqual(inbox.pendingCount, 2)
    }

    func testUndecryptableEnvelopeIsQuarantinedNotImported() throws {
        let writer = makeInbox(keys: InMemoryKeyProvider(key: SymmetricKey(size: .bits256)))
        try writer.enqueue(.text("Synthetic sealed with another key"))
        let reader = makeInbox(keys: InMemoryKeyProvider(key: SymmetricKey(size: .bits256)))
        var received: [PendingShare] = []
        let count = try reader.drain { received.append($0) }
        XCTAssertEqual(count, 0)
        XCTAssertTrue(received.isEmpty)
        XCTAssertEqual(reader.pendingCount, 0)
        XCTAssertEqual(reader.quarantinedCount, 1)
    }

    func testFailedConsumeKeepsEnvelopeQueued() throws {
        struct Boom: Error {}
        let inbox = makeInbox(keys: InMemoryKeyProvider())
        try inbox.enqueue(.text("Synthetic keep me"))
        XCTAssertThrowsError(try inbox.drain { _ in throw Boom() })
        XCTAssertEqual(inbox.pendingCount, 1, "a share must not be lost when the history write fails")
    }

    func testDrainOnMissingDirectoryIsNoOp() throws {
        let inbox = makeInbox(keys: InMemoryKeyProvider())
        XCTAssertEqual(try inbox.drain { _ in XCTFail("nothing to consume") }, 0)
    }
}
