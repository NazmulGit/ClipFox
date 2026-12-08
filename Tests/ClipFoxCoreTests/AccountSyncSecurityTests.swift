// CF-SM1 security tests: tamper, forgery, replay, revocation, rotation, caps, malformed input (typed errors, no crash,
// no plaintext in error text or engine events). Synthetic devices on an in-memory relay unless a folder is needed.
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

/// Deterministic pseudo-random bytes for fuzzing (no secrets involved).
private struct ASLCG {
    var s: UInt64
    mutating func next() -> UInt64 { s = s &* 6364136223846793005 &+ 1442695040888963407; return s >> 1 | (s << 63) }
    mutating func bytes(_ n: Int) -> [UInt8] { (0..<n).map { _ in UInt8(truncatingIfNeeded: next() >> 24) } }
}

/// True when `error` is one of the typed account-sync errors.
private func isTyped(_ error: Error) -> Bool { accountSyncErrorCode(error) != nil }

@Suite struct AccountSyncSecurityTests {

    private final class Pair {
        let clock = ASClock()
        let storage = AccountSyncMemoryRelay.Storage()
        let a: ASTestDevice
        let b: ASTestDevice
        init(configureA: (inout AccountSyncSettings) -> Void = { _ in }) throws {
            a = try ASTestDevice("A", relay: AccountSyncMemoryRelay(storage: storage), clock: clock, configure: configureA)
            b = try ASTestDevice("B", relay: AccountSyncMemoryRelay(storage: storage), clock: clock)
            try a.startAccount()
            try asPair(approver: a, joiner: b)
        }
        func device(_ name: String) throws -> ASTestDevice { try ASTestDevice(name, relay: AccountSyncMemoryRelay(storage: storage), clock: clock) }
        /// Appends a raw envelope as a relay item (what a hostile relay or a hostile device could place there).
        func inject(_ env: [UInt8], itemId: [UInt8]? = nil) {
            storage.nextSeq += 1
            let id = itemId ?? (try? AccountSyncEnvelope.parseHeader(env).itemId) ?? AccountSyncIds.newItemId()
            storage.items.append((sender: "relay", item: AccountSyncStoredItem(seq: storage.nextSeq, itemId: id, envelope: env,
                                                                                expiresAt: clock.now.addingTimeInterval(86_400))))
        }
        var lastEnvelope: [UInt8] { storage.items.last?.item.envelope ?? [] }
    }

    /// A synthetic clip body for `text` from `origin` at the roster view of `st`.
    private static func body(_ text: String, origin: String, st: AccountSyncRosterState?, extra: [SyncFormat] = [], hashAll: Bool = true) -> AccountSyncItemBody {
        let formats = [SyncFormat(type: ClipUTI.plainText, data: Data(text.utf8))] + extra
        let hashed = hashAll ? formats : Array(formats.prefix(1))
        let clip = SyncClip(contentHash: SyncHash.contentHash(hashed.map { ($0.type, $0.data) }), date: ASV.clock.timeIntervalSince1970,
                            lastPasteDate: ASV.clock.timeIntervalSince1970, description: text, formats: formats)
        return AccountSyncItemBody(kind: AccountSyncItemBody.kindClip, clip: clip, origin: origin, rosterSeq: st?.headSeq ?? 0,
                                   rosterHead: st?.headHash ?? "", knownEpoch: st?.epoch ?? 0)
    }

    // MARK: tamper / forgery / replay

    @Test func tamperedCiphertextHeaderOrSignatureIsDropped() throws {
        for offset in [8, 12, 30, 45, 55, 70, 115, 200, 1150, 1200] {
            let p = try Pair()
            #expect(try p.a.engine.share(asTextCandidate("synthetic tamper target")) == AccountSyncFilterCode.allowed)
            var env = p.lastEnvelope
            let recordId = Array(env[9..<25])              // the relay record keeps the original item id
            p.storage.items.removeAll()
            env[offset] ^= 0x01
            p.inject(env, itemId: recordId)
            let r = p.b.engine.syncRound()
            #expect(r.received == 0, "offset \(offset)")
            #expect(p.b.inbox.clips.isEmpty)
            #expect(p.b.engine.droppedTotal >= 1)
            #expect(!p.b.engine.events.joined().contains("synthetic tamper target"))
        }
    }

