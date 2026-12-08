// ClipFox for iPhone - clip detail: preview, copy (with expiration / this-device-only), pin, delete.
// SPDX-License-Identifier: GPL-3.0-or-later

import ClipFoxMobileCore
import SwiftUI
import UIKit

struct ClipDetailView: View {
    let itemID: UUID

    @EnvironmentObject private var model: HistoryViewModel
    @Environment(\.dismiss) private var dismiss
    @State private var expiration: CopyExpiration = .never
    @State private var localOnly = true
    @State private var didLoadOptions = false
    @State private var confirmDelete = false

    private static let previewLimit = 20_000

    var body: some View {
        if let item = model.items.first(where: { $0.id == itemID }) {
            detail(item)
        } else {
            ContentUnavailableView("Clip deleted", systemImage: "trash")
        }
    }

    private func detail(_ item: ClipItem) -> some View {
        Form {
            Section("Content") {
                preview(item)
            }
            Section("Details") {
                LabeledContent("Type", value: item.kind.displayName)
                LabeledContent("Size", value: Formatting.bytes(item.byteCount))
                LabeledContent("Added", value: Formatting.date(item.createdAt))
                LabeledContent("From", value: item.source.displayName)
            }
            Section {
                Button {
                    model.copy(item)
                } label: {
                    Label("Copy", systemImage: "doc.on.doc")
                }
            } footer: {
                Text("Uses the copy options from Settings.")
            }
            Section {
                Picker("Clear from clipboard after", selection: $expiration) {
                    ForEach(CopyExpiration.allCases) { option in
                        Text(option.label).tag(option)
                    }
                }
                Toggle("This iPhone only", isOn: $localOnly)
                Button {
                    model.copy(item, options: CopyOptions(expiration: expiration, localOnly: localOnly))
                } label: {
                    Label("Copy with these options", systemImage: "timer")
                }
            } header: {
                Text("Copy with options")
            } footer: {
                Text("\"This iPhone only\" keeps the copy off Universal Clipboard. Expiry asks iOS to remove the item from the clipboard after the chosen time.")
            }
            Section {
                Button {
                    model.togglePin(item)
                } label: {
                    Label(item.isPinned ? "Unpin" : "Pin", systemImage: item.isPinned ? "pin.slash" : "pin")
                }
                Button(role: .destructive) {
                    confirmDelete = true
                } label: {
                    Label("Delete", systemImage: "trash")
                }
            }
        }
        .navigationTitle(item.kind.displayName)
        .navigationBarTitleDisplayMode(.inline)
        .onAppear {
            guard !didLoadOptions else { return }
            expiration = model.settings.copyOptions.expiration
            localOnly = model.settings.copyOptions.localOnly
            didLoadOptions = true
        }
        .confirmationDialog("Delete this clip?", isPresented: $confirmDelete, titleVisibility: .visible) {
            Button("Delete", role: .destructive) {
                model.delete(item)
                dismiss()
            }
        }
    }

    @ViewBuilder
    private func preview(_ item: ClipItem) -> some View {
        switch item.kind {
        case .text:
            Text(String((item.text ?? "").prefix(Self.previewLimit)))
                .textSelection(.enabled)
        case .url:
            Text(item.text ?? "")
                .textSelection(.enabled)
                .foregroundStyle(.tint)
        case .image:
            if let data = model.blob(for: item), let image = UIImage(data: data) {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFit()
                    .frame(maxHeight: 320)
                    .accessibilityLabel("Saved image")
            } else {
                Text("Image preview unavailable")
                    .foregroundStyle(.secondary)
            }
        case .file:
            Label(item.fileName ?? "File", systemImage: "doc")
            Text(item.typeIdentifier)
                .font(.caption)
                .foregroundStyle(.secondary)
        }
    }
}
