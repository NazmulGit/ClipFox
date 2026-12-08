// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import UniformTypeIdentifiers
import XCTest

final class SharePayloadParserTests: TempDirectoryTestCase {
    // MARK: classify

    func testClassifyPrefersImageThenWebURLThenTextThenFile() {
        XCTAssertEqual(
            SharePayloadParser.classify([UTType.fileURL.identifier, UTType.jpeg.identifier]),
            .image(typeIdentifier: UTType.jpeg.identifier)
        )
        XCTAssertEqual(
            SharePayloadParser.classify([UTType.plainText.identifier, UTType.url.identifier]),
            .webURL(typeIdentifier: UTType.url.identifier)
        )
        XCTAssertEqual(
            SharePayloadParser.classify([UTType.utf8PlainText.identifier]),
            .text(typeIdentifier: UTType.utf8PlainText.identifier)
        )
        XCTAssertEqual(
            SharePayloadParser.classify([UTType.pdf.identifier]),
            .file(typeIdentifier: UTType.pdf.identifier)
        )
        XCTAssertEqual(
            SharePayloadParser.classify([UTType.fileURL.identifier]),
            .file(typeIdentifier: UTType.fileURL.identifier)
        )
    }

    func testClassifyRejectsUnsupportedTypes() {
        XCTAssertNil(SharePayloadParser.classify([]))
        XCTAssertNil(SharePayloadParser.classify([UTType.folder.identifier]))
    }

    // MARK: pure conversions

    func testTextPayloadFromStringDataAndRejectsEmpty() throws {
        XCTAssertEqual(try SharePayloadParser.textPayload(from: .string("Synthetic")), .text("Synthetic"))
        XCTAssertEqual(try SharePayloadParser.textPayload(from: .data(Data("Synthetic data".utf8))), .text("Synthetic data"))
        XCTAssertThrowsError(try SharePayloadParser.textPayload(from: .string("  \n"))) { error in
            XCTAssertEqual(error as? ShareParseError, .empty)
        }
        XCTAssertThrowsError(try SharePayloadParser.textPayload(from: .none))
        XCTAssertThrowsError(try SharePayloadParser.textPayload(from: .data(Data([0xFF, 0xFE, 0xFD])))) { error in
            XCTAssertEqual(error as? ShareParseError, .unreadable)
        }
        XCTAssertThrowsError(try SharePayloadParser.textPayload(from: .url(URL(fileURLWithPath: "/tmp/x.txt")))) { error in
            XCTAssertEqual(error as? ShareParseError, .unsupported)
        }
    }

    func testURLPayloadFromURLStringAndDataRepresentation() throws {
        XCTAssertEqual(try SharePayloadParser.urlPayload(from: .url(Synthetic.webURL)), .url(Synthetic.webURL))
        XCTAssertEqual(try SharePayloadParser.urlPayload(from: .string("  \(Synthetic.webURL.absoluteString)\n")), .url(Synthetic.webURL))
        XCTAssertEqual(try SharePayloadParser.urlPayload(from: .data(Synthetic.webURL.dataRepresentation)), .url(Synthetic.webURL))
        XCTAssertThrowsError(try SharePayloadParser.urlPayload(from: .string("no scheme here")))
        XCTAssertThrowsError(try SharePayloadParser.urlPayload(from: .url(URL(fileURLWithPath: "/tmp/x")))) { error in
            XCTAssertEqual(error as? ShareParseError, .unsupported)
        }
    }

