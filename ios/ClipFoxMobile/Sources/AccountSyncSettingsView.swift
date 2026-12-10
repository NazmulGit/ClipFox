// ClipFox for iPhone - Settings > Account sync (CF-IOS2).
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Default OFF; the toggle opens the consent screen first. Folder = one the user picks with the system document
// picker. Sync runs only while ClipFox is open (Sync now / opening the app); there is no background work.
// Test level: simulator + CI only, not tested on a physical iPhone.

import ClipFoxMobileCore
import SwiftUI

struct AccountSyncSettingsView: View {
    @EnvironmentObject private var sync: MobileSyncViewModel
    @State private var showFolderPicker = false
    @State private var typedA = ""
    @State private var typedB = ""
    @State private var recoveryText = ""
    @State private var enteredCodes: [String: String] = [:]
    @State private var deviceName = ""
    @State private var confirmLeave = false
    @State private var revokeTarget: MobileSyncDevice?

    private var snap: MobileSyncSnapshot { sync.snapshot }

    var body: some View {
        Form {
            overviewSection
            if snap.isOn {
                folderSection
                setupSection
            }
            if snap.step == .active {
                syncSection
                if !snap.pendingJoins.isEmpty { pendingSection }
                devicesSection
            }
            if snap.isOn {
                shareOptionsSection
                limitsSection
                sensitiveSection
                thisDeviceSection
            }
            notesSection
        }
        .navigationTitle("Account sync")
        .navigationBarTitleDisplayMode(.inline)
        .disabled(sync.busy)
        .onAppear { deviceName = snap.options.deviceName }
        .sheet(isPresented: $sync.consentSheetShown) {
            AccountSyncConsentView()
        }
        .sheet(isPresented: $showFolderPicker) {
            FolderPicker { url in
                showFolderPicker = false
                sync.folderPicked(url)
            }
        }
        .confirmationDialog("Leave sync on this iPhone?", isPresented: $confirmLeave, titleVisibility: .visible) {
            Button("Leave and delete this iPhone's keys", role: .destructive) { sync.leave() }
        } message: {
            Text("Your other devices remove this iPhone and rotate their keys. Clips already saved here stay.")
        }
        .confirmationDialog(
            "Remove \(revokeTarget?.name ?? "device")?",
            isPresented: Binding(get: { revokeTarget != nil }, set: { if !$0 { revokeTarget = nil } }),
            titleVisibility: .visible
        ) {
            Button("Remove device", role: .destructive) {
                if let target = revokeTarget { sync.revoke(deviceId: target.id) }
                revokeTarget = nil
            }
        } message: {
            Text("ClipFox rotates the keys, so the removed device cannot read anything shared after this.")
        }
    }

    // MARK: sections

    private var enabledBinding: Binding<Bool> {
        Binding(get: { snap.isOn || sync.consentSheetShown }, set: { sync.setEnabled($0) })
    }

    private var overviewSection: some View {
        Section {
            Toggle("Share clips with my other devices", isOn: enabledBinding)
            LabeledContent("Status") {
                Text(snap.statusText)
                    .foregroundStyle(snap.step == .possibleTampering ? Color.red : Color.secondary)
                    .multilineTextAlignment(.trailing)
            }
            if let message = sync.message {
                Text(message).font(.footnote)
            }
        } header: {
            Text("Account sync (preview)")
        } footer: {
            Text("Off by default. End-to-end encrypted, through a folder you choose. No ClipFox server. Test level: \(MobileSyncText.testLevel).")
        }
    }

    private var folderSection: some View {
        Section {
            LabeledContent("Folder", value: snap.folderName ?? (snap.hasFolder ? "Chosen" : "Not chosen"))
            Button(snap.hasFolder ? "Choose another folder…" : "Choose folder…") { showFolderPicker = true }
            if snap.hasFolder {
                Button("Forget folder", role: .destructive) { sync.forgetFolder() }
            }
        } header: {
            Text("Sync folder")
        } footer: {
            Text(MobileSyncText.folderHint)
        }
    }

