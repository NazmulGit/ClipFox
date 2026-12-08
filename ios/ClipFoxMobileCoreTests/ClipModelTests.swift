// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import UniformTypeIdentifiers
import XCTest

final class ClipModelTests: XCTestCase {
    func testPayloadKindsAndByteCounts() {
        XCTAssertEqual(IncomingPayload.text("h\u{E9}llo").kind, .text)
        XCTAssertEqual(IncomingPayload.text("h\u{E9}llo").byteCount, 6) // UTF-8 bytes, not characters
        XCTAssertEqual(IncomingPayload.url(Synthetic.webURL).kind, .url)
        XCTAssertEqual(IncomingPayload.image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier).byteCount, Synthetic.pngBytes.count)
        XCTAssertTrue(ClipKind.image.storesBlob)
        XCTAssertTrue(ClipKind.file.storesBlob)
        XCTAssertFalse(ClipKind.text.storesBlob)
        XCTAssertFalse(ClipKind.url.storesBlob)
    }

    func testContentHashIsStableAndKindSensitive() {
        let a = IncomingPayload.text("https://example.com/clipfox/synthetic-page")
        let b = IncomingPayload.text("https://example.com/clipfox/synthetic-page")
        let c = IncomingPayload.url(Synthetic.webURL)
        XCTAssertEqual(a.contentHash, b.contentHash)
        XCTAssertNotEqual(a.contentHash, c.contentHash, "same characters as text and as URL are different clips")
        XCTAssertEqual(a.contentHash.count, 64)
        let f1 = IncomingPayload.file(Synthetic.pdfBytes, fileName: "a.pdf", typeIdentifier: UTType.pdf.identifier)
        let f2 = IncomingPayload.file(Synthetic.pdfBytes, fileName: "b.pdf", typeIdentifier: UTType.pdf.identifier)
        XCTAssertNotEqual(f1.contentHash, f2.contentHash)
    }

    func testItemFromPayloadKeepsTextInIndexAndBytesOutOfIt() {
        let date = Date(timeIntervalSince1970: 1_800_000_000)
        let text = ClipItem(payload: .text("Synthetic note"), source: .pasteControl, at: date)
        XCTAssertEqual(text.text, "Synthetic note")
        XCTAssertEqual(text.typeIdentifier, UTType.utf8PlainText.identifier)
        XCTAssertEqual(text.createdAt, date)
        XCTAssertEqual(text.lastUsedAt, date)
        XCTAssertFalse(text.isPinned)

        let image = ClipItem(payload: .image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier), source: .shareExtension, at: date)
        XCTAssertNil(image.text)
        XCTAssertEqual(image.typeIdentifier, UTType.png.identifier)
        XCTAssertEqual(image.byteCount, Synthetic.pngBytes.count)

        let file = ClipItem(payload: .file(Synthetic.pdfBytes, fileName: "Synthetic.pdf", typeIdentifier: UTType.pdf.identifier), source: .shareExtension, at: date)
        XCTAssertEqual(file.fileName, "Synthetic.pdf")
        XCTAssertEqual(file.title, "Synthetic.pdf")
    }

    func testTitleUsesFirstLineAndTruncates() {
        let date = Date()
        let multi = ClipItem(payload: .text("\n  First line  \nSecond line"), source: .manual, at: date)
        XCTAssertEqual(multi.title, "First line")
        let long = ClipItem(payload: .text(String(repeating: "x", count: 500)), source: .manual, at: date)
        XCTAssertEqual(long.title.count, ClipItem.titleLimit + 1)
        XCTAssertTrue(long.title.hasSuffix("\u{2026}"))
    }

    func testEnvelopeRoundTripForEveryKind() throws {
        let date = Date(timeIntervalSince1970: 1_800_000_123)
        let payloads: [IncomingPayload] = [
            .text("Synthetic note"),
            .url(Synthetic.webURL),
            .image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier),
            .file(Synthetic.pdfBytes, fileName: "Synthetic.pdf", typeIdentifier: UTType.pdf.identifier),
        ]
        for payload in payloads {
            let encoded = try JSONEncoder().encode(PayloadEnvelope(payload: payload, createdAt: date))
            let decoded = try JSONDecoder().decode(PayloadEnvelope.self, from: encoded)
            XCTAssertEqual(try decoded.payload(), payload)
            XCTAssertEqual(decoded.createdAt, date)
        }
    }

    func testEnvelopeRejectsMalformedAndFutureVersions() {
        var envelope = PayloadEnvelope(payload: .text("x"), createdAt: Date())
        envelope.text = nil
        XCTAssertThrowsError(try envelope.payload()) { error in
            XCTAssertEqual(error as? PayloadEnvelopeError, .malformed)
        }
        var future = PayloadEnvelope(payload: .text("x"), createdAt: Date())
        future.version = 99
        XCTAssertThrowsError(try future.payload()) { error in
            XCTAssertEqual(error as? PayloadEnvelopeError, .unsupportedVersion(99))
        }
    }
}
