// TEST / DEMO adapters for account sync (design §13.2). They run in-process and open NO socket: no HttpClient, no
// System.Net types, no DNS. They exist so the engine can be tested end to end and so the Settings "Account sync
// (preview)" demo can run with "no server, nothing leaves this PC". They are NOT a production relay or sign-in.
using System.Security.Cryptography;
using System.Text;

namespace ClipFox.Core.AccountSync.InMemory;

/// Test clock (advance TTLs, pending-join expiry).
public sealed class FakeClock(DateTimeOffset start) : ISyncClock
{
    private readonly object _lock = new();
    private DateTimeOffset _now = start;
    public FakeClock() : this(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero)) { }
    public DateTimeOffset UtcNow { get { lock (_lock) return _now; } }
    public void Advance(TimeSpan by) { lock (_lock) _now += by; }
}

/// Fake sign-in: only addresses on the reserved ".test" TLD (RFC 2606 / 6761) are accepted. unverified@clipfox.test
/// signs in with EmailVerified = false. No real address is ever used.
public sealed class FakeIdentityProvider : IIdentityProvider
{
    public const string UnverifiedAddress = "unverified@clipfox.test";
    private readonly object _lock = new();
    private readonly Dictionary<string, (string AccountId, bool Verified)> _tokens = new(StringComparer.Ordinal);

    public static string AccountIdFor(string email) =>
        "acct-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant())))[..16];

    public Task<AccountSession> SignInAsync(string email, CancellationToken ct = default)
    {
        var e = (email ?? "").Trim().ToLowerInvariant();
        var at = e.IndexOf('@');
        if (at <= 0 || !e.EndsWith(".test", StringComparison.Ordinal) || e.IndexOf('@', at + 1) >= 0)
            throw new AccountSyncException("EMAIL_NOT_ALLOWED_IN_TEST");
        var verified = e != UnverifiedAddress;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var acct = AccountIdFor(e);
        lock (_lock) _tokens[token] = (acct, verified);
        return Task.FromResult(new AccountSession(acct, token, verified));
    }

    /// Relay-side token check.
    public bool Validate(AccountSession s, out bool verified)
    {
        lock (_lock)
        {
            if (_tokens.TryGetValue(s.DeviceToken, out var t) && t.AccountId == s.AccountId) { verified = t.Verified; return true; }
        }
        verified = false;
        return false;
    }
}

/// Real P-256 keys kept in memory (stand-in for hardware-backed key stores). Destroy simulates a lost device.
public sealed class InMemoryKeyStore : IDeviceKeyStore, IDisposable
{
    private sealed class Entry
    {
        public ECDsa? Dik;
        public ECDiffieHellman? Dek;
        public readonly Dictionary<string, byte[]> Secrets = new(StringComparer.Ordinal);
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _devices = new(StringComparer.Ordinal);

    private Entry Get(string id) => _devices.TryGetValue(id, out var e) ? e : _devices[id] = new Entry();

    public bool Has(string deviceId) { lock (_lock) return _devices.TryGetValue(deviceId, out var e) && e.Dik is not null; }

    public DevicePublicKeys GetOrCreate(string deviceId)
    {
        lock (_lock)
        {
            var e = Get(deviceId);
            e.Dik ??= ECDsa.Create(ECCurve.NamedCurves.nistP256);
            e.Dek ??= ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            return new DevicePublicKeys(P256.PublicKey(e.Dik), P256.PublicKey(e.Dek));
        }
    }

    public byte[] Sign(string deviceId, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var e) || e.Dik is null) throw new AccountSyncException("NO_DEVICE_KEY");
            return P256.Sign(e.Dik, data);
        }
    }

    public byte[] OpenHpke(string deviceId, ReadOnlySpan<byte> enc, ReadOnlySpan<byte> ct, ReadOnlySpan<byte> info, ReadOnlySpan<byte> aad)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var e) || e.Dek is null) throw new AccountSyncException("NO_DEVICE_KEY");
            return Hpke.ClipFox.Open(enc, e.Dek, info, aad, ct);
        }
    }

    public void PutSecret(string deviceId, string name, byte[] value) { lock (_lock) Get(deviceId).Secrets[name] = (byte[])value.Clone(); }

    public byte[]? GetSecret(string deviceId, string name)
    {
        lock (_lock) return _devices.TryGetValue(deviceId, out var e) && e.Secrets.TryGetValue(name, out var v) ? (byte[])v.Clone() : null;
    }

    public IReadOnlyList<string> SecretNames(string deviceId) { lock (_lock) return _devices.TryGetValue(deviceId, out var e) ? [.. e.Secrets.Keys] : []; }

    public void Destroy(string deviceId)
    {
        lock (_lock)
        {
            if (!_devices.Remove(deviceId, out var e)) return;
            e.Dik?.Dispose();
            e.Dek?.Dispose();
            foreach (var v in e.Secrets.Values) CryptographicOperations.ZeroMemory(v);
        }
    }

    public void Dispose() { lock (_lock) foreach (var id in _devices.Keys.ToList()) Destroy(id); }
}

/// Synchronous in-process push: an opaque poke with the account id only.
public sealed class InProcessPushChannel : IPushChannel
{
    public event Action<string>? Poked;
    public int PokeCount { get; private set; }
    public void Poke(string accountId) { PokeCount++; Poked?.Invoke(accountId); }
}
