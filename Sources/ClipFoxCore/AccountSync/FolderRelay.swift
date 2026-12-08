// FolderRelay.swift — the folder relay (spec §11): an AccountSyncTransport whose "relay" is a folder the user picked and
// that the user's own sync app already syncs (iCloud Drive, Google Drive, OneDrive, Dropbox) or a LAN / NAS share.
// No server, no sign-up, no credentials and NO network code: only files under "<chosen>/ClipFox Account Sync".
//
//   ClipFox Account Sync/
//     account.cfa                                        CFAC [ASCII account id]          create-exclusive, first device wins
//     roster/<seq:D10>-<hash:64>.cfre                    CFRE [body, sig, coSig or empty] create-exclusive, immutable
//     devices/<DEVICE-ID>/                               written ONLY by that device
//       items/<seq:D10>-<itemId:N>-<expires:D11>.cfit    raw CFIT envelope
//       wraps/<TO-ID>-<epoch:D10>-<rand32>.cfkw          CFKW [body, sig]
//       deletes/<itemId:N>.cfdl                          CFDL []
//       denies/<DEVICE-ID>.cfdn                          CFDN []
//       join.cfjr                                        CFJR [body, sig]
//       recovery.cfrr                                    CFRR [i64 BE roster seq, box, (wrapBody, wrapSig)*]
//       head.cfhd                                        CFHD [i64 BE own last item seq]
//     (any dir)/.tmp-<DEVICE-ID>-<guid N>                in-flight temp file
//
// Writes: temp file in the same directory (O_CREAT|O_EXCL, 0600), fsync, then link() (create-exclusive) or rename()
// (overwrite). Reads: O_NOFOLLOW, regular files only, size cap, a file that grows while read is "not ready".
// Names never carry content (no device name, app name, clip text or content hash). Not thread-safe: one thread.

import Foundation
#if canImport(Darwin)
import Darwin
#endif

public enum AccountSyncFolderLimits {
    public static let maxFilesPerDeviceDir = 6_000
    public static let maxDeviceDirs = 64
    public static let maxRosterFiles = 4_096
    public static let pageSize = 500
    public static let maxPageBytes = 64 << 20
    public static let maxWrapsPerDevice = 512
    public static let maxWrapsRead = 1_024
    public static let maxRecoveryWraps = 512
    public static let maxRecoveryBoxBytes = 16 * 1024
    public static let maxDeleteRequests = 1_000
    public static let overhead = 1_024
    public static let partialRetryRounds = 3
    public static let expiryGrace: TimeInterval = 24 * 3600
    public static let defaultMaxItems = 2_000
    public static let hardMaxItems = 5_000
    public static let maxAccountBytes: Int64 = 250 << 20
    public static let hardMaxRetentionDays = 90
    public static let maxPendingJoins = 3
    public static let pendingJoinTTL: TimeInterval = 15 * 60
    public static let maxSeq: Int64 = 9_999_999_999

    static let maxRosterFileBytes = AccountSyncSignedEntry.maxBodyBytes + 2 * 128 + overhead
    static let maxWrapFileBytes = AccountSyncKeyWrap.maxBodyBytes + 128 + overhead
    static let maxJoinFileBytes = AccountSyncSignedJoin.maxBodyBytes + 128 + overhead
    static let maxRecoveryFileBytes = maxRecoveryBoxBytes + maxRecoveryWraps * (AccountSyncKeyWrap.maxBodyBytes + 128 + 8) + overhead
}

// MARK: - Names (spec §11.1)

public enum AccountSyncFolderNames {
    public static let directoryName = "ClipFox Account Sync"
    /// The .dmsync folder-sync directories (`ClipFox Sync`): the relay never nests inside them.
    public static let folderSyncNames: Set<String> = ["ClipFox Sync", "DittoMac Sync"]
    public static let accountFile = "account.cfa"
    public static let rosterDir = "roster"
    public static let devicesDir = "devices"
    public static let itemsDir = "items", wrapsDir = "wraps", deletesDir = "deletes", deniesDir = "denies"
    public static let joinFile = "join.cfjr", recoveryFile = "recovery.cfrr", headFile = "head.cfhd"
    public static let tempPrefix = ".tmp-"

    static func digits(_ v: Int64, _ width: Int) -> String {
        let s = String(v)
        return s.count >= width ? s : String(repeating: "0", count: width - s.count) + s
    }

    public static func roster(seq: Int64, hash: String) -> String { digits(seq, 10) + "-" + hash + ".cfre" }
    public static func item(seq: Int64, itemId: [UInt8], expiresUnixSeconds: Int64) -> String {
        digits(seq, 10) + "-" + ASBytes.hex(itemId) + "-" + digits(expiresUnixSeconds, 11) + ".cfit"
    }
    public static func wrap(to deviceId: String, epoch: UInt32) -> String {
        deviceId + "-" + digits(Int64(epoch), 10) + "-" + ASBytes.hex(ASBytes.random(16)) + ".cfkw"
    }
    public static func delete(itemId: [UInt8]) -> String { ASBytes.hex(itemId) + ".cfdl" }
    public static func deny(_ deviceId: String) -> String { deviceId + ".cfdn" }
    public static func temp(_ deviceId: String) -> String { tempPrefix + deviceId + "-" + ASBytes.hex(ASBytes.random(16)) }

    public static func isDeviceId(_ s: String?) -> Bool { s.map(AccountSyncIds.isCanonicalDeviceId) ?? false }

    private static func isDigits(_ u: ArraySlice<UInt8>) -> Bool { u.allSatisfy { $0 >= 48 && $0 <= 57 } }
    private static func isLowerHex(_ u: ArraySlice<UInt8>) -> Bool { u.allSatisfy { ($0 >= 48 && $0 <= 57) || ($0 >= 97 && $0 <= 102) } }

    /// `^([0-9]{10})-([0-9a-f]{64})\.cfre$` → (seq, hash).
    public static func parseRoster(_ name: String) -> (seq: Int64, hash: String)? {
        let u = Array(name.utf8)
        guard u.count == 10 + 1 + 64 + 5, isDigits(u[0..<10]), u[10] == 45, isLowerHex(u[11..<75]), Array(u[75...]) == Array(".cfre".utf8),
              let seq = Int64(String(decoding: u[0..<10], as: UTF8.self)) else { return nil }
        return (seq, String(decoding: u[11..<75], as: UTF8.self))
    }

    /// `^([0-9]{10})-([0-9a-f]{32})-([0-9]{11})\.cfit$` → (seq, itemId, expires).
    public static func parseItem(_ name: String) -> (seq: Int64, itemId: [UInt8], expires: Int64)? {
        let u = Array(name.utf8)
        guard u.count == 10 + 1 + 32 + 1 + 11 + 5, isDigits(u[0..<10]), u[10] == 45, isLowerHex(u[11..<43]), u[43] == 45,
              isDigits(u[44..<55]), Array(u[55...]) == Array(".cfit".utf8),
              let seq = Int64(String(decoding: u[0..<10], as: UTF8.self)),
              let id = ASBytes.fromHex(String(decoding: u[11..<43], as: UTF8.self)),
              let exp = Int64(String(decoding: u[44..<55], as: UTF8.self)) else { return nil }
        return (seq, id, exp)
    }

