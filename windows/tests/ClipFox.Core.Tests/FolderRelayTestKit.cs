using System.Text;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.FolderRelay;
using ClipFox.Core.AccountSync.InMemory;

namespace ClipFox.Core.Tests;

/// Test directories for the folder-relay tests: D:/tmp/clipfox-i2-tests/<guid> (override with CLIPFOX_I2_TEST_ROOT). Never
/// Path.GetTempPath(). Without a D: drive the root falls back to a folder next to the test binaries.
internal static class FolderTestDirs
{
    public static string Root
    {
        get
        {
            if (Environment.GetEnvironmentVariable("CLIPFOX_I2_TEST_ROOT") is { Length: > 0 } r) return r;
            if (OperatingSystem.IsWindows() && Directory.Exists("D:\\")) return "D:\\tmp\\clipfox-i2-tests";
            return Path.Combine(AppContext.BaseDirectory, "clipfox-i2-tests");
        }
    }

    public static string New()
    {
        var d = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    public static void Delete(string dir)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var i = 0; i < 5; i++)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }
}

/// Shared "real" time; each simulated device sees it through its own offset (clock skew tests).
internal sealed class SharedClock
{
    private readonly object _lock = new();
    private DateTimeOffset _now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    public DateTimeOffset UtcNow { get { lock (_lock) return _now; } }
    public void Advance(TimeSpan by) { lock (_lock) _now += by; }
}

internal sealed class OffsetClock(SharedClock shared, TimeSpan offset) : ISyncClock
{
    public TimeSpan Offset { get; set; } = offset;
    public DateTimeOffset UtcNow => shared.UtcNow + Offset;
}

/// One simulated device on the folder relay: own ClipStore (SQLite file in its private dir), own key store, own transport
/// instance and clock; it shares ONLY the chosen folder with the others.
internal sealed class FolderDevice : IDisposable
{
    public required string Name { get; init; }
    public required string PrivateDir { get; init; }
    public required string DeviceId { get; init; }
    public required ClipStore Store { get; init; }
    public required IDeviceKeyStore Keys { get; set; }
    public required AccountSyncSettings Settings { get; init; }
    public required OffsetClock Clock { get; init; }
    public required FolderRelayOptions Options { get; init; }
    public required FolderRelayTransport Transport { get; set; }
    public required AccountSyncEngine Engine { get; set; }
    public IAccountSyncStateStore? State { get; init; }

    public long AddText(string text, string sourceApp = "test.exe", long parent = ClipConstants.TopLevelParent)
    {
        var r = Store.AddClip([new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(text))], text.Length > 500 ? text[..500] : text, sourceApp, parent);
        return r.Id;
    }

    public List<string> Texts() => Store.Clips(new ClipFilter { Limit = 0 }).Select(c => c.Text).ToList();
    public bool Has(string text) => Texts().Contains(text);
    public int CountOf(string text) => Texts().Count(t => t == text);

    public void Dispose()
    {
        Store.Dispose();
        (Keys as IDisposable)?.Dispose();
    }
}

internal sealed class FolderHub : IDisposable
{
    public const string Label = "alice@clipfox.test";
    public string Dir { get; } = FolderTestDirs.New();
    public string Shared => Path.Combine(Dir, "shared");
    public SharedClock Clock { get; } = new();
    private readonly List<FolderDevice> _devices = [];
    public IReadOnlyList<FolderDevice> Devices => _devices;

    public FolderHub() { Directory.CreateDirectory(Shared); }

    public string Root => FolderRelayTransport.ResolveRoot(Shared);

    /// `persistent`: key store and engine state in files in the device's private dir, so Restart works.
    public FolderDevice AddDevice(string name, TimeSpan offset = default, AccountSyncSettings? settings = null, FolderRelayOptions? options = null,
        bool persistent = false, string platform = "windows")
    {
        var priv = Path.Combine(Dir, "private-" + name);
        Directory.CreateDirectory(priv);
        var id = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var clock = new OffsetClock(Clock, offset);
        var opt = options ?? new FolderRelayOptions();
        if (persistent) opt.PrivateStateDirectory = priv;
        var store = new ClipStore(Path.Combine(priv, "clips.db"));
        IDeviceKeyStore keys = persistent ? new FileDeviceKeyStore(priv, NoProtection.Instance, Root) : new InMemoryKeyStore();
        var state = persistent ? new FileAccountSyncStateStore(Path.Combine(priv, FileAccountSyncStateStore.FileName)) : null;
        var s = settings ?? new AccountSyncSettings();
        var t = new FolderRelayTransport(Shared, clock, opt);
        var engine = new AccountSyncEngine(store, s, keys, t, new FolderIdentityProvider(t), clock,
            new AccountSyncDeviceOptions { DeviceId = id, Name = name, Platform = platform }, state);
        var d = new FolderDevice
        {
            Name = name, PrivateDir = priv, DeviceId = id, Store = store, Keys = keys, Settings = s, Clock = clock, Options = opt,
            Transport = t, Engine = engine, State = state,
        };
        _devices.Add(d);
        return d;
    }

    /// Simulates a process restart of a persistent device: new transport, key store and engine over the same private files.
    public async Task<bool> RestartAsync(FolderDevice d)
    {
        (d.Keys as IDisposable)?.Dispose();
        d.Keys = new FileDeviceKeyStore(d.PrivateDir, NoProtection.Instance, Root);
        d.Transport = new FolderRelayTransport(Shared, d.Clock, d.Options);
        d.Engine = new AccountSyncEngine(d.Store, d.Settings, d.Keys, d.Transport, new FolderIdentityProvider(d.Transport), d.Clock,
            new AccountSyncDeviceOptions { DeviceId = d.DeviceId, Name = d.Name }, d.State);
        return await d.Engine.ResumeAsync(Label);
    }

