// TEST / DEMO relay (design §13.2): a dictionary-backed copy of the relay rules, in-process, NO socket.
// Rules: verified sessions only; per-device session binding; revocation drops the device's sessions; roster prev-hash check
// (and nothing else: the relay cannot judge signatures it is not trusted with); item quotas (oldest dropped first, with a
// user-visible message code), TTL via ISyncClock (hard max 90 days), item size cap, dedupe tags; join requests limited to
// 3 pending per account with a 15-minute TTL and a deny list; device cap 20. The relay log holds op, status and the opaque
// account id only (no bodies, no email).

namespace ClipFox.Core.AccountSync.InMemory;

public class InMemoryRelay : ISyncTransport
{
    public const int PageSize = 500;

    private sealed class Account
    {
        public readonly List<SignedRosterEntry> Roster = [];
        public readonly Dictionary<string, (SignedJoinRequest Req, DateTimeOffset Expires)> Pending = new(StringComparer.Ordinal);
        public readonly HashSet<string> Denied = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<KeyWrap>> Wraps = new(StringComparer.Ordinal);
        public readonly List<StoredItem> Items = [];
        public readonly HashSet<string> RosterDevices = new(StringComparer.Ordinal);   // active ids parsed from entries
        public readonly HashSet<string> RevokedDevices = new(StringComparer.Ordinal);
        public RecoveryRecord? Recovery;
        public long NextSeq = 1;
        public int MaxItems = AccountSyncLimits.DefaultMaxItems;
    }

    private readonly object _lock = new();
    private readonly FakeIdentityProvider _identity;
    private readonly ISyncClock _clock;
    private readonly InProcessPushChannel? _push;
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessionDevice = new(StringComparer.Ordinal);   // token -> device id
    private readonly HashSet<string> _droppedSessions = new(StringComparer.Ordinal);
    private readonly List<string> _log = [];

    public InMemoryRelay(FakeIdentityProvider identity, ISyncClock clock, InProcessPushChannel? push = null)
    {
        _identity = identity;
        _clock = clock;
        _push = push;
    }

    /// Every API call (T-A1 asserts 0 before "Turn on").
    public int CallCount { get; private set; }
    public IReadOnlyList<string> Log { get { lock (_lock) return [.. _log]; } }

    private void Write(string op, string status, string? account) => _log.Add($"{op} {status} acct={account ?? "-"}");

    private Account Acc(string id) => _accounts.TryGetValue(id, out var a) ? a : _accounts[id] = new Account();

    /// Validates the session (verified, not dropped) and runs `body` under the lock.
    private T Call<T>(string op, AccountSession s, Func<Account, T> body, bool needsDevice = true)
    {
        lock (_lock)
        {
            CallCount++;
            if (!_identity.Validate(s, out var verified)) { Write(op, "401", null); throw new RelayException("SESSION_INVALID"); }
            if (!verified) { Write(op, "403-unverified", s.AccountId); throw new RelayException("EMAIL_NOT_VERIFIED"); }
            if (_droppedSessions.Contains(s.DeviceToken)) { Write(op, "401-revoked", s.AccountId); throw new RelayException("SESSION_REVOKED"); }
            if (needsDevice && !_sessionDevice.ContainsKey(s.DeviceToken)) { Write(op, "409-unbound", s.AccountId); throw new RelayException("SESSION_UNBOUND"); }
            var a = Acc(s.AccountId);
            Purge(a);
            try
            {
                var r = body(a);
                Write(op, "200", s.AccountId);
                return r;
            }
            catch (RelayException e) { Write(op, "4xx-" + e.Code, s.AccountId); throw; }
        }
    }

    private Task Done(string op, AccountSession s, Action<Account> body, bool needsDevice = true) =>
        Task.FromResult(Call(op, s, a => { body(a); return 0; }, needsDevice));