    /// `^(GUID-UPPER)-([0-9]{10})-([0-9a-f]{32})\.cfkw$` → (to, epoch).
    public static func parseWrap(_ name: String) -> (to: String, epoch: Int64)? {
        let u = Array(name.utf8)
        guard u.count == 36 + 1 + 10 + 1 + 32 + 5, u[36] == 45, isDigits(u[37..<47]), u[47] == 45, isLowerHex(u[48..<80]),
              Array(u[80...]) == Array(".cfkw".utf8) else { return nil }
        let to = String(decoding: u[0..<36], as: UTF8.self)
        guard isDeviceId(to), let epoch = Int64(String(decoding: u[37..<47], as: UTF8.self)) else { return nil }
        return (to, epoch)
    }

    /// `^([0-9a-f]{32})\.cfdl$` → itemId.
    public static func parseDelete(_ name: String) -> [UInt8]? {
        let u = Array(name.utf8)
        guard u.count == 37, isLowerHex(u[0..<32]), Array(u[32...]) == Array(".cfdl".utf8) else { return nil }
        return ASBytes.fromHex(String(decoding: u[0..<32], as: UTF8.self))
    }

    /// `^(GUID-UPPER)\.cfdn$` → device id.
    public static func parseDeny(_ name: String) -> String? {
        let u = Array(name.utf8)
        guard u.count == 41, Array(u[36...]) == Array(".cfdn".utf8) else { return nil }
        let id = String(decoding: u[0..<36], as: UTF8.self)
        return isDeviceId(id) ? id : nil
    }

    public static func isAccountId(_ s: String) -> Bool { AccountSyncIds.isAccountId(s) }

    /// Every name a reader accepts (layout and leak checks).
    public static func isKnownName(dir: String, name: String) -> Bool {
        if dir.isEmpty { return name == accountFile }
        if dir == rosterDir { return parseRoster(name) != nil }
        if dir.hasSuffix("/" + itemsDir) { return parseItem(name) != nil }
        if dir.hasSuffix("/" + wrapsDir) { return parseWrap(name) != nil }
        if dir.hasSuffix("/" + deletesDir) { return parseDelete(name) != nil }
        if dir.hasSuffix("/" + deniesDir) { return parseDeny(name) != nil }
        if dir.hasPrefix(devicesDir + "/") { return name == joinFile || name == recoveryFile || name == headFile }
        return false
    }

    /// The relay root for a picked folder (spec §11.1). Pure path logic.
    public static func resolveRoot(_ chosen: URL) -> URL {
        let c = chosen.standardizedFileURL
        let name = c.lastPathComponent
        if name == directoryName { return c }
        if folderSyncNames.contains(name) {
            let parent = c.deletingLastPathComponent()
            if parent.path != c.path { return parent.appendingPathComponent(directoryName, isDirectory: true) }
        }
        return c.appendingPathComponent(directoryName, isDirectory: true)
    }
}

// MARK: - Container (spec §11.2)

public enum AccountSyncFolderContainer {
    public static let version: UInt8 = 1
    public static let maxParts = 1 + 1 + 2 * 512

    public static func encode(_ magic: String, _ parts: [[UInt8]]) -> [UInt8]? {
        let m = Array(magic.utf8)
        guard m.count == 4, parts.count <= maxParts else { return nil }
        var out = m
        out.append(version)
        out.append(UInt8(min(parts.count, 255)))
        for p in parts {
            guard p.count <= Int(UInt32.max) else { return nil }
            out += ASBytes.be32(UInt32(p.count))
            out += p
        }
        return out
    }

    /// The parts, or nil when the bytes are not a complete container of this kind.
    public static func decode(_ data: [UInt8], _ magic: String, maxPartBytes: Int) -> [[UInt8]]? {
        let m = Array(magic.utf8)
        guard data.count >= 6, m.count == 4, Array(data[0..<4]) == m, data[4] == version else { return nil }
        var parts: [[UInt8]] = []
        var o = 6
        while o < data.count {
            guard parts.count < maxParts, data.count - o >= 4 else { return nil }
            let n = Int(ASBytes.readBE32(data, o))
            guard n <= maxPartBytes, n <= data.count - o - 4 else { return nil }
            parts.append(Array(data[(o + 4)..<(o + 4 + n)]))
            o += 4 + n
        }
        let declared = Int(data[5])
        if declared < 255 && parts.count != declared { return nil }
        return parts
    }
}

// MARK: - File I/O (spec §11.3, §11.4)

enum AccountSyncFolderIO {
    enum Kind { case missing, file, directory, link, other }