    @Test func itemFromADeviceOutsideTheRosterIsRejectedEvenWithTheRightKey() throws {
        let p = try Pair()
        let st = try #require(p.a.engine.roster)
        let srk = try #require(p.a.srk(1))
        let attacker = P256.Signing.PrivateKey()
        let attackerId = AccountSyncIds.newDeviceId()
        let env = try AccountSyncEnvelope.seal(Self.body("synthetic forged clip", origin: attackerId, st: st), keys: try AccountSyncEpochKeys(epoch: 1, srk: srk),
                                               itemId: AccountSyncIds.newItemId(), sender: try #require(AccountSyncIds.guidBytes(attackerId)),
                                               createdAtMs: 1_796_644_800_000, sign: { try AccountSyncP256.sign(attacker, $0) })
        p.inject(env)
        p.b.engine.syncRound()
        #expect(p.b.engine.drops["SENDER_UNKNOWN"] == 2)
        #expect(p.b.engine.drops["RETRY_FAILED"] == 1)
        #expect(p.b.inbox.clips.isEmpty)
    }

    @Test func itemClaimingATrustedSenderButSignedByAnotherKeyIsRejected() throws {
        let p = try Pair()
        let st = try #require(p.a.engine.roster)
        let env = try AccountSyncEnvelope.seal(Self.body("synthetic impersonation", origin: p.a.id, st: st),
                                               keys: try AccountSyncEpochKeys(epoch: 1, srk: try #require(p.a.srk(1))),
                                               itemId: AccountSyncIds.newItemId(), sender: try #require(AccountSyncIds.guidBytes(p.a.id)),
                                               createdAtMs: 1_796_644_800_000, sign: { try AccountSyncP256.sign(P256.Signing.PrivateKey(), $0) })
        p.inject(env)
        p.b.engine.syncRound()
        #expect(p.b.engine.drops == ["SIGNATURE_BAD": 1])
        #expect(p.b.inbox.clips.isEmpty)
    }

    @Test func replayedEnvelopeIsIgnored() throws {
        let p = try Pair()
        #expect(try p.a.engine.share(asTextCandidate("synthetic replay target")) == AccountSyncFilterCode.allowed)
        #expect(p.b.engine.syncRound().received == 1)
        let env = p.lastEnvelope
        p.inject(env)                     // same envelope, new relay sequence number
        p.inject(env)
        #expect(p.b.engine.syncRound().received == 0)
        #expect(asTexts(p.b.inbox) == ["synthetic replay target"])
        // a relay that resets its cursor replays everything: still nothing new
        p.b.state.state?.cursor = nil
        let fresh = AccountSyncEngine(device: p.b.engine.device, settings: p.b.settings, keys: p.b.keys,
                                      relay: AccountSyncMemoryRelay(storage: p.storage), inbox: p.b.inbox, stateStore: p.b.state,
                                      now: { [clock = p.clock] in clock.now })
        #expect(try fresh.resume())
        #expect(fresh.syncRound().received == 0)
        #expect(asTexts(p.b.inbox) == ["synthetic replay target"])
    }

    @Test func deleteEverywhereTombstoneAndReplayOfTheDeletedItem() throws {
        let p = try Pair()
        #expect(try p.a.engine.share(asTextCandidate("synthetic to delete")) == AccountSyncFilterCode.allowed)
        let original = p.lastEnvelope
        let itemId = try AccountSyncEnvelope.parseHeader(original).itemIdString
        let hash = SyncHash.contentHash([(ClipUTI.plainText, Data("synthetic to delete".utf8))])
        try p.a.engine.deleteEverywhere(itemId: itemId, contentHash: hash)
        #expect(!p.storage.items.contains { $0.item.envelope == original }, "relay copy deleted")
        p.b.engine.syncRound()
        #expect(p.b.inbox.deletedHashes.contains(hash))
        #expect(p.b.inbox.clips.isEmpty, "the tombstone arrived with (or before) the item")
        p.inject(original)                // a relay replays the deleted item later
        p.b.engine.syncRound()
        #expect(p.b.inbox.clips.isEmpty)
    }

    // MARK: roster forgery, rollback, fork

    @Test func forgedRosterEntryRaisesPossibleTampering() throws {
        let p = try Pair()
        let st = try #require(p.b.engine.roster)
        let attacker = P256.Signing.PrivateKey()
        let attackerId = AccountSyncIds.newDeviceId()
        var e = AccountSyncRosterEntry()
        e.account = st.accountId; e.seq = st.headSeq + 1; e.prevHash = st.headHash; e.type = AccountSyncRosterType.add
        e.signer = attackerId; e.deviceId = attackerId; e.dik = AccountSyncP256.publicKey(attacker)
        e.dek = AccountSyncP256.publicKey(P256.KeyAgreement.PrivateKey()); e.platform = "macos"; e.epoch = st.epoch; e.createdAt = 1
        p.storage.roster.append(try AccountSyncSignedEntry.create(e, sign: { try AccountSyncP256.sign(attacker, $0) }))
        let r = p.b.engine.syncRound()
        #expect(r.status == .possibleTampering)
        #expect(p.b.engine.isTampered)
        #expect(p.b.engine.events.contains { $0.hasPrefix("ROSTER_TAMPER_ROSTER_INVALID_") })
        #expect(try p.b.engine.share(asTextCandidate("synthetic after tamper")) == AccountSyncMessage.possibleTampering)
        #expect(throws: AccountSyncError.possibleTampering) { _ = try p.b.engine.pendingJoins() }
        // the state survives a restart
        let restarted = AccountSyncEngine(device: p.b.engine.device, settings: p.b.settings, keys: p.b.keys,
                                          relay: AccountSyncMemoryRelay(storage: p.storage), inbox: p.b.inbox, stateStore: p.b.state)
        #expect(try restarted.resume())
        #expect(restarted.isTampered)
    }

    @Test func rosterRollbackAndForkAreDetected() throws {
        let p = try Pair()
        let removed = p.storage.roster.removeLast()
        #expect(p.b.engine.syncRound().status == .possibleTampering)
        #expect(p.b.engine.events.contains("ROSTER_TAMPER_ROSTER_ROLLBACK"))

        // fork: same seq, different (validly signed) entry
        let q = try Pair()
        _ = removed
        let c = try q.device("C")
        let ticket = try c.engine.requestJoin()
        try q.a.engine.approve(deviceId: c.id, safetyCode: ticket.safetyCode)     // seq 3 = add C
        q.b.engine.syncRound()                                                    // B has seen seq 3
        let st2 = try AccountSyncRosterVerifier.verify(Array(q.storage.roster.prefix(2)), accountId: try #require(q.a.engine.accountId))
        var alt = AccountSyncRosterEntry()
        alt.account = st2.accountId; alt.seq = 3; alt.prevHash = st2.headHash; alt.type = AccountSyncRosterType.rotate
        alt.signer = q.a.id; alt.epoch = 2; alt.createdAt = 2
        let forked = try AccountSyncSignedEntry.create(alt, sign: { try q.a.keys.sign(q.a.id, $0) })
        q.storage.roster[2] = forked
        #expect(q.b.engine.syncRound().status == .possibleTampering)
        #expect(q.b.engine.events.contains("ROSTER_TAMPER_ROSTER_FORK"))
    }

    // MARK: join / approval

    @Test func approvalNeedsTheRightSafetyCodeOrQr() throws {
        let p = try Pair()
        let c = try p.device("C")
        let ticket = try c.engine.requestJoin()
        let before = p.storage.roster.count
        #expect(throws: AccountSyncError(AccountSyncMessage.safetyCodeMismatch)) {
            try p.a.engine.approve(deviceId: c.id, safetyCode: "0000 0000 0000 0000 0000 0000")
        }
        #expect(throws: AccountSyncError(AccountSyncMessage.safetyCodeMismatch)) { try p.a.engine.approve(deviceId: c.id, safetyCode: "1234") }
        #expect(throws: AccountSyncError(AccountSyncMessage.qrMismatch)) {
            try p.a.engine.approve(deviceId: c.id, qrPayload: ASBytes.random(64))
        }
        #expect(p.storage.roster.count == before, "nothing appended")
        #expect(c.engine.syncRound().status == .awaitingApproval)
        #expect(c.inbox.clips.isEmpty)
        // the right QR payload approves; the wrap carries the QR ack
        try p.a.engine.approve(deviceId: c.id, qrPayload: ticket.qrPayload)
        let wrap = try #require(p.storage.wraps.last { $0.to == c.id }?.wrap)
        #expect(try wrap.parse().qrAck == AccountSyncQrPayload.ack(ticket.qrPayload))
        #expect(c.engine.syncRound().status == .active)
    }

