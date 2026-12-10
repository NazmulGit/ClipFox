// End-to-end intake flow with a fake pasteboard: no read at launch or on foreground, clips arrive only
// through the Paste control's item providers or the Share inbox, Copy writes with the chosen options.
// SPDX-License-Identifier: GPL-3.0-or-later

@testable import ClipFoxMobileCore
import UniformTypeIdentifiers
import XCTest

final class PasteControlFlowTests: TempDirectoryTestCase {
    private struct Fixture {
        let model: HistoryViewModel
        let pasteboard: FakePasteboard
        let inbox: ShareInbox
        let clock: TestClock
        let defaults: UserDefaults
    }

    private var suiteNames: [String] = []

    override func tearDownWithError() throws {
        for name in suiteNames {
            UserDefaults().removePersistentDomain(forName: name)
        }
        try super.tearDownWithError()
    }

    private func makeFixture(seedInbox: [IncomingPayload] = []) throws -> Fixture {
        let keys = InMemoryKeyProvider()
        let clock = TestClock()
        let store = HistoryStore(directory: directory("History"), keyProvider: keys, now: { clock.now })
        let inbox = ShareInbox(directory: directory("Inbox"), keyProvider: keys)
        for (index, payload) in seedInbox.enumerated() {
            try inbox.enqueue(payload, at: clock.now.addingTimeInterval(TimeInterval(index)))
        }
        let suite = "com.clipfox.ios.tests.\(UUID().uuidString)"
        suiteNames.append(suite)
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        let pasteboard = FakePasteboard()
        let model = HistoryViewModel(
            store: store,
            inbox: inbox,
            pasteboard: pasteboard,
            settingsStore: SettingsStore(defaults: defaults),
            now: { clock.now }
        )
        return Fixture(model: model, pasteboard: pasteboard, inbox: inbox, clock: clock, defaults: defaults)
    }

    func testLaunchAndForegroundNeverReadThePasteboard() throws {
        let f = try makeFixture()
        f.model.start()
        f.model.sceneBecameActive()
        f.model.sceneBecameActive()
        XCTAssertEqual(f.pasteboard.readCount, 0, "ClipFox must not read the pasteboard at launch or on foreground")
        XCTAssertTrue(f.pasteboard.writes.isEmpty)
        XCTAssertTrue(f.model.items.isEmpty, "the seeded clipboard value must not be captured")
        XCTAssertFalse(f.model.items.contains { $0.text == f.pasteboard.seededSyntheticString })
    }

    @MainActor
    func testPasteControlProvidersBecomeClips() async throws {
        let f = try makeFixture()
        f.model.start()
        await f.model.receivePasteControl([
            Synthetic.textProvider("Synthetic pasted note"),
            Synthetic.urlProvider(),
            Synthetic.dataProvider(Synthetic.pngBytes, type: UTType.png.identifier),
        ])
        XCTAssertEqual(f.model.items.count, 3)
        XCTAssertTrue(f.model.items.allSatisfy { $0.source == .pasteControl })
        XCTAssertEqual(Set(f.model.items.map(\.kind)), [.text, .url, .image])
        XCTAssertEqual(f.model.statusMessage, "Saved 3 items")
        XCTAssertEqual(f.pasteboard.readCount, 0, "the Paste control hands over providers; the pasteboard is not read")
    }

    @MainActor
    func testPastingSameContentTwiceIsDeduplicated() async throws {
        let f = try makeFixture()
        f.model.start()
        await f.model.receivePasteControl([Synthetic.textProvider("Synthetic once")])
        f.clock.advance(5)
        await f.model.receivePasteControl([Synthetic.textProvider("Synthetic once")])
        XCTAssertEqual(f.model.items.count, 1)
        XCTAssertEqual(f.model.statusMessage, "1 already saved")
    }

    @MainActor
    func testUnsupportedOrEmptyPasteReportsProblemAndStoresNothing() async throws {
        let f = try makeFixture()
        f.model.start()
        await f.model.receivePasteControl([NSItemProvider(), Synthetic.textProvider("   ")])
        XCTAssertTrue(f.model.items.isEmpty)
        XCTAssertTrue(f.model.statusMessage?.hasPrefix("Not saved:") ?? false, f.model.statusMessage ?? "nil")
        await f.model.receivePasteControl([])
        XCTAssertTrue(f.model.items.isEmpty)
    }

