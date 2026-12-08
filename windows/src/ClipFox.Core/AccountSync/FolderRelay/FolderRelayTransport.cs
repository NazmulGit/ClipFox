// Folder relay (CF-I2): an ISyncTransport whose "relay" is a folder that the user's own sync app already syncs (Google Drive,
// OneDrive, Dropbox, iCloud Drive) or a LAN / NAS share. No server, no account sign-up, no credentials, NO network code: the
// transport only reads and writes files under "<chosen folder>/ClipFox Account Sync" (layout: FolderFiles.cs).
//
// What it can and cannot do (docs/kb/account-sync.md "Folder relay", threat model):
//  * It stores only what the in-memory relay stores: CFIT ciphertext envelopes, signed roster entries, signed join requests,
//    signed HPKE key wraps, the recovery record, delete / deny markers. Dedupe tags are NOT written (they stay in memory).
//  * There is no server, so nothing is enforced server-side. Every cap is enforced by this client on write, on prune and
//    again on read (a hostile peer or a stray file must not exhaust memory or disk here). A peer with write access to the
//    folder can still fill it or delete files (availability); it cannot read clips or forge roster entries.
//  * Revocation cannot drop a session or a mailbox. It rests only on the signed roster and key rotation; files of a revoked
//    device are ignored here except the "kept" item ids of its revoke entry (the engine applies the same rule again).
//  * Roster: one immutable file per (seq, hash), create-exclusive. The transport verifies the chain itself
//    (RosterVerifier). Entries that fail verification are dropped and counted. Two VALID entries at the same seq are a fork:
//    the transport never picks one; GetRosterAsync throws RelayException("ROSTER_FORK") and the engine stops (tampering).
//  * Each device writes only into devices/<its id>/. The only deletions of a file are by the device that wrote it (prune,
//    expired, over quota, honoured delete request, its own stale temp files).
//  * Ordering never depends on other devices' clocks: items are read per device by that device's sequence number, and the
//    engine cursor is a per-device map. Expiry of others' items gets a grace period (default 24 h) for clock skew; the
//    pending-join TTL is measured from when THIS device first saw the request.
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClipFox.Core.AccountSync.FolderRelay;

public sealed class FolderRelayOptions
{
    public const int HardMaxFilesPerDeviceDir = 6_000;
    public const int HardMaxDeviceDirs = 64;
    public const int HardMaxRosterFiles = 4_096;
    public const int PageSize = 500;
    public const long MaxPageBytes = 64L << 20;
    public const int MaxWrapsPerDevice = 512;
    public const int MaxRecoveryWraps = 512;
    public const int MaxRecoveryBoxBytes = 16 * 1024;
    public const int MaxDeleteRequests = 1_000;
    /// Container overhead allowance on top of the protocol body caps.
    public const int Overhead = 1_024;

    /// Items for the whole account (default 2000, hard 5000); over it, this device's oldest items go first.
    public int MaxItems { get; set; } = AccountSyncLimits.DefaultMaxItems;
    /// Total bytes of item files of the account (default and hard max 250 MiB; tests lower it).
    public long MaxAccountBytes { get; set; } = AccountSyncLimits.DefaultAccountBytes;
    /// Item files per device directory (written and read).
    public int MaxFilesPerDeviceDir { get; set; } = HardMaxFilesPerDeviceDir;
    /// Directory entries looked at per directory listing (bounds memory for a huge directory).
    public int MaxScanEntriesPerDir { get; set; } = 2 * HardMaxFilesPerDeviceDir;
    public int MaxDeviceDirs { get; set; } = HardMaxDeviceDirs;
    public int MaxRosterFiles { get; set; } = HardMaxRosterFiles;
    /// Clock-skew grace for the expiry of other devices' items.
    public TimeSpan ExpiryGrace { get; set; } = TimeSpan.FromHours(24);
    /// A file that does not parse is "not ready yet" (half-synced) for this many rounds, then counted as corrupt and skipped.
    public int PartialRetryRounds { get; set; } = 3;
    /// Optional PRIVATE local directory (never the shared folder) for this device's sequence head and first-seen times of
    /// join requests, so both survive a restart.
    public string? PrivateStateDirectory { get; set; }
    /// Test hook: runs between "temp file written and flushed" and "rename" (FR-10 kills the process here).
    internal Action<string>? BeforeRenameHook { get; set; }

    internal FolderRelayOptions Normalized() => new()
    {
        MaxItems = Math.Clamp(MaxItems, 1, AccountSyncLimits.HardMaxItems),
        MaxAccountBytes = Math.Clamp(MaxAccountBytes, 1_024, AccountSyncLimits.DefaultAccountBytes),
        MaxFilesPerDeviceDir = Math.Clamp(MaxFilesPerDeviceDir, 1, HardMaxFilesPerDeviceDir),
        MaxScanEntriesPerDir = Math.Clamp(MaxScanEntriesPerDir, 1, 2 * HardMaxFilesPerDeviceDir),
        MaxDeviceDirs = Math.Clamp(MaxDeviceDirs, 1, HardMaxDeviceDirs),
        MaxRosterFiles = Math.Clamp(MaxRosterFiles, 1, HardMaxRosterFiles),
        ExpiryGrace = ExpiryGrace < TimeSpan.Zero ? TimeSpan.Zero : ExpiryGrace > TimeSpan.FromDays(7) ? TimeSpan.FromDays(7) : ExpiryGrace,
        PartialRetryRounds = Math.Clamp(PartialRetryRounds, 0, 100),
        PrivateStateDirectory = PrivateStateDirectory,
        BeforeRenameHook = BeforeRenameHook,
    };
}

public sealed class FolderRelayTransport : ISyncTransport, ITransportInfo
{
    private static readonly long MaxRosterFileBytes = SignedRosterEntry.MaxBodyBytes + 2 * 128 + FolderRelayOptions.Overhead;
    private static readonly long MaxWrapFileBytes = KeyWrap.MaxBodyBytes + 128 + FolderRelayOptions.Overhead;
    private static readonly long MaxJoinFileBytes = SignedJoinRequest.MaxBodyBytes + 128 + FolderRelayOptions.Overhead;
    private static readonly long MaxRecoveryFileBytes = FolderRelayOptions.MaxRecoveryBoxBytes +
        FolderRelayOptions.MaxRecoveryWraps * (KeyWrap.MaxBodyBytes + 128 + 8L) + FolderRelayOptions.Overhead;
    private const string StateFileName = "folder-relay-state.json";