    @ViewBuilder
    private var setupSection: some View {
        switch snap.step {
        case .chooseRole:
            Section {
                Button("Set up as my first device") { sync.setUpFirstDevice() }
                Button("Join from another device") { sync.requestJoin() }
                TextField("Recovery key", text: $recoveryText, axis: .vertical)
                    .textInputAutocapitalization(.characters)
                    .autocorrectionDisabled()
                    .font(.body.monospaced())
                Button("Join with recovery key") {
                    sync.joinWithRecoveryKey(recoveryText)
                    recoveryText = ""
                }
                .disabled(recoveryText.isEmpty)
            } header: {
                Text("Set up this iPhone")
            } footer: {
                Text("Joining needs approval on one of your trusted devices (compare the safety code) or your recovery key. A cloud sign-in never grants access.")
            }
        case .confirmRecoveryKey:
            if let setup = snap.recovery {
                Section {
                    Text(setup.recoveryKey)
                        .font(.body.monospaced())
                        .textSelection(.enabled)
                    TextField("Group \(setup.groupA + 1)", text: $typedA)
                        .textInputAutocapitalization(.characters)
                        .autocorrectionDisabled()
                    TextField("Group \(setup.groupB + 1)", text: $typedB)
                        .textInputAutocapitalization(.characters)
                        .autocorrectionDisabled()
                    Button("I saved my recovery key") {
                        sync.confirmRecoveryKey(typedA: typedA, typedB: typedB)
                        typedA = ""
                        typedB = ""
                    }
                    .disabled(typedA.isEmpty || typedB.isEmpty)
                } header: {
                    Text("Your recovery key")
                } footer: {
                    Text("Write it down and keep it safe. It is shown only now. Type groups \(setup.groupA + 1) and \(setup.groupB + 1) back to confirm.")
                }
            }
        case .awaitingApproval:
            Section {
                if let code = snap.joinSafetyCode {
                    LabeledContent("Safety code") {
                        Text(code).font(.title3.monospaced()).textSelection(.enabled)
                    }
                }
                Button("Check again") { sync.syncNow() }
            } header: {
                Text("Waiting for approval")
            } footer: {
                Text("On a trusted device, open Account sync and type this safety code to approve this iPhone. ClipFox checks only while it is open.")
            }
        case .possibleTampering:
            Section {
                Text("Sync stopped because the folder contents look tampered with or rolled back. Nothing more is read or sent. You can leave sync on this iPhone and set it up again.")
                    .foregroundStyle(.red)
                Button("Leave sync on this iPhone", role: .destructive) { confirmLeave = true }
            }
        case .removedFromSync:
            Section {
                Text("This iPhone was removed from sync by one of your devices. Leave to delete its keys, then set it up again if you want.")
                Button("Leave sync on this iPhone", role: .destructive) { confirmLeave = true }
            }
        default:
            EmptyView()
        }
    }

    private var syncSection: some View {
        Section {
            Button {
                sync.syncNow()
            } label: {
                Label("Sync now", systemImage: "arrow.triangle.2.circlepath")
            }
            if let round = snap.lastRound {
                LabeledContent("Last round", value: "sent \(round.sent), received \(round.received), dropped \(round.dropped)")
            }
        } header: {
            Text("Sync")
        } footer: {
            Text("Sync runs only while ClipFox is open: when you open it or tap Sync now. Nothing runs in the background.")
        }
    }

    private var pendingSection: some View {
        Section {
            ForEach(snap.pendingJoins) { join in
                VStack(alignment: .leading, spacing: 8) {
                    Text("\(join.name) (\(join.platform))").font(.headline)
                    TextField("Safety code shown on that device", text: codeBinding(join.id))
                        .keyboardType(.numbersAndPunctuation)
                        .autocorrectionDisabled()
                    HStack {
                        Button("Approve") { sync.approve(deviceId: join.id, safetyCode: enteredCodes[join.id] ?? "") }
                            .disabled((enteredCodes[join.id] ?? "").isEmpty)
                        Spacer()
                        Button("Deny", role: .destructive) { sync.deny(deviceId: join.id) }
                    }
                    .buttonStyle(.borderless)
                }
            }
        } header: {
            Text("Devices asking to join")
        } footer: {
            Text("Approve only after you typed the code shown on the new device. A wrong code changes nothing.")
        }
    }

