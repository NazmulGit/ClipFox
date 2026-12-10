// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import UniformTypeIdentifiers
import XCTest

final class HistoryCapsTests: XCTestCase {
    private let caps = HistoryCaps(maxItems: 3, maxItemBytes: 100, maxTotalBytes: 250, maxTextCharacters: 50)

    private func item(_ seconds: TimeInterval, bytes: Int = 10, pinned: Bool = false) -> ClipItem {
        let date = Date(timeIntervalSince1970: 1_800_000_000 + seconds)
        return ClipItem(
            kind: .text,
            createdAt: date,
            source: .manual,
            isPinned: pinned,
            text: "item \(seconds)",
            typeIdentifier: UTType.utf8PlainText.identifier,
            byteCount: bytes,
            contentHash: UUID().uuidString
        )
    }

    func testValidateRejectsEmptyWhitespaceAndOversize() {
        XCTAssertEqual(CapsPolicy.validate(.text(""), caps: caps), .empty)
        XCTAssertEqual(CapsPolicy.validate(.text(" \n\t "), caps: caps), .empty)
        XCTAssertEqual(CapsPolicy.validate(.text(String(repeating: "a", count: 51)), caps: caps), .textTooLong(limit: 50))
        XCTAssertEqual(CapsPolicy.validate(.image(Data(), typeIdentifier: UTType.png.identifier), caps: caps), .empty)
        XCTAssertEqual(
            CapsPolicy.validate(.file(Data(count: 101), fileName: "big.bin", typeIdentifier: UTType.data.identifier), caps: caps),
            .itemTooLarge(limit: 100)
        )
        XCTAssertNil(CapsPolicy.validate(.text("ok"), caps: caps))
        XCTAssertNil(CapsPolicy.validate(.file(Data(count: 100), fileName: "edge.bin", typeIdentifier: UTType.data.identifier), caps: caps))
    }

    func testTextUnderCharacterCapButOverByteCapIsRejected() {
        // 40 four-byte emoji = 40 characters (under 50) but 160 UTF-8 bytes (over 100).
        let emoji = String(repeating: "\u{1F98A}", count: 40)
        XCTAssertEqual(CapsPolicy.validate(.text(emoji), caps: caps), .itemTooLarge(limit: 100))
    }

    func testNoEvictionUnderCaps() {
        XCTAssertEqual(CapsPolicy.evictionIDs([item(1), item(2), item(3)], caps: caps), [])
    }

    func testEvictsLeastRecentlyUsedFirstWhenOverCount() {
        let oldest = item(1)
        let middle = item(2)
        let newest = item(3)
        let extra = item(4)
        let ids = CapsPolicy.evictionIDs([newest, extra, oldest, middle], caps: caps)
        XCTAssertEqual(ids, [oldest.id])
    }

    func testPinnedItemsAreNeverEvicted() {
        let pinnedOld = item(1, pinned: true)
        let a = item(2)
        let b = item(3)
        let c = item(4)
        let d = item(5)
        let ids = CapsPolicy.evictionIDs([pinnedOld, a, b, c, d], caps: caps)
        XCTAssertEqual(ids, [a.id, b.id])
        XCTAssertFalse(ids.contains(pinnedOld.id))

        let allPinned = (1...5).map { item(TimeInterval($0), pinned: true) }
        XCTAssertEqual(CapsPolicy.evictionIDs(allPinned, caps: caps), [], "pinned clips may exceed the cap")
    }

    func testEvictsByTotalBytes() {
        let a = item(1, bytes: 100)
        let b = item(2, bytes: 100)
        let c = item(3, bytes: 100)
        XCTAssertEqual(CapsPolicy.evictionIDs([a, b, c], caps: caps), [a.id])
    }

    func testSearchMatchesTextUrlAndFileNameCaseInsensitively() {
        let date = Date()
        let items = [
            ClipItem(payload: .text("Synthetic Grocery List"), source: .manual, at: date),
            ClipItem(payload: .url(Synthetic.webURL), source: .manual, at: date),
            ClipItem(payload: .file(Synthetic.pdfBytes, fileName: "Quarterly-Synthetic.pdf", typeIdentifier: UTType.pdf.identifier), source: .manual, at: date),
        ]
        XCTAssertEqual(HistorySearch.filter(items, query: "grocery").count, 1)
        XCTAssertEqual(HistorySearch.filter(items, query: "EXAMPLE.COM").count, 1)
        XCTAssertEqual(HistorySearch.filter(items, query: "quarterly").count, 1)
        XCTAssertEqual(HistorySearch.filter(items, query: "synthetic").count, 3)
        XCTAssertEqual(HistorySearch.filter(items, query: "   ").count, 3)
        XCTAssertEqual(HistorySearch.filter(items, query: "absent").count, 0)
    }
}
