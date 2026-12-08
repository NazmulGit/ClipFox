// CF-SM1 vector tests: docs/sync-vectors/relay-layout.json (folder relay names, containers, and the exact files written).
// Runs against a fresh directory under NSTemporaryDirectory(); no real cloud folder, no network.
import Foundation
import CryptoKit
import Testing
@testable import ClipFoxCore

@Suite struct AccountSyncRelayLayoutTests {

    @Test func containers() throws {
        let file = try ASV.load("relay-layout.json")
        let list = try ASV.arr(file, "containers")
        #expect(list.count == 7)
        for c in list {
            let magic = try ASV.str(c, "magic")
            let parts = try ((c["parts"] as? [String]) ?? []).map { try ASV.hex($0) }
            let encoded = try ASV.hex(c, "encoded")
            #expect(AccountSyncFolderContainer.encode(magic, parts) == encoded, "\(magic) encode")
            #expect(AccountSyncFolderContainer.decode(encoded, magic, maxPartBytes: 1 << 20) == parts, "\(magic) decode")
        }
        let negatives = try ASV.arr(file, "containerDecodeNegatives")
        #expect(negatives.count == 6)
        for n in negatives {
            #expect(AccountSyncFolderContainer.decode(try ASV.hex(n, "data"), try ASV.str(n, "magic"),
                                                      maxPartBytes: Int(try ASV.int(n, "maxPartBytes"))) == nil)
        }
    }

    @Test func names() throws {
        let file = try ASV.load("relay-layout.json")
        let n = try ASV.obj(file, "names")
        #expect(AccountSyncFolderNames.directoryName == (try ASV.str(n, "directoryName")))
        let ri = try ASV.obj(n, "rosterInput")
        #expect(AccountSyncFolderNames.roster(seq: try ASV.int(ri, "seq"), hash: try ASV.str(ri, "hash")) == (try ASV.str(n, "roster")))
        let ii = try ASV.obj(n, "itemInput")
        let itemId = try #require(AccountSyncIds.guidBytes(try ASV.str(ii, "itemId")))
        #expect(AccountSyncFolderNames.item(seq: try ASV.int(ii, "seq"), itemId: itemId, expiresUnixSeconds: try ASV.int(ii, "expiresUnixSeconds"))
                == (try ASV.str(n, "item")))
        #expect(AccountSyncFolderNames.delete(itemId: itemId) == (try ASV.str(n, "delete")))
        #expect(AccountSyncFolderNames.deny("00000000-0000-4000-8000-00000000000D") == (try ASV.str(n, "deny")))
        #expect(AccountSyncFolderNames.temp("00000000-0000-4000-8000-00000000000A").hasPrefix(try ASV.str(n, "tempPrefix")))

        // generated names match the published patterns
        let p = try ASV.obj(n, "patterns")
        func matches(_ pattern: String, _ s: String) throws -> Bool {
            let rx = try NSRegularExpression(pattern: pattern)
            return rx.firstMatch(in: s, range: NSRange(location: 0, length: (s as NSString).length)) != nil
        }
        #expect(try matches(try ASV.str(p, "rosterFile"), try ASV.str(n, "roster")))
        #expect(try matches(try ASV.str(p, "itemFile"), try ASV.str(n, "item")))
        #expect(try matches(try ASV.str(p, "deleteFile"), try ASV.str(n, "delete")))
        #expect(try matches(try ASV.str(p, "denyFile"), try ASV.str(n, "deny")))
        #expect(try matches(try ASV.str(p, "wrapFile"), AccountSyncFolderNames.wrap(to: "00000000-0000-4000-8000-00000000000B", epoch: 1)))
        #expect(try matches(try ASV.str(p, "deviceDir"), AccountSyncIds.newDeviceId()))
        #expect(try matches(try ASV.str(p, "accountId"), AccountSyncIds.newAccountId()))

        for k in try ASV.arr(file, "isKnownName") {
            let dir = try ASV.str(k, "dir")
            let name = try ASV.str(k, "name")
            let known = try ASV.bool(k, "known")
            #expect(AccountSyncFolderNames.isKnownName(dir: dir, name: name) == known, "\(dir)/\(name)")
        }
        for d in try ASV.arr(file, "isDeviceId") {
            #expect(AccountSyncFolderNames.isDeviceId(try ASV.str(d, "value")) == (try ASV.bool(d, "valid")))
        }
        let base = URL(fileURLWithPath: NSTemporaryDirectory(), isDirectory: true).appendingPathComponent("resolve-root-check", isDirectory: true)
        for r in try ASV.arr(file, "resolveRoot") {
            let chosen = ((r["chosen"] as? [String]) ?? []).reduce(base) { $0.appendingPathComponent($1, isDirectory: true) }
            let want = ((r["root"] as? [String]) ?? []).reduce(base) { $0.appendingPathComponent($1, isDirectory: true) }
            #expect(AccountSyncFolderNames.resolveRoot(chosen).standardizedFileURL.path == want.standardizedFileURL.path)
        }
    }

    /// Relative paths of every regular file under `dir`, '/' separators, ordinal (byte) order.
    static func listFiles(_ dir: URL) -> [String] {
        guard let e = FileManager.default.enumerator(atPath: dir.path) else { return [] }
        var out: [String] = []
        while let rel = e.nextObject() as? String {
            let full = dir.appendingPathComponent(rel)
            if let t = (try? FileManager.default.attributesOfItem(atPath: full.path))?[.type] as? FileAttributeType, t == .typeRegular {
                out.append(rel)
            }
        }
        return out.sorted { Array($0.utf8).lexicographicallyPrecedes(Array($1.utf8)) }
    }

    @Test func stepsProduceTheExpectedFiles() throws {
        let file = try ASV.load("relay-layout.json")
        let fx = try ASFixtures(file)
        let input = try ASV.obj(file, "inputs")
        let tmp = try ASV.tempDir("relay-layout")
        defer { try? FileManager.default.removeItem(at: tmp) }
        let chosen = tmp.appendingPathComponent("Synthetic Cloud Folder", isDirectory: true)
        try FileManager.default.createDirectory(at: chosen, withIntermediateDirectories: false)
        let expires = ASV.clock.addingTimeInterval(30 * 86_400)
        #expect(Int64(expires.timeIntervalSince1970) == (try ASV.int(file, "expiresAtUnixSeconds")))
        let idA = try fx.deviceId("A"), idB = try fx.deviceId("B"), idD = try fx.deviceId("D")

        // account.cfa with the fixed id
        let a = AccountSyncFolderRelay(chosenFolder: chosen, now: { ASV.clock })
        #expect(a.root.standardizedFileURL.path == chosen.appendingPathComponent("ClipFox Account Sync").standardizedFileURL.path)
        try a.createAccount(fx.account)
        // A: register, genesis, add B
        try a.registerDevice(idA)
        try a.appendRoster(try asSignedEntry(try ASV.obj(input, "genesis")))
        try a.appendRoster(try asSignedEntry(try ASV.obj(input, "addB")))
        // A: two items, delete own second item
        let envA1 = try ASV.hex(input, "envA1"), envA2 = try ASV.hex(input, "envA2"), envB1 = try ASV.hex(input, "envB1")
        func idOf(_ env: [UInt8]) throws -> [UInt8] { try AccountSyncEnvelope.parseHeader(env).itemId }
        #expect(try a.putItem(envA1, itemId: try idOf(envA1), dedupeTag: "", expiresAt: expires, replace: false).stored)
        #expect(try a.putItem(envA2, itemId: try idOf(envA2), dedupeTag: "", expiresAt: expires, replace: false).stored)
        try a.deleteItem(try idOf(envA2))
        // A: wrap to B
        let wAB = try ASV.obj(input, "wrapAB")
        try a.putWrap(to: idB, AccountSyncKeyWrap(body: try ASV.hex(wAB, "body"), sig: try ASV.hex(wAB, "sig")))
        // B: register, item
        let b = AccountSyncFolderRelay(chosenFolder: chosen, now: { ASV.clock })
        #expect(try b.ensureAccount(create: false) == fx.account)
        try b.registerDevice(idB)
        #expect(try b.putItem(envB1, itemId: try idOf(envB1), dedupeTag: "", expiresAt: expires, replace: false).stored)
        // A: delete B's item → a delete request in A's own folder
        try a.deleteItem(try idOf(envB1))
        // D: join request
        let d = AccountSyncFolderRelay(chosenFolder: chosen, now: { ASV.clock })
        try d.registerDevice(idD)
        let jd = try ASV.obj(input, "joinD")
        try d.postJoinRequest(AccountSyncSignedJoin(body: try ASV.hex(jd, "body"), sig: try ASV.hex(jd, "sig")))
        #expect(try a.pendingJoins().count == 1)
        // A: deny D
        try a.denyJoin(idD)
        #expect(try a.pendingJoins().isEmpty)
        // A: recovery record
        let rw = try ASV.obj(input, "recoveryWrap")
        try a.putRecovery(AccountSyncRecoveryRecord(box: try ASV.hex(input, "recoveryBox"),
                                                    wraps: [AccountSyncKeyWrap(body: try ASV.hex(rw, "body"), sig: try ASV.hex(rw, "sig"))]))

        // list and compare
        let got = Self.listFiles(chosen)
        let want = try ASV.arr(file, "expectedFiles")
        #expect(got.count == want.count, "files: \(got)")
        for (g, w) in zip(got, want) {
            let path = try ASV.str(w, "path")
            if path.contains("{rand32}") {
                let rx = "^" + NSRegularExpression.escapedPattern(for: path).replacingOccurrences(of: "\\{rand32\\}", with: "[0-9a-f]{32}") + "$"
                #expect(g.range(of: rx, options: .regularExpression) != nil, "\(g) ~ \(path)")
            } else {
                #expect(g == path)
            }
            let data = Array(try Data(contentsOf: chosen.appendingPathComponent(g)))
            #expect(Int64(data.count) == (try ASV.int(w, "size")), "\(g) size")
            #expect(Array(data.prefix(4)) == ASV.utf8(try ASV.str(w, "magic")), "\(g) magic")
            #expect(ASBytes.hex(ASBytes.sha256(data)) == (try ASV.str(w, "sha256")), "\(g) sha256")
        }
        // nothing a reader would not accept, and no temp file left behind
        #expect(!got.contains { $0.contains("/.tmp-") })

        // reading back: B sees A's item; the recovery record round-trips; the denied device cannot post again
        let page = try b.items(cursor: nil)
        #expect(page.items.contains { $0.envelope == envA1 })
        #expect(try a.recovery()?.box == (try ASV.hex(input, "recoveryBox")))
        #expect(ASV.outcome { try d.postJoinRequest(AccountSyncSignedJoin(body: try ASV.hex(jd, "body"), sig: try ASV.hex(jd, "sig"))) }
                == "RelayException:JOIN_DENIED")
    }
}
