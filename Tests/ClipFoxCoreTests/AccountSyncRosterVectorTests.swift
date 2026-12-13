// CF-SM1 vector tests: docs/sync-vectors/roster.json, join.json, rotation.json (chain + expected state) and the
// negative.json malleability probe. Bodies and hashes are byte-exact; signatures are verify-only (RFC 6979 vectors).
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

/// Compares a verified roster state with an `expectedState` record of the vectors.
func asCheckState(_ st: AccountSyncRosterState, _ e: [String: Any], _ label: String) throws {
    #expect(Int64(st.epoch) == (try ASV.int(e, "epoch")), "\(label) epoch")
    #expect(st.headSeq == (try ASV.int(e, "headSeq")), "\(label) headSeq")
    #expect(st.headHash == (try ASV.str(e, "headHash")), "\(label) headHash")
    #expect(st.genesisHash == (try ASV.str(e, "genesisHash")), "\(label) genesisHash")
    #expect(st.rkSign == (try ASV.hex(e, "rkSignPub")), "\(label) rkSign")
    #expect(st.rkEnc == (try ASV.hex(e, "rkEncPub")), "\(label) rkEnc")
    let devices = try ASV.arr(e, "devices")
    #expect(st.devices.count == devices.count, "\(label) device count")
    for d in devices {
        let id = try ASV.str(d, "deviceId")
        guard let got = st.devices[id] else { Issue.record("\(label): missing device"); continue }
        #expect(got.platform == (try ASV.str(d, "platform")))
        #expect(got.addedSeq == (try ASV.int(d, "addedSeq")))
        #expect(got.addedBy == (try ASV.str(d, "addedBy")))
        #expect(got.isActive == (try ASV.bool(d, "active")))
        #expect(got.revokedSeq == (d["revokedSeq"] as? NSNumber)?.int64Value)
        #expect(got.viaRecoveryKey == (try ASV.bool(d, "viaRecoveryKey")))
        #expect(Int64(got.nameEpoch) == (try ASV.int(d, "nameEpoch")))
        let kept = Set(((d["keptItems"] as? [String]) ?? []).compactMap(AccountSyncIds.guidBytes))
        #expect(got.keptItems == kept, "\(label) kept items")
    }
}

@Suite struct AccountSyncRosterVectorTests {

    private func checkEntryRecord(_ r: [String: Any]) throws -> AccountSyncSignedEntry {
        let se = try asSignedEntry(r)
        #expect(se.hash == (try ASV.str(r, "hash")), "entry hash")
        #expect(se.body == ASV.utf8(try ASV.str(r, "bodyText")))
        let e = try se.parse()
        #expect(e.seq == (try ASV.int(r, "seq")))
        #expect(e.type == (try ASV.str(r, "type")))
        #expect(e.signer == (try ASV.str(r, "signer")))
        #expect(e.canonicalJSON() == se.body, "byte-exact canonical entry body")
        return se
    }

    @Test func rosterChainAndStateAfterEachEntry() throws {
        let file = try ASV.load("roster.json")
        let fx = try ASFixtures(file)
        let labels = try ASV.obj(file, "signatureLabels")
        #expect(AccountSyncSignedEntry.sigLabel == ASV.utf8(try ASV.str(labels, "entryText")))
        #expect(AccountSyncSignedEntry.coSigLabel == ASV.utf8(try ASV.str(labels, "coSignText")))
        #expect(AccountSyncProtocol.genesisPrevHash == (try ASV.str(labels, "genesisPrevHash")))
        let records = try ASV.arr(file, "entries")
        let after = try ASV.arr(file, "expectedStateAfterEach")
        #expect(records.count == 6 && after.count == 6)
        var entries: [AccountSyncSignedEntry] = []
        var st = AccountSyncRosterState(accountId: fx.account)
        for (i, r) in records.enumerated() {
            let se = try checkEntryRecord(r)
            entries.append(se)
            try AccountSyncRosterVerifier.apply(&st, se)
            try asCheckState(st, after[i], "roster after \(i + 1)")
        }
        let full = try AccountSyncRosterVerifier.verify(entries, accountId: fx.account, pinnedGenesisHash: try ASV.str(records[0], "hash"))
        try asCheckState(full, try ASV.obj(file, "expectedState"), "roster final")
        // the device names are sealed with the epoch key of the add entry
        let a = try #require(full.devices[try fx.deviceId("A")])
        #expect(try fx.epochKeys(Int64(a.nameEpoch)).openMeta(a.nameSealed ?? [], purpose: "device-name") != nil)
    }

