using System.Security.Cryptography;
using System.Text;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.InMemory;

namespace ClipFox.Core.Tests;

/// Synthetic identities and payloads of design §14.1. No real address, no real credential.
internal static class Synth
{
    public const string Alice = "alice@clipfox.test", Bob = "bob@clipfox.test", Mallory = "mallory@clipfox.test", Unverified = "unverified@clipfox.test";
    public static string Text(int n) => $"CF-SYNTH-TEXT-{n:D4}";
    public static string Link(int n) => $"https://example.com/cf/{n:D4}";
    public static string Canary(int n) => $"CF-CANARY-{new Guid(n, 0x1d2c, 0x4b3a, 0x99, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22):D}";
    public static string WithCanary(string s, int n) => $"{s} {Canary(n)}";

    /// A tiny synthetic PNG-typed blob (the sync layer treats formats as opaque bytes).
    public static byte[] Png(int seed, int size = 64)
    {
        var r = new SplitMix64((ulong)seed);
        var b = new byte[size];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        for (var i = 0; i < size; i++) b[i] = i < 8 ? sig[i] : (byte)r.Next();
        return b;
    }

    public static string RandomText(int chars, ulong seed)
    {
        const string a = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var r = new SplitMix64(seed);
        var sb = new StringBuilder(chars);
        for (var i = 0; i < chars; i++) sb.Append(a[(int)(r.Next() % 64)]);
        return sb.ToString();
    }
}

/// Decorator over the in-memory relay that misbehaves on request (design §13.2): drop, duplicate, reorder, delay, tamper
/// (bit flip), replay, withhold roster entries, fork roster per device, stale cursor. Switchable per test and per device.
internal sealed class ChaosRelay(FakeIdentityProvider identity, ISyncClock clock, InProcessPushChannel push) : InMemoryRelay(identity, clock, push)
{
    public Func<string?, bool> AppliesTo = _ => true;              // device id filter
    public bool Duplicate, Reorder, StaleCursor;
    public Func<StoredItem, bool>? DropWhen;
    public int DelayRounds;                                         // hide items for N GetItems calls after they appear
    public Func<byte[], byte[]>? TamperEnvelope;
    public readonly List<StoredItem> ReplayQueue = [];
    public readonly Dictionary<string, long> WithholdRosterFrom = new(StringComparer.Ordinal);   // device -> first hidden seq
    public readonly Dictionary<string, List<SignedRosterEntry>> ForkRoster = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<SignedRosterEntry>> RollbackRoster = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, int> _seenCount = new();

    public override async Task<IReadOnlyList<SignedRosterEntry>> GetRosterAsync(AccountSession s, long afterSeq, CancellationToken ct = default)
    {
        var real = await base.GetRosterAsync(s, afterSeq, ct);
        var dev = DeviceOf(s);
        if (dev is null) return real;
        if (ForkRoster.TryGetValue(dev, out var fork)) return fork;
        if (RollbackRoster.TryGetValue(dev, out var rb)) return rb;
        if (WithholdRosterFrom.TryGetValue(dev, out var from)) return real.Where(e => e.Parse().Seq < from).ToList();
        return real;
    }

    public override async Task<ItemPage> GetItemsAsync(AccountSession s, string? cursor, CancellationToken ct = default)
    {
        var dev = DeviceOf(s);
        if (!AppliesTo(dev)) return await base.GetItemsAsync(s, cursor, ct);
        var page = await base.GetItemsAsync(s, StaleCursor ? null : cursor, ct);
        IEnumerable<StoredItem> items = page.Items;
        if (DelayRounds > 0)
            items = items.Where(i => { var n = _seenCount[i.ItemId] = _seenCount.GetValueOrDefault(i.ItemId) + 1; return n > DelayRounds; }).ToList();
        if (DropWhen is { } drop) items = items.Where(i => !drop(i));
        if (TamperEnvelope is { } t) items = items.Select(i => i with { Envelope = t((byte[])i.Envelope.Clone()) });
        var list = items.ToList();
        if (Duplicate) list = list.SelectMany(i => new[] { i, i }).ToList();
        if (ReplayQueue.Count > 0) list.AddRange(ReplayQueue);
        if (Reorder) list.Reverse();
        return page with { Items = list, Cursor = DelayRounds > 0 && list.Count < page.Items.Count ? (cursor ?? "0") : page.Cursor };
    }
}

