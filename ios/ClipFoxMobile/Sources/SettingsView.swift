// ClipFox for iPhone - settings. Account sync is opt-in (default OFF) and has its own screen.
// SPDX-License-Identifier: GPL-3.0-or-later

import ClipFoxMobileCore
import SwiftUI

struct SettingsView: View {
    @EnvironmentObject private var model: HistoryViewModel
    @EnvironmentObject private var sync: MobileSyncViewModel
    @Environment(\.dismiss) private var dismiss
    @State private var confirmDeleteAll = false

    private var expirationBinding: Binding<CopyExpiration> {
        Binding(
            get: { model.settings.copyOptions.expiration },
            set: { value in model.updateSettings { $0.copyOptions.expiration = value } }
        )
    }

    private var localOnlyBinding: Binding<Bool> {
        Binding(
            get: { model.settings.copyOptions.localOnly },
            set: { value in model.updateSettings { $0.copyOptions.localOnly = value } }
        )
    }

    private var maxItemsBinding: Binding<Int> {
        Binding(
            get: { model.settings.maxItems },
            set: { value in model.updateSettings { $0.maxItems = value } }
        )
    }

    private var appVersion: String {
        let info = Bundle.main.infoDictionary
        let version = info?["CFBundleShortVersionString"] as? String ?? "?"
        let build = info?["CFBundleVersion"] as? String ?? "?"
        return "\(version) (\(build))"
    }

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    NavigationLink {
                        AccountSyncSettingsView()
                    } label: {
                        LabeledContent("Account sync", value: sync.snapshot.isOn ? "On" : "Off")
                    }
                } header: {
                    Text("Sync")
                } footer: {
                    Text("\(MobileSettings.syncStatusTitle). \(MobileSettings.syncStatusDetail)")
                }

                Section {
                    Picker("Clear from clipboard after", selection: expirationBinding) {
                        ForEach(CopyExpiration.allCases) { option in
                            Text(option.label).tag(option)
                        }
                    }
                    Toggle("This iPhone only", isOn: localOnlyBinding)
                } header: {
                    Text("Copy")
                } footer: {
                    Text("\"This iPhone only\" keeps copies off Universal Clipboard on your other devices.")
                }

                Section {
                    Picker("Keep at most", selection: maxItemsBinding) {
                        ForEach(MobileSettings.maxItemChoices, id: \.self) { count in
                            Text("\(count) clips").tag(count)
                        }
                    }
                    LabeledContent("Saved clips", value: "\(model.items.count)")
                    LabeledContent("Storage used", value: Formatting.bytes(model.totalBytes))
                    Button("Delete all history", role: .destructive) {
                        confirmDeleteAll = true
                    }
                } header: {
                    Text("History")
                } footer: {
                    Text("Pinned clips are kept when older clips are removed to stay under the limit.")
                }

                Section("Privacy") {
                    Text("ClipFox reads the clipboard only when you tap Paste. It never reads it in the background or when it opens.")
                    Text("Items you share to ClipFox from other apps are saved when you open ClipFox.")
                    Text("History is encrypted on this iPhone with a key kept in the Keychain. There is no ClipFox account, server, analytics or network access. Account sync, if you turn it on, only writes encrypted files into a folder you choose.")
                    if !model.shareInboxAvailable {
                        Text("The Share extension's shared storage is not available in this build.")
                            .foregroundStyle(.secondary)
                    }
                }
                .font(.footnote)

                Section("About") {
                    LabeledContent("Version", value: appVersion)
                    NavigationLink {
                        LicenseView()
                    } label: {
                        LabeledContent("License", value: "GPL-3.0")
                    }
                }
            }
            .navigationTitle("Settings")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { dismiss() }
                }
            }
            .confirmationDialog(
                "Delete all history?",
                isPresented: $confirmDeleteAll,
                titleVisibility: .visible
            ) {
                Button("Delete all, including pinned", role: .destructive) {
                    model.deleteAll()
                }
            } message: {
                Text("This removes every saved clip from this iPhone. It cannot be undone.")
            }
        }
    }
}
