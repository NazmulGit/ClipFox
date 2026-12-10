// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import UIKit
import UniformTypeIdentifiers
import XCTest

final class CopyOptionsTests: XCTestCase {
    private let now = Date(timeIntervalSince1970: 1_800_000_000)

    func testDefaultIsLocalOnlyWithoutExpiry() {
        let options = CopyOptions.default.pasteboardOptions(now: now)
        XCTAssertEqual(options[.localOnly] as? Bool, true)
        XCTAssertNil(options[.expirationDate])
    }

    func testExpirationDatesMatchChoice() {
        for choice in CopyExpiration.allCases {
            let options = CopyOptions(expiration: choice, localOnly: false).pasteboardOptions(now: now)
            XCTAssertNil(options[.localOnly], "localOnly=false must not set the key")
            if let interval = choice.interval {
                XCTAssertEqual(options[.expirationDate] as? Date, now.addingTimeInterval(interval), "\(choice)")
            } else {
                XCTAssertNil(options[.expirationDate], "\(choice)")
            }
        }
        XCTAssertEqual(CopyExpiration.oneMinute.interval, 60)
        XCTAssertEqual(CopyExpiration.oneDay.interval, 86_400)
    }

    func testCopyTextWritesUTF8PlainTextWithOptions() {
        let pasteboard = FakePasteboard()
        let item = ClipItem(payload: .text("Synthetic copy"), source: .manual, at: now)
        let ok = ClipboardCopier.copy(item, blob: nil, options: CopyOptions(expiration: .fiveMinutes, localOnly: true), to: pasteboard, now: now)
        XCTAssertTrue(ok)
        XCTAssertEqual(pasteboard.writes.count, 1)
        let write = pasteboard.writes[0]
        XCTAssertEqual(write.items.count, 1)
        XCTAssertEqual(write.items[0][UTType.utf8PlainText.identifier] as? String, "Synthetic copy")
        XCTAssertEqual(write.options[.localOnly] as? Bool, true)
        XCTAssertEqual(write.options[.expirationDate] as? Date, now.addingTimeInterval(300))
        XCTAssertEqual(pasteboard.readCount, 0)
    }

    func testCopyURLWritesURLAndText() {
        let pasteboard = FakePasteboard()
        let item = ClipItem(payload: .url(Synthetic.webURL), source: .manual, at: now)
        XCTAssertTrue(ClipboardCopier.copy(item, blob: nil, options: .default, to: pasteboard, now: now))
        let entry = pasteboard.writes[0].items[0]
        XCTAssertEqual(entry[UTType.url.identifier] as? URL, Synthetic.webURL)
        XCTAssertEqual(entry[UTType.utf8PlainText.identifier] as? String, Synthetic.webURL.absoluteString)
    }

    func testCopyImageUsesStoredTypeAndRefusesMissingBlob() {
        let pasteboard = FakePasteboard()
        let item = ClipItem(payload: .image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier), source: .manual, at: now)
        XCTAssertFalse(ClipboardCopier.copy(item, blob: nil, options: .default, to: pasteboard, now: now))
        XCTAssertTrue(pasteboard.writes.isEmpty)
        XCTAssertTrue(ClipboardCopier.copy(item, blob: Synthetic.pngBytes, options: .default, to: pasteboard, now: now))
        XCTAssertEqual(pasteboard.writes[0].items[0][UTType.png.identifier] as? Data, Synthetic.pngBytes)
    }
}
