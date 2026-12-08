// ClipFox for iPhone - Settings > About > License: the bundled GPL-3.0 text and notice.
// SPDX-License-Identifier: GPL-3.0-or-later

import ClipFoxMobileCore
import SwiftUI

struct LicenseView: View {
    private let notice = BundledLegal.noticeText()
    private let license = BundledLegal.licenseText()

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                Text("ClipFox is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version. It comes with NO WARRANTY.")
                Text("Source code: \(BundledLegal.sourceURL)")
                    .textSelection(.enabled)
                if let notice {
                    Text(notice)
                        .font(.footnote)
                        .textSelection(.enabled)
                }
                Divider()
                if let license {
                    Text(license)
                        .font(.system(.caption, design: .monospaced))
                        .textSelection(.enabled)
                } else {
                    Text("The licence text is missing from this build. The GPL-3.0 text is in the LICENSE file of the source repository.")
                        .foregroundStyle(.red)
                }
            }
            .padding()
        }
        .navigationTitle("License")
        .navigationBarTitleDisplayMode(.inline)
    }
}