    private void Purge(Account a)
    {
        var now = _clock.UtcNow;
        a.Items.RemoveAll(i => i.ExpiresAt <= now);
        foreach (var k in a.Pending.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToList()) a.Pending.Remove(k);
    }

    private string Device(AccountSession s) => _sessionDevice[s.DeviceToken];

    /// Device bound to a session, or null (for test decorators that act per device).
    protected string? DeviceOf(AccountSession s) { lock (_lock) return _sessionDevice.TryGetValue(s.DeviceToken, out var d) ? d : null; }

    // MARK: test / chaos hooks (bypass sessions; simulate a malicious or broken relay)

    public void SetMaxItems(string accountId, int maxItems) { lock (_lock) Acc(accountId).MaxItems = Math.Clamp(maxItems, 1, AccountSyncLimits.HardMaxItems); }
    public IReadOnlyList<StoredItem> RawItems(string accountId) { lock (_lock) { var a = Acc(accountId); Purge(a); return [.. a.Items]; } }
    public IReadOnlyList<SignedRosterEntry> RawRoster(string accountId) { lock (_lock) return [.. Acc(accountId).Roster]; }
    public IReadOnlyList<KeyWrap> RawWraps(string accountId, string deviceId) { lock (_lock) return Acc(accountId).Wraps.TryGetValue(deviceId, out var l) ? [.. l] : []; }
    public int PendingCount(string accountId) { lock (_lock) { var a = Acc(accountId); Purge(a); return a.Pending.Count; } }
    public bool HasAccountData(string accountId) { lock (_lock) return _accounts.TryGetValue(accountId, out var a) && (a.Roster.Count > 0 || a.Items.Count > 0); }

    /// Everything the relay stores, as raw bytes (for the T-L1 leak scan: what an operator / attacker with the database sees).
    public IReadOnlyList<byte[]> RawDump()
    {
        lock (_lock)
        {
            var all = new List<byte[]>();
            foreach (var (id, a) in _accounts)
            {
                all.Add(System.Text.Encoding.UTF8.GetBytes(id));
                all.AddRange(a.Roster.SelectMany(e => new[] { e.Body, e.Sig, e.CoSig ?? [] }));
                all.AddRange(a.Pending.Values.Select(p => p.Req.Body));
                all.AddRange(a.Wraps.Values.SelectMany(l => l).Select(w => w.Body));
                all.AddRange(a.Items.SelectMany(i => new[] { i.Envelope, System.Text.Encoding.UTF8.GetBytes(i.DedupeTag) }));
                if (a.Recovery is { } r) { all.Add(r.Box); all.AddRange(r.Wraps.Select(w => w.Body)); }
            }
            return all;
        }
    }

    /// A malicious relay inserting an envelope that no session posted.
    public void InjectItem(string accountId, byte[] envelope, Guid itemId, DateTimeOffset expiresAt)
    {
        lock (_lock)
        {
            var a = Acc(accountId);
            a.Items.Add(new StoredItem(a.NextSeq++, itemId, envelope, "injected-" + a.NextSeq, expiresAt));
        }
    }

    public void InjectWrap(string accountId, string deviceId, KeyWrap w)
    {
        lock (_lock)
        {
            var a = Acc(accountId);
            if (!a.Wraps.TryGetValue(deviceId, out var l)) a.Wraps[deviceId] = l = [];
            l.Add(w);
        }
    }

    // MARK: ISyncTransport

    public virtual Task RegisterDeviceAsync(AccountSession s, string deviceId, CancellationToken ct = default) =>
        Done("register", s, a =>
        {
            if (a.RevokedDevices.Contains(deviceId)) throw new RelayException("DEVICE_REVOKED");
            _sessionDevice[s.DeviceToken] = deviceId;
        }, needsDevice: false);

    public virtual Task<IReadOnlyList<SignedRosterEntry>> GetRosterAsync(AccountSession s, long afterSeq, CancellationToken ct = default) =>
        Task.FromResult(Call("roster.get", s, a => (IReadOnlyList<SignedRosterEntry>)a.Roster.Skip((int)Math.Clamp(afterSeq, 0, a.Roster.Count)).ToList(), needsDevice: false));