    @Test func revokedDeviceCannotApproveOrBeApproved() throws {
        let p = try Pair()
        try p.a.engine.revoke(deviceId: p.b.id)
        p.b.engine.syncRound()
        #expect(p.b.engine.status == .removedFromSync)
        let c = try p.device("C")
        _ = try c.engine.requestJoin()
        #expect(throws: AccountSyncError.notActive) { _ = try p.b.engine.pendingJoins() }
        #expect(throws: AccountSyncError.notActive) { try p.b.engine.approve(deviceId: c.id, safetyCode: "0") }
        // wraps to B are refused / gone, and the revoked id cannot be re-added
        #expect(!p.storage.wraps.contains { $0.to == p.b.id })
        let st = try #require(p.a.engine.roster)
        var e = AccountSyncRosterEntry()
        e.account = st.accountId; e.seq = st.headSeq + 1; e.prevHash = st.headHash; e.type = AccountSyncRosterType.add; e.signer = p.a.id
        e.deviceId = p.b.id; e.dik = try p.b.keys.publicKeys(p.b.id).dik; e.dek = try p.b.keys.publicKeys(p.b.id).dek; e.epoch = st.epoch
        let readd = try AccountSyncSignedEntry.create(e, sign: { try p.a.keys.sign(p.a.id, $0) })
        var s2 = st
        #expect(throws: AccountSyncRosterError("ADD_DUPLICATE")) { try AccountSyncRosterVerifier.apply(&s2, readd) }
    }

