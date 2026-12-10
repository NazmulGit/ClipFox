// ClipFox for iPhone - Share extension.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Runs only when the user picks ClipFox in the Share sheet. Loads the shared text / URL / image /
// file attachments (with size caps), seals each one into the app group inbox, and finishes. The
// app imports the inbox the next time it is opened. No network, no pasteboard access.

import ClipFoxMobileCore
import UIKit

final class ShareViewController: UIViewController {
    private let statusLabel = UILabel()
    private let spinner = UIActivityIndicatorView(style: .medium)
    private var didStart = false

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .systemBackground

        statusLabel.text = "Saving to ClipFox\u{2026}"
        statusLabel.textAlignment = .center
        statusLabel.numberOfLines = 0
        statusLabel.font = .preferredFont(forTextStyle: .body)
        statusLabel.adjustsFontForContentSizeCategory = true

        let stack = UIStackView(arrangedSubviews: [spinner, statusLabel])
        stack.axis = .vertical
        stack.spacing = 12
        stack.alignment = .center
        stack.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            stack.centerYAnchor.constraint(equalTo: view.centerYAnchor),
            stack.leadingAnchor.constraint(greaterThanOrEqualTo: view.layoutMarginsGuide.leadingAnchor),
            stack.trailingAnchor.constraint(lessThanOrEqualTo: view.layoutMarginsGuide.trailingAnchor),
        ])
        spinner.startAnimating()
    }

    override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        guard !didStart else { return }
        didStart = true
        Task { @MainActor in
            let message = await self.saveAttachments()
            self.finish(message)
        }
    }

    @MainActor
    private func saveAttachments() async -> String {
        let extensionItems = extensionContext?.inputItems.compactMap { $0 as? NSExtensionItem } ?? []
        let providers = extensionItems.flatMap { $0.attachments ?? [] }
        guard !providers.isEmpty else { return "Nothing to save." }

        let root = ClipFoxAppGroup.resolveStorageRoot()
        guard root.isShared else {
            return "ClipFox cannot reach its shared storage in this build."
        }
        let inbox = ShareInbox(directory: root.inboxDirectory, keyProvider: ClipFoxAppGroup.makeKeyProvider(for: root))
        let loader = ItemProviderLoader(maxBytes: HistoryCaps.standard.maxItemBytes)

        var saved = 0
        var firstProblem: String?
        for provider in providers.prefix(ShareInbox.maxAttachmentsPerShare) {
            do {
                let payload = try await loader.load(provider)
                if let violation = CapsPolicy.validate(payload, caps: .standard) {
                    throw violation
                }
                try inbox.enqueue(payload)
                saved += 1
            } catch {
                if firstProblem == nil {
                    firstProblem = (error as? LocalizedError)?.errorDescription ?? "The item could not be saved."
                }
            }
        }
        let skippedForLimit = max(0, providers.count - ShareInbox.maxAttachmentsPerShare)
        var message = saved == 1 ? "Saved 1 item to ClipFox." : "Saved \(saved) items to ClipFox."
        if skippedForLimit > 0 {
            message += " \(skippedForLimit) more were skipped (limit \(ShareInbox.maxAttachmentsPerShare) per share)."
        }
        if let problem = firstProblem {
            message += " \(problem)"
        }
        return message
    }

    private func finish(_ message: String) {
        spinner.stopAnimating()
        spinner.isHidden = true
        statusLabel.text = message
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.0) { [weak self] in
            self?.extensionContext?.completeRequest(returningItems: nil, completionHandler: nil)
        }
    }
}
