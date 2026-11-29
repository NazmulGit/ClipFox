// Cross-platform .dmsync compatibility harness. Compiled together with the macOS SyncEngine and its dependencies
// (Sources/ClipFoxCore or Sources/DittoCore) by windows/scripts/verify-sync-compat.sh.
//
//   harness generate <out-dir>                 writes mac-snapshot.dmsync + mac-snapshot.json (the expected decode)
//   harness verify <file.dmsync> <expected.json> decodes a file (e.g. the C#-produced win-snapshot.dmsync) with the
//                                               macOS codec, compares it with the expected JSON and merges it into
//                                               an in-memory ClipStore; exit code 0 = compatible.
import Foundation

let fixturePassphrase = "Grüße-Füchse cross-platform 🦊"   // non-ASCII on purpose (NFC + UTF-8 in the KDF)
let fixtureIterations = 100_000

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data(("error: " + message + "\n").utf8))
    exit(1)
}

func deterministicBytes(_ count: Int, seed: UInt64) -> Data {
    var s = seed
    var out = Data(capacity: count)
    for _ in 0..<count {
        s = s &* 6364136223846793005 &+ 1442695040888963407
        out.append(UInt8(truncatingIfNeeded: s >> 33))
    }
    return out
}

func clip(_ formats: [SyncFormat], date: Double, lastPaste: Double, description: String, quickPaste: String = "",
          neverAutoDelete: Bool = false, stickyTop: Bool = false, stickyLast: Bool = false, group: String? = nil) -> SyncClip {
    let hash = SyncHash.contentHash(formats.map { ClipFormat(type: $0.type, data: $0.data) })
    return SyncClip(contentHash: hash, date: date, lastPasteDate: lastPaste, description: description, quickPasteText: quickPaste,
                    neverAutoDelete: neverAutoDelete, stickyTop: stickyTop, stickyLast: stickyLast, groupUID: group, formats: formats)
}

func macSnapshot() -> SyncSnapshot {
    let hello = "Hello from macOS 👋 — ünïcödé ½ “quotes” </script>"
    var longText = ""
    var s: UInt64 = 7
    let words = ["clip", "fox", "sync", "Ditto", "Mac", "Windows", "paste", "board", "history", "vault", "über", "日本語"]
    while longText.utf8.count < 60_000 {
        s = s &* 6364136223846793005 &+ 1442695040888963407
        longText += words[Int(s >> 59) % words.count] + ((s >> 20) % 7 == 0 ? "\n" : " ")
    }
    return SyncSnapshot(
        deviceID: "6F1C2B4A-8E3D-4F5A-9B7C-0D1E2F3A4B5C", deviceName: "Fixture Mac", createdAt: 1_764_000_000.25,
        groups: [SyncGroup(uid: "g11", name: "Work"), SyncGroup(uid: "g12", name: "Sub group", parentUID: "g11")],
        clips: [
            clip([SyncFormat(type: "public.utf8-plain-text", data: Data(hello.utf8)),
                  SyncFormat(type: "public.html", data: Data("<p><b>Hello</b> from macOS</p>".utf8))],
                 date: 1_763_990_000, lastPaste: 1_763_995_000.5, description: hello, quickPaste: "hi",
                 neverAutoDelete: true, stickyTop: true, group: "g12"),
            clip([SyncFormat(type: "public.png", data: deterministicBytes(700, seed: 42))],
                 date: 1_763_980_000, lastPaste: 1_763_980_000, description: "PNG Image", stickyLast: true),
            clip([SyncFormat(type: "public.utf8-plain-text", data: Data("line1\nline2\tTab\r\nend".utf8)),
                  SyncFormat(type: "public.rtf", data: Data("{\\rtf1\\ansi line1\\par line2}".utf8))],
                 date: 1_763_970_000, lastPaste: 1_763_970_100, description: "line1\nline2\tTab\r\nend", group: "g11"),
            clip([SyncFormat(type: "public.utf8-plain-text", data: Data(longText.utf8))],
                 date: 1_763_960_000, lastPaste: 1_763_960_000, description: String(longText.prefix(500))),
        ])
}

func jsonString(_ snap: SyncSnapshot) throws -> Data {
    let enc = JSONEncoder()
    enc.outputFormatting = [.prettyPrinted, .sortedKeys]
    return try enc.encode(snap)
}

func describe(_ s: SyncSnapshot) -> String {
    "device \(s.deviceID) “\(s.deviceName)”, \(s.groups.count) groups, \(s.clips.count) clips, \(s.clips.reduce(0) { $0 + $1.formats.count }) formats"
}

let args = CommandLine.arguments
guard args.count >= 2 else { fail("usage: harness generate <out-dir> | verify <file.dmsync> <expected.json>") }

switch args[1] {
case "generate":
    guard args.count == 3 else { fail("usage: harness generate <out-dir>") }
    let dir = URL(fileURLWithPath: args[2], isDirectory: true)
    try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    let snap = macSnapshot()
    let blob = try SyncCodec.seal(snap, passphrase: fixturePassphrase, iterations: fixtureIterations)
    // The expected JSON is what the macOS codec itself decodes (after validation).
    let decoded = try SyncCodec.open(blob, passphrase: fixturePassphrase)
    guard decoded == snap else { fail("macOS round trip changed the snapshot") }
    try blob.write(to: dir.appendingPathComponent("mac-snapshot.dmsync"))
    try jsonString(decoded).write(to: dir.appendingPathComponent("mac-snapshot.json"))
    print("wrote mac-snapshot.dmsync (\(blob.count) bytes) and mac-snapshot.json: \(describe(decoded))")

case "verify":
    guard args.count == 4 else { fail("usage: harness verify <file.dmsync> <expected.json>") }
    let blob = try Data(contentsOf: URL(fileURLWithPath: args[2]))
    let expected = try JSONDecoder().decode(SyncSnapshot.self, from: Data(contentsOf: URL(fileURLWithPath: args[3])))
    let snap: SyncSnapshot
    do { snap = try SyncCodec.open(blob, passphrase: fixturePassphrase) } catch { fail("macOS codec could not open \(args[2]): \(error)") }
    guard snap.deviceID == expected.deviceID, snap.deviceName == expected.deviceName, snap.createdAt == expected.createdAt else {
        fail("header fields differ: \(describe(snap)) vs \(describe(expected))")
    }
    guard snap.groups == expected.groups else { fail("groups differ: \(snap.groups) vs \(expected.groups)") }
    guard snap.clips.count == expected.clips.count else { fail("clip count differs") }
    for (a, b) in zip(snap.clips, expected.clips) where a != b { fail("clip differs: \(a.contentHash) vs \(b.contentHash)") }
    for c in snap.clips {
        let h = SyncHash.contentHash(c.formats.map { ClipFormat(type: $0.type, data: $0.data) })
        guard h == c.contentHash else { fail("contentHash mismatch for \(c.description.prefix(30)): \(h) vs \(c.contentHash)") }
    }
    // And the clips merge into a macOS ClipStore.
    let store = try ClipStore.inMemory()
    let engine = SyncEngine(store: store, stateDirectory: nil, deviceID: UUID().uuidString)
    let m = try engine.merge(snap)
    guard m.imported == snap.clips.count else { fail("merge imported \(m.imported) of \(snap.clips.count)") }
    print("OK: macOS decoded \(args[2]) — \(describe(snap)); merged \(m.imported) clips, \(m.groupsCreated) groups")

default:
    fail("unknown command \(args[1])")
}