    static func kind(_ url: URL) -> Kind {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),     // lstat: links are not followed
              let t = attrs[.type] as? FileAttributeType else { return .missing }
        switch t {
        case .typeRegular: return .file
        case .typeDirectory: return .directory
        case .typeSymbolicLink: return .link
        default: return .other
        }
    }

    static func size(_ url: URL) -> Int64 {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path), let n = attrs[.size] as? NSNumber else { return -1 }
        return n.int64Value
    }

    /// Direct entries of `dir` (names), at most `cap`; nothing for a missing directory, a link or an access error.
    static func list(_ dir: URL, cap: Int) -> (names: [String], capped: Bool) {
        guard kind(dir) == .directory, let names = try? FileManager.default.contentsOfDirectory(atPath: dir.path) else { return ([], false) }
        let sorted = names.sorted()
        return (Array(sorted.prefix(cap)), sorted.count > cap)
    }

    /// At most `cap` bytes of a regular file (O_NOFOLLOW). nil for links, non-regular files, over-cap files, read errors, or a
    /// file that grew during the read (not ready).
    static func readCapped(_ url: URL, cap: Int) -> [UInt8]? {
        let fd = open(url.path, O_RDONLY | O_NOFOLLOW | O_CLOEXEC)
        guard fd >= 0 else { return nil }
        defer { close(fd) }
        var st = stat()
        guard fstat(fd, &st) == 0, (st.st_mode & S_IFMT) == S_IFREG, st.st_size >= 0, Int64(st.st_size) <= Int64(cap) else { return nil }
        let want = Int(st.st_size) + 1                     // one extra byte detects growth
        var buf = [UInt8](repeating: 0, count: want)
        var got = 0
        while got < want {
            let n = buf.withUnsafeMutableBytes { p -> Int in
                guard let base = p.baseAddress else { return -1 }
                return Darwin.read(fd, base + got, want - got)
            }
            if n < 0 { if errno == EINTR { continue }; return nil }
            if n == 0 { break }
            got += n
        }
        guard got < want else { return nil }
        return Array(buf[0..<got])
    }

    /// Creates `dir` (0700) when missing; refuses a link or a file in its place.
    static func ensureDir(_ dir: URL) throws {
        switch kind(dir) {
        case .directory: return
        case .link: throw AccountSyncRelayError("FOLDER_IS_LINK")
        case .file, .other: throw AccountSyncRelayError("FOLDER_BLOCKED_BY_FILE")
        case .missing:
            do {
                try FileManager.default.createDirectory(atPath: dir.path, withIntermediateDirectories: false,
                                                        attributes: [.posixPermissions: NSNumber(value: 0o700)])
            } catch {
                if kind(dir) != .directory { throw AccountSyncRelayError("FOLDER_WRITE_FAILED") }
            }
        }
    }

    private static func writeAll(_ fd: Int32, _ data: [UInt8]) -> Bool {
        var off = 0
        while off < data.count {
            let n = data.withUnsafeBytes { p -> Int in
                guard let base = p.baseAddress else { return -1 }
                return Darwin.write(fd, base + off, data.count - off)
            }
            if n < 0 { if errno == EINTR { continue }; return false }
            if n == 0 { return false }
            off += n
        }
        return true
    }

    /// Temp file in the same directory, flushed, then renamed. With `overwrite == false` the final step is create-exclusive
    /// (link(2), or an existence check + rename(2) where the file system has no hard links): false when the name exists.
    @discardableResult
    static func atomicWrite(_ dir: URL, _ name: String, _ data: [UInt8], writer: String, overwrite: Bool,
                            beforeRename: ((URL) -> Void)? = nil) throws -> Bool {
        try ensureDir(dir)
        let dest = dir.appendingPathComponent(name)
        let tmp = dir.appendingPathComponent(AccountSyncFolderNames.temp(writer))
        let fd = open(tmp.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw AccountSyncRelayError("FOLDER_WRITE_FAILED") }
        let ok = writeAll(fd, data) && fsync(fd) == 0
        close(fd)
        guard ok else { unlink(tmp.path); throw AccountSyncRelayError("FOLDER_WRITE_FAILED") }
        beforeRename?(tmp)
        if overwrite {
            guard rename(tmp.path, dest.path) == 0 else { unlink(tmp.path); throw AccountSyncRelayError("FOLDER_WRITE_FAILED") }
            return true
        }
        if link(tmp.path, dest.path) == 0 { unlink(tmp.path); return true }
        let e = errno
        if e == EEXIST || kind(dest) != .missing { unlink(tmp.path); return false }
        // no hard links on this file system (some network / cloud mounts): check, then rename
        guard rename(tmp.path, dest.path) == 0 else { unlink(tmp.path); throw AccountSyncRelayError("FOLDER_WRITE_FAILED") }
        return true
    }

    /// Deletes a regular file (never a link or a directory).
    @discardableResult
    static func tryDelete(_ url: URL) -> Bool {
        guard kind(url) == .file else { return false }
        return unlink(url.path) == 0
    }
}

// MARK: - Folder relay transport

public final class AccountSyncFolderRelay: AccountSyncTransport {
    public let chosenFolder: URL
    public let root: URL
    public private(set) var accountId: String?
    public private(set) var deviceId: String?
    public private(set) var counters: [String: Int] = [:]
    public var maxItems: Int { didSet { maxItems = min(max(maxItems, 1), AccountSyncFolderLimits.hardMaxItems) } }
    public var maxAccountBytes: Int64 { didSet { maxAccountBytes = min(max(maxAccountBytes, 1_024), AccountSyncFolderLimits.maxAccountBytes) } }
    /// Test hook: runs between "temp written and flushed" and "rename".
    var beforeRenameHook: ((URL) -> Void)?

    private let now: () -> Date
    private var counted: Set<String> = []
    private var notReady: [String: Int] = [:]
    private var ownTags: [String: [UInt8]] = [:]
    private var firstSeen: [String: Int64] = [:]
    private var view: AccountSyncRosterState?
    private var ownSeq: Int64 = 0

    public var joinExpiryByTransport: Bool { true }

    /// `chosenFolder` = the folder the user picked (it must exist). Nothing is created until the first write.
    public init(chosenFolder: URL, now: @escaping () -> Date = Date.init) {
        self.chosenFolder = chosenFolder
        self.root = AccountSyncFolderNames.resolveRoot(chosenFolder)
        self.now = now
        self.maxItems = AccountSyncFolderLimits.defaultMaxItems
        self.maxAccountBytes = AccountSyncFolderLimits.maxAccountBytes
    }

    private var rosterURL: URL { root.appendingPathComponent(AccountSyncFolderNames.rosterDir, isDirectory: true) }
    private var devicesURL: URL { root.appendingPathComponent(AccountSyncFolderNames.devicesDir, isDirectory: true) }
    private func deviceURL(_ id: String) -> URL { devicesURL.appendingPathComponent(id, isDirectory: true) }
    private func ownURL() throws -> URL {
        guard let d = deviceId else { throw AccountSyncRelayError("SESSION_UNBOUND") }
        return deviceURL(d)
    }

    private func count(_ code: String, key: String? = nil) {
        if let key, !counted.insert(code + "|" + key).inserted { return }
        counters[code, default: 0] += 1
    }

    // MARK: account

    public func ensureAccount(create: Bool) throws -> String {
        if let a = accountId { return a }
        guard AccountSyncFolderIO.kind(chosenFolder.standardizedFileURL) == .directory else { throw AccountSyncRelayError("FOLDER_MISSING") }
        let path = root.appendingPathComponent(AccountSyncFolderNames.accountFile)
        if let existing = readAccount(path) { accountId = existing; return existing }
        if AccountSyncFolderIO.kind(path) != .missing { throw AccountSyncRelayError("ACCOUNT_FILE_NOT_READY") }
        guard create else { throw AccountSyncRelayError("NO_ACCOUNT_IN_FOLDER") }
        return try createAccount(AccountSyncIds.newAccountId())
    }

    /// Writes account.cfa with a given id (create-exclusive; the vector test pins the id). Returns the winner's id.
    @discardableResult
    func createAccount(_ id: String) throws -> String {
        guard AccountSyncIds.isAccountId(id), let data = AccountSyncFolderContainer.encode("CFAC", [Array(id.utf8)]) else {
            throw AccountSyncRelayError("ACCOUNT_BAD")
        }
        try AccountSyncFolderIO.ensureDir(root)
        try AccountSyncFolderIO.atomicWrite(root, AccountSyncFolderNames.accountFile, data, writer: "ACCOUNT", overwrite: false)
        guard let a = readAccount(root.appendingPathComponent(AccountSyncFolderNames.accountFile)) else {
            throw AccountSyncRelayError("ACCOUNT_FILE_NOT_READY")
        }
        accountId = a
        return a
    }

    private func readAccount(_ url: URL) -> String? {
        guard AccountSyncFolderIO.kind(url) == .file, let data = AccountSyncFolderIO.readCapped(url, cap: 256),
              let parts = AccountSyncFolderContainer.decode(data, "CFAC", maxPartBytes: 64), parts.count == 1 else { return nil }
        let id = String(decoding: parts[0], as: UTF8.self)
        return AccountSyncIds.isAccountId(id) ? id : nil
    }