    @Test func deviceLimitIsEnforced() throws {
        let p = try Pair(configureA: { $0.maxDevices = 2 })
        let c = try p.device("C")
        let t = try c.engine.requestJoin()
        #expect(throws: AccountSyncError(AccountSyncMessage.deviceLimit)) { try p.a.engine.approve(deviceId: c.id, safetyCode: t.safetyCode) }
        // the hard roster cap (20) cannot be raised by settings
        var s = AccountSyncSettings()
        s.maxDevices = 500
        s.normalize()
        #expect(s.maxDevices == AccountSyncLimits.hardMaxDevices)
    }

    // MARK: rotation

    @Test func rotationKeysOnlyReachActiveDevices() throws {
        let p = try Pair()
        let c = try p.device("C")
        try asPair(approver: p.a, joiner: c)
        try p.a.engine.revoke(deviceId: c.id)            // revoke + rotate to epoch 2
        p.b.engine.syncRound()
        c.engine.syncRound()
        #expect(p.b.engine.heldEpochs == [1, 2])
        #expect(c.engine.heldEpochs == [1])
        #expect(p.storage.wraps.allSatisfy { $0.to != c.id || (try? $0.wrap.parse().epoch) == 1 })
        #expect(try p.a.engine.share(asTextCandidate("synthetic epoch two only")) == AccountSyncFilterCode.allowed)
        p.b.engine.syncRound()
        c.engine.syncRound()
        #expect(asTexts(p.b.inbox) == ["synthetic epoch two only"])
        #expect(c.inbox.clips.isEmpty)
        // B's own wrap from the rotation cannot be opened by C
        let toB = try #require(p.storage.wraps.last { $0.to == p.b.id }?.wrap).parse()
        let account = try #require(p.a.engine.accountId)
        #expect(throws: AccountSyncCryptoError("HPKE_OPEN_FAIL")) { _ = try c.keys.openWrap(c.id, toB, account: account) }
    }

    @Test func wrapReplayAndDowngradeAreHarmless() throws {
        let p = try Pair()
        try p.a.engine.rotateKeys()
        p.b.engine.syncRound()
        let srk2 = p.b.srk(2)
        // the relay re-delivers every old wrap: held keys are never overwritten
        p.storage.wraps += p.storage.wraps
        p.b.engine.syncRound()
        #expect(p.b.srk(2) == srk2)
        #expect(p.b.engine.events.filter { $0 == "KEY_RECEIVED(2)" }.count == 1)
    }