    private var devicesSection: some View {
        Section {
            ForEach(snap.devices) { device in
                HStack {
                    VStack(alignment: .leading) {
                        Text(device.name + (device.isThisDevice ? " (this iPhone)" : ""))
                        Text(device.platform + (device.isActive ? "" : " · removed") + (device.viaRecoveryKey ? " · via recovery key" : ""))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    if device.isActive && !device.isThisDevice {
                        Button("Remove", role: .destructive) { revokeTarget = device }
                            .buttonStyle(.borderless)
                    }
                }
            }
            Button("Rotate keys") { sync.rotateKeys() }
        } header: {
            Text("Trusted devices")
        } footer: {
            Text("Removing a device rotates the keys so it cannot read anything shared later.")
        }
    }

    private func option<T>(_ keyPath: WritableKeyPath<MobileSyncOptions, T>) -> Binding<T> {
        Binding(
            get: { sync.snapshot.options[keyPath: keyPath] },
            set: { value in sync.updateOptions { $0[keyPath: keyPath] = value } }
        )
    }

    private func codeBinding(_ id: String) -> Binding<String> {
        Binding(get: { enteredCodes[id] ?? "" }, set: { enteredCodes[id] = $0 })
    }

    private var shareOptionsSection: some View {
        Section {
            Toggle("Share new clips automatically on Sync now", isOn: option(\.automatic))
            Toggle("Text", isOn: option(\.syncText))
            Toggle("Links", isOn: option(\.syncLinks))
            Toggle("Images", isOn: option(\.syncImages))
        } header: {
            Text("What to share")
        } footer: {
            Text("Manual sharing is the default: open a clip and tap Send to my devices. Automatic sharing sends only clips saved after you turned it on, only the kinds selected here, and only while ClipFox is open. Files are not shared from iPhone. Clips received from your devices are never sent again.")
        }
    }

    private var limitsSection: some View {
        Section {
            Picker("Keep shared clips for", selection: option(\.retentionDays)) {
                ForEach(MobileSyncChoices.retentionDays, id: \.self) { days in
                    Text(days == 1 ? "1 day" : "\(days) days").tag(days)
                }
            }
            Picker("At most", selection: option(\.maxItems)) {
                ForEach(MobileSyncChoices.maxItems, id: \.self) { count in
                    Text("\(count) clips").tag(count)
                }
            }
            Picker("Text clip size limit", selection: option(\.textItemMaxBytes)) {
                ForEach(MobileSyncChoices.textItemBytes, id: \.self) { bytes in
                    Text(Formatting.bytes(bytes)).tag(bytes)
                }
            }
            Picker("Image size limit", selection: option(\.imageItemMaxBytes)) {
                ForEach(MobileSyncChoices.imageItemBytes, id: \.self) { bytes in
                    Text(Formatting.bytes(bytes)).tag(bytes)
                }
            }
            Stepper("At most \(snap.options.maxDevices) devices", value: option(\.maxDevices),
                    in: MobileSyncChoices.minDevices...MobileSyncChoices.hardMaxDevices)
        } header: {
            Text("Limits")
        } footer: {
            Text("Hard limits that no setting can exceed: \(MobileSyncChoices.hardMaxRetentionDays) days, \(MobileSyncChoices.hardMaxItems) clips, \(Formatting.bytes(MobileSyncChoices.hardItemBytes)) per clip, \(MobileSyncChoices.hardMaxDevices) devices.")
        }
    }

    private var sensitiveSection: some View {
        Section {
            Toggle("Card numbers", isOn: option(\.detectPaymentCards))
            Toggle("IBANs", isOn: option(\.detectIbans))
            Toggle("Private keys", isOn: option(\.detectPrivateKeys))
            Toggle("API tokens", isOn: option(\.detectApiTokens))
            Toggle("One-time codes", isOn: option(\.detectOneTimeCodes))
            Toggle("Other high-entropy text", isOn: option(\.detectHighEntropy))
        } header: {
            Text("Ask before sharing")
        } footer: {
            Text("Checked on this iPhone only. A matching clip is never shared automatically; sharing it by hand needs a second confirmation.")
        }
    }

    private var thisDeviceSection: some View {
        Section {
            TextField("Device name", text: $deviceName)
                .onSubmit {
                    let name = deviceName
                    sync.updateOptions { $0.deviceName = name }
                }
            if let fingerprint = snap.fingerprint {
                LabeledContent("Key fingerprint") {
                    Text(fingerprint).font(.caption.monospaced()).textSelection(.enabled)
                }
            }
            Button("Leave sync on this iPhone", role: .destructive) { confirmLeave = true }
        } header: {
            Text("This iPhone")
        } footer: {
            Text("The name is shown to your other devices (encrypted). Set it before setting up this iPhone. Leave deletes this iPhone's keys and turns sync off.")
        }
    }

    private var notesSection: some View {
        Section("iPhone limits") {
            Text(MobileSyncText.iPhoneLimits)
            Text("Test level: \(MobileSyncText.testLevel).")
                .foregroundStyle(.secondary)
        }
        .font(.footnote)
    }
}

struct AccountSyncConsentView: View {
    @EnvironmentObject private var sync: MobileSyncViewModel
    @State private var automatic = false

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    Text(MobileSyncText.consentTitle).font(.title2.bold())
                    Text(MobileSyncText.consentBody)
                    Text("On iPhone").font(.headline)
                    Text(MobileSyncText.iPhoneLimits)
                    Toggle("Also share new clips automatically when I tap Sync now", isOn: $automatic)
                    Text("Test level: \(MobileSyncText.testLevel). Consent text version \(MobileSyncText.consentVersion).")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }
                .padding()
            }
            .navigationTitle("Account sync")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Not now") { sync.answerConsent(accepted: false, automatic: false) }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Turn On") { sync.answerConsent(accepted: true, automatic: automatic) }
                }
            }
        }
        .interactiveDismissDisabled()
    }
}