    private func requireAccount() throws -> String {
        if let a = accountId { return a }
        guard let a = readAccount(root.appendingPathComponent(AccountSyncFolderNames.accountFile)) else { throw AccountSyncRelayError("SESSION_INVALID") }
        accountId = a
        return a
    }

    public func registerDevice(_ deviceId: String) throws {
        _ = try requireAccount()
        guard AccountSyncFolderNames.isDeviceId(deviceId) else { throw AccountSyncRelayError("DEVICE_ID_BAD") }
        if let d = self.deviceId, d != deviceId { throw AccountSyncRelayError("SESSION_BOUND_TO_OTHER_DEVICE") }
        self.deviceId = deviceId
        cleanOwnTemps()
    }

    // MARK: scans

    private func deviceDirs() -> [(id: String, url: URL)] {
        let (names, capped) = AccountSyncFolderIO.list(devicesURL, cap: 2 * AccountSyncFolderLimits.maxFilesPerDeviceDir)
        if capped { count("SCAN_CAP_DEVICES") }
        var dirs: [(id: String, url: URL)] = []
        for n in names {
            let u = deviceURL(n)
            guard AccountSyncFolderNames.isDeviceId(n), AccountSyncFolderIO.kind(u) == .directory else {
                if !n.hasPrefix(".") { count("NAME_REJECTED", key: "devices/" + n) }
                continue
            }
            dirs.append((n, u))
        }
        dirs.sort { $0.id < $1.id }
        if dirs.count > AccountSyncFolderLimits.maxDeviceDirs {
            count("SCAN_CAP_DEVICES")
            dirs = Array(dirs.prefix(AccountSyncFolderLimits.maxDeviceDirs))
        }
        return dirs
    }

    /// Regular files of `dir` whose names `parse` accepts; others are skipped and counted.
    private func files<T>(_ dir: URL, _ where_: String, _ parse: (String) -> T?) -> [(url: URL, name: String, m: T)] {
        let (names, capped) = AccountSyncFolderIO.list(dir, cap: 2 * AccountSyncFolderLimits.maxFilesPerDeviceDir)
        if capped { count("SCAN_CAP_DIR", key: where_) }
        var out: [(url: URL, name: String, m: T)] = []
        for n in names {
            if n.hasPrefix(".") { continue }
            let u = dir.appendingPathComponent(n)
            switch AccountSyncFolderIO.kind(u) {
            case .file: break
            case .link: count("LINK_IGNORED", key: where_ + "/" + n); continue
            default: count("NOT_A_FILE", key: where_ + "/" + n); continue
            }
            guard let m = parse(n) else { count("NAME_REJECTED", key: where_ + "/" + n); continue }
            out.append((u, n, m))
        }
        return out
    }

    private func cleanOwnTemps() {
        guard let d = deviceId else { return }
        let prefix = AccountSyncFolderNames.tempPrefix + d + "-"
        let own = deviceURL(d)
        var dirs = [root, rosterURL, own]
        for sub in [AccountSyncFolderNames.itemsDir, AccountSyncFolderNames.wrapsDir, AccountSyncFolderNames.deletesDir, AccountSyncFolderNames.deniesDir] {
            dirs.append(own.appendingPathComponent(sub, isDirectory: true))
        }
        var cleaned = 0
        for dir in dirs {
            for n in AccountSyncFolderIO.list(dir, cap: 2 * AccountSyncFolderLimits.maxFilesPerDeviceDir).names where n.hasPrefix(prefix) {
                if AccountSyncFolderIO.tryDelete(dir.appendingPathComponent(n)) { cleaned += 1 }
            }
        }
        if cleaned > 0 { counters["OWN_TEMP_CLEANED", default: 0] += cleaned }
    }

    // MARK: roster (spec §11.4)

    public func roster() throws -> [AccountSyncSignedEntry] {
        _ = try requireAccount()
        return try loadChain()
    }

    private func loadChain() throws -> [AccountSyncSignedEntry] {
        let account = try requireAccount()
        var fs = files(rosterURL, AccountSyncFolderNames.rosterDir, AccountSyncFolderNames.parseRoster)
        if fs.count > AccountSyncFolderLimits.maxRosterFiles {
            count("SCAN_CAP_ROSTER")
            fs = Array(fs.sorted { $0.name < $1.name }.prefix(AccountSyncFolderLimits.maxRosterFiles))
        }
        var bySeq: [Int64: [(se: AccountSyncSignedEntry, e: AccountSyncRosterEntry)]] = [:]
        for f in fs {
            guard let data = AccountSyncFolderIO.readCapped(f.url, cap: AccountSyncFolderLimits.maxRosterFileBytes),
                  let parts = AccountSyncFolderContainer.decode(data, "CFRE", maxPartBytes: AccountSyncSignedEntry.maxBodyBytes),
                  parts.count == 2 || parts.count == 3 else { count("ROSTER_FILE_UNREADABLE", key: f.name); continue }
            let se = AccountSyncSignedEntry(body: parts[0], sig: parts[1], coSig: parts.count == 3 && !parts[2].isEmpty ? parts[2] : nil)
            guard se.hash == f.m.hash else { count("ROSTER_NAME_HASH_MISMATCH", key: f.name); continue }
            guard let e = try? se.parse(), e.seq == f.m.seq, e.account == account else { count("ROSTER_ENTRY_INVALID", key: f.name); continue }
            bySeq[f.m.seq, default: []].append((se, e))
        }
        var chain: [AccountSyncSignedEntry] = []
        var st = AccountSyncRosterState(accountId: account)
        var prev = AccountSyncProtocol.genesisPrevHash
        var seq: Int64 = 1
        while let cands = bySeq[seq] {
            var linked: [AccountSyncSignedEntry] = []
            for c in cands {
                if c.e.prevHash == prev { linked.append(c.se) } else { count("ROSTER_ENTRY_ORPHAN", key: c.se.hash) }
            }
            var valid: [AccountSyncSignedEntry] = []
            for c in linked {
                var trial = st
                do { try AccountSyncRosterVerifier.apply(&trial, c); valid.append(c) } catch { count("ROSTER_ENTRY_INVALID", key: c.hash) }
            }
            if valid.count > 1 {
                count("ROSTER_FORK", key: String(seq))
                view = nil
                throw AccountSyncRelayError("ROSTER_FORK")       // the relay never picks a branch
            }
            guard let v = valid.first else { break }
            try AccountSyncRosterVerifier.apply(&st, v)
            chain.append(v)
            prev = v.hash
            seq += 1
        }
        view = chain.isEmpty ? nil : st
        // once this device is in the roster its join request has done its job: delete it (own file)
        if let d = deviceId, view?.devices[d] != nil {
            AccountSyncFolderIO.tryDelete(deviceURL(d).appendingPathComponent(AccountSyncFolderNames.joinFile))
        }
        return chain
    }

    private func refreshViewSafe() {
        do { _ = try loadChain() } catch { }
    }