    func testSanitizedFileNameBlocksTraversalAndControlCharacters() {
        let pdf = UTType.pdf.identifier
        XCTAssertEqual(SharePayloadParser.sanitizedFileName("../../etc/passwd", typeIdentifier: UTType.data.identifier), "passwd")
        XCTAssertEqual(SharePayloadParser.sanitizedFileName("..\\..\\boot.ini", typeIdentifier: UTType.data.identifier), "boot.ini")
        XCTAssertEqual(SharePayloadParser.sanitizedFileName("Re\u{0}port\u{7}.pdf", typeIdentifier: pdf), "Report.pdf")
        XCTAssertEqual(SharePayloadParser.sanitizedFileName("...hidden.pdf", typeIdentifier: pdf), "hidden.pdf")
        XCTAssertEqual(SharePayloadParser.sanitizedFileName("Synthetic Report", typeIdentifier: pdf), "Synthetic Report.pdf")
        XCTAssertEqual(SharePayloadParser.sanitizedFileName(nil, typeIdentifier: pdf), "Shared file.pdf")
        XCTAssertEqual(SharePayloadParser.sanitizedFileName("..", typeIdentifier: pdf), "Shared file.pdf")
        let long = SharePayloadParser.sanitizedFileName(String(repeating: "n", count: 300) + ".pdf", typeIdentifier: pdf)
        XCTAssertEqual(long.count, SharePayloadParser.maxFileNameLength)
        XCTAssertTrue(long.hasSuffix(".pdf"))
    }

    // MARK: NSItemProvider loading (in-process synthetic providers)

    func testLoaderReadsTextProvider() async throws {
        let payload = try await ItemProviderLoader().load(Synthetic.textProvider("Synthetic shared note"))
        XCTAssertEqual(payload, .text("Synthetic shared note"))
    }

    func testLoaderReadsURLProvider() async throws {
        let payload = try await ItemProviderLoader().load(Synthetic.urlProvider())
        guard case .url(let url) = payload else { return XCTFail("expected url, got \(payload)") }
        XCTAssertEqual(url.absoluteString, Synthetic.webURL.absoluteString)
    }

    func testLoaderReadsImageDataProvider() async throws {
        let provider = Synthetic.dataProvider(Synthetic.pngBytes, type: UTType.png.identifier)
        let payload = try await ItemProviderLoader().load(provider)
        XCTAssertEqual(payload, .image(Synthetic.pngBytes, typeIdentifier: UTType.png.identifier))
    }

    func testLoaderReadsFileRepresentationWithSanitizedName() async throws {
        let fileURL = directory("share").appendingPathComponent("synthetic-report.pdf")
        try FileManager.default.createDirectory(at: fileURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Synthetic.pdfBytes.write(to: fileURL)
        let provider = Synthetic.fileProvider(fileURL, type: UTType.pdf.identifier, suggestedName: "../Synthetic Report")
        let payload = try await ItemProviderLoader().load(provider)
        XCTAssertEqual(payload, .file(Synthetic.pdfBytes, fileName: "Synthetic Report.pdf", typeIdentifier: UTType.pdf.identifier))
    }

    func testLoaderRefusesOversizedImageAndFile() async throws {
        let loader = ItemProviderLoader(maxBytes: 8)
        do {
            _ = try await loader.load(Synthetic.dataProvider(Synthetic.pngBytes, type: UTType.png.identifier))
            XCTFail("expected tooLarge")
        } catch {
            XCTAssertEqual(error as? ShareParseError, .tooLarge(limit: 8))
        }

        let fileURL = directory("big").appendingPathComponent("big.pdf")
        try FileManager.default.createDirectory(at: fileURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Synthetic.pdfBytes.write(to: fileURL)
        do {
            _ = try await loader.load(Synthetic.fileProvider(fileURL, type: UTType.pdf.identifier, suggestedName: "big"))
            XCTFail("expected tooLarge")
        } catch {
            XCTAssertEqual(error as? ShareParseError, .tooLarge(limit: 8))
        }
    }

    func testLoaderRejectsProviderWithoutSupportedTypes() async {
        do {
            _ = try await ItemProviderLoader().load(NSItemProvider())
            XCTFail("expected unsupported")
        } catch {
            XCTAssertEqual(error as? ShareParseError, .unsupported)
        }
    }

    func testLoadAllKeepsOrderAndReportsFailuresPerItem() async {
        let results = await ItemProviderLoader().loadAll([
            Synthetic.textProvider("Synthetic one"),
            NSItemProvider(),
            Synthetic.textProvider("Synthetic two"),
        ])
        XCTAssertEqual(results.count, 3)
        XCTAssertEqual(try results[0].get(), .text("Synthetic one"))
        XCTAssertThrowsError(try results[1].get())
        XCTAssertEqual(try results[2].get(), .text("Synthetic two"))
    }
}