    private readonly object _lock = new();
    private readonly ISyncClock _clock;
    private readonly FolderRelayOptions _opt;
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _notReady = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> _ownTags = new(StringComparer.Ordinal);

    private string? _accountId;
    private string? _deviceId;
    private RosterState? _view;
    private List<SignedRosterEntry> _chain = [];
    private string? _rosterListingKey;
    private long _ownSeq;
    private PrivateState _private = new();

    private sealed class PrivateState
    {
        public long OwnHead { get; set; }
        public Dictionary<string, long> FirstSeen { get; set; } = new(StringComparer.Ordinal);
    }

    /// `chosenFolder` = the folder the user picked (it must exist). The relay root is its "ClipFox Account Sync" sub-folder,
    /// created only on the first write after "Turn on".
    public FolderRelayTransport(string chosenFolder, ISyncClock clock, FolderRelayOptions? options = null)
    {
        ChosenFolder = chosenFolder;
        Root = ResolveRoot(chosenFolder);
        _clock = clock;
        _opt = (options ?? new FolderRelayOptions()).Normalized();
    }

    public string ChosenFolder { get; }
    /// "<chosen folder>/ClipFox Account Sync" (not created by the constructor).
    public string Root { get; }
    public string? AccountId { get { lock (_lock) return _accountId; } }
    public string? BoundDeviceId { get { lock (_lock) return _deviceId; } }

    // MARK: ITransportInfo
    public bool SupportsServerSessions => false;
    public bool EnforcesQuotasServerSide => false;
    public bool JoinExpiryByTransport => true;
    public IReadOnlyDictionary<string, int> Counters { get { lock (_lock) return new Dictionary<string, int>(_counters, StringComparer.Ordinal); } }

    /// The relay root for a picked folder: the folder itself when it already is "ClipFox Account Sync"; the parent's
    /// "ClipFox Account Sync" when the user picked the .dmsync folder "ClipFox Sync" (never nest inside it); otherwise
    /// "<picked>/ClipFox Account Sync". Pure path logic.
    public static string ResolveRoot(string chosenFolder)
    {
        var trimmed = (chosenFolder ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0) trimmed = chosenFolder ?? "";
        var name = Path.GetFileName(trimmed);
        if (name == FolderNames.DirectoryName) return trimmed;
        if (name is SyncFolder.DirectoryName or SyncFolder.LegacyDirectoryName && Path.GetDirectoryName(trimmed) is { Length: > 0 } parent)
            return Path.Combine(parent, FolderNames.DirectoryName);
        return Path.Combine(trimmed, FolderNames.DirectoryName);
    }

    private string RosterPath => Path.Combine(Root, FolderNames.RosterDir);
    private string DevicesPath => Path.Combine(Root, FolderNames.DevicesDir);
    private string DevicePath(string id) => Path.Combine(DevicesPath, id);
    private string OwnPath => DevicePath(_deviceId!);
    private DateTimeOffset Now => _clock.UtcNow;

    private void Count(string code, string? key = null)
    {
        if (key is not null && !_counted.Add(code + "|" + key)) return;
        _counters[code] = _counters.GetValueOrDefault(code) + 1;
    }

    private void Bump(string code, int by)
    {
        if (by > 0) _counters[code] = _counters.GetValueOrDefault(code) + by;
    }

    // MARK: account file (used by FolderIdentityProvider)

    /// Reads the folder's account id, or creates it (random) when `create` and missing. First device wins: the account file is
    /// written create-exclusive; a device that loses the race reads the winner's id.
    public string EnsureAccount(bool create)
    {
        lock (_lock)
        {
            if (_accountId is not null) return _accountId;
            if (string.IsNullOrWhiteSpace(ChosenFolder) || !Directory.Exists(ChosenFolder)) throw new RelayException("FOLDER_MISSING");
            var path = Path.Combine(Root, FolderNames.AccountFile);
            if (ReadAccount(path) is { } existing) return _accountId = existing;
            if (File.Exists(path)) throw new RelayException("ACCOUNT_FILE_NOT_READY");
            if (!create) throw new RelayException("NO_ACCOUNT_IN_FOLDER");
            var id = "fr-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            FolderIo.EnsureDir(Root);
            FolderIo.AtomicWrite(Root, FolderNames.AccountFile, FolderContainer.Encode("CFAC", Encoding.ASCII.GetBytes(id)), "ACCOUNT", overwrite: false);
            return _accountId = ReadAccount(path) ?? throw new RelayException("ACCOUNT_FILE_NOT_READY");
        }
    }

    /// True when the chosen folder already holds an account (no write).
    public bool HasAccount() => ReadAccount(Path.Combine(Root, FolderNames.AccountFile)) is not null;

    private static string? ReadAccount(string path)
    {
        var f = new FileInfo(path);
        if (!FolderIo.IsCandidateFile(f, out f)) return null;
        var data = FolderIo.ReadCapped(f, 256);
        if (data is null || FolderContainer.Decode(data, "CFAC", 64) is not [var idBytes]) return null;
        var id = Encoding.ASCII.GetString(idBytes);
        return FolderNames.AccountId.IsMatch(id) ? id : null;
    }

    // MARK: session checks (no server: the "session" only binds this transport to the folder's account and one device)

    private void Check(AccountSession s, bool needsDevice)
    {
        var acct = _accountId ?? ReadAccount(Path.Combine(Root, FolderNames.AccountFile));
        if (acct is null || s is null || s.AccountId != acct) throw new RelayException("SESSION_INVALID");
        _accountId = acct;
        if (needsDevice && _deviceId is null) throw new RelayException("SESSION_UNBOUND");
    }