    public func appendRoster(_ entry: AccountSyncSignedEntry) throws {
        let account = try requireAccount()
        guard !entry.body.isEmpty, entry.body.count <= AccountSyncSignedEntry.maxBodyBytes else { throw AccountSyncRelayError("ENTRY_TOO_LARGE") }
        guard let parsed = try? entry.parse() else { throw AccountSyncRelayError("ENTRY_BAD") }
        let chain = try loadChain()
        let head = chain.last?.hash ?? AccountSyncProtocol.genesisPrevHash
        guard parsed.prevHash == head, parsed.seq == Int64(chain.count + 1), parsed.account == account else {
            throw AccountSyncRelayError("ROSTER_CONFLICT")
        }
        guard (try? AccountSyncRosterVerifier.verify(chain + [entry], accountId: account)) != nil else { throw AccountSyncRelayError("ENTRY_BAD") }
        guard let data = AccountSyncFolderContainer.encode("CFRE", [entry.body, entry.sig, entry.coSig ?? []]) else {
            throw AccountSyncRelayError("ENTRY_TOO_LARGE")
        }
        try AccountSyncFolderIO.ensureDir(root)
        // create-exclusive: the name holds the entry hash, so an existing file with this name IS this entry (idempotent)
        try AccountSyncFolderIO.atomicWrite(rosterURL, AccountSyncFolderNames.roster(seq: parsed.seq, hash: entry.hash), data,
                                            writer: deviceId ?? "UNBOUND", overwrite: false, beforeRename: beforeRenameHook)
        _ = try loadChain()
    }

    // MARK: join requests

    private func isDenied(_ id: String) -> Bool {
        guard let v = view else { return false }
        for d in v.devices.values where d.isActive {
            let f = deviceURL(d.id).appendingPathComponent(AccountSyncFolderNames.deniesDir, isDirectory: true)
                .appendingPathComponent(AccountSyncFolderNames.deny(id))
            if AccountSyncFolderIO.kind(f) == .file && AccountSyncFolderIO.size(f) > 0 { return true }
        }
        return false
    }

    private func firstSeenMs(_ key: String) -> Int64 {
        let t = Int64((now().timeIntervalSince1970 * 1000).rounded(.down))
        if let s = firstSeen[key] { return s }
        firstSeen[key] = t
        firstSeen = firstSeen.filter { t - $0.value <= 86_400_000 }
        return t
    }

    private func pendingInternal() -> [(seen: Int64, id: String, req: AccountSyncSignedJoin)] {
        var list: [(seen: Int64, id: String, req: AccountSyncSignedJoin)] = []
        let t = Int64((now().timeIntervalSince1970 * 1000).rounded(.down))
        for (id, url) in deviceDirs() {
            if view?.devices[id] != nil { continue }
            let f = url.appendingPathComponent(AccountSyncFolderNames.joinFile)
            switch AccountSyncFolderIO.kind(f) {
            case .missing: continue
            case .file: break
            default: count("LINK_IGNORED", key: id + "/join"); continue
            }
            guard let data = AccountSyncFolderIO.readCapped(f, cap: AccountSyncFolderLimits.maxJoinFileBytes),
                  let parts = AccountSyncFolderContainer.decode(data, "CFJR", maxPartBytes: AccountSyncSignedJoin.maxBodyBytes),
                  parts.count == 2 else { count("JOIN_FILE_UNREADABLE", key: id); continue }
            let req = AccountSyncSignedJoin(body: parts[0], sig: parts[1])
            guard let j = try? req.verify(), j.deviceId == id, j.account == accountId else { count("JOIN_FILE_INVALID", key: id); continue }
            if isDenied(id) { continue }
            let seen = firstSeenMs(id + ":" + String(ASBytes.hex(ASBytes.sha256(parts[0])).prefix(16)))
            if Double(t - seen) >= AccountSyncFolderLimits.pendingJoinTTL * 1000 { count("JOIN_EXPIRED", key: id); continue }
            list.append((seen, id, req))
        }
        list.sort { $0.seen != $1.seen ? $0.seen < $1.seen : $0.id < $1.id }
        if list.count > AccountSyncFolderLimits.maxPendingJoins {
            count("PENDING_OVER_CAP")
            list = Array(list.prefix(AccountSyncFolderLimits.maxPendingJoins))
        }
        return list
    }

    public func postJoinRequest(_ request: AccountSyncSignedJoin) throws {
        let account = try requireAccount()
        let own = try ownURL()
        guard let j = try? request.verify(), j.account == account, j.deviceId == deviceId else { throw AccountSyncRelayError("JOIN_BAD") }
        refreshViewSafe()
        if view?.devices[j.deviceId] != nil { throw AccountSyncRelayError("ALREADY_IN_ROSTER") }
        if isDenied(j.deviceId) { throw AccountSyncRelayError("JOIN_DENIED") }
        if pendingInternal().filter({ $0.id != j.deviceId }).count >= AccountSyncFolderLimits.maxPendingJoins {
            throw AccountSyncRelayError("PENDING_LIMIT")
        }
        guard let data = AccountSyncFolderContainer.encode("CFJR", [request.body, request.sig]) else { throw AccountSyncRelayError("JOIN_BAD") }
        try AccountSyncFolderIO.ensureDir(devicesURL)
        try AccountSyncFolderIO.atomicWrite(own, AccountSyncFolderNames.joinFile, data, writer: j.deviceId, overwrite: true, beforeRename: beforeRenameHook)
    }

    public func pendingJoins() throws -> [AccountSyncSignedJoin] {
        _ = try requireAccount()
        _ = try ownURL()
        refreshViewSafe()
        return pendingInternal().map { $0.req }
    }

    public func denyJoin(_ id: String) throws {
        _ = try requireAccount()
        let own = try ownURL()
        guard AccountSyncFolderNames.isDeviceId(id), let data = AccountSyncFolderContainer.encode("CFDN", []) else {
            throw AccountSyncRelayError("DEVICE_ID_BAD")
        }
        try AccountSyncFolderIO.ensureDir(devicesURL)
        try AccountSyncFolderIO.ensureDir(own)
        try AccountSyncFolderIO.atomicWrite(own.appendingPathComponent(AccountSyncFolderNames.deniesDir, isDirectory: true),
                                            AccountSyncFolderNames.deny(id), data, writer: deviceId ?? "", overwrite: true)
    }

    /// No-op: a device cannot delete another device's join file; the approved device deletes its own once it is in the roster.
    public func removeJoin(_ deviceId: String) throws { _ = try requireAccount(); _ = try ownURL() }

    // MARK: key wraps

