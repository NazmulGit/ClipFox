// CF-SM1: sensitive-entry exclusion and selective sharing, applied BEFORE anything is sealed.
// Every sample here is synthetic: the well-known test card number 4111 1111 1111 1111, the ISO 13616 example IBAN
// GB82 WEST 1234 5698 7654 32, and made-up token shapes. Nothing is read from a real clipboard.
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncSensitiveTests {
    private let on = AccountSyncSensitiveOptions()

    @Test func detectorFindsSyntheticSamples() {
        let token36 = String(repeating: "a1B2", count: 9)
        #expect(AccountSyncSensitiveDetector.detect("card 4111 1111 1111 1111 exp", on) == .paymentCard)
        #expect(AccountSyncSensitiveDetector.detect("4111-1111-1111-1111", on) == .paymentCard)
        #expect(AccountSyncSensitiveDetector.detect("4111 1111 1111 1112", on) == .none, "Luhn fails")
        #expect(AccountSyncSensitiveDetector.detect("pay to GB82 WEST 1234 5698 7654 32 please", on) == .iban)
        #expect(AccountSyncSensitiveDetector.detect("GB82WEST12345698765432", on) == .iban)
        #expect(AccountSyncSensitiveDetector.detect("GB83WEST12345698765432", on) == .none, "mod 97 fails")
        // PEM and JWT samples are assembled at runtime so repository secret scanners do not flag synthetic test data.
        let pemLabel = "PRIVATE" + " KEY"
        let pemSample = "-----BEGIN " + pemLabel + "-----\nMIIsynthetic\n-----END " + pemLabel + "-----"
        #expect(AccountSyncSensitiveDetector.detect(pemSample, on) == .privateKey)
        #expect(AccountSyncSensitiveDetector.detect("-----BEGIN OPENSSH PRIVATE KEY-----", on) == .privateKey)
        #expect(AccountSyncSensitiveDetector.detect("token ghp_" + token36, on) == .apiToken)
        #expect(AccountSyncSensitiveDetector.detect("AKIA" + "ABCDEFGHIJKLMNOP", on) == .apiToken)
        #expect(AccountSyncSensitiveDetector.detect("sk-" + token36, on) == .apiToken)
        let jwtSample = ["eyJhbGciOiJIUzI1NiJ9", "eyJzdWIiOiJzeW50aGV0aWMifQ", "c2lnbmF0dXJl"].joined(separator: ".")
        #expect(AccountSyncSensitiveDetector.detect(jwtSample, on) == .apiToken)
        // one-time codes: desktop only from OTP-like apps, mobile any 6–8 digit-only clip
        #expect(AccountSyncSensitiveDetector.detect("482913", on) == .none)
        #expect(AccountSyncSensitiveDetector.detect("482913", on, sourceApp: "com.example.authenticator") == .oneTimeCode)
        #expect(AccountSyncSensitiveDetector.detect(" 482913 ", on, mobile: true) == .oneTimeCode)
        #expect(AccountSyncSensitiveDetector.detect("4829", on, mobile: true) == .none)
        // high entropy is off by default
        let noisy = "q8ZrT2vLx9WmPa4KdF7sYc1NbH6uJe3G"
        #expect(AccountSyncSensitiveDetector.detect(noisy, on) == .none)
        var withEntropy = on
        withEntropy.highEntropy = true
        #expect(AccountSyncSensitiveDetector.detect(noisy, withEntropy) == .highEntropy)
        // ordinary text
        #expect(AccountSyncSensitiveDetector.detect("synthetic shopping list: milk, eggs", on) == .none)
        #expect(AccountSyncSensitiveDetector.detect("call me at 2026 12 07", on) == .none)
        // switched-off kinds are not reported
        var noCards = on
        noCards.paymentCards = false
        #expect(AccountSyncSensitiveDetector.detect("4111 1111 1111 1111", noCards) == .none)
    }

    @Test func detectorHelpers() {
        #expect(AccountSyncSensitiveDetector.luhn("4111111111111111"))
        #expect(!AccountSyncSensitiveDetector.luhn("411111111111"), "too short")
        #expect(AccountSyncSensitiveDetector.ibanValid("DE89 3704 0044 0532 0130 00"))
        #expect(!AccountSyncSensitiveDetector.ibanValid("DE89 3704 0044 0532 0130 01"))
        #expect(AccountSyncSensitiveDetector.shannonBitsPerChar("aaaa") == 0)
        // the detector looks at a bounded prefix only (no unbounded regex work)
        let huge = String(repeating: "x", count: AccountSyncSensitiveDetector.maxInput + 10) + " 4111 1111 1111 1111"
        #expect(AccountSyncSensitiveDetector.detect(huge, on) == .none)
    }

    private func settings(_ mode: AccountSyncMode = .manualOnly) throws -> AccountSyncSettings {
        var s = AccountSyncSettings()
        try s.turnOn(mode, now: ASV.clock)
        return s
    }

    @Test func hardExclusionsWinOverEverything() throws {
        let s = try settings(.automatic)
        let concealed = asTextCandidate("synthetic password-manager copy", captureTypes: [PasteboardPolicy.concealedType])
        let transient = asTextCandidate("synthetic transient", captureTypes: [PasteboardPolicy.transientType])
        for c in [concealed, transient] {
            for manual in [true, false] {
                let d = AccountSyncOutboundFilter.evaluate(c, settings: s, manual: manual, confirmSensitive: true)
                #expect(!d.allowed && d.code == AccountSyncFilterCode.hardCaptureMarker && d.isHardExclusion && d.formats.isEmpty)
            }
        }
        // a marker stored as a format is caught too
        let markerFormat = AccountSyncOutboundCandidate(formats: [SyncFormat(type: ClipUTI.plainText, data: Data("synthetic".utf8)),
                                                                  SyncFormat(type: PasteboardPolicy.concealedType, data: Data([1]))],
                                                        description: "synthetic", date: ASV.clock)
        #expect(AccountSyncOutboundFilter.evaluate(markerFormat, settings: s, manual: true).code == AccountSyncFilterCode.hardCaptureMarker)
        var locked = asTextCandidate("synthetic locked"); locked.isLocked = true
        var lockedGroup = asTextCandidate("synthetic locked group"); lockedGroup.groupLocked = true
        var buffer = asTextCandidate("synthetic buffer"); buffer.isCopyBuffer = true
        var noCloud = asTextCandidate("synthetic no-cloud"); noCloud.noCloud = true
        var received = asTextCandidate("synthetic received"); received.received = true
        let fileOnly = AccountSyncOutboundCandidate(formats: [SyncFormat(type: ClipUTI.fileURL, data: Data("file:///synthetic".utf8))],
                                                    description: "synthetic file", date: ASV.clock)
        let expected: [(AccountSyncOutboundCandidate, String)] = [
            (locked, AccountSyncFilterCode.hardLocked), (lockedGroup, AccountSyncFilterCode.hardLocked),
            (buffer, AccountSyncFilterCode.hardCopyBuffer), (noCloud, AccountSyncFilterCode.hardNoCloud),
            (received, AccountSyncFilterCode.hardReceived), (fileOnly, AccountSyncFilterCode.hardFileReference),
        ]
        for (c, code) in expected {
            #expect(AccountSyncOutboundFilter.evaluate(c, settings: s, manual: true, confirmSensitive: true).code == code)
        }
    }

    @Test func sensitiveNeedsExplicitConfirmationAndIsNeverAutomatic() throws {
        let manual = try settings(.manualOnly)
        let auto = try settings(.automatic)
        let card = asTextCandidate("synthetic card 4111 1111 1111 1111")
        let ask = AccountSyncOutboundFilter.evaluate(card, settings: manual, manual: true)
        #expect(!ask.allowed && ask.code == AccountSyncFilterCode.needsConfirmation && ask.sensitive == .paymentCard)
        let yes = AccountSyncOutboundFilter.evaluate(card, settings: manual, manual: true, confirmSensitive: true)
        #expect(yes.allowed && yes.sensitive == .paymentCard)
        let automatic = AccountSyncOutboundFilter.evaluate(card, settings: auto, manual: false)
        #expect(!automatic.allowed && automatic.code == AccountSyncFilterCode.sensitive)
        // the description is checked as well (e.g. an image whose title is a token)
        let image = AccountSyncOutboundCandidate(formats: [SyncFormat(type: ClipUTI.png, data: Data([0x89, 0x50, 0x4E, 0x47]))],
                                                 description: "ghp_" + String(repeating: "x1Y2", count: 9), date: ASV.clock)
        #expect(AccountSyncOutboundFilter.evaluate(image, settings: manual, manual: true).code == AccountSyncFilterCode.needsConfirmation)
    }

    @Test func selectiveSyncTypesAppsAndGroups() throws {
        var s = try settings(.automatic)
        s.syncImages = false
        s.onlySyncApps = "com.example.synthetic-notes"
        let rich = AccountSyncOutboundCandidate(formats: [SyncFormat(type: ClipUTI.plainText, data: Data("synthetic".utf8)),
                                                          SyncFormat(type: ClipUTI.html, data: Data("<b>synthetic</b>".utf8))],
                                                description: "synthetic", date: ASV.clock, sourceApp: "com.example.synthetic-notes")
        let d = AccountSyncOutboundFilter.evaluate(rich, settings: s, manual: false)
        #expect(d.allowed && d.formats.map(\.type) == [ClipUTI.plainText], "rich text is off by default: only plain text leaves")
        #expect(AccountSyncOutboundFilter.evaluate(asTextCandidate("synthetic", sourceApp: "com.example.other"), settings: s, manual: false).code
                == AccountSyncFilterCode.appNotIncluded)
        let png = AccountSyncOutboundCandidate(formats: [SyncFormat(type: ClipUTI.png, data: Data([1, 2, 3]))], description: "synthetic image",
                                               date: ASV.clock, sourceApp: "com.example.synthetic-notes")
        #expect(AccountSyncOutboundFilter.evaluate(png, settings: s, manual: false).code == AccountSyncFilterCode.typeExcluded)
        // a manual share is an explicit choice of that clip: selective-sync rules do not block it
        #expect(AccountSyncOutboundFilter.evaluate(png, settings: s, manual: true).allowed)
        var g = asTextCandidate("synthetic grouped", sourceApp: "com.example.synthetic-notes")
        g.groupName = "Synthetic work"
        #expect(AccountSyncOutboundFilter.evaluate(g, settings: s, manual: false).code == AccountSyncFilterCode.groupNotSynced)
        s.syncedGroups = ["Synthetic work"]
        #expect(AccountSyncOutboundFilter.evaluate(g, settings: s, manual: false).allowed)
    }

    @Test func engineSealsNothingUntilTheUserConfirms() throws {
        let clock = ASClock()
        let storage = AccountSyncMemoryRelay.Storage()
        let a = try ASTestDevice("A", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
        let b = try ASTestDevice("B", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
        try a.startAccount()
        try asPair(approver: a, joiner: b)
        let card = asTextCandidate("synthetic card 4111 1111 1111 1111")
        #expect(try a.engine.share(card) == AccountSyncFilterCode.needsConfirmation)
        #expect(storage.items.isEmpty, "nothing sealed or uploaded")
        #expect(try a.engine.share(asTextCandidate("synthetic", captureTypes: [PasteboardPolicy.concealedType]), confirmSensitive: true)
                == AccountSyncFilterCode.hardCaptureMarker)
        #expect(storage.items.isEmpty)
        // the user confirms: it is shared and marked sensitive on the receiver
        #expect(try a.engine.share(card, confirmSensitive: true) == AccountSyncFilterCode.allowed)
        b.engine.syncRound()
        let got = try #require(b.inbox.clips.first)
        #expect(got.sensitive)
        #expect(b.engine.isSensitiveReceived(itemId: got.itemId))
    }

    @Test func receiverDropsMarkerFormatsFromAnOlderOrHostileSender() throws {
        let clock = ASClock()
        let storage = AccountSyncMemoryRelay.Storage()
        let a = try ASTestDevice("A", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
        let b = try ASTestDevice("B", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
        try a.startAccount()
        try asPair(approver: a, joiner: b)
        let st = try #require(a.engine.roster)
        // A's own keys seal a clip that still carries a concealed marker (bypassing A's outbound filter)
        let formats = [SyncFormat(type: ClipUTI.plainText, data: Data("synthetic concealed".utf8)),
                       SyncFormat(type: PasteboardPolicy.concealedType, data: Data([1]))]
        let clip = SyncClip(contentHash: SyncHash.contentHash(formats.map { ($0.type, $0.data) }), date: clock.now.timeIntervalSince1970,
                            lastPasteDate: clock.now.timeIntervalSince1970, description: "synthetic concealed", formats: formats)
        let body = AccountSyncItemBody(clip: clip, origin: a.id, rosterSeq: st.headSeq, rosterHead: st.headHash, knownEpoch: st.epoch)
        let env = try AccountSyncEnvelope.seal(body, keys: try AccountSyncEpochKeys(epoch: st.epoch, srk: try #require(a.srk(st.epoch))),
                                               itemId: AccountSyncIds.newItemId(), sender: try #require(AccountSyncIds.guidBytes(a.id)),
                                               createdAtMs: 1_796_644_800_000, sign: { try a.keys.sign(a.id, $0) })
        _ = try AccountSyncMemoryRelay(storage: storage).putItemAs(a.id, env)
        b.engine.syncRound()
        #expect(b.inbox.clips.isEmpty, "a clip carrying a concealed marker is never imported")
        #expect(b.engine.droppedTotal == 1)
    }
}

private extension AccountSyncMemoryRelay {
    /// Test helper: stores an envelope as `deviceId` would.
    func putItemAs(_ deviceId: String, _ env: [UInt8]) throws -> AccountSyncPutResult {
        try registerDevice(deviceId)
        let h = try AccountSyncEnvelope.parseHeader(env)
        return try putItem(env, itemId: h.itemId, dedupeTag: "", expiresAt: ASV.clock.addingTimeInterval(86_400), replace: false)
    }
}
