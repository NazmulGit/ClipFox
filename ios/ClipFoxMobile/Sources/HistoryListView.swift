// ClipFox for iPhone - history list with search, pin, delete and the system Paste control.
// SPDX-License-Identifier: GPL-3.0-or-later

import ClipFoxMobileCore
import SwiftUI

struct HistoryListView: View {
    @EnvironmentObject private var model: HistoryViewModel
    @EnvironmentObject private var sync: MobileSyncViewModel
    @State private var showSettings = false

    var body: some View {
        NavigationStack {
            List {
                ForEach(model.visibleItems) { item in
                    NavigationLink(value: item.id) {
                        ClipRow(item: item)
                    }
                    .swipeActions(edge: .trailing, allowsFullSwipe: true) {
                        Button(role: .destructive) {
                            model.delete(item)
                        } label: {
                            Label("Delete", systemImage: "trash")
                        }
                    }
                    .swipeActions(edge: .leading) {
                        Button {
                            model.togglePin(item)
                        } label: {
                            Label(item.isPinned ? "Unpin" : "Pin", systemImage: item.isPinned ? "pin.slash" : "pin")
                        }
                        .tint(.orange)
                    }
                    .contextMenu {
                        Button {
                            model.copy(item)
                        } label: {
                            Label("Copy", systemImage: "doc.on.doc")
                        }
                        Button {
                            model.togglePin(item)
                        } label: {
                            Label(item.isPinned ? "Unpin" : "Pin", systemImage: item.isPinned ? "pin.slash" : "pin")
                        }
                        Button(role: .destructive) {
                            model.delete(item)
                        } label: {
                            Label("Delete", systemImage: "trash")
                        }
                    }
                }
            }
            .listStyle(.plain)
            .overlay {
                if model.visibleItems.isEmpty {
                    if model.query.isEmpty {
                        ContentUnavailableView(
                            "No clips yet",
                            systemImage: "doc.on.clipboard",
                            description: Text("Tap Paste to save what you copied, or share text, links, images or files to ClipFox from another app.")
                        )
                    } else {
                        ContentUnavailableView.search(text: model.query)
                    }
                }
            }
            .navigationTitle("ClipFox")
            .navigationDestination(for: UUID.self) { id in
                ClipDetailView(itemID: id)
            }
            .searchable(text: $model.query, prompt: "Search history")
            .toolbar {
                ToolbarItem(placement: .topBarLeading) {
                    Button {
                        showSettings = true
                    } label: {
                        Image(systemName: "gearshape")
                    }
                    .accessibilityLabel("Settings")
                }
                ToolbarItem(placement: .topBarTrailing) {
                    // System Paste control (UIPasteControl underneath): the user's tap is the consent,
                    // so iOS does not show the "Allow Paste" prompt and ClipFox never reads the
                    // pasteboard on its own.
                    PasteButton(supportedContentTypes: HistoryViewModel.pasteContentTypes) { providers in
                        Task { @MainActor in
                            await model.receivePasteControl(providers)
                        }
                    }
                }
            }
            .safeAreaInset(edge: .bottom) {
                StatusBanner()
            }
            .sheet(isPresented: $showSettings) {
                SettingsView()
                    .environmentObject(model)
                    .environmentObject(sync)
            }
        }
    }
}

struct ClipRow: View {
    let item: ClipItem

    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            Image(systemName: item.kind.symbolName)
                .foregroundStyle(.secondary)
                .frame(width: 24)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(item.title.isEmpty ? item.kind.displayName : item.title)
                    .lineLimit(2)
                Text("\(item.kind.displayName) \u{00B7} \(Formatting.bytes(item.byteCount)) \u{00B7} \(Formatting.date(item.lastUsedAt))")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer(minLength: 0)
            if item.isPinned {
                Image(systemName: "pin.fill")
                    .foregroundStyle(.orange)
                    .accessibilityLabel("Pinned")
            }
        }
        .padding(.vertical, 2)
    }
}

struct StatusBanner: View {
    @EnvironmentObject private var model: HistoryViewModel

    var body: some View {
        if let message = model.statusMessage {
            Text(message)
                .font(.footnote)
                .multilineTextAlignment(.center)
                .padding(.horizontal, 14)
                .padding(.vertical, 8)
                .background(.thinMaterial, in: Capsule())
                .padding(.bottom, 8)
                .onTapGesture { model.clearStatus() }
                .task(id: message) {
                    try? await Task.sleep(nanoseconds: 3_500_000_000)
                    model.clearStatus(ifEqual: message)
                }
                .accessibilityAddTraits(.updatesFrequently)
        }
    }
}