    public func putWrap(to toId: String, _ w: AccountSyncKeyWrap) throws {
        _ = try requireAccount()
        let own = try ownURL()
        guard !w.body.isEmpty, w.body.count <= AccountSyncKeyWrap.maxBodyBytes else { throw AccountSyncRelayError("WRAP_TOO_LARGE") }
        guard AccountSyncFolderNames.isDeviceId(toId), let b = try? w.parse(), b.to == toId else { throw AccountSyncRelayError("WRAP_BAD") }
        refreshViewSafe()
        if let d = view?.devices[toId], !d.isActive { throw AccountSyncRelayError("DEVICE_REVOKED") }
        let dir = own.appendingPathComponent(AccountSyncFolderNames.wrapsDir, isDirectory: true)
        let existing = files(dir, "own/wraps", AccountSyncFolderNames.parseWrap)
        if existing.count >= AccountSyncFolderLimits.maxWrapsPerDevice {
            // make room: wraps to devices that are no longer active first, then the lowest epochs
            let order = existing.sorted { a, b in
                let aa = view?.isActive(a.m.to) == true ? 1 : 0, ba = view?.isActive(b.m.to) == true ? 1 : 0
                return aa != ba ? aa < ba : a.m.epoch < b.m.epoch
            }
            for o in order.prefix(existing.count - AccountSyncFolderLimits.maxWrapsPerDevice + 1) { AccountSyncFolderIO.tryDelete(o.url) }
        }
        guard let data = AccountSyncFolderContainer.encode("CFKW", [w.body, w.sig]) else { throw AccountSyncRelayError("WRAP_BAD") }
        try AccountSyncFolderIO.ensureDir(devicesURL)
        try AccountSyncFolderIO.ensureDir(own)
        try AccountSyncFolderIO.atomicWrite(dir, AccountSyncFolderNames.wrap(to: toId, epoch: b.epoch), data, writer: deviceId ?? "",
                                            overwrite: false, beforeRename: beforeRenameHook)
    }

    public func wraps() throws -> [AccountSyncKeyWrap] {
        _ = try requireAccount()
        let me = try ownURL().lastPathComponent
        refreshViewSafe()
        guard let v = view else { return [] }
        var list: [AccountSyncKeyWrap] = []
        outer: for (id, url) in deviceDirs() {
            if id == me || !v.isActive(id) { continue }
            for f in files(url.appendingPathComponent(AccountSyncFolderNames.wrapsDir, isDirectory: true), id + "/wraps", AccountSyncFolderNames.parseWrap) {
                if f.m.to != me { continue }
                if list.count >= AccountSyncFolderLimits.maxWrapsRead { count("SCAN_CAP_WRAPS"); break outer }
                guard let data = AccountSyncFolderIO.readCapped(f.url, cap: AccountSyncFolderLimits.maxWrapFileBytes),
                      let parts = AccountSyncFolderContainer.decode(data, "CFKW", maxPartBytes: AccountSyncKeyWrap.maxBodyBytes),
                      parts.count == 2 else { count("WRAP_FILE_UNREADABLE", key: f.name); continue }
                list.append(AccountSyncKeyWrap(body: parts[0], sig: parts[1]))
            }
        }
        return list
    }

    public func deleteWraps(for id: String) throws {
        _ = try requireAccount()
        let own = try ownURL()
        for f in files(own.appendingPathComponent(AccountSyncFolderNames.wrapsDir, isDirectory: true), "own/wraps", AccountSyncFolderNames.parseWrap)
        where f.m.to == id { AccountSyncFolderIO.tryDelete(f.url) }
    }

    // MARK: items (spec §11.5, §11.6)

    private struct ItemFile {
        let deviceId: String
        let url: URL
        let name: String
        let seq: Int64
        let itemId: [UInt8]
        let expires: Date
        let size: Int64
    }

    private func itemsOf(_ id: String, _ url: URL) -> [ItemFile] {
        files(url.appendingPathComponent(AccountSyncFolderNames.itemsDir, isDirectory: true), id + "/items", AccountSyncFolderNames.parseItem)
            .map { ItemFile(deviceId: id, url: $0.url, name: $0.name, seq: $0.m.seq, itemId: $0.m.itemId,
                            expires: Date(timeIntervalSince1970: TimeInterval(min($0.m.expires, 253_402_300_799))),
                            size: AccountSyncFolderIO.size($0.url)) }
            .sorted { $0.seq < $1.seq }
    }

    private func inventory() -> [ItemFile] {
        var all: [ItemFile] = []
        for (id, url) in deviceDirs() where id == deviceId || view?.devices[id] != nil { all += itemsOf(id, url) }
        return all
    }

    private func nextSeq(_ own: URL) throws -> Int64 {
        var head: Int64 = 0
        let hf = own.appendingPathComponent(AccountSyncFolderNames.headFile)
        if AccountSyncFolderIO.kind(hf) == .file, let data = AccountSyncFolderIO.readCapped(hf, cap: 64),
           let parts = AccountSyncFolderContainer.decode(data, "CFHD", maxPartBytes: 8), parts.count == 1, parts[0].count == 8 {
            head = Int64(bitPattern: ASBytes.readBE64(parts[0], 0))
        }
        let maxFile = itemsOf(own.lastPathComponent, own).map { $0.seq }.max() ?? 0
        ownSeq = max(ownSeq, head, maxFile) + 1
        guard ownSeq <= AccountSyncFolderLimits.maxSeq else { throw AccountSyncRelayError("SEQ_EXHAUSTED") }
        return ownSeq
    }

    private func writeHead(_ own: URL) throws {
        guard let data = AccountSyncFolderContainer.encode("CFHD", [ASBytes.be64(UInt64(bitPattern: ownSeq))]) else { return }
        try AccountSyncFolderIO.atomicWrite(own, AccountSyncFolderNames.headFile, data, writer: own.lastPathComponent, overwrite: true)
    }

    /// Owner-side maintenance of this device's files only (spec §11.5).
    @discardableResult
    private func pruneOwn(_ t: Date) -> Int {
        guard let me = deviceId else { return 0 }
        let own = deviceURL(me)
        guard AccountSyncFolderIO.kind(own) == .directory else { return 0 }
        cleanOwnTemps()
        var mine = itemsOf(me, own)
        for i in mine where i.expires <= t {
            if AccountSyncFolderIO.tryDelete(i.url) { mine.removeAll { $0.url == i.url }; counters["PRUNED_EXPIRED", default: 0] += 1 }
        }
        if let v = view {
            var requested = Set<[UInt8]>()
            for (id, url) in deviceDirs() where id != me && v.isActive(id) {
                for f in files(url.appendingPathComponent(AccountSyncFolderNames.deletesDir, isDirectory: true), id + "/deletes",
                               AccountSyncFolderNames.parseDelete).prefix(AccountSyncFolderLimits.maxDeleteRequests) {
                    requested.insert(f.m)
                }
            }
            for i in mine where requested.contains(i.itemId) {
                if AccountSyncFolderIO.tryDelete(i.url) { mine.removeAll { $0.url == i.url }; counters["DELETE_REQUEST_HONOURED", default: 0] += 1 }
            }
            for f in files(own.appendingPathComponent(AccountSyncFolderNames.wrapsDir, isDirectory: true), "own/wraps", AccountSyncFolderNames.parseWrap) {
                if let d = v.devices[f.m.to], !d.isActive { AccountSyncFolderIO.tryDelete(f.url) }
            }
        }
        let all = inventory()
        let present = Set(all.map { $0.itemId })
        for f in files(own.appendingPathComponent(AccountSyncFolderNames.deletesDir, isDirectory: true), "own/deletes", AccountSyncFolderNames.parseDelete)
        where !present.contains(f.m) { AccountSyncFolderIO.tryDelete(f.url) }
        var itemCount = all.count
        var bytes = all.reduce(Int64(0)) { $0 + $1.size }
        var trimmed = 0
        while (itemCount > maxItems || bytes > maxAccountBytes || mine.count > AccountSyncFolderLimits.maxFilesPerDeviceDir), !mine.isEmpty {
            let oldest = mine.removeFirst()
            guard AccountSyncFolderIO.tryDelete(oldest.url) else { continue }
            itemCount -= 1
            bytes -= oldest.size
            trimmed += 1
        }
        if trimmed > 0 { counters["TRIMMED_OLDEST", default: 0] += trimmed }
        return trimmed
    }

