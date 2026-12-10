// ClipFox for iPhone - app entry point.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// No background modes, no background task or refresh, no launch-time pasteboard read, no polling. When the
// app becomes active it loads its own encrypted history, imports items the user shared through the Share
// sheet and - only if the user turned account sync on - runs one sync round. When the scene leaves the
// foreground, the sync gate closes: no sync operation runs until the app is active again.

import ClipFoxMobileCore
import SwiftUI

@main
struct ClipFoxApp: App {
    @StateObject private var model = HistoryViewModel.makeDefault()
    @StateObject private var sync = MobileSyncViewModel.makeDefault()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            HistoryListView()
                .environmentObject(model)
                .environmentObject(sync)
                .onAppear {
                    model.start()
                    sync.attach(history: model)
                    // the window appears only in the foreground
                    sync.foreground.isForeground = scenePhase == .active
                }
        }
        .onChange(of: scenePhase) { _, newPhase in
            if newPhase == .active {
                model.sceneBecameActive()
                sync.attach(history: model)
                sync.sceneBecameActive()
            } else {
                sync.sceneLeftForeground()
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
        case .accountSync: return "Your other device"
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
