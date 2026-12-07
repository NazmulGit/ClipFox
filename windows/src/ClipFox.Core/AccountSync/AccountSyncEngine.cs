// Opt-in, end-to-end-encrypted account sync engine (PREVIEW; design SYNC_ARCHITECTURE.md). Default OFF.
//
// It depends only on the seams in Interfaces.cs plus the existing ClipStore, SyncValidator and folder-sync merge. Today the
// only transport / identity implementations are the in-process test and demo adapters (AccountSync/InMemory): there is no
// production relay or sign-in (blockers B1–B3, docs/kb/account-sync.md).
//
// Rules this class enforces:
//  * nothing (no key, no sign-in, no relay call) happens while the settings say Off or before TurnOn…;
//  * every received item: signature by a roster device that is still active -> epoch -> unwrap -> open -> inflate (capped)
//    -> content-hash check -> SyncValidator.Sanitize + additive merge (SyncEngine.Merge). Any failure drops the item and
//    increments a counter; no exception escapes SyncAsync;
//  * roster: verified from the pinned genesis on every refresh; rollback / fork / withheld entries -> PossibleTampering,
//    which stops sending (and receiving) until the user reviews it;
//  * revocation appends revoke + rotate and wraps the new SRK to the remaining devices only;
//  * logs hold event codes and numbers only.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ClipFox.Core.AccountSync;

public sealed class AccountSyncException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public enum AccountSyncStatus { Off, AwaitingRecoveryConfirmation, AwaitingApproval, Active, PossibleTampering, RemovedFromSync }

public sealed class AccountSyncDeviceOptions
{
    /// Stable per-installation UUID ("D" format).
    public string DeviceId = Guid.NewGuid().ToString("D").ToUpperInvariant();
    public string Name = "This device";
    /// windows | macos | android | ios
    public string Platform = "windows";
    /// Simulated mobile capture rules (one-time-code rule; see MobileClipboardBridge).
    public bool IsMobile;
}

public sealed record JoinTicket(string SafetyCode, byte[] QrPayload);
public sealed record PendingJoin(string DeviceId, string Name, string Platform, string SafetyCode, DateTimeOffset CreatedAt);
public sealed record RecoveryKeySetup(string RecoveryKey, int ConfirmGroupA, int ConfirmGroupB);
public sealed record TrashEntry(string ItemId, DateTimeOffset DeletedAt, string Description);
public sealed record DeviceInfo(string DeviceId, string Name, string Platform, DateTimeOffset AddedAt, string AddedBy, bool Active, bool ThisDevice, bool ViaRecoveryKey);

public sealed class SyncRoundResult
{
    public int Sent, Received, Dropped, Merged, Tombstoned;
    public string? MessageCode;
    public AccountSyncStatus Status;
}

public sealed class AccountSyncEngine
{
    private const string SrkSecretPrefix = "srk-";

    public ClipStore Store { get; }
    public AccountSyncSettings Settings { get; }
    public AccountSyncDeviceOptions Device { get; }
    public AccountSyncLog Log { get; } = new();
    public AccountSyncStatus Status { get; private set; } = AccountSyncStatus.Off;
    /// Last user-visible message code (never content).
    public string? LastMessageCode { get; private set; }
    public RosterState? Roster => _roster;
    public string DeviceId => Device.DeviceId;
    public int SentCount { get; private set; }
    public int ReceivedCount { get; private set; }
    public IReadOnlyDictionary<string, int> DropCounters { get { lock (_lock) return new Dictionary<string, int>(_drops); } }
    public int DroppedTotal { get { lock (_lock) return _drops.Values.Sum(); } }
    public IReadOnlyList<TrashEntry> Trash { get { lock (_lock) return _trash.Select(t => new TrashEntry(t.ItemId, t.DeletedAt, t.Description)).ToList(); } }

    private readonly IDeviceKeyStore _keys;
    private readonly ISyncTransport _relay;
    private readonly IIdentityProvider _identity;
    private readonly ISyncClock _clock;
    private readonly IAccountSyncStateStore? _stateStore;
    private readonly SyncEngine _merge;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _drops = new(StringComparer.Ordinal);
    private readonly HashSet<string> _processed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sensitiveItems = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, EpochKeys> _epochs = new();
    private readonly List<(string ItemId, SyncClip Clip, string? Group, DateTimeOffset DeletedAt, string Description)> _trash = [];
    private readonly List<long> _backfill = [];

    private AccountSession? _session;
    private RosterState? _roster;
    private string? _pinnedGenesis;
    private long _highSeq;
    private string _highHash = SignedRosterEntry.GenesisPrevHash;
    private string? _cursor;
    private long _watermark = long.MaxValue;
    private bool _tamper;
    private byte[]? _pendingRk;               // first device: shown once, until the user confirms it was saved
    private (ECDsa Sign, ECDiffieHellman Enc)? _pendingRecoveryKeys;
    private byte[]? _pendingSrk;
    private byte[]? _qrSecret;

    /// `stateStore` (optional, CF-I2): persists the roster head, cursor and processed ids so a restarted process resumes
    /// (ResumeAsync) without re-importing and without accepting a rolled-back roster. Null = in-memory state only (as before).
    public AccountSyncEngine(ClipStore store, AccountSyncSettings settings, IDeviceKeyStore keys, ISyncTransport relay, IIdentityProvider identity,
        ISyncClock clock, AccountSyncDeviceOptions device, IAccountSyncStateStore? stateStore = null)
    {
        _stateStore = stateStore;
        Store = store;
        Settings = settings;
        Device = device;
        _keys = keys;
        _relay = relay;
        _identity = identity;
        _clock = clock;
        // the existing folder-sync merge (content-hash index, 90-day tombstones, SyncValidator.Sanitize), in memory only
        _merge = new SyncEngine(store, new SyncOptions { DeviceId = device.DeviceId, DeviceName = device.Name, StateDirectory = null });
    }

    /// Capabilities of the transport (null for transports that don't describe themselves, e.g. the in-memory relay).
    public ITransportInfo? TransportInfo => _relay as ITransportInfo;
    /// Counters of files the transport skipped (codes only; empty for the in-memory relay).
    public IReadOnlyDictionary<string, int> TransportCounters => TransportInfo?.Counters ?? new Dictionary<string, int>();

    private Guid MyGuid => Guid.ParseExact(Device.DeviceId, "D");
    private DateTimeOffset Now => _clock.UtcNow;

    private void Drop(string code)
    {
        lock (_lock) _drops[code] = _drops.GetValueOrDefault(code) + 1;
        Log.Event("ITEM_DROPPED_" + code);
    }

    private void Tamper(string code)
    {
        if (!_tamper) Log.Event("ROSTER_TAMPER_" + code);
        _tamper = true;
        Status = AccountSyncStatus.PossibleTampering;
        LastMessageCode = AccountSyncMessages.PossibleTampering;
    }

    private AccountSession Session => _session ?? throw new AccountSyncException("NOT_SIGNED_IN");