/// A device with valid keys that sends hostile items (design §13.2 MaliciousDevice): it signs with its real DIK and seals with
/// the real SRK, so the receiver's signature and decryption checks pass and only Sanitize / caps can stop the payload.
internal sealed class MaliciousDevice(SimDevice device, InMemoryRelay relay, string accountId)
{
    public EpochKeys CurrentKeys()
    {
        var epoch = device.Engine.Roster!.Epoch;
        return new EpochKeys(epoch, device.Keys.GetSecret(device.DeviceId, "srk-" + epoch)!);
    }

    public Guid Send(ItemBody body, DateTimeOffset now, uint? epochOverride = null, EpochKeys? keys = null)
    {
        var k = keys ?? CurrentKeys();
        var st = device.Engine.Roster!;
        body.RosterSeq = st.HeadSeq;
        body.RosterHead = st.HeadHash;
        body.KnownEpoch = epochOverride ?? k.Epoch;
        var id = Guid.NewGuid();
        var env = ItemEnvelope.Seal(body, k, id, Guid.ParseExact(device.DeviceId, "D"), now, d => device.Keys.Sign(device.DeviceId, d));
        relay.InjectItem(accountId, env, id, now.AddDays(30));
        return id;
    }

    /// Seals raw (already serialised) body bytes, e.g. a decompression bomb.
    public Guid SendRawJson(byte[] json, DateTimeOffset now)
    {
        var k = CurrentKeys();
        var compressed = ItemEnvelope.Deflate(json);
        var bucket = ItemEnvelope.BucketFor(4L + compressed.Length);
        var padded = new byte[ItemEnvelope.Buckets[bucket]];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(padded, (uint)compressed.Length);
        compressed.CopyTo(padded, 4);
        // reuse Seal's layout by sealing a placeholder, then replacing the content (keeps the code path honest: signature
        // and AEAD are recomputed over the hostile plaintext)
        var id = Guid.NewGuid();
        var ik = RandomNumberGenerator.GetBytes(32);
        var output = new byte[ItemEnvelope.HeaderLength + padded.Length + 16 + 64];
        var s = output.AsSpan();
        "CFIT"u8.CopyTo(s);
        s[4] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(s[5..], k.Epoch);
        ItemEnvelope.GuidBytes(id).CopyTo(s[9..]);
        ItemEnvelope.GuidBytes(Guid.ParseExact(device.DeviceId, "D")).CopyTo(s[25..]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(s[41..], (ulong)now.ToUnixTimeMilliseconds());
        s[49] = (byte)bucket;
        var wn = RandomNumberGenerator.GetBytes(12);
        wn.CopyTo(s[50..]);
        Aead.Seal(k.ItemWrapKey, wn, ik, ItemEnvelope.WrapAad(id, k.Epoch)).CopyTo(s[62..]);
        var nonce = RandomNumberGenerator.GetBytes(12);
        nonce.CopyTo(s[110..]);
        using (var g = new AesGcm(ik, 16))
            g.Encrypt(nonce, padded, s.Slice(122, padded.Length), s.Slice(122 + padded.Length, 16), s[..122]);
        device.Keys.Sign(device.DeviceId, output[..^64]).CopyTo(s[^64..]);
        relay.InjectItem(accountId, output, id, now.AddDays(30));
        return id;
    }
}

/// Fake mobile clipboard that counts every access (T-P1).
internal sealed class FakeMobileClipboard : IMobileClipboard
{
    public string? Content = "CF-SYNTH-TEXT-0700 on the phone clipboard";
    public int Reads, Writes;
    public ClipboardWriteFlags LastFlags;
    public TimeSpan? LastExpiry;
    public string? LastWritten;
    public string? ReadText() { Reads++; return Content; }
    public void WriteText(string text, ClipboardWriteFlags flags, TimeSpan? expiresAfter) { Writes++; LastWritten = text; LastFlags = flags; LastExpiry = expiresAfter; }
}

/// Base for engine tests: a hub on temp SQLite files under the test temp dir.
public abstract class AccountSyncTestBase : IDisposable
{
    internal readonly string Dir = TestUtil.TempDir();
    private readonly List<LoopbackHub> _hubs = [];

