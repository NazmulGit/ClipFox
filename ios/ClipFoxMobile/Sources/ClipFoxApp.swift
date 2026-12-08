// ClipFox for iPhone - app entry point.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// No background modes, no launch-time pasteboard read, no polling. When the app becomes active it
// only loads its own encrypted history and imports items the user shared through the Share sheet.

import ClipFoxMobileCore
import SwiftUI

@main
struct ClipFoxApp: App {
    @StateObject private var model = HistoryViewModel.makeDefault()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            HistoryListView()
                .environmentObject(model)
                .onAppear { model.start() }
        }
        .onChange(of: scenePhase) { _, newPhase in
            if newPhase == .active {
                model.sceneBecameActive()
            }
        }
    }
}

extension ClipKind {
    var displayName: String {
        switch self {
        case .text: return "Text"
        case .url: return "Link"
        case .image: return "Image"
        case .file: return "File"
        }
    }

    var symbolName: String {
        switch self {
        case .text: return "text.alignleft"
        case .url: return "link"
        case .image: return "photo"
        case .file: return "doc"
        }
    }
}

extension ClipSource {
    var displayName: String {
        switch self {
        case .pasteControl: return "Paste button"
        case .shareExtension: return "Share sheet"
        case .manual: return "Added in ClipFox"
        }
    }
}

enum Formatting {
    static func bytes(_ count: Int) -> String {
        ByteCountFormatter.string(fromByteCount: Int64(count), countStyle: .file)
    }

    static func date(_ date: Date) -> String {
        date.formatted(date: .abbreviated, time: .shortened)
    }
}
