// CF-SM1 vector tests: every case of docs/sync-vectors/negative.json and the rotation.json engine cases.
// Outcomes are compared as "<ExceptionType>:<Code>" exactly as the vectors record them (C# names; see ASV.reason).
// Where Swift is deliberately stricter than C# on a PROBE (allowed by docs/sync-vectors/README.md "Probes"), the expected
// stricter outcome is listed in `stricterThanCSharp` and reported in the evidence (SPEC_DEFECTS / SUMMARY), never hidden.
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncNegativeVectorTests {

    /// Probe ids where this implementation rejects what C# accepts (README: "SHOULD be stricter ... MUST NOT be more lenient").
    static let stricterThanCSharp: [String: String] = [
        "probe-duplicate-key": "RosterException:JOIN_BAD",          // duplicate JSON keys are rejected (spec §4.3 "MUST NOT be produced")
        "probe-lowercase-device-id": "RosterException:JOIN_BAD",    // non-canonical device id in a join request
    ]

    private static func mutate(_ env: [UInt8], _ m: [String: Any]?) throws -> [UInt8] {
        guard let m else { return env }
        var b = env
        switch try ASV.str(m, "op") {
        case "flipBit":
            let o = Int(try ASV.int(m, "offset")), bit = Int(try ASV.int(m, "bit"))
            b[o] ^= UInt8(1 << bit)
        case "setByte":
            b[Int(try ASV.int(m, "offset"))] = UInt8(try ASV.int(m, "value"))
        case "truncate":
            b = Array(b.prefix(Int(try ASV.int(m, "length"))))
        case "extend":
            let n = Int(try ASV.int(m, "length"))
            b += [UInt8](repeating: 0, count: max(0, n - b.count))
        default:
            throw ASV.VectorError("unknown mutation")
        }
        return b
    }

    @Test func envelopeCases() throws {
        let file = try ASV.load("negative.json")
        let fx = try ASFixtures(file)
        let base = try ASV.hex(try ASV.obj(file, "baseEnvelope"), "envelope")
        let cases = try ASV.arr(file, "envelopeCases")
        #expect(cases.count == 26)
        for c in cases {
            let id = try ASV.str(c, "id")
            let env = try Self.mutate(ASV.optStr(c, "envelope").map { try ASV.hex($0) } ?? base, c["mutation"] as? [String: Any])
            let e = try ASV.obj(c, "expect")
            let dik = try fx.dikPub(try ASV.str(c, "verifyWithSender"))
            let keys = try fx.epochKeys(try ASV.int(c, "openWithEpoch"))
            let parse = ASV.outcome { _ = try AccountSyncEnvelope.parseHeader(env) }
            let verified = parse == "OK" && AccountSyncEnvelope.verifySignature(env, senderDik: dik)
            let open = ASV.outcome { _ = try AccountSyncEnvelope.open(env, keys: keys) }
            #expect(parse == (try ASV.str(e, "parseHeader")), "\(id) parseHeader")
            #expect(verified == (try ASV.bool(e, "verifySignature")), "\(id) verifySignature")
            #expect(open == (try ASV.str(e, "open")), "\(id) open")
            // the engine's order: header, signature, then open
            let reason: String
            if parse != "OK" { reason = String(parse.split(separator: ":").last ?? "") }
            else if !verified { reason = "SIGNATURE_BAD" }
            else if open != "OK" { reason = String(open.split(separator: ":").last ?? "") }
            else { reason = "OK" }
            #expect(reason == (try ASV.str(e, "reason")), "\(id) reason")
            // error descriptions never carry content
            do { _ = try AccountSyncEnvelope.open(env, keys: keys) } catch {
                #expect(String(describing: error).count < 64, "\(id) short, code-only error text")
            }
        }
    }

    @Test func sealCases() throws {
        let file = try ASV.load("negative.json")
        let fx = try ASFixtures(file)
        let cases = try ASV.arr(file, "sealCases")
        #expect(cases.count == 1)
        for c in cases {
            let body = try AccountSyncItemBody.parse(ASV.utf8(try ASV.str(c, "bodyText")))
            let signer = try fx.signingKey("A")
            let sender = try #require(AccountSyncIds.guidBytes(try fx.deviceId("A")))
            let keys = try fx.epochKeys(1)
            let maxBucket = Int(try ASV.int(c, "maxBucketBytes"))
            let outcome = ASV.outcome {
                _ = try AccountSyncEnvelope.seal(body, keys: keys, itemId: AccountSyncIds.newItemId(), sender: sender,
                                                 createdAtMs: 1_796_644_800_000, maxBucketBytes: maxBucket,
                                                 sign: { try AccountSyncP256.sign(signer, $0) })
            }
            let expected = try ASV.str(c, "expect")
            let caseId = try ASV.str(c, "id")
            #expect(outcome == expected, "\(caseId)")
        }
    }

    @Test func rosterCases() throws {
        let file = try ASV.load("negative.json")
        let fx = try ASFixtures(file)
        let base = try ASV.arr(file, "baseRoster").map(asSignedEntry)
        #expect(base.count == 4)
        let cases = try ASV.arr(file, "rosterCases")
        #expect(cases.count == 32)
        for c in cases {
            let id = try ASV.str(c, "id")
            let entries = Array(base.prefix(Int(try ASV.int(c, "prefix")))) + (try ASV.arr(c, "append").map(asSignedEntry))
            let pin = ASV.optStr(c, "pinnedGenesis")
            let maxDevices = (c["maxDevices"] as? NSNumber)?.intValue ?? AccountSyncRosterVerifier.hardMaxDevices
            let outcome = ASV.outcome { _ = try AccountSyncRosterVerifier.verify(entries, accountId: fx.account, pinnedGenesisHash: pin, maxDevices: maxDevices) }
            #expect(outcome == (try ASV.str(c, "expect")), "\(id)")
            // apply() is atomic: a rejected entry leaves the state unchanged
            if outcome != "OK", entries.count > 1, let good = try? AccountSyncRosterVerifier.verify(Array(entries.dropLast()), accountId: fx.account,
                                                                                                     pinnedGenesisHash: pin, maxDevices: maxDevices) {
                var st = good
                if let last = entries.last { _ = try? AccountSyncRosterVerifier.apply(&st, last, pinnedGenesisHash: pin, maxDevices: maxDevices) }
                #expect(st == good, "\(id) state unchanged after a rejected entry")
            }
        }
    }

    private static func joinOutcome(_ c: [String: Any]) throws -> String {
        let req = AccountSyncSignedJoin(body: try ASV.hex(c, "body"), sig: try ASV.hex(c, "sig"))
        do { return "OK deviceId=" + (try req.verify()).deviceId } catch { return ASV.reason(error) }
    }

    @Test func joinCases() throws {
        let file = try ASV.load("negative.json")
        let cases = try ASV.arr(file, "joinCases")
        #expect(cases.count == 9)
        for c in cases {
            let outcome = try Self.joinOutcome(c)
            let expected = try ASV.str(c, "expect")
            let caseId = try ASV.str(c, "id")
            #expect(outcome == expected, "\(caseId)")
        }
    }

    @Test func parserProbes() throws {
        let file = try ASV.load("negative.json")
        let cases = try ASV.arr(file, "parserProbes")
        #expect(cases.count == 10)
        for c in cases {
            let id = try ASV.str(c, "id")
            let csharpExpected = try ASV.str(c, "expect")
            let expected = Self.stricterThanCSharp[id] ?? csharpExpected
            #expect(try Self.joinOutcome(c) == expected, "\(id)")
        }
        // never more lenient: every probe C# rejects is rejected here too
        for c in cases {
            let csharp = try ASV.str(c, "expect")
            if !csharp.hasPrefix("OK") {
                let outcome = try Self.joinOutcome(c)
                let caseId = try ASV.str(c, "id")
                #expect(!outcome.hasPrefix("OK"), "\(caseId)")
            }
        }
    }

    @Test func wrapCases() throws {
        let file = try ASV.load("negative.json")
        let fx = try ASFixtures(file)
        let cases = try ASV.arr(file, "wrapCases")
        #expect(cases.count == 10)
        for c in cases {
            let id = try ASV.str(c, "id")
            let e = try ASV.obj(c, "expect")
            let wrap = AccountSyncKeyWrap(body: try ASV.hex(c, "body"), sig: try ASV.hex(c, "sig"))
            var body: AccountSyncKeyWrapBody?
            let parse: String
            do { body = try wrap.parse(); parse = "OK" } catch { parse = ASV.reason(error) }
            #expect(parse == (try ASV.str(e, "parse")), "\(id) parse")
            #expect(wrap.verifyFrom(try fx.dikPub(try ASV.str(c, "verifyWith"))) == (try ASV.bool(e, "verifySignature")), "\(id) verify")
            var open = "SKIPPED"
            if let b = body {
                let info = AccountSyncKeyWrap.info(account: fx.account, to: try fx.deviceId(try ASV.str(c, "infoTo")), epoch: UInt32(try ASV.int(c, "infoEpoch")))
                let recipient = try fx.agreementKey(try ASV.str(c, "openWith"))
                open = ASV.outcome { _ = try AccountSyncHPKE.clipFox.open(enc: b.enc, recipient: recipient, info: info, aad: [], ct: b.ct) }
            }
            #expect(open == (try ASV.str(e, "open")), "\(id) open")
        }
    }

    @Test func recoveryCases() throws {
        let file = try ASV.load("negative.json")
        let cases = try ASV.arr(file, "recoveryCases")
        #expect(cases.count == 3)
        for c in cases {
            let outcome = ASV.outcome {
                _ = try AccountSyncRecoveryBox.open(recoveryKey: try ASV.hex(c, "recoveryKey"), accountId: try ASV.str(c, "account"), box: try ASV.hex(c, "box"))
            }
            let expected = try ASV.str(c, "expect")
            let caseId = try ASV.str(c, "id")
            #expect(outcome == expected, "\(caseId)")
        }
    }

    private static func checkEngine(_ c: [String: Any], _ fx: ASFixtures, _ rosterSource: [[String: Any]]) throws {
        let id = try ASV.str(c, "id")
        let got = try asRunEngineCase(c, fixtures: fx, rosterSource: rosterSource)
        let want = try asExpectedEngine(c)
        #expect(got.resumed == want.resumed, "\(id) resumed")
        #expect(got.status == want.status, "\(id) status")
        #expect(got.received == want.received, "\(id) received")
        #expect(got.drops == want.drops, "\(id) drops \(got.drops)")
        #expect(got.tamper == want.tamper, "\(id) tamper \(got.tamper)")
        #expect(got.keysReceived == want.keysReceived, "\(id) keys \(got.keysReceived)")
        #expect(got.clipsInStore == want.clipsInStore, "\(id) clips")
    }

    @Test func engineCases() throws {
        let file = try ASV.load("negative.json")
        let fx = try ASFixtures(file)
        let rosterSource = try ASV.arr(file, "baseRoster")
        let cases = try ASV.arr(file, "engineCases")
        #expect(cases.count == 24)
        for c in cases { try Self.checkEngine(c, fx, rosterSource) }
    }

    @Test func rotationEngineCases() throws {
        let file = try ASV.load("rotation.json")
        let fx = try ASFixtures(file)
        let cases = try ASV.arr(file, "engine")
        #expect(cases.count == 2)
        for c in cases { try Self.checkEngine(c, fx, try ASV.arr(file, "entries")) }
    }
}
