// SPDX-License-Identifier: GPL-3.0-or-later

import ClipFoxMobileCore
import XCTest

final class BundledLegalTests: XCTestCase {
    private func nonEmptyLines(_ text: String) -> [String] {
        text.components(separatedBy: .newlines)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
    }

    func testLicenseResourceIsBundledAndIsGPLVersion3() throws {
        let url = try XCTUnwrap(BundledLegal.licenseURL(), "LICENSE is not in the ClipFoxMobileCore bundle")
        XCTAssertEqual(url.lastPathComponent, "LICENSE")
        let text = try XCTUnwrap(BundledLegal.licenseText(), "LICENSE is not UTF-8 text")
        let lines = nonEmptyLines(text)
        XCTAssertGreaterThan(lines.count, 2)
        XCTAssertEqual(lines[0], "GNU GENERAL PUBLIC LICENSE")
        XCTAssertTrue(lines[1].hasPrefix("Version 3"), "second line was: \(lines[1])")
        XCTAssertGreaterThan(text.utf8.count, 30_000, "GPL-3.0 full text is about 35 KB; got a truncated file")
    }

    func testNoticeResourceIsBundledAndStatesLicenceSourceAndDependencies() throws {
        let text = try XCTUnwrap(BundledLegal.noticeText(), "NOTICE.md is not in the ClipFoxMobileCore bundle")
        XCTAssertTrue(text.contains(BundledLegal.spdxIdentifier))
        XCTAssertTrue(text.contains(BundledLegal.sourceURL))
        XCTAssertTrue(text.contains("Third-party components bundled: none"))
    }
}
