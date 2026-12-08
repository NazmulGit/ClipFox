// ClipFox for iPhone - the licence text and notice shipped inside the app.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// LICENSE is the repository-root GPL-3.0 text, copied into the bundle at build time by an XcodeGen
// resource reference (ios/project.yml); it is not duplicated in the source tree. NOTICE.md is ios/NOTICE.md.

import Foundation

public enum BundledLegal {
    public static let spdxIdentifier = "GPL-3.0-or-later"
    public static let sourceURL = "https://github.com/NazmulGit/ClipFox"

    private final class BundleToken {}

    /// The ClipFoxMobileCore framework bundle, which carries LICENSE and NOTICE.md.
    public static var bundle: Bundle { Bundle(for: BundleToken.self) }

    public static func licenseURL(in bundle: Bundle = BundledLegal.bundle) -> URL? {
        bundle.url(forResource: "LICENSE", withExtension: nil)
    }

    public static func noticeURL(in bundle: Bundle = BundledLegal.bundle) -> URL? {
        bundle.url(forResource: "NOTICE", withExtension: "md")
    }

    public static func licenseText(in bundle: Bundle = BundledLegal.bundle) -> String? {
        licenseURL(in: bundle).flatMap(readText)
    }

    public static func noticeText(in bundle: Bundle = BundledLegal.bundle) -> String? {
        noticeURL(in: bundle).flatMap(readText)
    }

    private static func readText(_ url: URL) -> String? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        return String(data: data, encoding: .utf8)
    }
}