    public virtual Task AppendRosterAsync(AccountSession s, SignedRosterEntry e, CancellationToken ct = default) =>
        Done("roster.append", s, a =>
        {
            if (e.Body is null || e.Body.Length > SignedRosterEntry.MaxBodyBytes) throw new RelayException("ENTRY_TOO_LARGE");
            RosterEntry parsed;
            try { parsed = e.Parse(); } catch (RosterException) { throw new RelayException("ENTRY_BAD"); }
            var head = a.Roster.Count == 0 ? SignedRosterEntry.GenesisPrevHash : a.Roster[^1].Hash;
            if (parsed.PrevHash != head || parsed.Seq != a.Roster.Count + 1 || parsed.AccountId != s.AccountId) throw new RelayException("ROSTER_CONFLICT");
            switch (parsed.Type)
            {
                case RosterTypes.Genesis or RosterTypes.Add when parsed.DeviceId is { } id:
                    if (a.RosterDevices.Count >= AccountSyncLimits.HardMaxDevices) throw new RelayException("DEVICE_LIMIT");
                    a.RosterDevices.Add(id);
                    break;
                case RosterTypes.Revoke when parsed.DeviceId is { } rid:
                    a.RosterDevices.Remove(rid);
                    a.RevokedDevices.Add(rid);
                    // defence in depth (not the security boundary): drop the revoked device's sessions and mailbox
                    foreach (var (tok, dev) in _sessionDevice.Where(kv => kv.Value == rid).ToList()) { _droppedSessions.Add(tok); _sessionDevice.Remove(tok); }
                    a.Wraps.Remove(rid);
                    break;
            }
            a.Roster.Add(e);
            _push?.Poke(s.AccountId);
        }, needsDevice: false);

    public virtual Task PostJoinRequestAsync(AccountSession s, SignedJoinRequest r, CancellationToken ct = default) =>
        Done("join.post", s, a =>
        {
            JoinRequest jr;
            try { jr = r.Verify(); } catch (RosterException) { throw new RelayException("JOIN_BAD"); }
            if (jr.AccountId != s.AccountId) throw new RelayException("JOIN_BAD");
            if (a.Denied.Contains(jr.DeviceId)) throw new RelayException("JOIN_DENIED");
            if (!a.Pending.ContainsKey(jr.DeviceId) && a.Pending.Count >= AccountSyncLimits.MaxPendingJoins) throw new RelayException("PENDING_LIMIT");
            a.Pending[jr.DeviceId] = (r, _clock.UtcNow + AccountSyncLimits.PendingJoinTtl);
            _push?.Poke(s.AccountId);
        });

    public virtual Task<IReadOnlyList<SignedJoinRequest>> PendingJoinsAsync(AccountSession s, CancellationToken ct = default) =>
        Task.FromResult(Call("join.list", s, a => (IReadOnlyList<SignedJoinRequest>)a.Pending.Values.Select(p => p.Req).ToList()));

    public virtual Task DenyJoinAsync(AccountSession s, string deviceId, CancellationToken ct = default) =>
        Done("join.deny", s, a => { a.Pending.Remove(deviceId); a.Denied.Add(deviceId); });

    public virtual Task RemoveJoinAsync(AccountSession s, string deviceId, CancellationToken ct = default) =>
        Done("join.remove", s, a => a.Pending.Remove(deviceId));

    public virtual Task PutWrapAsync(AccountSession s, string toDeviceId, KeyWrap w, CancellationToken ct = default) =>
        Done("wrap.put", s, a =>
        {
            if (w.Body is null || w.Body.Length > KeyWrap.MaxBodyBytes) throw new RelayException("WRAP_TOO_LARGE");
            if (a.RevokedDevices.Contains(toDeviceId)) throw new RelayException("DEVICE_REVOKED");
            if (!a.Wraps.TryGetValue(toDeviceId, out var l)) a.Wraps[toDeviceId] = l = [];
            if (l.Count >= 256) l.RemoveAt(0);
            l.Add(w);
        });