    // MARK: caps and retention

    @Test func oversizeItemIsRefusedBeforeAnythingIsWritten() throws {
        let p = try Pair(configureA: { $0.textItemMaxBytes = 1024 })
        var g = ASLCG(s: 42)
        // poorly compressible synthetic text over letters g…z only (no digits: nothing the sensitive detector could match)
        let letters = Array("ghijklmnopqrstuvwxyz".utf8)
        let noise = String(decoding: g.bytes(4000).map { letters[Int($0) % letters.count] }, as: UTF8.self)
        let before = p.storage.items.count
        #expect(try p.a.engine.share(asTextCandidate(noise), confirmSensitive: true) == AccountSyncMessage.itemTooLarge)
        #expect(p.storage.items.count == before)
        // a small one still goes
        #expect(try p.a.engine.share(asTextCandidate("synthetic small")) == AccountSyncFilterCode.allowed)
    }

    @Test func settingsCannotExceedHardCaps() {
        var s = AccountSyncSettings()
        s.maxItems = 1_000_000; s.textItemMaxBytes = Int.max; s.imageItemMaxBytes = -5; s.retentionDays = 365
        s.normalize()
        #expect(s.maxItems == AccountSyncLimits.hardMaxItems)
        #expect(s.textItemMaxBytes == AccountSyncLimits.hardItemBytes)
        #expect(s.imageItemMaxBytes == AccountSyncLimits.defaultImageItemBytes)
        #expect(s.retentionDays == 90)
        #expect(AccountSyncLimits.clampRetention(0) == 30)
        #expect(AccountSyncLimits.clampRetention(5) == 7)
        #expect(AccountSyncLimits.clampRetention(31) == 90)
        #expect(AccountSyncLimits.clampRetention(1) == 1)
    }