    public async Task<string> CreateAccountAsync(FolderDevice first, AccountSyncMode mode = AccountSyncMode.Automatic)
    {
        var setup = await first.Engine.TurnOnAsFirstDeviceAsync(Label, mode);
        await first.Engine.ConfirmRecoveryKeySavedAsync(setup.ConfirmGroupA, RecoveryKey.Group(setup.RecoveryKey, setup.ConfirmGroupA),
            setup.ConfirmGroupB, RecoveryKey.Group(setup.RecoveryKey, setup.ConfirmGroupB));
        return setup.RecoveryKey;
    }

    public async Task JoinAsync(FolderDevice device, FolderDevice approver, AccountSyncMode mode = AccountSyncMode.Automatic)
    {
        var ticket = await device.Engine.TurnOnAsNewDeviceAsync(Label, mode);
        await approver.Engine.ApproveWithSafetyCodeAsync(device.DeviceId, ticket.SafetyCode);
        await device.Engine.SyncAsync();
    }

    public async Task RoundAsync(params FolderDevice[] only)
    {
        var list = only.Length > 0 ? only : [.. _devices];
        for (var pass = 0; pass < 2; pass++)
            foreach (var d in list) await d.Engine.SyncAsync();
    }

    /// Every file under the relay root: relative path and bytes (FR-12 leak / layout scan).
    public List<(string Rel, string Name, byte[] Bytes)> Dump() => FolderLeakScan.Dump(Root);

    public List<string> ItemFiles(FolderDevice? of = null) =>
        Dump().Where(f => f.Name.EndsWith(".cfit", StringComparison.Ordinal) && (of is null || f.Rel == $"devices/{of.DeviceId}/items"))
            .Select(f => f.Rel + "/" + f.Name).ToList();

    public void Dispose()
    {
        foreach (var d in _devices) d.Dispose();
        _devices.Clear();
        FolderTestDirs.Delete(Dir);
    }
}

/// FR-12: what a folder owner / cloud provider sees must not contain plaintext. Returns the violations.
internal static class FolderLeakScan
{
    public static readonly string[] Needles =
    [
        "CF-CANARY-", "CF-SYNTH-TEXT-", "CF-SYNTH-IMG-", "example.com/cf/", "cf-synth-app", "@clipfox.test", "alice", "bob@",
        AccountSyncFilterTests.Samples.Card, "4111111111111111", AccountSyncFilterTests.Samples.Iban, "GB82WEST", AccountSyncFilterTests.Samples.AwsDocKey,
        AccountSyncFilterTests.Samples.GitHubLike, "PRIVATE KEY", AccountSyncFilterTests.Samples.Jwt,
    ];

    private static readonly Dictionary<string, string> Magic = new(StringComparer.Ordinal)
    {
        [".cfit"] = "CFIT", [".cfre"] = "CFRE", [".cfkw"] = "CFKW", [".cfjr"] = "CFJR", [".cfrr"] = "CFRR", [".cfhd"] = "CFHD", [".cfdl"] = "CFDL",
        [".cfdn"] = "CFDN", [".cfa"] = "CFAC",
    };

    /// Device names are needles everywhere EXCEPT in a pending join request (join.cfjr): the signed join request carries the
    /// joining device's name in plaintext until it is approved (documented open issue from CF-I1, not made worse here; the
    /// joining device deletes its join file once it is in the roster, which FR-12 asserts).
    public static List<string> Scan(FolderHub hub, IEnumerable<string>? deviceNames = null, IEnumerable<string>? extraNeedles = null) =>
        Scan(hub.Root, deviceNames, extraNeedles);

    public static List<(string Rel, string Name, byte[] Bytes)> Dump(string root)
    {
        var list = new List<(string, string, byte[])>();
        if (!Directory.Exists(root)) return list;
        foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, f.DirectoryName!).Replace('\\', '/');
            list.Add((rel == "." ? "" : rel, f.Name, File.ReadAllBytes(f.FullName)));
        }
        return list;
    }

    public static List<string> Scan(string root, IEnumerable<string>? deviceNames = null, IEnumerable<string>? extraNeedles = null)
    {
        var names = (deviceNames ?? []).Append("CF-DEVNAME-").ToList();
        var bad = new List<string>();
        foreach (var (rel, name, bytes) in Dump(root))
        {
            var needles = Needles.Concat(extraNeedles ?? []).Concat(name == FolderNames.JoinFile ? [] : names).ToList();
            if (!FolderNames.IsKnownName(rel, name)) bad.Add($"unexpected name: {rel}/{name}");
            var ext = Path.GetExtension(name);
            if (!Magic.TryGetValue(ext, out var m) || bytes.Length < 4 || Encoding.ASCII.GetString(bytes, 0, 4) != m) bad.Add($"unexpected kind: {rel}/{name}");
            foreach (var n in needles)
            {
                if ((rel + "/" + name).Contains(n, StringComparison.OrdinalIgnoreCase)) bad.Add($"name contains {n}: {rel}/{name}");
                if (bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(n)) >= 0) bad.Add($"bytes contain {n}: {rel}/{name}");
                if (bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(n)) >= 0) bad.Add($"utf16 bytes contain {n}: {rel}/{name}");
            }
        }
        return bad;
    }
}