    public Task RegisterDeviceAsync(AccountSession s, string deviceId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: false);
            if (!FolderNames.IsDeviceId(deviceId)) throw new RelayException("DEVICE_ID_BAD");
            if (_deviceId is not null && _deviceId != deviceId) throw new RelayException("SESSION_BOUND_TO_OTHER_DEVICE");
            _deviceId = deviceId;
            LoadPrivate();
            CleanOwnTemps();
        }
        return Task.CompletedTask;
    }

    // MARK: private local state

    private string? PrivatePath => _opt.PrivateStateDirectory is { Length: > 0 } d ? Path.Combine(d, StateFileName) : null;

    private void LoadPrivate()
    {
        if (PrivatePath is not { } p) return;
        try
        {
            if (File.Exists(p) && new FileInfo(p).Length < 4 << 20)
                _private = JsonSerializer.Deserialize<PrivateState>(File.ReadAllBytes(p)) ?? new PrivateState();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { _private = new PrivateState(); }
        _private.FirstSeen ??= new Dictionary<string, long>(StringComparer.Ordinal);
        _ownSeq = Math.Max(_ownSeq, _private.OwnHead);
    }

    private void SavePrivate()
    {
        if (PrivatePath is not { } p) return;
        try
        {
            var dir = Path.GetDirectoryName(p)!;
            if (!Directory.Exists(dir)) ClipStore.CreatePrivateDirectory(dir);
            var tmp = p + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(_private));
            ClipStore.RestrictToUser(tmp, false);
            File.Move(tmp, p, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Count("PRIVATE_STATE_SAVE_FAILED"); }
    }

    // MARK: directory scans

    private IEnumerable<(string Id, string Path)> DeviceDirs()
    {
        var list = FolderIo.List(DevicesPath, _opt.MaxScanEntriesPerDir, out var capped);
        if (capped) Count("SCAN_CAP_DEVICES");
        var dirs = new List<(string, string)>();
        foreach (var e in list)
        {
            if (e is not DirectoryInfo d || FolderIo.IsLink(d) || !FolderNames.IsDeviceId(d.Name))
            {
                if (!e.Name.StartsWith('.')) Count("NAME_REJECTED", "devices/" + e.Name);
                continue;
            }
            dirs.Add((d.Name, d.FullName));
        }
        dirs.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        if (dirs.Count > _opt.MaxDeviceDirs) { Count("SCAN_CAP_DEVICES"); dirs.RemoveRange(_opt.MaxDeviceDirs, dirs.Count - _opt.MaxDeviceDirs); }
        return dirs;
    }

    /// Candidate files of one directory matching `pattern` (names that don't match, temp files, links and directories are skipped).
    private List<(FileInfo File, System.Text.RegularExpressions.Match M)> Files(string dir, System.Text.RegularExpressions.Regex pattern, string where)
    {
        var output = new List<(FileInfo, System.Text.RegularExpressions.Match)>();
        var list = FolderIo.List(dir, _opt.MaxScanEntriesPerDir, out var capped);
        if (capped) Count("SCAN_CAP_DIR", where);
        foreach (var e in list)
        {
            if (e.Name.StartsWith('.')) continue;   // temp / hidden: ignored
            if (!FolderIo.IsCandidateFile(e, out var f)) { Count(FolderIo.IsLink(e) ? "LINK_IGNORED" : "NOT_A_FILE", where + "/" + e.Name); continue; }
            var m = pattern.Match(f.Name);
            if (!m.Success) { Count("NAME_REJECTED", where + "/" + f.Name); continue; }
            if (!FolderIo.IsInside(Root, f.FullName)) { Count("OUTSIDE_ROOT", where + "/" + f.Name); continue; }
            output.Add((f, m));
        }
        return output;
    }

    private void CleanOwnTemps()
    {
        if (_deviceId is null) return;
        var prefix = FolderNames.TempPrefix + _deviceId + "-";
        var dirs = new List<string> { Root, RosterPath, OwnPath };
        dirs.AddRange(new[] { FolderNames.ItemsDir, FolderNames.WrapsDir, FolderNames.DeletesDir, FolderNames.DeniesDir }.Select(d => Path.Combine(OwnPath, d)));
        var cleaned = 0;
        foreach (var dir in dirs)
            foreach (var e in FolderIo.List(dir, _opt.MaxScanEntriesPerDir, out _))
                if (e is FileInfo f && f.Name.StartsWith(prefix, StringComparison.Ordinal) && FolderIo.TryDelete(f.FullName)) cleaned++;
        Bump("OWN_TEMP_CLEANED", cleaned);
    }

    // MARK: roster

    public Task<IReadOnlyList<SignedRosterEntry>> GetRosterAsync(AccountSession s, long afterSeq, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: false);
            var chain = LoadChain();
            return Task.FromResult<IReadOnlyList<SignedRosterEntry>>(chain.Skip((int)Math.Clamp(afterSeq, 0, chain.Count)).ToList());
        }
    }

    /// The verified chain. Invalid candidates are dropped and counted; two valid candidates at one seq throw ROSTER_FORK.
    private List<SignedRosterEntry> LoadChain()
    {
        var files = Files(RosterPath, FolderNames.RosterFile, FolderNames.RosterDir);
        if (files.Count > _opt.MaxRosterFiles) { Count("SCAN_CAP_ROSTER"); files = files.OrderBy(f => f.File.Name, StringComparer.Ordinal).Take(_opt.MaxRosterFiles).ToList(); }
        var key = string.Join("|", files.Select(f => f.File.Name + ":" + f.File.Length).Order(StringComparer.Ordinal));
        if (key == _rosterListingKey && _view is not null) return _chain;

        var bySeq = new SortedDictionary<long, List<(SignedRosterEntry Se, RosterEntry E)>>();
        foreach (var (f, m) in files)
        {
            var seq = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var hash = m.Groups[2].Value;
            if (f.Length > MaxRosterFileBytes) { Count("FILE_TOO_LARGE", f.Name); continue; }
            var data = FolderIo.ReadCapped(f, MaxRosterFileBytes);
            var parts = data is null ? null : FolderContainer.Decode(data, "CFRE", SignedRosterEntry.MaxBodyBytes);
            if (parts is null || parts.Count is < 2 or > 3) { Count("ROSTER_FILE_UNREADABLE", f.Name); continue; }
            var se = new SignedRosterEntry(parts[0], parts[1], parts.Count == 3 && parts[2].Length > 0 ? parts[2] : null);
            if (se.Hash != hash) { Count("ROSTER_NAME_HASH_MISMATCH", f.Name); continue; }
            RosterEntry e;
            try { e = se.Parse(); }
            catch (RosterException) { Count("ROSTER_ENTRY_INVALID", f.Name); continue; }
            if (e.Seq != seq || e.AccountId != _accountId) { Count("ROSTER_ENTRY_INVALID", f.Name); continue; }
            if (!bySeq.TryGetValue(seq, out var l)) bySeq[seq] = l = [];
            l.Add((se, e));
        }

        var chain = new List<SignedRosterEntry>();
        var st = new RosterState { AccountId = _accountId! };
        var prev = SignedRosterEntry.GenesisPrevHash;
        for (long seq = 1; bySeq.TryGetValue(seq, out var cands); seq++)
        {
            var linked = new List<SignedRosterEntry>();
            foreach (var (se, e) in cands)
                if (e.PrevHash == prev) linked.Add(se);
                else Count("ROSTER_ENTRY_ORPHAN", se.Hash);
            var valid = new List<SignedRosterEntry>();
            if (linked.Count == 1)
            {
                // RosterVerifier.Apply checks everything before it changes the state, so a failed Apply leaves `st` intact
                try { RosterVerifier.Apply(st, linked[0]); valid.Add(linked[0]); }
                catch (RosterException) { Count("ROSTER_ENTRY_INVALID", linked[0].Hash); }
            }
            else
            {
                foreach (var c in linked)
                {
                    try { RosterVerifier.Verify([.. chain, c], _accountId!); valid.Add(c); }
                    catch (RosterException) { Count("ROSTER_ENTRY_INVALID", c.Hash); }
                }
                if (valid.Count > 1)
                {
                    Count("ROSTER_FORK", seq.ToString(CultureInfo.InvariantCulture));
                    _view = null;
                    _rosterListingKey = null;
                    throw new RelayException("ROSTER_FORK");
                }
                if (valid.Count == 1) RosterVerifier.Apply(st, valid[0]);
            }
            if (valid.Count == 0) break;
            chain.Add(valid[0]);
            prev = valid[0].Hash;
        }
        _chain = chain;
        _view = chain.Count > 0 ? st : null;
        _rosterListingKey = key;
        // once this device is in the roster its join request has done its job: delete it (own file)
        if (_deviceId is not null && _view?.Devices.ContainsKey(_deviceId) == true) FolderIo.TryDelete(Path.Combine(OwnPath, FolderNames.JoinFile));
        return chain;
    }

    /// Refreshes the verified view; a fork leaves the view empty (callers then act as if there were no roster).
    private void RefreshViewSafe()
    {
        try { LoadChain(); }
        catch (RelayException e) when (e.Code == "ROSTER_FORK") { }
    }

    public Task AppendRosterAsync(AccountSession s, SignedRosterEntry e, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: false);
            if (e.Body is null || e.Body.Length > SignedRosterEntry.MaxBodyBytes || e.Sig is null) throw new RelayException("ENTRY_TOO_LARGE");
            RosterEntry parsed;
            try { parsed = e.Parse(); } catch (RosterException) { throw new RelayException("ENTRY_BAD"); }
            _rosterListingKey = null;                     // re-scan right before writing (narrows the race window)
            var chain = LoadChain();
            var head = chain.Count == 0 ? SignedRosterEntry.GenesisPrevHash : chain[^1].Hash;
            if (parsed.PrevHash != head || parsed.Seq != chain.Count + 1 || parsed.AccountId != _accountId) throw new RelayException("ROSTER_CONFLICT");
            try { RosterVerifier.Verify([.. chain, e], _accountId!); }
            catch (RosterException) { throw new RelayException("ENTRY_BAD"); }
            FolderIo.EnsureDir(Root);
            // create-exclusive: the name holds the entry hash, so an existing file with this name IS this entry (idempotent)
            FolderIo.AtomicWrite(RosterPath, FolderNames.Roster(parsed.Seq, e.Hash), FolderContainer.Encode("CFRE", e.Body, e.Sig, e.CoSig ?? []),
                _deviceId ?? "UNBOUND", overwrite: false, _opt.BeforeRenameHook);
            _rosterListingKey = null;
            LoadChain();
        }
        return Task.CompletedTask;
    }

    // MARK: join requests

    private bool IsDenied(string deviceId)
    {
        if (_view is null) return false;
        foreach (var d in _view.Devices.Values.Where(d => d.IsActive))
        {
            var f = new FileInfo(Path.Combine(DevicePath(d.Id), FolderNames.DeniesDir, FolderNames.Deny(deviceId)));
            if (FolderIo.IsCandidateFile(f, out f) && f.Length > 0) return true;
        }
        return false;
    }

    private long FirstSeen(string key)
    {
        var now = Now.ToUnixTimeMilliseconds();
        if (_private.FirstSeen.TryGetValue(key, out var t)) return t;
        _private.FirstSeen[key] = now;
        // forget entries older than a day (bounded)
        foreach (var k in _private.FirstSeen.Where(kv => now - kv.Value > 86_400_000).Select(kv => kv.Key).ToList()) _private.FirstSeen.Remove(k);
        SavePrivate();
        return now;
    }

    private List<(long FirstSeen, string DeviceId, SignedJoinRequest Req)> PendingInternal()
    {
        var list = new List<(long, string, SignedJoinRequest)>();
        var now = Now.ToUnixTimeMilliseconds();
        foreach (var (id, path) in DeviceDirs())
        {
            if (_view?.Devices.ContainsKey(id) == true) continue;
            var f = new FileInfo(Path.Combine(path, FolderNames.JoinFile));
            if (!f.Exists) continue;
            if (!FolderIo.IsCandidateFile(f, out f)) { Count("LINK_IGNORED", id + "/join"); continue; }
            var data = FolderIo.ReadCapped(f, MaxJoinFileBytes);
            if (data is null || FolderContainer.Decode(data, "CFJR", SignedJoinRequest.MaxBodyBytes) is not [var body, var sig]) { Count("JOIN_FILE_UNREADABLE", id); continue; }
            var req = new SignedJoinRequest(body, sig);
            JoinRequest j;
            try { j = req.Verify(); }
            catch (RosterException) { Count("JOIN_FILE_INVALID", id); continue; }
            if (j.DeviceId != id || j.AccountId != _accountId) { Count("JOIN_FILE_INVALID", id); continue; }
            if (IsDenied(id)) continue;
            var seen = FirstSeen(id + ":" + Convert.ToHexStringLower(SHA256.HashData(body))[..16]);
            if (now - seen >= (long)AccountSyncLimits.PendingJoinTtl.TotalMilliseconds) { Count("JOIN_EXPIRED", id); continue; }
            list.Add((seen, id, req));
        }
        list.Sort((a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item2, b.Item2));
        if (list.Count > AccountSyncLimits.MaxPendingJoins)
        {
            Count("PENDING_OVER_CAP");
            list.RemoveRange(AccountSyncLimits.MaxPendingJoins, list.Count - AccountSyncLimits.MaxPendingJoins);
        }
        return list;
    }

    public Task PostJoinRequestAsync(AccountSession s, SignedJoinRequest r, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            JoinRequest jr;
            try { jr = r.Verify(); } catch (RosterException) { throw new RelayException("JOIN_BAD"); }
            if (jr.AccountId != _accountId || jr.DeviceId != _deviceId) throw new RelayException("JOIN_BAD");
            RefreshViewSafe();
            if (_view?.Devices.ContainsKey(jr.DeviceId) == true) throw new RelayException("ALREADY_IN_ROSTER");
            if (IsDenied(jr.DeviceId)) throw new RelayException("JOIN_DENIED");
            if (PendingInternal().Count(p => p.DeviceId != jr.DeviceId) >= AccountSyncLimits.MaxPendingJoins) throw new RelayException("PENDING_LIMIT");
            FolderIo.EnsureDir(DevicesPath);
            FolderIo.AtomicWrite(OwnPath, FolderNames.JoinFile, FolderContainer.Encode("CFJR", r.Body, r.Sig), _deviceId!, overwrite: true, _opt.BeforeRenameHook);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SignedJoinRequest>> PendingJoinsAsync(AccountSession s, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            RefreshViewSafe();
            return Task.FromResult<IReadOnlyList<SignedJoinRequest>>(PendingInternal().Select(p => p.Req).ToList());
        }
    }

    public Task DenyJoinAsync(AccountSession s, string deviceId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            if (!FolderNames.IsDeviceId(deviceId)) throw new RelayException("DEVICE_ID_BAD");
            FolderIo.EnsureDir(DevicesPath);
            FolderIo.EnsureDir(OwnPath);
            FolderIo.AtomicWrite(Path.Combine(OwnPath, FolderNames.DeniesDir), FolderNames.Deny(deviceId), FolderContainer.Encode("CFDN"), _deviceId!, overwrite: true);
        }
        return Task.CompletedTask;
    }

    /// No-op: the folder cannot delete another device's join file. The approved device deletes its own once it is in the roster,
    /// and requests of roster devices are never listed as pending.
    public Task RemoveJoinAsync(AccountSession s, string deviceId, CancellationToken ct = default)
    {
        lock (_lock) Check(s, needsDevice: true);
        return Task.CompletedTask;
    }

    // MARK: key wraps

    public Task PutWrapAsync(AccountSession s, string toDeviceId, KeyWrap w, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            if (w.Body is null || w.Body.Length > KeyWrap.MaxBodyBytes || w.Sig is null) throw new RelayException("WRAP_TOO_LARGE");
            if (!FolderNames.IsDeviceId(toDeviceId)) throw new RelayException("WRAP_BAD");
            KeyWrapBody b;
            try { b = w.Parse(); } catch (RosterException) { throw new RelayException("WRAP_BAD"); }
            if (b.ToDeviceId != toDeviceId) throw new RelayException("WRAP_BAD");
            RefreshViewSafe();
            if (_view?.Devices.TryGetValue(toDeviceId, out var d) == true && !d.IsActive) throw new RelayException("DEVICE_REVOKED");
            var dir = Path.Combine(OwnPath, FolderNames.WrapsDir);
            var own = Files(dir, FolderNames.WrapFile, "own/wraps");
            if (own.Count >= FolderRelayOptions.MaxWrapsPerDevice)
            {
                // make room: wraps to devices that are no longer active first, then the lowest epochs
                var order = own.OrderBy(o => _view?.IsActive(o.M.Groups[1].Value) == true ? 1 : 0).ThenBy(o => o.M.Groups[2].Value, StringComparer.Ordinal).ToList();
                foreach (var o in order.Take(own.Count - FolderRelayOptions.MaxWrapsPerDevice + 1)) FolderIo.TryDelete(o.File.FullName);
            }
            FolderIo.EnsureDir(DevicesPath);
            FolderIo.EnsureDir(OwnPath);
            FolderIo.AtomicWrite(dir, FolderNames.Wrap(toDeviceId, b.Epoch), FolderContainer.Encode("CFKW", w.Body, w.Sig), _deviceId!, overwrite: false, _opt.BeforeRenameHook);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<KeyWrap>> GetWrapsAsync(AccountSession s, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            RefreshViewSafe();
            var list = new List<KeyWrap>();
            if (_view is null) return Task.FromResult<IReadOnlyList<KeyWrap>>(list);
            foreach (var (id, path) in DeviceDirs())
            {
                if (id == _deviceId || !_view.IsActive(id)) continue;
                foreach (var (f, m) in Files(Path.Combine(path, FolderNames.WrapsDir), FolderNames.WrapFile, id + "/wraps"))
                {
                    if (m.Groups[1].Value != _deviceId) continue;
                    if (list.Count >= 1_024) { Count("SCAN_CAP_WRAPS"); break; }
                    var data = FolderIo.ReadCapped(f, MaxWrapFileBytes);
                    if (data is null || FolderContainer.Decode(data, "CFKW", KeyWrap.MaxBodyBytes) is not [var body, var sig]) { Count("WRAP_FILE_UNREADABLE", f.Name); continue; }
                    list.Add(new KeyWrap(body, sig));
                }
            }
            return Task.FromResult<IReadOnlyList<KeyWrap>>(list);
        }
    }

    public Task DeleteWrapsForAsync(AccountSession s, string deviceId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            foreach (var (f, m) in Files(Path.Combine(OwnPath, FolderNames.WrapsDir), FolderNames.WrapFile, "own/wraps"))
                if (m.Groups[1].Value == deviceId) FolderIo.TryDelete(f.FullName);
        }
        return Task.CompletedTask;
    }

    // MARK: items

    private sealed record ItemFile(string DeviceId, FileInfo File, long Seq, Guid ItemId, DateTimeOffset Expires)
    {
        public long Size => File.Length;
    }

    private List<ItemFile> ItemsOf(string deviceId, string path)
    {
        var list = new List<ItemFile>();
        foreach (var (f, m) in Files(Path.Combine(path, FolderNames.ItemsDir), FolderNames.ItemFile, deviceId + "/items"))
        {
            var seq = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var id = Guid.ParseExact(m.Groups[2].Value, "N");
            var exp = long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            list.Add(new ItemFile(deviceId, f, seq, id, DateTimeOffset.FromUnixTimeSeconds(Math.Min(exp, 253_402_300_799))));
        }
        list.Sort((a, b) => a.Seq.CompareTo(b.Seq));
        return list;
    }

    /// Item files of every roster device (plus this device). Unknown directories are not read, counted or touched.
    private List<ItemFile> Inventory()
    {
        var all = new List<ItemFile>();
        foreach (var (id, path) in DeviceDirs())
            if (id == _deviceId || _view?.Devices.ContainsKey(id) == true) all.AddRange(ItemsOf(id, path));
        return all;
    }

    private long NextSeq()
    {
        var head = 0L;
        var hf = new FileInfo(Path.Combine(OwnPath, FolderNames.HeadFile));
        if (FolderIo.IsCandidateFile(hf, out hf) && FolderIo.ReadCapped(hf, 64) is { } data &&
            FolderContainer.Decode(data, "CFHD", 8) is [{ Length: 8 } h]) head = BinaryPrimitives.ReadInt64BigEndian(h);
        var maxFile = ItemsOf(_deviceId!, OwnPath).Select(i => i.Seq).DefaultIfEmpty(0).Max();
        _ownSeq = Math.Max(Math.Max(_ownSeq, _private.OwnHead), Math.Max(head, maxFile)) + 1;
        if (_ownSeq > 9_999_999_999) throw new RelayException("SEQ_EXHAUSTED");
        return _ownSeq;
    }

    private void WriteHead()
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, _ownSeq);
        FolderIo.AtomicWrite(OwnPath, FolderNames.HeadFile, FolderContainer.Encode("CFHD", b), _deviceId!, overwrite: true);
        _private.OwnHead = _ownSeq;
        SavePrivate();
    }

    /// Owner-side maintenance of THIS device's files only: stale temps, expired items (own clock), delete requests from active
    /// devices, own delete requests that are done, own wraps to devices that are no longer active, and the caps.
    private int PruneOwn(DateTimeOffset now)
    {
        if (_deviceId is null || !Directory.Exists(OwnPath)) return 0;
        CleanOwnTemps();
        var own = ItemsOf(_deviceId, OwnPath);
        foreach (var i in own.Where(i => i.Expires <= now).ToList())
            if (FolderIo.TryDelete(i.File.FullName)) { own.Remove(i); Bump("PRUNED_EXPIRED", 1); }
        if (_view is not null)
        {
            var requested = new HashSet<Guid>();
            foreach (var (id, path) in DeviceDirs())
            {
                if (id == _deviceId || !_view.IsActive(id)) continue;
                foreach (var (_, m) in Files(Path.Combine(path, FolderNames.DeletesDir), FolderNames.DeleteFile, id + "/deletes").Take(FolderRelayOptions.MaxDeleteRequests))
                    requested.Add(Guid.ParseExact(m.Groups[1].Value, "N"));
            }
            foreach (var i in own.Where(i => requested.Contains(i.ItemId)).ToList())
                if (FolderIo.TryDelete(i.File.FullName)) { own.Remove(i); Bump("DELETE_REQUEST_HONOURED", 1); }
            foreach (var (f, m) in Files(Path.Combine(OwnPath, FolderNames.WrapsDir), FolderNames.WrapFile, "own/wraps"))
                if (_view.Devices.TryGetValue(m.Groups[1].Value, out var d) && !d.IsActive) FolderIo.TryDelete(f.FullName);
        }
        var all = Inventory();
        var present = all.Select(i => i.ItemId).ToHashSet();
        foreach (var (f, m) in Files(Path.Combine(OwnPath, FolderNames.DeletesDir), FolderNames.DeleteFile, "own/deletes"))
            if (!present.Contains(Guid.ParseExact(m.Groups[1].Value, "N"))) FolderIo.TryDelete(f.FullName);
        var count = all.Count;
        var bytes = all.Sum(i => i.Size);
        var trimmed = 0;
        while ((count > _opt.MaxItems || bytes > _opt.MaxAccountBytes || own.Count > _opt.MaxFilesPerDeviceDir) && own.Count > 0)
        {
            var oldest = own[0];
            own.RemoveAt(0);
            if (!FolderIo.TryDelete(oldest.File.FullName)) continue;
            count--;
            bytes -= oldest.Size;
            trimmed++;
        }
        Bump("TRIMMED_OLDEST", trimmed);
        return trimmed;
    }

    public Task<PutItemResult> PutItemAsync(AccountSession s, byte[] envelope, Guid itemId, string dedupeTag, DateTimeOffset expiresAt, bool replace, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            if (envelope is null || envelope.Length > ItemEnvelope.MaxEnvelopeBytes) throw new RelayException(AccountSyncMessages.ItemTooLarge);
            var now = Now;
            var exp = expiresAt > now.AddDays(AccountSyncLimits.HardMaxRetentionDays) ? now.AddDays(AccountSyncLimits.HardMaxRetentionDays) : expiresAt;
            if (exp <= now) throw new RelayException("EXPIRES_IN_PAST");
            ItemEnvelope.Header h;
            try { h = ItemEnvelope.ParseHeader(envelope); }
            catch (AccountSyncCryptoException) { throw new RelayException("ITEM_BAD"); }
            if (h.ItemId != itemId || h.Sender != Guid.ParseExact(_deviceId!, "D") || h.Length != envelope.Length) throw new RelayException("ITEM_BAD");
            RefreshViewSafe();
            FolderIo.EnsureDir(DevicesPath);
            FolderIo.EnsureDir(OwnPath);
            var pruned = PruneOwn(now);
            var trimmed = pruned;
            var all = Inventory();
            var mineSame = all.Where(i => i.DeviceId == _deviceId && i.ItemId == itemId).ToList();
            if (mineSame.Count > 0 && !replace) return Task.FromResult(new PutItemResult(false, true, 0));
            if (!replace && dedupeTag is { Length: > 0 } && _ownTags.TryGetValue(dedupeTag, out var prior) && all.Any(i => i.DeviceId == _deviceId && i.ItemId == prior))
                return Task.FromResult(new PutItemResult(false, true, 0));
            var count = all.Count - mineSame.Count + 1;
            var bytes = all.Sum(i => i.Size) - mineSame.Sum(i => i.Size) + envelope.Length;
            var own = all.Where(i => i.DeviceId == _deviceId && i.ItemId != itemId).OrderBy(i => i.Seq).ToList();
            var ownCount = own.Count + 1;
            while ((count > _opt.MaxItems || bytes > _opt.MaxAccountBytes || ownCount > _opt.MaxFilesPerDeviceDir) && own.Count > 0)
            {
                var oldest = own[0];
                own.RemoveAt(0);
                if (!FolderIo.TryDelete(oldest.File.FullName)) continue;
                count--;
                bytes -= oldest.Size;
                ownCount--;
                trimmed++;
            }
            if (count > _opt.MaxItems || bytes > _opt.MaxAccountBytes)
            {
                // what is left belongs to other devices: this device cannot delete it, so it refuses to grow the folder
                Count("FOLDER_FULL");
                throw new RelayException("FOLDER_FULL");
            }
            var seq = NextSeq();
            FolderIo.AtomicWrite(Path.Combine(OwnPath, FolderNames.ItemsDir), FolderNames.Item(seq, itemId, exp.ToUnixTimeSeconds()), envelope, _deviceId!,
                overwrite: false, _opt.BeforeRenameHook);
            WriteHead();
            foreach (var old in mineSame) FolderIo.TryDelete(old.File.FullName);
            if (replace)
                foreach (var other in all.Where(i => i.DeviceId != _deviceId && i.ItemId == itemId)) WriteDeleteRequest(other.ItemId);
            if (dedupeTag is { Length: > 0 }) _ownTags[dedupeTag] = itemId;
            Bump("TRIMMED_OLDEST", trimmed - pruned);   // PruneOwn counted its own share
            return Task.FromResult(new PutItemResult(true, false, trimmed));
        }
    }

    private void WriteDeleteRequest(Guid itemId)
    {
        var dir = Path.Combine(OwnPath, FolderNames.DeletesDir);
        var existing = Files(dir, FolderNames.DeleteFile, "own/deletes");
        if (existing.Count >= FolderRelayOptions.MaxDeleteRequests)
            foreach (var o in existing.OrderBy(e => e.File.LastWriteTimeUtc).Take(existing.Count - FolderRelayOptions.MaxDeleteRequests + 1)) FolderIo.TryDelete(o.File.FullName);
        FolderIo.AtomicWrite(dir, FolderNames.Delete(itemId), FolderContainer.Encode("CFDL"), _deviceId!, overwrite: true);
    }

    private enum Readiness { Ok, NotReady, Corrupt }

    private static Readiness Validate(byte[]? data, string deviceId, Guid itemId)
    {
        if (data is null || data.Length < ItemEnvelope.HeaderLength) return Readiness.NotReady;
        ItemEnvelope.Header h;
        try { h = ItemEnvelope.ParseHeader(data); }
        catch (AccountSyncCryptoException) { return Readiness.NotReady; }
        if (data.Length < h.Length) return Readiness.NotReady;
        if (data.Length > h.Length) return Readiness.Corrupt;
        if (h.ItemId != itemId || h.Sender != Guid.ParseExact(deviceId, "D")) return Readiness.Corrupt;
        return Readiness.Ok;
    }

    private static Dictionary<string, long> ParseCursor(string? cursor)
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(cursor) || !cursor.StartsWith("f1;", StringComparison.Ordinal) || cursor.Length > 64 * 64) return d;
        foreach (var part in cursor[3..].Split(';', StringSplitOptions.RemoveEmptyEntries).Take(FolderRelayOptions.HardMaxDeviceDirs))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var id = part[..eq];
            if (FolderNames.IsDeviceId(id) && long.TryParse(part.AsSpan(eq + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) d[id] = seq;
        }
        return d;
    }

    private static string FormatCursor(Dictionary<string, long> d) =>
        "f1;" + string.Join(";", d.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture)));

    public Task<ItemPage> GetItemsAsync(AccountSession s, string? cursor, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            RefreshViewSafe();
            var cur = ParseCursor(cursor);
            if (_view is null) return Task.FromResult(new ItemPage([], FormatCursor(cur), false));
            var now = Now;
            PruneOwn(now);
            var result = new List<StoredItem>();
            long bytes = 0;
            var more = false;
            foreach (var (id, path) in DeviceDirs())
            {
                if (more) break;
                // own items are listed too (the engine marks them processed; "re-encrypt history" pages through all items)
                if (!_view.Devices.TryGetValue(id, out var dev)) { if (id != _deviceId) Count("UNKNOWN_DEVICE_DIR", id); continue; }
                var files = ItemsOf(id, path);
                if (files.Count > _opt.MaxFilesPerDeviceDir) { Count("SCAN_CAP_ITEMS", id); files = files.Skip(files.Count - _opt.MaxFilesPerDeviceDir).ToList(); }
                var after = cur.GetValueOrDefault(id);
                if (files.Count > 0 && files[^1].Seq < after) { after = 0; Count("DEVICE_SEQ_RESET"); }   // seq went back: re-read; the engine dedupes by item id
                var next = after;
                foreach (var f in files)
                {
                    if (f.Seq <= after) continue;
                    if (result.Count >= FolderRelayOptions.PageSize || bytes > FolderRelayOptions.MaxPageBytes) { more = true; break; }
                    if (f.Expires + _opt.ExpiryGrace < now) { Count("ITEM_EXPIRED_SKIPPED", f.File.Name); next = f.Seq; continue; }
                    if (!dev.IsActive && !dev.KeptItems.Contains(f.ItemId)) { Count("REVOKED_DEVICE_FILE_IGNORED", f.File.Name); next = f.Seq; continue; }
                    if (f.Size > ItemEnvelope.MaxEnvelopeBytes) { Count("FILE_TOO_LARGE", f.File.Name); next = f.Seq; continue; }
                    var data = FolderIo.ReadCapped(f.File, ItemEnvelope.MaxEnvelopeBytes);
                    var r = Validate(data, id, f.ItemId);
                    if (r == Readiness.NotReady)
                    {
                        var key = f.File.FullName;
                        var tries = _notReady[key] = _notReady.GetValueOrDefault(key) + 1;
                        if (tries <= _opt.PartialRetryRounds) { Count("ITEM_NOT_READY"); break; }   // keep the cursor before it; retry next round
                        _notReady.Remove(key);
                        Count("ITEM_CORRUPT", f.File.Name);
                        next = f.Seq;
                        continue;
                    }
                    if (r == Readiness.Corrupt) { Count("ITEM_CORRUPT", f.File.Name); next = f.Seq; continue; }
                    _notReady.Remove(f.File.FullName);
                    var exp = f.Expires > now.AddDays(AccountSyncLimits.HardMaxRetentionDays) ? now.AddDays(AccountSyncLimits.HardMaxRetentionDays) : f.Expires;
                    result.Add(new StoredItem(f.Seq, f.ItemId, data!, "", exp));
                    bytes += data!.Length;
                    next = f.Seq;
                }
                cur[id] = next;
            }
            return Task.FromResult(new ItemPage(result, FormatCursor(cur), more));
        }
    }

    public Task DeleteItemAsync(AccountSession s, Guid itemId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            RefreshViewSafe();
            var all = Inventory();
            foreach (var i in all.Where(i => i.ItemId == itemId))
            {
                if (i.DeviceId == _deviceId) FolderIo.TryDelete(i.File.FullName);
                else { FolderIo.EnsureDir(OwnPath); WriteDeleteRequest(itemId); }
            }
        }
        return Task.CompletedTask;
    }

    // MARK: recovery record (each device keeps its own copy; readers take the box written at the highest roster seq and the
    // union of all wraps. The engine verifies every wrap and the box itself.)

    public Task PutRecoveryAsync(AccountSession s, RecoveryRecord r, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: true);
            if (r.Box.Length > FolderRelayOptions.MaxRecoveryBoxBytes || r.Wraps.Count > FolderRelayOptions.MaxRecoveryWraps ||
                r.Wraps.Any(w => w.Body is null || w.Body.Length > KeyWrap.MaxBodyBytes || w.Sig is null)) throw new RelayException("RECOVERY_TOO_LARGE");
            RefreshViewSafe();
            var seq = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(seq, _view?.HeadSeq ?? 0);
            var parts = new List<byte[]> { seq, r.Box };
            foreach (var w in r.Wraps) { parts.Add(w.Body); parts.Add(w.Sig); }
            FolderIo.EnsureDir(DevicesPath);
            FolderIo.EnsureDir(OwnPath);
            FolderIo.AtomicWrite(OwnPath, FolderNames.RecoveryFile, FolderContainer.Encode("CFRR", [.. parts]), _deviceId!, overwrite: true);
        }
        return Task.CompletedTask;
    }

    public Task<RecoveryRecord?> GetRecoveryAsync(AccountSession s, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Check(s, needsDevice: false);
            RefreshViewSafe();
            if (_view is null) return Task.FromResult<RecoveryRecord?>(null);
            var copies = new List<(long Seq, string Id, byte[] Box, List<KeyWrap> Wraps)>();
            foreach (var (id, path) in DeviceDirs())
            {
                if (!_view.Devices.ContainsKey(id)) continue;
                var f = new FileInfo(Path.Combine(path, FolderNames.RecoveryFile));
                if (!f.Exists) continue;
                if (!FolderIo.IsCandidateFile(f, out f)) { Count("LINK_IGNORED", id + "/recovery"); continue; }
                var data = FolderIo.ReadCapped(f, MaxRecoveryFileBytes);
                var parts = data is null ? null : FolderContainer.Decode(data, "CFRR", Math.Max(FolderRelayOptions.MaxRecoveryBoxBytes, KeyWrap.MaxBodyBytes));
                if (parts is null || parts.Count < 2 || parts[0].Length != 8 || parts.Count % 2 != 0) { Count("RECOVERY_FILE_UNREADABLE", id); continue; }
                var wraps = new List<KeyWrap>();
                for (var i = 2; i + 1 < parts.Count; i += 2) wraps.Add(new KeyWrap(parts[i], parts[i + 1]));
                copies.Add((BinaryPrimitives.ReadInt64BigEndian(parts[0]), id, parts[1], wraps));
            }
            if (copies.Count == 0) return Task.FromResult<RecoveryRecord?>(null);
            var best = copies.OrderByDescending(c => c.Seq).ThenByDescending(c => c.Id, StringComparer.Ordinal).First();
            var record = new RecoveryRecord { Box = best.Box };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var w in best.Wraps.Concat(copies.Where(c => c != best).SelectMany(c => c.Wraps)))
            {
                if (record.Wraps.Count >= FolderRelayOptions.MaxRecoveryWraps) break;
                if (seen.Add(Convert.ToHexString(SHA256.HashData(w.Body)))) record.Wraps.Add(w);
            }
            return Task.FromResult<RecoveryRecord?>(record);
        }
    }
}
