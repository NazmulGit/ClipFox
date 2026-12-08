// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import CryptoKit
import UniformTypeIdentifiers
import XCTest

final class HistoryStoreTests: TempDirectoryTestCase {
    private var clock: TestClock!
    private var keys: InMemoryKeyProvider!

    override func setUpWithError() throws {
        try super.setUpWithError()
        clock = TestClock()
        keys = InMemoryKeyProvider()
    }

    private func makeStore(caps: HistoryCaps = .standard, keys: KeyProviding? = nil) -> HistoryStore {
        let clock = self.clock!
        return HistoryStore(directory: directory("History"), keyProvider: keys ?? self.keys, caps: caps, now: { clock.now })
    }

    private func added(_ outcome: HistoryStore.AddOutcome, file: StaticString = #filePath, line: UInt = #line) -> ClipItem? {
        if case .added(let item) = outcome { return item }
        XCTFail("expected .added, got \(outcome)", file: file, line: line)
        return nil
    }

    func testAddPersistAndReload() throws {
        let store = makeStore()
        _ = try store.add(.text("Synthetic note one"), source: .pasteControl)
        clock.advance(1)
        _ = try store.add(.url(Synthetic.webURL), source: .shareExtension)

        let reopened = makeStore()
        try reopened.load()
        XCTAssertEqual(reopened.items.count, 2)
        XCTAssertEqual(reopened.items.first?.kind, .url, "newest first")
        XCTAssertEqual(reopened.items.last?.text, "Synthetic note one")
        XCTAssertEqual(reopened.items, store.items)
    }

    func testIndexAndBlobsAreEncryptedAtRest() throws {
        let store = makeStore()
        let marker = "SYNTHETIC-SECRET-MARKER-7f3a"
        _ = try store.add(.text(marker), source: .pasteControl)
        let blobMarker = Data("SYNTHETIC-BLOB-MARKER-91c2".utf8)
        let image = try XCTUnwrap(added(try store.add(.image(Synthetic.pngBytes + blobMarker, typeIdentifier: UTType.png.identifier), source: .pasteControl)))

        let indexBytes = try Data(contentsOf: store.indexURL)
        XCTAssertEqual(indexBytes.prefix(4), SealedCodec.magic)
        XCTAssertFalse(indexBytes.containsBytes(Data(marker.utf8)))

        let blobBytes = try Data(contentsOf: store.blobURL(for: image.id))
        XCTAssertFalse(blobBytes.containsBytes(blobMarker))
        XCTAssertEqual(try store.blobData(for: image), Synthetic.pngBytes + blobMarker)
    }

    func testLoadWithWrongKeyFailsInsteadOfReturningGarbage() throws {
        let store = makeStore()
        _ = try store.add(.text("Synthetic"), source: .manual)
        let other = makeStore(keys: InMemoryKeyProvider(key: SymmetricKey(size: .bits256)))
        XCTAssertThrowsError(try other.load())
        XCTAssertTrue(other.items.isEmpty)
    }

    func testLoadOnFreshDirectoryIsEmpty() throws {
        let store = makeStore()
        try store.load()
        XCTAssertTrue(store.items.isEmpty)
    }

    func testDuplicateMovesToTopInsteadOfAddingTwice() throws {
        let store = makeStore()
        let first = try XCTUnwrap(added(try store.add(.text("Synthetic A"), source: .pasteControl)))
        clock.advance(1)
        _ = try store.add(.text("Synthetic B"), source: .pasteControl)
        clock.advance(1)
        let outcome = try store.add(.text("Synthetic A"), source: .shareExtension)
        guard case .duplicate(let dup) = outcome else { return XCTFail("expected duplicate, got \(outcome)") }
        XCTAssertEqual(dup.id, first.id)
        XCTAssertEqual(store.items.count, 2)
        XCTAssertEqual(store.items.first?.id, first.id)
    }

    func testRejectedPayloadIsNotStored() throws {
        let caps = HistoryCaps(maxItems: 10, maxItemBytes: 16, maxTotalBytes: 1000, maxTextCharacters: 100)
        let store = makeStore(caps: caps)
        XCTAssertEqual(try store.add(.text("   "), source: .pasteControl), .rejected(.empty))
        XCTAssertEqual(try store.add(.image(Data(count: 17), typeIdentifier: UTType.png.identifier), source: .pasteControl), .rejected(.itemTooLarge(limit: 16)))
        XCTAssertTrue(store.items.isEmpty)
        XCTAssertFalse(FileManager.default.fileExists(atPath: store.blobsDirectory.path))
    }