    /// Folder relay caps (spec §11.7): item count trimming, FOLDER_FULL, pending joins, expiry, size, wrong owner.
    @Test func folderRelayCaps() throws {
        let file = try ASV.load("relay-layout.json")
        let fx = try ASFixtures(file)
        let input = try ASV.obj(file, "inputs")
        let tmp = try ASV.tempDir("caps")
        defer { try? FileManager.default.removeItem(at: tmp) }
        let clock = ASClock()
        let a = AccountSyncFolderRelay(chosenFolder: tmp, now: { clock.now })
        try a.createAccount(fx.account)
        try a.registerDevice(try fx.deviceId("A"))
        try a.appendRoster(try asSignedEntry(try ASV.obj(input, "genesis")))
        try a.appendRoster(try asSignedEntry(try ASV.obj(input, "addB")))
        let envA1 = try ASV.hex(input, "envA1"), envA2 = try ASV.hex(input, "envA2"), envB1 = try ASV.hex(input, "envB1")
        let exp = clock.now.addingTimeInterval(86_400)
        func id(_ e: [UInt8]) throws -> [UInt8] { try AccountSyncEnvelope.parseHeader(e).itemId }

        // wrong sender / id / expiry / size
        #expect(throws: AccountSyncRelayError("ITEM_BAD")) { _ = try a.putItem(envB1, itemId: try id(envB1), dedupeTag: "", expiresAt: exp, replace: false) }
        #expect(throws: AccountSyncRelayError("ITEM_BAD")) { _ = try a.putItem(envA1, itemId: try id(envA2), dedupeTag: "", expiresAt: exp, replace: false) }
        #expect(throws: AccountSyncRelayError("EXPIRES_IN_PAST")) {
            _ = try a.putItem(envA1, itemId: try id(envA1), dedupeTag: "", expiresAt: clock.now.addingTimeInterval(-1), replace: false)
        }
        #expect(throws: AccountSyncRelayError("ITEM_TOO_LARGE")) {
            _ = try a.putItem([UInt8](repeating: 0, count: AccountSyncEnvelope.maxEnvelopeBytes + 1), itemId: try id(envA1), dedupeTag: "",
                              expiresAt: exp, replace: false)
        }
        // count cap: the oldest own item is trimmed
        a.maxItems = 1
        #expect(try a.putItem(envA1, itemId: try id(envA1), dedupeTag: "t1", expiresAt: exp, replace: false).stored)
        let second = try a.putItem(envA2, itemId: try id(envA2), dedupeTag: "t2", expiresAt: exp, replace: false)
        #expect(second.stored && second.trimmedOldest == 1)
        // dedupe: same tag again is not stored twice
        #expect(try a.putItem(envA1, itemId: try id(envA1), dedupeTag: "t2", expiresAt: exp, replace: false).duplicate)
        // another device's items count too: nothing of A's left to trim → FOLDER_FULL
        let b = AccountSyncFolderRelay(chosenFolder: tmp, now: { clock.now })
        try b.registerDevice(try fx.deviceId("B"))
        b.maxItems = 1
        #expect(throws: AccountSyncRelayError("FOLDER_FULL")) { _ = try b.putItem(envB1, itemId: try id(envB1), dedupeTag: "", expiresAt: exp, replace: false) }
        #expect(b.counters["FOLDER_FULL"] == 1)
        // expired items are pruned by their owner
        clock.advance(2 * 86_400)
        _ = try a.items(cursor: nil)
        #expect(a.counters["PRUNED_EXPIRED", default: 0] >= 1)

        // pending joins: at most 3 at a time
        var posted = 0
        for i in 0..<4 {
            let r = AccountSyncFolderRelay(chosenFolder: tmp, now: { clock.now })
            let devId = AccountSyncIds.newDeviceId()
            try r.registerDevice(devId)
            let dik = P256.Signing.PrivateKey()
            var j = AccountSyncJoinRequest()
            j.account = fx.account; j.deviceId = devId; j.platform = "macos"; j.name = "Synthetic joiner \(i)"
            j.dik = AccountSyncP256.publicKey(dik); j.dek = AccountSyncP256.publicKey(P256.KeyAgreement.PrivateKey())
            j.nonce = ASBytes.random(32); j.createdAt = 1
            let req = try AccountSyncSignedJoin.create(j, sign: { try AccountSyncP256.sign(dik, $0) })
            if i < 3 {
                try r.postJoinRequest(req)
                posted += 1
            } else {
                #expect(throws: AccountSyncRelayError("PENDING_LIMIT")) { try r.postJoinRequest(req) }
            }
        }
        #expect(posted == 3)
        #expect(try a.pendingJoins().count == 3)
        // after the TTL they no longer count
        clock.advance(AccountSyncLimits.pendingJoinTTL + 1)
        #expect(try a.pendingJoins().isEmpty)
    }

    // MARK: malformed / truncated input: typed errors, never a crash, never plaintext in errors

    @Test func truncatedAndRandomInputGivesTypedErrors() throws {
        let file = try ASV.load("negative.json")
        let fx = try ASFixtures(file)
        let env = try ASV.hex(try ASV.obj(file, "baseEnvelope"), "envelope")
        let keys = try fx.epochKeys(1)
        let rosterBody = try asSignedEntry(try ASV.arr(file, "baseRoster")[0])
        let join = try ASV.arr(file, "joinCases")[0]
        let joinBody = try ASV.hex(join, "body"), joinSig = try ASV.hex(join, "sig")
        let wrap = try ASV.arr(file, "wrapCases")[0]
        let wrapBody = try ASV.hex(wrap, "body"), wrapSig = try ASV.hex(wrap, "sig")
        let itemBody = try AccountSyncEnvelope.openJSON(env, keys: keys)

        var cuts = Array(0..<200) + [600, 1000, 1224, 1225]
        cuts = cuts.filter { $0 < env.count }
        for n in cuts {
            let t = Array(env.prefix(n))
            do { _ = try AccountSyncEnvelope.open(t, keys: keys); Issue.record("truncated envelope opened") } catch { #expect(isTyped(error)) }
        }
        for n in stride(from: 0, to: itemBody.count, by: 7) {
            do { _ = try AccountSyncItemBody.parse(Array(itemBody.prefix(n))) } catch { #expect(error as? AccountSyncCryptoError == AccountSyncCryptoError("BODY_BAD")) }
        }
        for n in stride(from: 0, to: rosterBody.body.count, by: 5) {
            do { _ = try AccountSyncSignedEntry(body: Array(rosterBody.body.prefix(n)), sig: rosterBody.sig).parse() } catch { #expect(error is AccountSyncRosterError) }
        }
        for n in stride(from: 0, to: joinBody.count, by: 5) {
            do { _ = try AccountSyncSignedJoin(body: Array(joinBody.prefix(n)), sig: joinSig).verify(); Issue.record("truncated join verified") }
            catch { #expect(error is AccountSyncRosterError) }
        }
        for n in stride(from: 0, to: wrapBody.count, by: 5) {
            do { _ = try AccountSyncKeyWrap(body: Array(wrapBody.prefix(n)), sig: wrapSig).parse() } catch { #expect(error is AccountSyncRosterError) }
        }
        var g = ASLCG(s: 7)
        for i in 0..<300 {
            let blob = g.bytes(Int(g.next() % 2048))
            do { _ = try AccountSyncEnvelope.parseHeader(blob) } catch { #expect(isTyped(error)) }
            do { _ = try AccountSyncItemBody.parse(blob) } catch { #expect(isTyped(error)) }
            do { _ = try AccountSyncSignedEntry(body: blob, sig: []).parse() } catch { #expect(isTyped(error)) }
            do { _ = try AccountSyncSignedJoin(body: blob, sig: []).verify() } catch { #expect(isTyped(error)) }
            do { _ = try AccountSyncKeyWrap(body: blob, sig: []).parse() } catch { #expect(isTyped(error)) }
            do { _ = try AccountSyncRecoveryBox.open(recoveryKey: g.bytes(32), accountId: fx.account, box: blob) } catch { #expect(isTyped(error)) }
            _ = AccountSyncFolderContainer.decode(blob, "CFRE", maxPartBytes: 4096)
            _ = AccountSyncRecoveryKey.parse(String(decoding: blob, as: UTF8.self))
            _ = AccountSyncFolderNames.isKnownName(dir: "roster", name: String(decoding: blob.prefix(90), as: UTF8.self))
            if i % 50 == 0 { _ = AccountSyncFolderRelay.parseCursor(String(decoding: blob, as: UTF8.self)) }
        }
        // a deeply nested body is rejected without recursion trouble
        let deep = Array(("{\"kind\":" + String(repeating: "[", count: 100_000)).utf8)
        #expect(throws: AccountSyncCryptoError("BODY_BAD")) { _ = try AccountSyncItemBody.parse(deep) }
        // wrong key sizes are typed errors
        #expect(throws: AccountSyncCryptoError("BAD_PUBLIC_KEY")) { _ = try AccountSyncP256.agreementPublicKey([4] + [UInt8](repeating: 1, count: 64)) }
        #expect(throws: AccountSyncCryptoError("BAD_PRIVATE_KEY")) { _ = try AccountSyncP256.signingKey(scalar: [UInt8](repeating: 0, count: 32)) }
    }

    @Test func errorsAndEventsNeverCarryPlaintext() throws {
        let marker = "synthetic-plaintext-7f3a"
        // a body with the marker but a missing required clip field
        let bad = Array("{\"kind\":\"clip\",\"clip\":{\"contentHash\":\"x\",\"description\":\"\(marker)\"}}".utf8)
        do { _ = try AccountSyncItemBody.parse(bad); Issue.record("parsed") } catch {
            #expect(!String(describing: error).contains(marker))
            #expect(!error.localizedDescription.contains(marker))
        }
        let p = try Pair()
        #expect(try p.a.engine.share(asTextCandidate(marker)) == AccountSyncFilterCode.allowed)
        p.b.engine.syncRound()
        #expect(asTexts(p.b.inbox) == [marker])
        for e in p.a.engine.events + p.b.engine.events { #expect(!e.contains(marker)) }
        for e in p.a.engine.events + p.b.engine.events { #expect(!e.contains("Synthetic device")) }
        // the relay holds only ciphertext
        for item in p.storage.items { #expect(Data(item.item.envelope).range(of: Data(marker.utf8)) == nil) }
        // persisted engine state carries ids and hashes only
        let state = try JSONEncoder().encode(try #require(p.b.state.state))
        #expect(state.range(of: Data(marker.utf8)) == nil)
    }
}