    func testShareInboxIsImportedOnStartAndForeground() throws {
        let f = try makeFixture(seedInbox: [.text("Synthetic shared A"), .url(Synthetic.webURL)])
        f.model.start()
        XCTAssertEqual(f.model.items.count, 2)
        XCTAssertTrue(f.model.items.allSatisfy { $0.source == .shareExtension })
        XCTAssertEqual(f.inbox.pendingCount, 0)
        XCTAssertEqual(f.model.statusMessage, "Added 2 shared items")

        try f.inbox.enqueue(.file(Synthetic.pdfBytes, fileName: "Synthetic.pdf", typeIdentifier: UTType.pdf.identifier))
        f.model.sceneBecameActive()
        XCTAssertEqual(f.model.items.count, 3)
        XCTAssertEqual(f.pasteboard.readCount, 0)
    }

    func testCopyUsesSettingsAndExplicitOptions() throws {
        let f = try makeFixture()
        f.model.start()
        let outcome = f.model.ingest(.text("Synthetic to copy"))
        guard case .added(let item)? = outcome else { return XCTFail("expected added, got \(String(describing: outcome))") }

        XCTAssertTrue(f.model.copy(item))
        XCTAssertEqual(f.pasteboard.writes.last?.options[.localOnly] as? Bool, true)
        XCTAssertNil(f.pasteboard.writes.last?.options[.expirationDate])

        f.model.updateSettings { $0.copyOptions = CopyOptions(expiration: .oneMinute, localOnly: false) }
        XCTAssertTrue(f.model.copy(item))
        XCTAssertNil(f.pasteboard.writes.last?.options[.localOnly])
        XCTAssertEqual(f.pasteboard.writes.last?.options[.expirationDate] as? Date, f.clock.now.addingTimeInterval(60))

        XCTAssertTrue(f.model.copy(item, options: CopyOptions(expiration: .oneHour, localOnly: true)))
        XCTAssertEqual(f.pasteboard.writes.last?.options[.localOnly] as? Bool, true)
        XCTAssertEqual(f.pasteboard.writes.last?.options[.expirationDate] as? Date, f.clock.now.addingTimeInterval(3600))
        XCTAssertEqual(f.pasteboard.writes.count, 3)
        XCTAssertEqual(f.pasteboard.readCount, 0)
    }

    func testPinDeleteSearchThroughModel() throws {
        let f = try makeFixture()
        f.model.start()
        _ = f.model.ingest(.text("Synthetic apple"))
        f.clock.advance(1)
        _ = f.model.ingest(.text("Synthetic banana"))
        let apple = try XCTUnwrap(f.model.items.first { $0.text == "Synthetic apple" })
        f.model.togglePin(apple)
        XCTAssertEqual(f.model.items.first?.text, "Synthetic apple")
        f.model.query = "BANANA"
        XCTAssertEqual(f.model.visibleItems.map(\.text), ["Synthetic banana"])
        f.model.query = ""
        let banana = try XCTUnwrap(f.model.items.first { $0.text == "Synthetic banana" })
        f.model.delete(banana)
        XCTAssertEqual(f.model.items.map(\.text), ["Synthetic apple"])
        f.model.deleteAll()
        XCTAssertTrue(f.model.items.isEmpty)
    }

    func testSettingsPersistAndSyncStaysOff() throws {
        let f = try makeFixture()
        let sync = MobileAccountSync(defaults: f.defaults, keyStorage: .inMemoryForTests,
                                     foreground: MobileSyncForegroundGate(isForeground: true))
        XCTAssertFalse(sync.isOn, "account sync is OFF by default")
        f.model.updateSettings {
            $0.maxItems = 100
            $0.copyOptions.expiration = .oneDay
        }
        let reloaded = SettingsStore(defaults: f.defaults).load()
        XCTAssertEqual(reloaded.maxItems, 100)
        XCTAssertEqual(reloaded.copyOptions.expiration, .oneDay)
        XCTAssertFalse(MobileAccountSync(defaults: f.defaults, keyStorage: .inMemoryForTests,
                                         foreground: MobileSyncForegroundGate(isForeground: true)).isOn,
                       "changing history settings never turns account sync on")
        XCTAssertEqual(f.model.store.caps.maxItems, 100)

        f.model.updateSettings { $0.maxItems = 7 } // not an offered choice -> normalised to the default
        XCTAssertEqual(f.model.settings.maxItems, HistoryCaps.standard.maxItems)
        XCTAssertTrue(MobileSettings.syncStatusTitle.contains("OFF"))
        XCTAssertTrue(MobileSettings.syncStatusDetail.contains(MobileSyncText.testLevel))
    }
}