    func testPinOrderingAndUnpin() throws {
        let store = makeStore()
        let old = try XCTUnwrap(added(try store.add(.text("Synthetic old"), source: .manual)))
        clock.advance(1)
        _ = try store.add(.text("Synthetic new"), source: .manual)
        try store.setPinned(old.id, true)
        XCTAssertEqual(store.items.first?.id, old.id, "pinned first")
        XCTAssertTrue(store.items.first?.isPinned ?? false)
        try store.setPinned(old.id, false)
        XCTAssertEqual(store.items.last?.id, old.id)

        let reopened = makeStore()
        try reopened.load()
        XCTAssertEqual(reopened.items.map(\.isPinned), [false, false])
    }

    func testDeleteRemovesItemAndBlob() throws {
        let store = makeStore()
        let file = try XCTUnwrap(added(try store.add(.file(Synthetic.pdfBytes, fileName: "Synthetic.pdf", typeIdentifier: UTType.pdf.identifier), source: .shareExtension)))
        XCTAssertTrue(FileManager.default.fileExists(atPath: store.blobURL(for: file.id).path))
        try store.delete(file.id)
        XCTAssertTrue(store.items.isEmpty)
        XCTAssertFalse(FileManager.default.fileExists(atPath: store.blobURL(for: file.id).path))
    }

    func testDeleteAllRemovesPinnedAndBlobs() throws {
        let store = makeStore()
        let image = try XCTUnwrap(added(try store.add(.image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier), source: .pasteControl)))
        let text = try XCTUnwrap(added(try store.add(.text("Synthetic"), source: .pasteControl)))
        try store.setPinned(text.id, true)
        try store.deleteAll()
        XCTAssertTrue(store.items.isEmpty)
        XCTAssertFalse(FileManager.default.fileExists(atPath: store.blobURL(for: image.id).path))
        let reopened = makeStore()
        try reopened.load()
        XCTAssertTrue(reopened.items.isEmpty)
    }

    func testCapEvictionOnAddRemovesOldestUnpinnedAndItsBlob() throws {
        let caps = HistoryCaps(maxItems: 2, maxItemBytes: 1024, maxTotalBytes: 1024 * 1024, maxTextCharacters: 1000)
        let store = makeStore(caps: caps)
        let oldImage = try XCTUnwrap(added(try store.add(.image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier), source: .pasteControl)))
        clock.advance(1)
        let pinned = try XCTUnwrap(added(try store.add(.text("Synthetic pinned"), source: .pasteControl)))
        try store.setPinned(pinned.id, true)
        clock.advance(1)
        _ = try store.add(.text("Synthetic newest"), source: .pasteControl)

        XCTAssertEqual(store.items.count, 2)
        XCTAssertFalse(store.items.contains { $0.id == oldImage.id })
        XCTAssertTrue(store.items.contains { $0.id == pinned.id })
        XCTAssertFalse(FileManager.default.fileExists(atPath: store.blobURL(for: oldImage.id).path))
    }

    func testLoweringCapAndEnforcing() throws {
        let store = makeStore()
        for index in 0..<5 {
            _ = try store.add(.text("Synthetic \(index)"), source: .manual)
            clock.advance(1)
        }
        store.caps.maxItems = 3
        let evicted = try store.enforceCaps()
        XCTAssertEqual(evicted.count, 2)
        XCTAssertEqual(store.items.map(\.text), ["Synthetic 4", "Synthetic 3", "Synthetic 2"])
    }

    func testMarkUsedMovesItemToTop() throws {
        let store = makeStore()
        let first = try XCTUnwrap(added(try store.add(.text("Synthetic first"), source: .manual)))
        clock.advance(1)
        _ = try store.add(.text("Synthetic second"), source: .manual)
        clock.advance(1)
        try store.markUsed(first.id)
        XCTAssertEqual(store.items.first?.id, first.id)
    }

    func testSearchDelegatesToFilter() throws {
        let store = makeStore()
        _ = try store.add(.text("Synthetic Alpha"), source: .manual)
        _ = try store.add(.text("Synthetic Beta"), source: .manual)
        XCTAssertEqual(store.search("alpha").map(\.text), ["Synthetic Alpha"])
    }
}