    public func putItem(_ envelope: [UInt8], itemId: [UInt8], dedupeTag: String, expiresAt: Date, replace: Bool) throws -> AccountSyncPutResult {
        _ = try requireAccount()
        let own = try ownURL()
        guard let me = deviceId else { throw AccountSyncRelayError("SESSION_UNBOUND") }
        guard envelope.count <= AccountSyncEnvelope.maxEnvelopeBytes else { throw AccountSyncRelayError("ITEM_TOO_LARGE") }
        let t = now()
        let hardMax = t.addingTimeInterval(TimeInterval(AccountSyncFolderLimits.hardMaxRetentionDays) * 86_400)
        let exp = min(expiresAt, hardMax)
        guard exp > t else { throw AccountSyncRelayError("EXPIRES_IN_PAST") }
        guard let h = try? AccountSyncEnvelope.parseHeader(envelope), h.itemId == itemId, h.senderId == me, h.length == envelope.count else {
            throw AccountSyncRelayError("ITEM_BAD")
        }
        refreshViewSafe()
        try AccountSyncFolderIO.ensureDir(devicesURL)
        try AccountSyncFolderIO.ensureDir(own)
        var trimmed = pruneOwn(t)
        let all = inventory()
        let mineSame = all.filter { $0.deviceId == me && $0.itemId == itemId }
        if !mineSame.isEmpty && !replace { return AccountSyncPutResult(stored: false, duplicate: true, trimmedOldest: 0) }
        if !replace, !dedupeTag.isEmpty, let prior = ownTags[dedupeTag], all.contains(where: { $0.deviceId == me && $0.itemId == prior }) {
            return AccountSyncPutResult(stored: false, duplicate: true, trimmedOldest: 0)
        }
        var itemCount = all.count - mineSame.count + 1
        var bytes = all.reduce(Int64(0)) { $0 + $1.size } - mineSame.reduce(Int64(0)) { $0 + $1.size } + Int64(envelope.count)
        var older = all.filter { $0.deviceId == me && $0.itemId != itemId }.sorted { $0.seq < $1.seq }
        var ownCount = older.count + 1
        while (itemCount > maxItems || bytes > maxAccountBytes || ownCount > AccountSyncFolderLimits.maxFilesPerDeviceDir), !older.isEmpty {
            let oldest = older.removeFirst()
            guard AccountSyncFolderIO.tryDelete(oldest.url) else { continue }
            itemCount -= 1
            bytes -= oldest.size
            ownCount -= 1
            trimmed += 1
        }
        if itemCount > maxItems || bytes > maxAccountBytes {
            count("FOLDER_FULL")
            throw AccountSyncRelayError("FOLDER_FULL")
        }
        let seq = try nextSeq(own)
        let expSeconds = Int64(exp.timeIntervalSince1970.rounded(.down))
        try AccountSyncFolderIO.atomicWrite(own.appendingPathComponent(AccountSyncFolderNames.itemsDir, isDirectory: true),
                                            AccountSyncFolderNames.item(seq: seq, itemId: itemId, expiresUnixSeconds: expSeconds), envelope,
                                            writer: me, overwrite: false, beforeRename: beforeRenameHook)
        try writeHead(own)
        for old in mineSame { AccountSyncFolderIO.tryDelete(old.url) }
        if replace {
            for other in all where other.deviceId != me && other.itemId == itemId { try writeDeleteRequest(own, itemId) }
        }
        if !dedupeTag.isEmpty { ownTags[dedupeTag] = itemId }
        return AccountSyncPutResult(stored: true, duplicate: false, trimmedOldest: trimmed)
    }

    private func writeDeleteRequest(_ own: URL, _ itemId: [UInt8]) throws {
        let dir = own.appendingPathComponent(AccountSyncFolderNames.deletesDir, isDirectory: true)
        let existing = files(dir, "own/deletes", AccountSyncFolderNames.parseDelete)
        if existing.count >= AccountSyncFolderLimits.maxDeleteRequests {
            for o in existing.prefix(existing.count - AccountSyncFolderLimits.maxDeleteRequests + 1) { AccountSyncFolderIO.tryDelete(o.url) }
        }
        guard let data = AccountSyncFolderContainer.encode("CFDL", []) else { return }
        try AccountSyncFolderIO.atomicWrite(dir, AccountSyncFolderNames.delete(itemId: itemId), data, writer: own.lastPathComponent, overwrite: true)
    }

    private enum Readiness { case ok, notReady, corrupt }

    private static func validate(_ data: [UInt8]?, _ deviceId: String, _ itemId: [UInt8]) -> Readiness {
        guard let data, data.count >= AccountSyncEnvelope.headerLength else { return .notReady }
        // a header that does not parse may still be arriving (truncated); a complete wrong one shows up as a size mismatch
        let declared: Int
        if data.count >= 50, Array(data[0..<4]) == AccountSyncEnvelope.magic, data[4] == AccountSyncEnvelope.version,
           Int(data[49]) <= AccountSyncEnvelope.maxBucketIndex {
            declared = AccountSyncEnvelope.headerLength + AccountSyncEnvelope.buckets[Int(data[49])] + AccountSyncEnvelope.tagLength + AccountSyncEnvelope.sigLength
        } else {
            return .notReady
        }
        if data.count < declared { return .notReady }
        if data.count > declared { return .corrupt }
        guard let h = try? AccountSyncEnvelope.parseHeader(data) else { return .corrupt }
        if h.itemId != itemId || h.senderId != deviceId { return .corrupt }
        return .ok
    }

    static func parseCursor(_ cursor: String?) -> [String: Int64] {
        var d: [String: Int64] = [:]
        guard let c = cursor, c.hasPrefix("f1;"), c.utf8.count <= 64 * 64 else { return d }
        for part in c.dropFirst(3).split(separator: ";").prefix(AccountSyncFolderLimits.maxDeviceDirs) {
            guard let eq = part.firstIndex(of: "="), eq != part.startIndex else { continue }
            let id = String(part[part.startIndex..<eq])
            let num = part[part.index(after: eq)...]
            if AccountSyncFolderNames.isDeviceId(id), !num.isEmpty, num.utf8.allSatisfy({ $0 >= 48 && $0 <= 57 }), let seq = Int64(num) { d[id] = seq }
        }
        return d
    }

    static func formatCursor(_ d: [String: Int64]) -> String {
        "f1;" + d.keys.sorted().map { $0 + "=" + String(d[$0] ?? 0) }.joined(separator: ";")
    }