    internal LoopbackHub NewHub(bool chaos = false, bool files = true)
    {
        var hub = new LoopbackHub(files ? Path.Combine(Dir, "hub" + _hubs.Count) : null,
            chaos ? (i, c, p) => new ChaosRelay(i, c, p) : null);
        _hubs.Add(hub);
        return hub;
    }

    internal static string AliceAccount => FakeIdentityProvider.AccountIdFor(Synth.Alice);

    internal static List<string> Texts(SimDevice d) => d.Store.Clips(new ClipFilter { Limit = 0 }).Select(c => c.Text).ToList();

    internal static bool Has(SimDevice d, string text) => Texts(d).Contains(text);

    internal static int CountOf(SimDevice d, string text) => Texts(d).Count(t => t == text);

    /// alice-win (first device) + the given extra devices approved by alice-win; all synced.
    internal static async Task<(SimDevice First, List<SimDevice> Others, string RecoveryKey)> AliceAsync(LoopbackHub hub, params string[] others)
    {
        var win = hub.AddDevice("alice-win", "windows");
        var rk = await hub.CreateAccountAsync(win, Synth.Alice);
        var list = new List<SimDevice>();
        foreach (var name in others)
        {
            var platform = name.Contains("mac") ? "macos" : name.Contains("android") ? "android" : name.Contains("iphone") ? "ios" : "windows";
            var d = hub.AddDevice(name, platform);
            await hub.JoinAsync(d, win, Synth.Alice);
            list.Add(d);
        }
        await hub.RoundAsync();
        return (win, list, rk);
    }

    /// T-L1 scan: content needles must never appear in any log / counter / message code, nor in plaintext anywhere the relay
    /// stores data. Runs at the end of EVERY engine test (Dispose), so the whole account-sync suite is covered.
    internal static readonly string[] ContentNeedles =
    [
        "CF-CANARY-", "CF-SYNTH-TEXT-", "CF-SYNTH-IMG-", "example.com/cf/", AccountSyncFilterTests.Samples.Card, "4111111111111111",
        AccountSyncFilterTests.Samples.Iban, "GB82WEST", AccountSyncFilterTests.Samples.AwsDocKey, AccountSyncFilterTests.Samples.GitHubLike,
        "PRIVATE KEY", AccountSyncFilterTests.Samples.Jwt,
    ];

    internal static readonly string[] LogOnlyNeedles = [Synth.Alice, Synth.Bob, Synth.Mallory, Synth.Unverified, "@clipfox.test"];

    internal static List<string> LeakScan(LoopbackHub hub)
    {
        var hits = new List<string>();
        var texts = new List<(string Where, string Text)>();
        foreach (var d in hub.Devices)
        {
            texts.AddRange(d.Engine.Log.Lines.Select(l => ($"log:{d.Name}", l)));
            texts.AddRange(d.Engine.DropCounters.Keys.Select(k => ($"drops:{d.Name}", k)));
            if (d.Engine.LastMessageCode is { } m) texts.Add(($"message:{d.Name}", m));
        }
        texts.AddRange(hub.Relay.Log.Select(l => ("relay-log", l)));
        foreach (var (where, text) in texts)
            foreach (var n in ContentNeedles.Concat(LogOnlyNeedles))
                if (text.Contains(n, StringComparison.OrdinalIgnoreCase)) hits.Add($"{where}: {n}");
        var needleBytes = ContentNeedles.Select(n => (n, Encoding.UTF8.GetBytes(n))).ToList();
        foreach (var blob in hub.Relay.RawDump())
            foreach (var (n, b) in needleBytes)
                if (blob.AsSpan().IndexOf(b) >= 0) hits.Add($"relay-storage: {n}");
        return hits;
    }

    public void Dispose()
    {
        var leaks = _hubs.SelectMany(LeakScan).Distinct().ToList();
        foreach (var h in _hubs) h.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { }
        GC.SuppressFinalize(this);
        Assert.True(leaks.Count == 0, "T-L1 leak scan: " + string.Join("; ", leaks));
    }
}
