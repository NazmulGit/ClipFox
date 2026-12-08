// Test helpers. All content is synthetic; no test reads the real system pasteboard.
// SPDX-License-Identifier: GPL-3.0-or-later

import ClipFoxMobileCore
import Foundation
import UIKit
import XCTest

/// Stand-in for the system pasteboard. It holds a synthetic "already copied" value so tests can
/// prove the app never reads it: `readCount` only changes if something calls `readSyntheticString()`.
final class FakePasteboard: PasteboardWriting {
    struct Write {
        let items: [[String: Any]]
        let options: [UIPasteboard.OptionsKey: Any]
    }

    let seededSyntheticString: String
    private(set) var readCount = 0
    private(set) var writes: [Write] = []

    init(seededSyntheticString: String = "SYNTHETIC-SEED-DO-NOT-CAPTURE") {
        self.seededSyntheticString = seededSyntheticString
    }

    func readSyntheticString() -> String {
        readCount += 1
        return seededSyntheticString
    }

    func setItems(_ items: [[String: Any]], options: [UIPasteboard.OptionsKey: Any]) {
        writes.append(Write(items: items, options: options))
    }
}

/// Fixed, controllable clock.
final class TestClock {
    var now: Date

    init(_ start: Date = Date(timeIntervalSince1970: 1_800_000_000)) {
        now = start
    }

    func advance(_ seconds: TimeInterval) {
        now = now.addingTimeInterval(seconds)
    }
}

class TempDirectoryTestCase: XCTestCase {
    private(set) var tempRoot: URL!

    override func setUpWithError() throws {
        try super.setUpWithError()
        tempRoot = FileManager.default.temporaryDirectory
            .appendingPathComponent("ClipFoxMobileTests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempRoot, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        if let root = tempRoot {
            try? FileManager.default.removeItem(at: root)
        }
        try super.tearDownWithError()
    }

    func directory(_ name: String) -> URL {
        tempRoot.appendingPathComponent(name, isDirectory: true)
    }
}

enum Synthetic {
    /// Bytes that start with the PNG signature; never decoded by the code under test.
    static let pngBytes = Data([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) + Data((0..<64).map { UInt8($0) })
    static let pdfBytes = Data("%PDF-1.4\n% synthetic test document\n".utf8)
    static let webURL = URL(string: "https://example.com/clipfox/synthetic-page")!

    static func textProvider(_ text: String) -> NSItemProvider {
        NSItemProvider(object: text as NSString)
    }

    static func urlProvider(_ url: URL = webURL) -> NSItemProvider {
        NSItemProvider(object: url as NSURL)
    }

    static func dataProvider(_ data: Data, type: String) -> NSItemProvider {
        let provider = NSItemProvider()
        provider.registerDataRepresentation(forTypeIdentifier: type, visibility: .all) { completion in
            completion(data, nil)
            return nil
        }
        return provider
    }

    static func fileProvider(_ fileURL: URL, type: String, suggestedName: String?) -> NSItemProvider {
        let provider = NSItemProvider()
        provider.registerFileRepresentation(forTypeIdentifier: type, fileOptions: [], visibility: .all) { completion in
            completion(fileURL, false, nil)
            return nil
        }
        provider.suggestedName = suggestedName
        return provider
    }
}

extension Data {
    func containsBytes(_ needle: Data) -> Bool {
        range(of: needle) != nil
    }
}