    public virtual Task<IReadOnlyList<KeyWrap>> GetWrapsAsync(AccountSession s, CancellationToken ct = default) =>
        Task.FromResult(Call("wrap.get", s, a => (IReadOnlyList<KeyWrap>)(a.Wraps.TryGetValue(Device(s), out var l) ? l.ToList() : [])));

    public virtual Task DeleteWrapsForAsync(AccountSession s, string deviceId, CancellationToken ct = default) =>
        Done("wrap.delete", s, a => a.Wraps.Remove(deviceId));

    public virtual Task<PutItemResult> PutItemAsync(AccountSession s, byte[] envelope, Guid itemId, string dedupeTag, DateTimeOffset expiresAt, bool replace, CancellationToken ct = default) =>
        Task.FromResult(Call("item.put", s, a =>
        {
            if (envelope is null || envelope.Length > ItemEnvelope.MaxEnvelopeBytes) throw new RelayException(AccountSyncMessages.ItemTooLarge);
            var now = _clock.UtcNow;
            var exp = expiresAt > now.AddDays(AccountSyncLimits.HardMaxRetentionDays) ? now.AddDays(AccountSyncLimits.HardMaxRetentionDays) : expiresAt;
            if (exp <= now) throw new RelayException("EXPIRES_IN_PAST");
            var existing = a.Items.FindIndex(i => i.ItemId == itemId);
            if (existing >= 0)
            {
                if (!replace) return new PutItemResult(false, true, 0);
                var old = a.Items[existing];
                a.Items[existing] = old with { Envelope = envelope, DedupeTag = dedupeTag, ExpiresAt = exp };
                return new PutItemResult(true, false, 0);
            }
            if (a.Items.Any(i => i.DedupeTag == dedupeTag)) return new PutItemResult(false, true, 0);
            a.Items.Add(new StoredItem(a.NextSeq++, itemId, envelope, dedupeTag, exp));
            var trimmed = 0;
            while (a.Items.Count > a.MaxItems) { a.Items.RemoveAt(0); trimmed++; }   // oldest first
            _push?.Poke(s.AccountId);
            return new PutItemResult(true, false, trimmed);
        }));

    public virtual Task<ItemPage> GetItemsAsync(AccountSession s, string? cursor, CancellationToken ct = default) =>
        Task.FromResult(Call("item.get", s, a =>
        {
            var after = long.TryParse(cursor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var c) ? c : 0;
            var page = a.Items.Where(i => i.Seq > after).OrderBy(i => i.Seq).Take(PageSize + 1).ToList();
            var more = page.Count > PageSize;
            if (more) page.RemoveAt(PageSize);
            var next = page.Count > 0 ? page[^1].Seq : after;
            return new ItemPage(page, next.ToString(System.Globalization.CultureInfo.InvariantCulture), more);
        }));

    public virtual Task DeleteItemAsync(AccountSession s, Guid itemId, CancellationToken ct = default) =>
        Done("item.delete", s, a => a.Items.RemoveAll(i => i.ItemId == itemId));

    public virtual Task PutRecoveryAsync(AccountSession s, RecoveryRecord r, CancellationToken ct = default) =>
        Done("recovery.put", s, a =>
        {
            if (r.Box.Length > 16 * 1024 || r.Wraps.Count > 512) throw new RelayException("RECOVERY_TOO_LARGE");
            a.Recovery = r.Clone();
        });

    public virtual Task<RecoveryRecord?> GetRecoveryAsync(AccountSession s, CancellationToken ct = default) =>
        Task.FromResult(Call("recovery.get", s, a => a.Recovery?.Clone(), needsDevice: false));
}