    @Test func joinApprovalFlow() throws {
        let file = try ASV.load("join.json")
        let fx = try ASFixtures(file)
        let before = try ASV.arr(file, "rosterBefore").map { try checkEntryRecord($0) }
        var st = try AccountSyncRosterVerifier.verify(before, accountId: fx.account)

        let jr = try ASV.obj(file, "joinRequest")
        #expect(AccountSyncSignedJoin.sigLabel == ASV.utf8(try ASV.str(jr, "signedBytesPrefixText")))
        let rq = try ASV.obj(jr, "request")
        let req = AccountSyncSignedJoin(body: try ASV.hex(rq, "body"), sig: try ASV.hex(rq, "sig"))
        #expect(req.body == ASV.utf8(try ASV.str(rq, "bodyText")))
        #expect(req.hash == (try ASV.hex(rq, "bodySha256")))
        let j = try req.verify()
        let ex = try ASV.obj(jr, "expect")
        #expect(j.account == (try ASV.str(ex, "account")))
        #expect(j.deviceId == (try ASV.str(ex, "deviceId")))
        #expect(j.platform == (try ASV.str(ex, "platform")))
        #expect(j.name == (try ASV.str(ex, "name")))
        #expect(j.nonce == (try ASV.hex(ex, "nonce")))
        #expect(j.createdAt == (try ASV.int(ex, "createdAt")))
        let dikD = try fx.dikPub("D")
        let dekD = try fx.dekPub("D")
        #expect(j.dik == dikD)
        #expect(j.dek == dekD)
        #expect(j.canonicalJSON() == req.body, "byte-exact join body")

        let sc = try ASV.obj(file, "safetyCode")
        #expect(st.headHash == (try ASV.str(sc, "rosterHeadHash")))
        let code = AccountSyncSafetyCode.compute(req, rosterHeadHash: st.headHash)
        #expect(code == (try ASV.str(sc, "code")))
        let matches = try ASV.arr(sc, "matches")
        #expect(matches.count == 4)
        for m in matches {
            #expect(AccountSyncSafetyCode.matches(code, try ASV.str(m, "entered")) == (try ASV.bool(m, "result")))
        }

        let qr = try ASV.obj(file, "qr")
        let payload = try #require(AccountSyncQrPayload.create(req, secret: try ASV.hex(qr, "oneTimeSecret")))
        #expect(payload == (try ASV.hex(qr, "payload")))
        #expect(ASBytes.base64URLUnpadded(payload) == (try ASV.str(qr, "payloadBase64Url")))
        #expect(AccountSyncQrPayload.matches(payload, req))
        #expect(!AccountSyncQrPayload.matches(Array(payload.prefix(63)), req))
        let ack = try #require(AccountSyncQrPayload.ack(payload))
        #expect(ack == (try ASV.hex(qr, "ack")))

        let approval = try ASV.obj(file, "approval")
        let add = try checkEntryRecord(try ASV.obj(approval, "addEntry"))
        try AccountSyncRosterVerifier.apply(&st, add)
        try asCheckState(st, try ASV.obj(approval, "expectedState"), "join approval")

        let w = try ASV.obj(approval, "wrap")
        let wrap = AccountSyncKeyWrap(body: try ASV.hex(w, "body"), sig: try ASV.hex(w, "sig"))
        #expect(wrap.verifyFrom(try fx.dikPub("A")))
        let wb = try wrap.parse()
        #expect(wb.qrAck == ack)
        #expect(wb.canonicalJSON() == wrap.body)
        #expect(try AccountSyncKeyWrap.open(wb, recipient: try fx.agreementKey("D"), account: fx.account, to: try fx.deviceId("D"))
                == (try ASV.hex(try ASV.obj(w, "expect"), "srk")))
    }

    @Test func rotationChain() throws {
        let file = try ASV.load("rotation.json")
        let fx = try ASFixtures(file)
        let entries = try ASV.arr(file, "entries").map { try checkEntryRecord($0) }
        #expect(entries.count == 5)
        let st = try AccountSyncRosterVerifier.verify(entries, accountId: fx.account)
        try asCheckState(st, try ASV.obj(file, "expectedState"), "rotation")
    }

    /// PROBE (negative.json `malleability`): C# accepts the high-S twin of a signature. The README lets a stricter reader
    /// reject it. Whatever CryptoKit does, the folder relay must never pick a branch: two valid seq-2 files are a fork.
    @Test func malleabilityProbe() throws {
        let file = try ASV.load("negative.json")
        let fx = try ASFixtures(file)
        let m = try ASV.obj(file, "malleability")
        let original = try asSignedEntry(try ASV.obj(m, "original"))
        let malleated = try asSignedEntry(try ASV.obj(m, "malleated"))
        let expect = try ASV.obj(m, "expect")
        let dikA = try fx.dikPub("A")
        let verifyOriginal = AccountSyncP256.verify(publicKey: dikA, data: AccountSyncSignedEntry.signedBytes(original.body), signature: original.sig)
        let verifyMalleated = AccountSyncP256.verify(publicKey: dikA, data: AccountSyncSignedEntry.signedBytes(malleated.body), signature: malleated.sig)
        #expect(verifyOriginal == (try ASV.bool(expect, "verifyOriginal")))
        #expect(malleated.hash == (try ASV.str(try ASV.obj(m, "malleated"), "hash")))
        let base = try ASV.arr(file, "baseRoster").map(asSignedEntry)
        let chainOutcome = ASV.outcome { _ = try AccountSyncRosterVerifier.verify([base[0], malleated], accountId: fx.account) }
        if verifyMalleated {
            #expect(verifyMalleated == (try ASV.bool(expect, "verifyMalleated")))
            #expect(chainOutcome == (try ASV.str(expect, "chainWithMalleated")))
        } else {
            // stricter than C# (allowed for probes): the twin does not verify, so the chain rejects it
            #expect(chainOutcome == "RosterException:SIGNATURE_BAD")
        }

        // folder relay: genesis + both seq-2 files
        let dir = try ASV.tempDir("malleability")
        defer { try? FileManager.default.removeItem(at: dir) }
        let relay = AccountSyncFolderRelay(chosenFolder: dir, now: { ASV.clock })
        try relay.createAccount(fx.account)
        let rosterDir = relay.root.appendingPathComponent("roster", isDirectory: true)
        try FileManager.default.createDirectory(at: rosterDir, withIntermediateDirectories: true)
        for se in [base[0], original, malleated] {
            let data = try #require(AccountSyncFolderContainer.encode("CFRE", [se.body, se.sig, se.coSig ?? []]))
            let seq = try se.parse().seq
            try Data(data).write(to: rosterDir.appendingPathComponent(AccountSyncFolderNames.roster(seq: seq, hash: se.hash)))
        }
        let read = ASV.outcome { _ = try relay.roster() }
        if verifyMalleated {
            #expect(read == (try ASV.str(expect, "folderRelayRead")))
        } else {
            #expect(read == "OK")
            #expect(try relay.roster().map(\.hash) == [base[0].hash, original.hash])
        }
    }
}