    private async Task<T> Locked<T>(Func<Task<T>> body)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { return await body().ConfigureAwait(false); }
        finally
        {
            Persist();
            _gate.Release();
        }
    }

    private Task Locked(Func<Task> body) => Locked(async () => { await body().ConfigureAwait(false); return 0; });

    // MARK: keys

    private void StoreSrk(uint epoch, byte[] srk)
    {
        _keys.PutSecret(DeviceId, SrkSecretPrefix + epoch.ToString(CultureInfo.InvariantCulture), srk);
        _epochs[epoch] = new EpochKeys(epoch, srk);
    }

    private EpochKeys? Keys(uint epoch)
    {
        if (_epochs.TryGetValue(epoch, out var k)) return k;
        if (_keys.GetSecret(DeviceId, SrkSecretPrefix + epoch.ToString(CultureInfo.InvariantCulture)) is { } srk) return _epochs[epoch] = new EpochKeys(epoch, srk);
        return null;
    }

    private byte[]? Srk(uint epoch) => _keys.GetSecret(DeviceId, SrkSecretPrefix + epoch.ToString(CultureInfo.InvariantCulture));

    private IEnumerable<uint> HeldEpochs() => _keys.SecretNames(DeviceId).Where(n => n.StartsWith(SrkSecretPrefix, StringComparison.Ordinal))
        .Select(n => uint.TryParse(n.AsSpan(SrkSecretPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var e) ? e : 0).Where(e => e > 0).Order();

    /// Epochs this device holds keys for (tests / status).
    public IReadOnlyList<uint> KnownEpochs => HeldEpochs().ToList();

    private byte[] Sign(byte[] data) => _keys.Sign(DeviceId, data);

    // MARK: consent and setup

    private void RequireConsent()
    {
        if (!Settings.IsOn) throw new AccountSyncException("SYNC_OFF");
    }

    private async Task<AccountSession> SignInAsync(string email)
    {
        var s = await _identity.SignInAsync(email).ConfigureAwait(false);
        if (!s.EmailVerified)
        {
            Settings.TurnOff();
            Status = AccountSyncStatus.Off;
            LastMessageCode = AccountSyncMessages.EmailNotVerified;
            Log.Event("SIGN_IN_REFUSED_UNVERIFIED");
            throw new AccountSyncException(AccountSyncMessages.EmailNotVerified);
        }
        return s;
    }

    /// First device ("Turn on" on the consent screen, design §4.2). Records consent, signs in, makes the device keys, the
    /// first SRK and the recovery key. Nothing is uploaded until ConfirmRecoveryKeySavedAsync.
    public Task<RecoveryKeySetup> TurnOnAsFirstDeviceAsync(string email, AccountSyncMode mode) => Locked(async () =>
    {
        Settings.TurnOn(mode, Now);
        var s = await SignInAsync(email).ConfigureAwait(false);
        await _relay.RegisterDeviceAsync(s, DeviceId).ConfigureAwait(false);
        if ((await _relay.GetRosterAsync(s, 0).ConfigureAwait(false)).Count > 0) throw new AccountSyncException("ACCOUNT_HAS_DEVICES");
        _session = s;
        _keys.GetOrCreate(DeviceId);
        _pendingRk = RecoveryKey.NewKey();
        _pendingRecoveryKeys = (ECDsa.Create(ECCurve.NamedCurves.nistP256), ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));
        _pendingSrk = RandomNumberGenerator.GetBytes(32);
        Status = AccountSyncStatus.AwaitingRecoveryConfirmation;
        var a = RandomNumberGenerator.GetInt32(0, RecoveryKey.Groups);
        int b;
        do b = RandomNumberGenerator.GetInt32(0, RecoveryKey.Groups); while (b == a);
        Log.Event("RECOVERY_KEY_SHOWN");
        return new RecoveryKeySetup(RecoveryKey.Format(_pendingRk), Math.Min(a, b), Math.Max(a, b));
    });

    /// "I saved my recovery key": the user types two groups back. Then the genesis entry and the recovery record go up.
    public Task ConfirmRecoveryKeySavedAsync(int groupA, string typedA, int groupB, string typedB) => Locked(async () =>
    {
        if (Status != AccountSyncStatus.AwaitingRecoveryConfirmation || _pendingRk is null || _pendingRecoveryKeys is not { } rk || _pendingSrk is null)
            throw new AccountSyncException("NOT_AWAITING_RECOVERY_CONFIRMATION");
        var formatted = RecoveryKey.Format(_pendingRk);
        static string Norm(string? x) => (x ?? "").Trim().ToUpperInvariant();
        if (Norm(typedA) != RecoveryKey.Group(formatted, groupA) || Norm(typedB) != RecoveryKey.Group(formatted, groupB))
            throw new AccountSyncException("RECOVERY_CONFIRMATION_MISMATCH");
        var s = Session;
        var pub = _keys.GetOrCreate(DeviceId);
        var epoch1 = new EpochKeys(1, _pendingSrk);
        var genesis = SignedRosterEntry.Create(new RosterEntry
        {
            AccountId = s.AccountId, Seq = 1, PrevHash = SignedRosterEntry.GenesisPrevHash, Type = RosterTypes.Genesis, Signer = DeviceId,
            DeviceId = DeviceId, Dik = pub.Dik, Dek = pub.Dek, NameSealed = epoch1.SealMeta(Device.Name, "device-name"), Platform = Device.Platform,
            Epoch = 1, RkSignPub = P256.PublicKey(rk.Sign), RkEncPub = P256.PublicKey(rk.Enc), CreatedAtMs = Now.ToUnixTimeMilliseconds(),
        }, Sign);
        await _relay.AppendRosterAsync(s, genesis).ConfigureAwait(false);
        StoreSrk(1, _pendingSrk);
        var record = new RecoveryRecord { Box = RecoveryRecord.SealBox(_pendingRk, s.AccountId, rk.Sign, rk.Enc) };
        record.Wraps.Add(KeyWrap.Create(s.AccountId, DeviceId, KeyWrapBody.ToRecovery, 1, _pendingSrk, P256.PublicKey(rk.Enc), Sign, Now));
        await _relay.PutRecoveryAsync(s, record).ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(_pendingRk);
        _pendingRk = null;
        rk.Sign.Dispose(); rk.Enc.Dispose();
        _pendingRecoveryKeys = null;
        _pendingSrk = null;
        Settings.RecoveryKeySavedAt = Now;
        await RefreshRosterAsync().ConfigureAwait(false);
        Activate();
    });

    private void Activate()
    {
        Status = AccountSyncStatus.Active;
        _watermark = Store.MaxClipId();
        _backfill.Clear();
        if (Settings.BackfillCount > 0)
        {
            var all = Store.ClipIdsAfter(0);
            _backfill.AddRange(all.Skip(Math.Max(0, all.Count - Math.Min(Settings.BackfillCount, 1000))));
        }
        Log.Event("SYNC_ACTIVE");
    }

    /// Another device of the same account: posts a join request signed by the new DIK and waits for a trusted device.
    public Task<JoinTicket> TurnOnAsNewDeviceAsync(string email, AccountSyncMode mode) => Locked(async () =>
    {
        Settings.TurnOn(mode, Now);
        var s = await SignInAsync(email).ConfigureAwait(false);
        await _relay.RegisterDeviceAsync(s, DeviceId).ConfigureAwait(false);
        _session = s;
        var entries = await _relay.GetRosterAsync(s, 0).ConfigureAwait(false);
        var roster = RosterVerifier.Verify(entries, s.AccountId);   // TOFU pin of the genesis on first contact
        _pinnedGenesis = roster.GenesisHash;
        _roster = roster;
        _highSeq = roster.HeadSeq;
        _highHash = roster.HeadHash;
        var pub = _keys.GetOrCreate(DeviceId);
        var req = SignedJoinRequest.Create(new JoinRequest
        {
            AccountId = s.AccountId, DeviceId = DeviceId, Platform = Device.Platform, Name = Protocol.CleanLabel(Device.Name, SyncLimits.MaxDeviceNameChars),
            Dik = pub.Dik, Dek = pub.Dek, Nonce = RandomNumberGenerator.GetBytes(32), CreatedAtMs = Now.ToUnixTimeMilliseconds(),
        }, d => Sign(d));
        await _relay.PostJoinRequestAsync(s, req).ConfigureAwait(false);
        _qrSecret = RandomNumberGenerator.GetBytes(32);
        Status = AccountSyncStatus.AwaitingApproval;
        Log.Event("JOIN_REQUESTED");
        return new JoinTicket(SafetyCode.Compute(req, roster.HeadHash), QrPayload.Create(req, _qrSecret));
    });

    /// Recovery-key path (no trusted device left): opens the recovery record and adds this device with an entry co-signed by
    /// the recovery signing key.
    public Task JoinWithRecoveryKeyAsync(string email, string recoveryKey, AccountSyncMode mode) => Locked(async () =>
    {
        var rk = RecoveryKey.Parse(recoveryKey) ?? throw new AccountSyncException(AccountSyncMessages.RecoveryKeyWrong);
        Settings.TurnOn(mode, Now);
        var s = await SignInAsync(email).ConfigureAwait(false);
        await _relay.RegisterDeviceAsync(s, DeviceId).ConfigureAwait(false);
        _session = s;
        var roster = RosterVerifier.Verify(await _relay.GetRosterAsync(s, 0).ConfigureAwait(false), s.AccountId);
        var record = await _relay.GetRecoveryAsync(s).ConfigureAwait(false) ?? throw new AccountSyncException("NO_RECOVERY_RECORD");
        ECDsa sign;
        ECDiffieHellman enc;
        try { (sign, enc) = RecoveryRecord.OpenBox(rk, s.AccountId, record.Box); }
        catch (AccountSyncCryptoException) { throw new AccountSyncException(AccountSyncMessages.RecoveryKeyWrong); }
        using (sign)
        using (enc)
        {
            if (!P256.PublicKey(sign).AsSpan().SequenceEqual(roster.RkSignPub)) throw new AccountSyncException("RECOVERY_KEY_ROTATED");
            var srks = new Dictionary<uint, byte[]>();
            foreach (var w in record.Wraps)
            {
                try
                {
                    var b = w.Parse();
                    if (b.AccountId != s.AccountId || b.ToDeviceId != KeyWrapBody.ToRecovery) continue;
                    if (!roster.Devices.TryGetValue(b.FromDeviceId, out var from) || !from.IsActive || !w.VerifyFrom(from.Dik)) continue;
                    srks[b.Epoch] = Hpke.ClipFox.Open(b.Enc, enc, KeyWrap.Info(s.AccountId, KeyWrapBody.ToRecovery, b.Epoch), [], b.Ct);
                }
                catch (Exception e) when (e is RosterException or AccountSyncCryptoException) { Log.Event("RECOVERY_WRAP_SKIPPED"); }
            }
            if (!srks.TryGetValue(roster.Epoch, out var current)) throw new AccountSyncException("RECOVERY_MISSING_CURRENT_EPOCH");
            var pub = _keys.GetOrCreate(DeviceId);
            var entry = SignedRosterEntry.Create(new RosterEntry
            {
                AccountId = s.AccountId, Seq = roster.HeadSeq + 1, PrevHash = roster.HeadHash, Type = RosterTypes.Add, Signer = DeviceId,
                DeviceId = DeviceId, Dik = pub.Dik, Dek = pub.Dek, NameSealed = new EpochKeys(roster.Epoch, current).SealMeta(Device.Name, "device-name"),
                Platform = Device.Platform, Epoch = roster.Epoch, CreatedAtMs = Now.ToUnixTimeMilliseconds(),
            }, Sign, d => P256.Sign(sign, d));
            await _relay.AppendRosterAsync(s, entry).ConfigureAwait(false);
            foreach (var (e, k) in srks) StoreSrk(e, k);
        }
        _pinnedGenesis = roster.GenesisHash;
        await RefreshRosterAsync().ConfigureAwait(false);
        if (_roster?.IsActive(DeviceId) != true) throw new AccountSyncException("RECOVERY_JOIN_FAILED");
        Log.Event("JOINED_WITH_RECOVERY_KEY");
        Activate();
    });

    // MARK: persistence (CF-I2, only when a state store was given)

    private void Persist()
    {
        if (_stateStore is null || _session is null || Status == AccountSyncStatus.Off) return;
        try
        {
            AccountSyncPersistedState st;
            lock (_lock)
            {
                st = new AccountSyncPersistedState
                {
                    AccountId = _session.AccountId, DeviceId = DeviceId, Status = Status, Tamper = _tamper, PinnedGenesis = _pinnedGenesis,
                    HeadSeq = _highSeq, HeadHash = _highHash, Cursor = _cursor, Watermark = _watermark == long.MaxValue ? -1 : _watermark,
                    Processed = _processed.Take(AccountSyncPersistedState.MaxIds).ToList(),
                    Sensitive = _sensitiveItems.Take(AccountSyncPersistedState.MaxIds).ToList(),
                    AcceptedFrom = _acceptedFrom.ToDictionary(kv => kv.Key, kv => kv.Value.Select(g => g.ToString("D")).Take(AccountSyncPersistedState.MaxIds).ToList(), StringComparer.Ordinal),
                };
            }
            _stateStore.Save(st);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { Log.Event("STATE_SAVE_FAILED"); }
    }

    /// Restart path (folder relay): restores the persisted state and verifies the roster against the persisted head. Returns
    /// false when there is nothing to resume (no state, other device, sync off, or the setup was not finished). A roster that is
    /// shorter than, or forked from, the persisted head sets PossibleTampering (rollback across restarts is detected).
    public Task<bool> ResumeAsync(string accountLabel) => Locked(async () =>
    {
        if (_stateStore?.Load() is not { } p || p.DeviceId != DeviceId || !Settings.IsOn) return false;
        if (p.Status is AccountSyncStatus.Off or AccountSyncStatus.AwaitingRecoveryConfirmation) return false;
        var s = await SignInAsync(accountLabel).ConfigureAwait(false);
        if (s.AccountId != p.AccountId) { Log.Event("RESUME_ACCOUNT_CHANGED"); return false; }
        await _relay.RegisterDeviceAsync(s, DeviceId).ConfigureAwait(false);
        lock (_lock)
        {
            _session = s;
            _pinnedGenesis = p.PinnedGenesis;
            _highSeq = Math.Max(0, p.HeadSeq);
            _highHash = p.HeadHash ?? SignedRosterEntry.GenesisPrevHash;
            _cursor = p.Cursor;
            _watermark = p.Watermark < 0 ? long.MaxValue : p.Watermark;
            foreach (var id in p.Processed) _processed.Add(id);
            foreach (var id in p.Sensitive) _sensitiveItems.Add(id);
            foreach (var (dev, ids) in p.AcceptedFrom)
            {
                if (!_acceptedFrom.TryGetValue(dev, out var set)) _acceptedFrom[dev] = set = [];
                foreach (var g in ids) if (Guid.TryParseExact(g, "D", out var gid)) set.Add(gid);
            }
        }
        Status = p.Status;
        Log.Event("STATE_RESUMED", p.HeadSeq);
        if (p.Tamper || p.Status == AccountSyncStatus.PossibleTampering) { Tamper("PERSISTED"); return true; }
        await RefreshRosterAsync().ConfigureAwait(false);
        return true;
    });

    // MARK: roster

    private async Task RefreshRosterAsync()
    {
        var s = Session;
        IReadOnlyList<SignedRosterEntry> entries;
        // folder relay: two valid entries at one seq (it never picks a branch for us) -> same outcome as a detected fork
        try { entries = await _relay.GetRosterAsync(s, 0).ConfigureAwait(false); }
        catch (RelayException e) when (e.Code == "ROSTER_FORK") { Tamper("ROSTER_FORK"); return; }
        RosterState st;
        try { st = RosterVerifier.Verify(entries, s.AccountId, _pinnedGenesis); }
        catch (RosterException e) { Tamper("ROSTER_INVALID_" + e.Code); return; }
        if (st.HeadSeq < _highSeq) { Tamper("ROSTER_ROLLBACK"); return; }
        if (_highSeq > 0 && st.HashAt(_highSeq) != _highHash) { Tamper("ROSTER_FORK"); return; }
        _pinnedGenesis ??= st.GenesisHash;
        var wasActive = _roster?.IsActive(DeviceId) == true;
        _roster = st;
        if (st.HeadSeq != _highSeq) Log.Event("ROSTER_APPLIED", st.HeadSeq);
        _highSeq = st.HeadSeq;
        _highHash = st.HeadHash;
        if (st.Devices.TryGetValue(DeviceId, out var me) && !me.IsActive)
        {
            Status = AccountSyncStatus.RemovedFromSync;
            LastMessageCode = AccountSyncMessages.RemovedFromSync;
            Log.Event("REMOVED_FROM_SYNC");
            return;
        }
        if (!wasActive && st.IsActive(DeviceId) && Status == AccountSyncStatus.AwaitingApproval) Activate();
    }

    private async Task AppendAsync(RosterEntry e, Func<byte[], byte[]>? coSign = null)
    {
        var st = _roster ?? throw new AccountSyncException("NO_ROSTER");
        e.AccountId = Session.AccountId;
        e.Seq = st.HeadSeq + 1;
        e.PrevHash = st.HeadHash;
        e.Signer = DeviceId;
        e.CreatedAtMs = Now.ToUnixTimeMilliseconds();
        var se = SignedRosterEntry.Create(e, Sign, coSign);
        RosterVerifier.Apply(st, se);           // must be valid for us before anyone else sees it
        await _relay.AppendRosterAsync(Session, se).ConfigureAwait(false);
        _highSeq = st.HeadSeq;
        _highHash = st.HeadHash;
        Log.Event("ROSTER_APPENDED", st.HeadSeq);
    }

    private void RequireActive()
    {
        RequireConsent();
        if (_tamper) throw new AccountSyncException(AccountSyncMessages.PossibleTampering);
        if (Status != AccountSyncStatus.Active || _roster?.IsActive(DeviceId) != true) throw new AccountSyncException("NOT_ACTIVE");
    }

    public IReadOnlyList<DeviceInfo> Devices()
    {
        var st = _roster;
        if (st is null) return [];
        return st.Devices.Values.OrderBy(d => d.AddedSeq).Select(d => new DeviceInfo(d.Id,
            Keys(d.NameEpoch)?.OpenMeta(d.NameSealed ?? [], "device-name") ?? "Device", d.Platform,
            DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, d.AddedAtMs)), d.AddedBy, d.IsActive, d.Id == DeviceId, d.ViaRecoveryKey)).ToList();
    }

    /// This device's key fingerprint (6×4 digits) for Settings › This device.
    public string? Fingerprint() => _keys.Has(DeviceId) ? SafetyCode.Fingerprint(_keys.GetOrCreate(DeviceId).Dik, _keys.GetOrCreate(DeviceId).Dek) : null;

    // MARK: approvals

    public Task<IReadOnlyList<PendingJoin>> PendingJoinsAsync() => Locked(async () =>
    {
        RequireActive();
        await RefreshRosterAsync().ConfigureAwait(false);
        var list = new List<PendingJoin>();
        foreach (var r in await _relay.PendingJoinsAsync(Session).ConfigureAwait(false))
        {
            try
            {
                var j = r.Verify();
                if (j.AccountId != Session.AccountId) continue;
                list.Add(new PendingJoin(j.DeviceId, Protocol.CleanLabel(j.Name, SyncLimits.MaxDeviceNameChars), Protocol.CleanLabel(j.Platform, 32),
                    SafetyCode.Compute(r, _roster!.HeadHash), DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, j.CreatedAtMs))));
            }
            catch (RosterException) { Log.Event("JOIN_REQUEST_INVALID"); }
        }
        return (IReadOnlyList<PendingJoin>)list;
    });

    /// Approve after the user compared the safety code shown on both devices (wrong code -> refused, nothing changes).
    public Task ApproveWithSafetyCodeAsync(string deviceId, string enteredCode) =>
        ApproveAsync(deviceId, (req, head) => SafetyCode.Matches(SafetyCode.Compute(req, head), enteredCode) ? null : AccountSyncMessages.SafetyCodeMismatch, null);

    /// Approve by scanning the new device's QR code (hash of its join request + one-time secret).
    public Task ApproveWithQrAsync(string deviceId, byte[] qrPayload) =>
        ApproveAsync(deviceId, (req, _) => QrPayload.Matches(qrPayload, req) ? null : AccountSyncMessages.QrMismatch, qrPayload);

    private Task ApproveAsync(string deviceId, Func<SignedJoinRequest, string, string?> check, byte[]? qr) => Locked(async () =>
    {
        RequireActive();
        await RefreshRosterAsync().ConfigureAwait(false);
        RequireActive();
        var st = _roster!;
        var req = (await _relay.PendingJoinsAsync(Session).ConfigureAwait(false)).FirstOrDefault(r =>
        {
            try { return r.Verify().DeviceId == deviceId; } catch (RosterException) { return false; }
        }) ?? throw new AccountSyncException(AccountSyncMessages.JoinExpired);
        var j = req.Verify();
        if (j.AccountId != Session.AccountId) throw new AccountSyncException("JOIN_WRONG_ACCOUNT");
        // a transport that applies the TTL itself (from when it first saw the request) is not second-guessed with the requester's
        // clock: the folder relay must work with clock skew between devices
        if (TransportInfo is not { JoinExpiryByTransport: true } && DateTimeOffset.FromUnixTimeMilliseconds(j.CreatedAtMs) + AccountSyncLimits.PendingJoinTtl <= Now)
            throw new AccountSyncException(AccountSyncMessages.JoinExpired);
        if (check(req, st.HeadHash) is { } refusal) { Log.Event("APPROVAL_REFUSED_" + refusal); throw new AccountSyncException(refusal); }
        if (st.ActiveCount >= Math.Min(Settings.MaxDevices, AccountSyncLimits.HardMaxDevices))
        {
            LastMessageCode = AccountSyncMessages.DeviceLimit;
            throw new AccountSyncException(AccountSyncMessages.DeviceLimit);
        }
        var current = Keys(st.Epoch) ?? throw new AccountSyncException("NO_CURRENT_KEY");
        await AppendAsync(new RosterEntry
        {
            Type = RosterTypes.Add, DeviceId = j.DeviceId, Dik = j.Dik, Dek = j.Dek, NameSealed = current.SealMeta(j.Name, "device-name"),
            Platform = j.Platform, Epoch = st.Epoch,
        }).ConfigureAwait(false);
        var ack = qr is not null ? QrPayload.Ack(qr) : null;
        foreach (var e in HeldEpochs())
            if (Srk(e) is { } srk)
                await _relay.PutWrapAsync(Session, j.DeviceId, KeyWrap.Create(Session.AccountId, DeviceId, j.DeviceId, e, srk, j.Dek, Sign, Now, ack)).ConfigureAwait(false);
        await _relay.RemoveJoinAsync(Session, j.DeviceId).ConfigureAwait(false);
        Log.Event("DEVICE_APPROVED");
    });

    public Task DenyAsync(string deviceId) => Locked(async () =>
    {
        RequireActive();
        await _relay.DenyJoinAsync(Session, deviceId).ConfigureAwait(false);
        Log.Event("DEVICE_DENIED");
    });

    // MARK: revocation, rotation, recovery-key rotation

    /// Removes a device: revoke entry, new SRK wrapped to the remaining devices only, rotate entry. Optionally re-encrypts
    /// the retained history so the removed device cannot open it even with the old SRK.
    public Task RevokeAsync(string deviceId, bool reencryptHistory = false) => Locked(async () =>
    {
        RequireActive();
        await RefreshRosterAsync().ConfigureAwait(false);
        RequireActive();
        if (!_roster!.IsActive(deviceId)) throw new AccountSyncException("DEVICE_NOT_ACTIVE");
        if (deviceId == DeviceId) throw new AccountSyncException("USE_LEAVE_FOR_THIS_DEVICE");
        await AppendAsync(new RosterEntry { Type = RosterTypes.Revoke, DeviceId = deviceId, Reason = "removed", Epoch = _roster.Epoch, KeptItems = KeptFrom(deviceId) }).ConfigureAwait(false);
        await RotateLockedAsync().ConfigureAwait(false);
        try { await _relay.DeleteWrapsForAsync(Session, deviceId).ConfigureAwait(false); } catch (RelayException) { }
        Log.Event("DEVICE_REVOKED");
        if (reencryptHistory) await ReencryptLockedAsync().ConfigureAwait(false);
    });

    public Task RotateKeysAsync() => Locked(async () =>
    {
        RequireActive();
        await RefreshRosterAsync().ConfigureAwait(false);
        RequireActive();
        await RotateLockedAsync().ConfigureAwait(false);
    });

    private async Task RotateLockedAsync()
    {
        var st = _roster!;
        var next = st.Epoch + 1;
        var srk = RandomNumberGenerator.GetBytes(32);
        await AppendAsync(new RosterEntry { Type = RosterTypes.Rotate, Epoch = next }).ConfigureAwait(false);
        StoreSrk(next, srk);
        foreach (var d in st.Devices.Values.Where(d => d.IsActive && d.Id != DeviceId))
            await _relay.PutWrapAsync(Session, d.Id, KeyWrap.Create(Session.AccountId, DeviceId, d.Id, next, srk, d.Dek, Sign, Now)).ConfigureAwait(false);
        // keep recovery working: add a wrap of the new SRK to the recovery encryption key (no RK needed)
        var rec = await _relay.GetRecoveryAsync(Session).ConfigureAwait(false);
        if (rec is not null)
        {
            rec.Wraps.Add(KeyWrap.Create(Session.AccountId, DeviceId, KeyWrapBody.ToRecovery, next, srk, st.RkEncPub, Sign, Now));
            if (rec.Wraps.Count > 64) rec.Wraps.RemoveRange(0, rec.Wraps.Count - 64);
            await _relay.PutRecoveryAsync(Session, rec).ConfigureAwait(false);
        }
        Log.Event("KEYS_ROTATED", next);
    }

    /// "Re-encrypt history": every retained item sealed under an older epoch is re-sealed under the current SRK (same item id,
    /// signed by this device, origin kept in the body) and replaces the old blob on the relay. Returns the number re-sealed.
    public Task<int> ReencryptHistoryAsync() => Locked(async () =>
    {
        RequireActive();
        return await ReencryptLockedAsync().ConfigureAwait(false);
    });

    private async Task<int> ReencryptLockedAsync()
    {
        var st = _roster!;
        var current = Keys(st.Epoch) ?? throw new AccountSyncException("NO_CURRENT_KEY");
        string? cursor = null;
        var count = 0;
        while (true)
        {
            var page = await _relay.GetItemsAsync(Session, cursor).ConfigureAwait(false);
            foreach (var item in page.Items)
            {
                try
                {
                    var h = ItemEnvelope.ParseHeader(item.Envelope);
                    if (h.Epoch >= st.Epoch) continue;
                    if (!st.Devices.TryGetValue(h.Sender.ToString("D").ToUpperInvariant(), out var sender) || !ItemEnvelope.VerifySignature(item.Envelope, sender.Dik)) continue;
                    // a revoked sender's items count only if this device accepted them before (they were sent while trusted)
                    if (!sender.IsActive && !_processed.Contains(item.ItemId.ToString("D"))) continue;
                    if (Keys(h.Epoch) is not { } old) continue;
                    var body = ItemEnvelope.Open(item.Envelope, old);
                    body.OriginDeviceId ??= sender.Id;
                    body.RosterSeq = st.HeadSeq;
                    body.RosterHead = st.HeadHash;
                    body.KnownEpoch = st.Epoch;
                    var env = ItemEnvelope.Seal(body, current, item.ItemId, MyGuid, DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Min(h.CreatedAtMs, long.MaxValue)), Sign);
                    var tag = body.Clip is { } c ? current.DedupeTag(c.ContentHash) : "tomb-" + item.ItemId.ToString("N");
                    await _relay.PutItemAsync(Session, env, item.ItemId, tag, item.ExpiresAt, replace: true).ConfigureAwait(false);
                    count++;
                }
                catch (Exception e) when (e is AccountSyncCryptoException or RosterException) { Log.Event("REENCRYPT_SKIPPED"); }
            }
            cursor = page.Cursor;
            if (!page.More) break;
        }
        Log.Event("HISTORY_REENCRYPTED", count);
        return count;
    }

    /// "Make new recovery key": new recovery signing / encryption keys and box; the old recovery key stops working.
    public Task<string> RotateRecoveryKeyAsync() => Locked(async () =>
    {
        RequireActive();
        await RefreshRosterAsync().ConfigureAwait(false);
        RequireActive();
        var rk = RecoveryKey.NewKey();
        using var sign = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var enc = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        await AppendAsync(new RosterEntry
        {
            Type = RosterTypes.RecoveryRotate, Epoch = _roster!.Epoch, RkSignPub = P256.PublicKey(sign), RkEncPub = P256.PublicKey(enc),
        }).ConfigureAwait(false);
        var record = new RecoveryRecord { Box = RecoveryRecord.SealBox(rk, Session.AccountId, sign, enc) };
        foreach (var e in HeldEpochs())
            if (Srk(e) is { } srk) record.Wraps.Add(KeyWrap.Create(Session.AccountId, DeviceId, KeyWrapBody.ToRecovery, e, srk, P256.PublicKey(enc), Sign, Now));
        await _relay.PutRecoveryAsync(Session, record).ConfigureAwait(false);
        Log.Event("RECOVERY_KEY_ROTATED");
        var text = RecoveryKey.Format(rk);
        CryptographicOperations.ZeroMemory(rk);
        return text;
    });

    /// "Leave sync on this device": revokes this device, deletes its keys and wraps, keeps the local history.
    public Task LeaveAsync() => Locked(async () =>
    {
        if (Status == AccountSyncStatus.Active && !_tamper && _roster?.IsActive(DeviceId) == true && _roster.ActiveCount > 1)
        {
            try { await AppendAsync(new RosterEntry { Type = RosterTypes.Revoke, DeviceId = DeviceId, Reason = "left", Epoch = _roster.Epoch, KeptItems = KeptFrom(DeviceId) }).ConfigureAwait(false); }
            catch (Exception e) when (e is RelayException or RosterException) { Log.Event("LEAVE_REVOKE_FAILED"); }
        }
        _keys.Destroy(DeviceId);
        _epochs.Clear();
        _session = null;
        _roster = null;
        _stateStore?.Clear();
        Settings.TurnOff();
        Status = AccountSyncStatus.Off;
        Log.Event("LEFT_SYNC");
    });

    // MARK: sync rounds

    /// One sync pass: roster, key wraps, incoming items, outgoing items, trash purge. Never throws.
    public Task<SyncRoundResult> SyncAsync() => Locked(async () =>
    {
        var r = new SyncRoundResult();
        if (!Settings.IsOn || _session is null || Status is AccountSyncStatus.Off or AccountSyncStatus.AwaitingRecoveryConfirmation)
        {
            r.Status = Status;
            return r;
        }
        var dropsBefore = DroppedTotal;
        try
        {
            if (_tamper) { r.Status = Status; return r; }
            await RefreshRosterAsync().ConfigureAwait(false);
            if (_tamper || Status is AccountSyncStatus.RemovedFromSync or AccountSyncStatus.AwaitingApproval) { r.Status = Status; return r; }
            await ApplyWrapsAsync().ConfigureAwait(false);
            await PullAsync(r).ConfigureAwait(false);
            if (!_tamper && Status == AccountSyncStatus.Active && Settings.Mode == AccountSyncMode.Automatic) await PushAutoAsync(r).ConfigureAwait(false);
            PurgeTrash();
        }
        catch (Exception e) when (e is RelayException or AccountSyncException or RosterException or AccountSyncCryptoException or SyncException
                                  or Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            Log.Event("SYNC_ROUND_FAILED_" + (e switch
            {
                RelayException re => re.Code, AccountSyncException ae => ae.Code, RosterException ro => ro.Code, AccountSyncCryptoException ce => ce.Code,
                _ => e.GetType().Name,
            }));
        }
        r.Dropped = DroppedTotal - dropsBefore;
        r.Status = Status;
        r.MessageCode = LastMessageCode;
        return r;
    });

    private async Task ApplyWrapsAsync()
    {
        var st = _roster!;
        foreach (var w in await _relay.GetWrapsAsync(Session).ConfigureAwait(false))
        {
            try
            {
                var b = w.Parse();
                if (b.AccountId != Session.AccountId || b.ToDeviceId != DeviceId) { Drop("WRAP_MISROUTED"); continue; }
                if (Srk(b.Epoch) is not null) continue;
                if (!st.Devices.TryGetValue(b.FromDeviceId, out var from) || !from.IsActive) { Drop("WRAP_SIGNER_NOT_TRUSTED"); continue; }
                if (!w.VerifyFrom(from.Dik)) { Drop("WRAP_SIGNATURE_BAD"); continue; }
                if (b.Epoch > st.Epoch || b.Epoch == 0) { Drop("WRAP_EPOCH_UNKNOWN"); continue; }
                var srk = _keys.OpenHpke(DeviceId, b.Enc, b.Ct, KeyWrap.Info(Session.AccountId, DeviceId, b.Epoch), []);
                if (srk.Length != 32) { Drop("WRAP_BAD"); continue; }
                StoreSrk(b.Epoch, srk);
                Log.Event("KEY_RECEIVED", b.Epoch);
            }
            catch (Exception e) when (e is RosterException or AccountSyncCryptoException) { Drop("WRAP_BAD"); }
        }
    }

    private readonly List<(long Seq, string Head)> _peerViews = [];

    /// Item ids accepted (or sent) per sender device, for the "kept" list of a later revoke entry.
    private readonly Dictionary<string, HashSet<Guid>> _acceptedFrom = new(StringComparer.Ordinal);

    private void Accepted(string senderId, Guid itemId)
    {
        lock (_lock)
        {
            if (!_acceptedFrom.TryGetValue(senderId, out var set)) _acceptedFrom[senderId] = set = [];
            set.Add(itemId);
        }
    }

    /// The newest MaxKeptItems ids accepted from `deviceId`, sorted, as concatenated big-endian GUIDs (null when none).
    private byte[]? KeptFrom(string deviceId)
    {
        lock (_lock)
        {
            if (!_acceptedFrom.TryGetValue(deviceId, out var set) || set.Count == 0) return null;
            var ids = set.Select(ItemEnvelope.GuidBytes).Select(Convert.ToHexString).Order(StringComparer.Ordinal)
                .TakeLast(RosterEntry.MaxKeptItems).ToList();
            return ids.SelectMany(Convert.FromHexString).ToArray();
        }
    }

    private async Task PullAsync(SyncRoundResult r)
    {
        var retry = new List<StoredItem>();
        _peerViews.Clear();
        while (true)
        {
            var page = await _relay.GetItemsAsync(Session, _cursor).ConfigureAwait(false);
            foreach (var item in page.Items)
                if (ProcessItem(item, r) == ItemOutcome.Retry) retry.Add(item);
            _cursor = page.Cursor;
            if (_tamper || !page.More) break;
        }
        if (_tamper) return;
        // a peer saw a newer roster than we have: refresh once in this round; if the relay still doesn't show it, it is
        // withholding entries (or forking us): possible tampering
        var ahead = _peerViews.Where(v => v.Seq > _roster!.HeadSeq).ToList();
        if (ahead.Count > 0 || retry.Count > 0)
        {
            await RefreshRosterAsync().ConfigureAwait(false);
            if (_tamper) return;
            foreach (var (seq, head) in _peerViews)
            {
                var mine = _roster!.HashAt(seq);
                if (mine is null) { Tamper("ROSTER_WITHHELD"); return; }
                if (mine != head) { Tamper("ROSTER_FORK"); return; }
            }
            // a trusted sender sealed under an epoch our (refreshed) roster still doesn't have: rotate entries are withheld
            foreach (var item in retry)
            {
                try
                {
                    var h = ItemEnvelope.ParseHeader(item.Envelope);
                    if (h.Epoch > _roster!.Epoch && _roster.Devices.TryGetValue(h.Sender.ToString("D").ToUpperInvariant(), out var snd) && snd.IsActive
                        && ItemEnvelope.VerifySignature(item.Envelope, snd.Dik)) { Tamper("ROSTER_WITHHELD"); return; }
                }
                catch (AccountSyncCryptoException) { }
            }
            if (retry.Count > 0)
            {
                await ApplyWrapsAsync().ConfigureAwait(false);
                foreach (var item in retry)
                    if (ProcessItem(item, r) == ItemOutcome.Retry) Drop("RETRY_FAILED");
            }
        }
    }

    private enum ItemOutcome { Done, Dropped, Retry }

    private ItemOutcome ProcessItem(StoredItem item, SyncRoundResult r)
    {
        var id = item.ItemId.ToString("D");
        try
        {
            lock (_lock) if (_processed.Contains(id)) return ItemOutcome.Done;
            var h = ItemEnvelope.ParseHeader(item.Envelope);
            if (h.ItemId != item.ItemId) { Drop("ITEM_ID_MISMATCH"); return ItemOutcome.Dropped; }
            var senderId = h.Sender.ToString("D").ToUpperInvariant();
            var st = _roster!;
            if (!st.Devices.TryGetValue(senderId, out var sender)) { Drop("SENDER_UNKNOWN"); return ItemOutcome.Retry; }
            if (!ItemEnvelope.VerifySignature(item.Envelope, sender.Dik)) { Drop("SIGNATURE_BAD"); return ItemOutcome.Dropped; }
            // a revoked sender's items stay valid only if the revoke entry kept them (accepted before the revocation)
            if (!sender.IsActive && !sender.KeptItems.Contains(item.ItemId)) { Drop("SENDER_REVOKED"); return ItemOutcome.Dropped; }
            if (senderId == DeviceId) { lock (_lock) _processed.Add(id); Accepted(senderId, item.ItemId); return ItemOutcome.Done; }
            if (h.Epoch > st.Epoch) { Drop("EPOCH_AHEAD"); return ItemOutcome.Retry; }
            if (Keys(h.Epoch) is not { } keys) { Drop("EPOCH_UNKNOWN"); return ItemOutcome.Retry; }
            var body = ItemEnvelope.Open(item.Envelope, keys);
            if (body.KnownEpoch > h.Epoch) { Drop("EPOCH_DOWNGRADE"); return ItemOutcome.Dropped; }
            // fork / withholding detection from the sender's roster view
            if (body.RosterSeq > 0)
            {
                var mine = st.HashAt(body.RosterSeq);
                if (mine is not null && mine != body.RosterHead) { Tamper("ROSTER_FORK"); return ItemOutcome.Dropped; }
                if (mine is null) _peerViews.Add((body.RosterSeq, body.RosterHead));
            }
            // "Send to my devices" -> one chosen device: other devices skip it (the target is inside the ciphertext, so the
            // relay / folder cannot see it; every device holds the key, so this is routing, not access control)
            if (body.TargetDeviceId is { Length: > 0 } target && !string.Equals(target, DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _processed.Add(id);
                Accepted(senderId, item.ItemId);
                Log.Event("ITEM_FOR_OTHER_DEVICE");
                return ItemOutcome.Done;
            }
            switch (body.Kind)
            {
                case ItemBody.KindClip:
                    if (!MergeClip(id, senderId, body, r)) return ItemOutcome.Dropped;
                    break;
                case ItemBody.KindTombstone:
                    ApplyTombstone(body, r);
                    break;
                default:
                    Drop("KIND_UNKNOWN");
                    return ItemOutcome.Dropped;
            }
            lock (_lock) _processed.Add(id);
            Accepted(senderId, item.ItemId);
            ReceivedCount++;
            r.Received++;
            Log.Event("ITEM_RECEIVED", h.Bucket);
            return ItemOutcome.Done;
        }
        catch (AccountSyncCryptoException e) { Drop(e.Code); }
        catch (SyncException e) { Drop("SANITIZE_" + e.Kind); }
        catch (Exception e) when (e is RosterException or ArgumentException or FormatException or OverflowException or InvalidOperationException
                                  or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        { Drop("INVALID_" + e.GetType().Name); }
        return ItemOutcome.Dropped;
    }

    private bool MergeClip(string itemId, string senderId, ItemBody body, SyncRoundResult r)
    {
        if (body.Clip is not { } clip || clip.Formats is null) { Drop("BODY_NO_CLIP"); return false; }
        // receiver-side Includes(): file references, internal markers, invalid types and oversize formats never come in
        var o = new SyncOptions { IncludeImages = true, IncludeRichFormats = true };
        var formats = clip.Formats.Where(f => f is not null && f.Data is not null && SyncEngine.Includes(f.Type, f.Data.Length, o)).ToList();
        if (formats.Count == 0) { Drop("NO_SYNCABLE_FORMAT"); return false; }
        if (formats.Count != clip.Formats.Count) clip.Formats = formats;
        // the content hash must describe the formats (it drives dedupe and tombstones)
        if (clip.ContentHash != SyncHash.ContentHash(clip.Formats.Select(f => (f.Type, f.Data)))) { Drop("HASH_MISMATCH"); return false; }
        var groupName = body.GroupName is null ? null : Protocol.CleanLabel(body.GroupName, SyncLimits.MaxNameChars);
        clip.GroupUid = string.IsNullOrEmpty(groupName) ? null : "g1";
        var snap = new SyncSnapshot
        {
            DeviceId = senderId, DeviceName = "", CreatedAt = Now.ToUnixTimeMilliseconds() / 1000.0,
            Groups = clip.GroupUid is null ? [] : [new SyncGroup("g1", groupName!)],
            Clips = [clip],
        };
        var m = _merge.Merge(snap, honourTombstones: true, maxNewClips: null, now: Now);   // runs SyncValidator.Sanitize
        if (m.Tombstoned > 0) { r.Tombstoned++; Log.Event("ITEM_TOMBSTONED"); return true; }
        if (m.Imported > 0)
        {
            r.Merged++;
            if (_merge.LocalIdForHash(clip.ContentHash) is { } localId) Store.SetSyncState(localId, ClipSyncState.Received, itemId);
            if (body.Sensitive) lock (_lock) _sensitiveItems.Add(itemId);
        }
        else if (m.AlreadyPresent > 0 && _merge.LocalIdForHash(clip.ContentHash) is { } present && Store.SyncMeta(present) is { State: ClipSyncState.Local })
        {
            // the same content already arrived another way (e.g. the .dmsync folder sync, or copied on both devices): mark it
            // received so automatic sync does not echo it back as a new item (CF-I2, additive)
            Store.SetSyncState(present, ClipSyncState.Received, itemId);
        }
        return true;
    }

    private void ApplyTombstone(ItemBody body, SyncRoundResult r)
    {
        long? local = null;
        if (body.DeletedItemId is { } del)
        {
            local = Store.ClipIdForSyncItem(del);
            lock (_lock) _processed.Add(del);    // a replay of the deleted item is ignored
        }
        if (local is null && body.DeletedContentHash is { } hash && SyncUtil.IsHash(hash)) local = _merge.LocalIdForHash(hash);
        if (local is { } id) MoveToTrashAndDelete(id, body.DeletedItemId ?? "");
        r.Tombstoned++;
        Log.Event("TOMBSTONE_APPLIED");
    }

    private void MoveToTrashAndDelete(long clipId, string itemId)
    {
        var clip = Store.Clip(clipId);
        if (clip is null || clip.IsLocked) return;
        var formats = Store.UnlockedFormats(clipId);
        if (formats is null) return;
        var sc = new SyncClip
        {
            ContentHash = SyncHash.ContentHash(formats), Date = clip.Date.ToUnixTimeSeconds(), LastPasteDate = clip.LastPasteDate.ToUnixTimeSeconds(),
            Description = clip.Text, QuickPasteText = clip.QuickPasteText, NeverAutoDelete = clip.DontAutoDelete,
            Formats = formats.Select(f => new SyncFormat(f.Type, f.Data)).ToList(),
        };
        var group = clip.ParentId != ClipConstants.TopLevelParent ? Store.Clip(clip.ParentId)?.Text : null;
        _merge.CurrentDigest(Now);                 // index it, so the deletion leaves a 90-day tombstone
        Store.Delete([clipId]);
        _merge.CurrentDigest(Now);                 // records the tombstone (content hash)
        lock (_lock) _trash.Add((itemId, sc, group, Now, Protocol.CleanLabel(clip.Text, 80)));
    }

    private void PurgeTrash()
    {
        lock (_lock) _trash.RemoveAll(t => Now - t.DeletedAt > TimeSpan.FromDays(AccountSyncLimits.TrashDays));
    }

    /// Restores a clip deleted by "Delete everywhere" (here or on another device) within 7 days. Local only.
    public bool RestoreFromTrash(string itemId)
    {
        (string ItemId, SyncClip Clip, string? Group, DateTimeOffset DeletedAt, string Description) t;
        lock (_lock)
        {
            var i = _trash.FindIndex(x => x.ItemId == itemId);
            if (i < 0 || Now - _trash[i].DeletedAt > TimeSpan.FromDays(AccountSyncLimits.TrashDays)) return false;
            t = _trash[i];
            _trash.RemoveAt(i);
        }
        t.Clip.GroupUid = t.Group is null ? null : "g1";
        var snap = new SyncSnapshot { DeviceId = DeviceId, CreatedAt = Now.ToUnixTimeSeconds(), Groups = t.Group is null ? [] : [new SyncGroup("g1", t.Group)], Clips = [t.Clip] };
        var m = _merge.Merge(snap, honourTombstones: false, now: Now);
        Log.Event("TRASH_RESTORED");
        return m.Imported > 0 || m.AlreadyPresent > 0;
    }

    // MARK: outbound

    private async Task PushAutoAsync(SyncRoundResult r)
    {
        var candidates = _backfill.Concat(Store.ClipIdsAfter(_watermark)).Distinct().ToList();
        foreach (var id in candidates)
        {
            if (_tamper) return;
            var meta = Store.SyncMeta(id);
            if (meta is null || meta.State != ClipSyncState.Local) continue;
            var d = OutboundFilter.Evaluate(Store, id, Settings, manual: false, mobile: Device.IsMobile);
            if (!d.Allowed)
            {
                if (d.IsHardExclusion || d.Code == FilterCodes.Sensitive) Store.SetSyncState(id, ClipSyncState.Excluded, null);
                if (d.Code != FilterCodes.NotAClip) Log.Event("ITEM_EXCLUDED_" + d.Code);
                continue;
            }
            if (await SendLockedAsync(id, d).ConfigureAwait(false) == FilterCodes.Allowed) r.Sent++;
        }
        _backfill.Clear();
    }

    /// "Send to my devices" (any mode except Off). A sensitive match needs confirmSensitive (the UI shows the warning).
    /// Returns a filter / result code; never throws for content reasons.
    public Task<string> SendToMyDevicesAsync(long clipId, bool confirmSensitive = false, string? targetDeviceId = null) => Locked(async () =>
    {
        if (!Settings.IsOn) return FilterCodes.ModeOff;
        if (_tamper) return AccountSyncMessages.PossibleTampering;
        if (Status != AccountSyncStatus.Active) return "NOT_ACTIVE";
        var d = OutboundFilter.Evaluate(Store, clipId, Settings, manual: true, confirmSensitive, Device.IsMobile);
        if (!d.Allowed)
        {
            if (d.Code == FilterCodes.NeedsConfirmation) LastMessageCode = AccountSyncMessages.SensitiveNeedsConfirmation;
            return d.Code;
        }
        if (Store.SyncMeta(clipId) is { State: ClipSyncState.Sent }) return FilterCodes.AlreadySent;
        return await SendLockedAsync(clipId, d, targetDeviceId).ConfigureAwait(false);
    });

    private async Task<string> SendLockedAsync(long clipId, OutboundDecision d, string? target = null)
    {
        var st = _roster!;
        var keys = Keys(st.Epoch);
        if (keys is null) { Log.Event("SEND_SKIPPED_NO_KEY"); return "NO_CURRENT_KEY"; }
        var clip = Store.Clip(clipId);
        if (clip is null) return FilterCodes.NotAClip;
        var flags = SyncEngine.StickyFlags(clip);
        var sc = new SyncClip
        {
            ContentHash = SyncHash.ContentHash(d.Formats.Select(f => (f.Type, f.Data))),
            Date = clip.Date.ToUnixTimeSeconds(), LastPasteDate = clip.LastPasteDate.ToUnixTimeSeconds(),
            Description = clip.Text, QuickPasteText = clip.QuickPasteText, NeverAutoDelete = clip.DontAutoDelete,
            StickyTop = flags == "T", StickyLast = flags == "L",
            Formats = d.Formats.Select(f => new SyncFormat(f.Type, f.Data)).ToList(),
        };
        var body = new ItemBody
        {
            Kind = ItemBody.KindClip, Clip = sc, GroupName = d.GroupName, Sensitive = d.Sensitive != SensitiveKind.None, OriginDeviceId = DeviceId,
            TargetDeviceId = target, RosterSeq = st.HeadSeq, RosterHead = st.HeadHash, KnownEpoch = st.Epoch,
        };
        var hasImage = d.Formats.Any(f => ClipTypes.ImageTypes.Contains(f.Type) || f.Type is ClipTypes.Pdf or ClipTypes.RawDib);
        var cap = Math.Min(hasImage ? Settings.ImageItemMaxBytes : Settings.TextItemMaxBytes, AccountSyncLimits.HardItemBytes);
        var itemId = Guid.NewGuid();
        byte[] env;
        try { env = ItemEnvelope.Seal(body, keys, itemId, MyGuid, Now, Sign, cap); }
        catch (AccountSyncCryptoException e) when (e.Code == "ITEM_TOO_LARGE")
        {
            Store.SetSyncState(clipId, ClipSyncState.Excluded, null);
            LastMessageCode = AccountSyncMessages.ItemTooLarge;
            Log.Event("ITEM_EXCLUDED_ITEM_TOO_LARGE");
            return AccountSyncMessages.ItemTooLarge;
        }
        var res = await _relay.PutItemAsync(Session, env, itemId, keys.DedupeTag(sc.ContentHash), Now.AddDays(AccountSyncLimits.ClampRetention(Settings.RetentionDays)), false)
            .ConfigureAwait(false);
        if (res.MessageCode is { } msg) { LastMessageCode = msg; Log.Event("RELAY_TRIMMED_OLDEST", res.TrimmedOldest); }
        if (res.Duplicate)
        {
            Store.SetSyncState(clipId, ClipSyncState.Sent, null);
            Log.Event("ITEM_DUPLICATE_ON_RELAY");
            return FilterCodes.Allowed;
        }
        Store.SetSyncState(clipId, ClipSyncState.Sent, itemId.ToString("D"));
        lock (_lock) _processed.Add(itemId.ToString("D"));
        Accepted(DeviceId, itemId);
        SentCount++;
        Log.Event("ITEM_SENT", ItemEnvelope.ParseHeader(env).Bucket);
        return FilterCodes.Allowed;
    }

    /// "Delete everywhere": signed, encrypted tombstone (the relay cannot see which content was deleted) plus a relay-side
    /// delete of the original blob. The clip goes to this device's Trash (7 days).
    public Task<string> DeleteEverywhereAsync(long clipId) => Locked(async () =>
    {
        RequireActive();
        var st = _roster!;
        var keys = Keys(st.Epoch) ?? throw new AccountSyncException("NO_CURRENT_KEY");
        var meta = Store.SyncMeta(clipId) ?? throw new AccountSyncException("NOT_A_CLIP");
        if (Store.UnlockedFormats(clipId) is not { } formats) throw new AccountSyncException("CLIP_LOCKED");
        var hash = SyncHash.ContentHash(formats);
        var body = new ItemBody
        {
            Kind = ItemBody.KindTombstone, DeletedItemId = meta.ItemId, DeletedContentHash = hash, OriginDeviceId = DeviceId,
            RosterSeq = st.HeadSeq, RosterHead = st.HeadHash, KnownEpoch = st.Epoch,
        };
        var tombId = Guid.NewGuid();
        var env = ItemEnvelope.Seal(body, keys, tombId, MyGuid, Now, Sign);
        await _relay.PutItemAsync(Session, env, tombId, "tomb-" + tombId.ToString("N"), Now.AddDays(AccountSyncLimits.HardMaxRetentionDays), false).ConfigureAwait(false);
        if (meta.ItemId is { } orig && Guid.TryParse(orig, out var g)) await _relay.DeleteItemAsync(Session, g).ConfigureAwait(false);
        lock (_lock) _processed.Add(tombId.ToString("D"));
        Accepted(DeviceId, tombId);
        MoveToTrashAndDelete(clipId, meta.ItemId ?? "");
        Log.Event("DELETED_EVERYWHERE");
        return meta.ItemId ?? "";
    });

    /// True when the clip came from another device with the sender's sensitive flag (mobile writes it with
    /// IS_SENSITIVE / localOnly + expiry).
    public bool IsSensitiveReceived(long clipId)
    {
        if (Store.SyncMeta(clipId) is not { State: ClipSyncState.Received, ItemId: { } id }) return false;
        lock (_lock) return _sensitiveItems.Contains(id);
    }
}