    public func items(cursor: String?) throws -> AccountSyncItemPage {
        _ = try requireAccount()
        guard let me = deviceId else { throw AccountSyncRelayError("SESSION_UNBOUND") }
        refreshViewSafe()
        var cur = Self.parseCursor(cursor)
        guard let v = view else { return AccountSyncItemPage(items: [], cursor: Self.formatCursor(cur), more: false) }
        let t = now()
        pruneOwn(t)
        var result: [AccountSyncStoredItem] = []
        var bytes = 0
        var more = false
        for (id, url) in deviceDirs() {
            if more { break }
            guard let dev = v.devices[id] else { if id != me { count("UNKNOWN_DEVICE_DIR", key: id) }; continue }
            var fs = itemsOf(id, url)
            if fs.count > AccountSyncFolderLimits.maxFilesPerDeviceDir {
                count("SCAN_CAP_ITEMS", key: id)
                fs = Array(fs.suffix(AccountSyncFolderLimits.maxFilesPerDeviceDir))
            }
            var after = cur[id] ?? 0
            if let last = fs.last, last.seq < after { after = 0; count("DEVICE_SEQ_RESET") }
            var next = after
            for f in fs {
                if f.seq <= after { continue }
                if result.count >= AccountSyncFolderLimits.pageSize || bytes > AccountSyncFolderLimits.maxPageBytes { more = true; break }
                if f.expires.addingTimeInterval(AccountSyncFolderLimits.expiryGrace) < t { count("ITEM_EXPIRED_SKIPPED", key: f.name); next = f.seq; continue }
                if !dev.isActive && !dev.keptItems.contains(f.itemId) { count("REVOKED_DEVICE_FILE_IGNORED", key: f.name); next = f.seq; continue }
                if f.size > Int64(AccountSyncEnvelope.maxEnvelopeBytes) { count("FILE_TOO_LARGE", key: f.name); next = f.seq; continue }
                let data = AccountSyncFolderIO.readCapped(f.url, cap: AccountSyncEnvelope.maxEnvelopeBytes)
                switch Self.validate(data, id, f.itemId) {
                case .notReady:
                    let tries = (notReady[f.url.path] ?? 0) + 1
                    notReady[f.url.path] = tries
                    if tries <= AccountSyncFolderLimits.partialRetryRounds { count("ITEM_NOT_READY"); break }
                    notReady[f.url.path] = nil
                    count("ITEM_CORRUPT", key: f.name)
                    next = f.seq
                    continue
                case .corrupt:
                    count("ITEM_CORRUPT", key: f.name)
                    next = f.seq
                    continue
                case .ok:
                    notReady[f.url.path] = nil
                    guard let data else { continue }
                    let hardMax = t.addingTimeInterval(TimeInterval(AccountSyncFolderLimits.hardMaxRetentionDays) * 86_400)
                    result.append(AccountSyncStoredItem(seq: f.seq, itemId: f.itemId, envelope: data, expiresAt: min(f.expires, hardMax)))
                    bytes += data.count
                    next = f.seq
                    continue
                }
                break                       // not ready: keep the cursor before it, retry next round
            }
            cur[id] = next
        }
        return AccountSyncItemPage(items: result, cursor: Self.formatCursor(cur), more: more)
    }

    public func deleteItem(_ itemId: [UInt8]) throws {
        _ = try requireAccount()
        let own = try ownURL()
        refreshViewSafe()
        for i in inventory() where i.itemId == itemId {
            if i.deviceId == deviceId {
                AccountSyncFolderIO.tryDelete(i.url)
            } else {
                try AccountSyncFolderIO.ensureDir(own)
                try writeDeleteRequest(own, itemId)
            }
        }
    }

    // MARK: recovery record

    public func putRecovery(_ r: AccountSyncRecoveryRecord) throws {
        _ = try requireAccount()
        let own = try ownURL()
        guard r.box.count <= AccountSyncFolderLimits.maxRecoveryBoxBytes, r.wraps.count <= AccountSyncFolderLimits.maxRecoveryWraps,
              r.wraps.allSatisfy({ !$0.body.isEmpty && $0.body.count <= AccountSyncKeyWrap.maxBodyBytes }) else {
            throw AccountSyncRelayError("RECOVERY_TOO_LARGE")
        }
        refreshViewSafe()
        var parts: [[UInt8]] = [ASBytes.be64(UInt64(bitPattern: view?.headSeq ?? 0)), r.box]
        for w in r.wraps { parts.append(w.body); parts.append(w.sig) }
        guard let data = AccountSyncFolderContainer.encode("CFRR", parts) else { throw AccountSyncRelayError("RECOVERY_TOO_LARGE") }
        try AccountSyncFolderIO.ensureDir(devicesURL)
        try AccountSyncFolderIO.ensureDir(own)
        try AccountSyncFolderIO.atomicWrite(own, AccountSyncFolderNames.recoveryFile, data, writer: own.lastPathComponent, overwrite: true)
    }

    public func recovery() throws -> AccountSyncRecoveryRecord? {
        _ = try requireAccount()
        refreshViewSafe()
        guard let v = view else { return nil }
        var copies: [(seq: Int64, id: String, box: [UInt8], wraps: [AccountSyncKeyWrap])] = []
        for (id, url) in deviceDirs() where v.devices[id] != nil {
            let f = url.appendingPathComponent(AccountSyncFolderNames.recoveryFile)
            switch AccountSyncFolderIO.kind(f) {
            case .missing: continue
            case .file: break
            default: count("LINK_IGNORED", key: id + "/recovery"); continue
            }
            guard let data = AccountSyncFolderIO.readCapped(f, cap: AccountSyncFolderLimits.maxRecoveryFileBytes),
                  let parts = AccountSyncFolderContainer.decode(data, "CFRR", maxPartBytes: max(AccountSyncFolderLimits.maxRecoveryBoxBytes, AccountSyncKeyWrap.maxBodyBytes)),
                  parts.count >= 2, parts[0].count == 8, parts.count % 2 == 0 else { count("RECOVERY_FILE_UNREADABLE", key: id); continue }
            var wraps: [AccountSyncKeyWrap] = []
            var i = 2
            while i + 1 < parts.count { wraps.append(AccountSyncKeyWrap(body: parts[i], sig: parts[i + 1])); i += 2 }
            copies.append((Int64(bitPattern: ASBytes.readBE64(parts[0], 0)), id, parts[1], wraps))
        }
        guard let best = copies.max(by: { $0.seq != $1.seq ? $0.seq < $1.seq : $0.id < $1.id }) else { return nil }
        var record = AccountSyncRecoveryRecord(box: best.box)
        var seen = Set<[UInt8]>()
        let others = copies.filter { $0.id != best.id }.flatMap { $0.wraps }
        for w in best.wraps + others {
            if record.wraps.count >= AccountSyncFolderLimits.maxRecoveryWraps { break }
            if seen.insert(ASBytes.sha256(w.body)).inserted { record.wraps.append(w) }
        }
        return record
    }
}
