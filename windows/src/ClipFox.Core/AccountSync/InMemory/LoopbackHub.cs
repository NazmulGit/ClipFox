// TEST / DEMO: N simulated devices, each with its own ClipStore (a temp SQLite file under `directory`, or in memory when
// no directory is given) and its own in-memory key store, all wired to one in-process relay. No socket, no network.
namespace ClipFox.Core.AccountSync.InMemory;

public sealed class SimDevice : IDisposable
{
    public required string Name { get; init; }
    public required ClipStore Store { get; init; }
    public required InMemoryKeyStore Keys { get; init; }
    public required AccountSyncEngine Engine { get; init; }
    public required AccountSyncSettings Settings { get; init; }
    public string DeviceId => Engine.DeviceId;

    public long AddText(string text, string sourceApp = "test.exe", long parent = ClipConstants.TopLevelParent)
    {
        var r = Store.AddClip([new ClipFormat(ClipTypes.PlainText, System.Text.Encoding.UTF8.GetBytes(text))], text.Length > 500 ? text[..500] : text, sourceApp, parent);
        return r.Id;
    }

    public void Dispose() { Store.Dispose(); Keys.Dispose(); }
}

public sealed class LoopbackHub : IDisposable
{
    public FakeClock Clock { get; } = new();
    public FakeIdentityProvider Identity { get; } = new();
    public InProcessPushChannel Push { get; } = new();
    public InMemoryRelay Relay { get; }
    private readonly string? _directory;
    private readonly List<SimDevice> _devices = [];

    public LoopbackHub(string? directory = null, Func<FakeIdentityProvider, ISyncClock, InProcessPushChannel, InMemoryRelay>? relayFactory = null)
    {
        _directory = directory;
        Relay = relayFactory?.Invoke(Identity, Clock, Push) ?? new InMemoryRelay(Identity, Clock, Push);
    }

    public IReadOnlyList<SimDevice> Devices => _devices;

    public SimDevice AddDevice(string name, string platform = "windows", AccountSyncSettings? settings = null, ISyncTransport? transport = null, bool mobile = false)
    {
        ClipStore store;
        if (_directory is null) store = ClipStore.InMemory();
        else
        {
            Directory.CreateDirectory(_directory);
            store = new ClipStore(Path.Combine(_directory, $"{name}-{Guid.NewGuid():N}.db"));
        }
        var keys = new InMemoryKeyStore();
        var s = settings ?? new AccountSyncSettings();
        var engine = new AccountSyncEngine(store, s, keys, transport ?? Relay, Identity, Clock,
            new AccountSyncDeviceOptions { Name = name, Platform = platform, IsMobile = mobile || platform is "android" or "ios" });
        var d = new SimDevice { Name = name, Store = store, Keys = keys, Engine = engine, Settings = s };
        _devices.Add(d);
        return d;
    }

    /// Sets up `first` as the account's first device (consent, recovery key confirmed). Returns the recovery key text.
    public async Task<string> CreateAccountAsync(SimDevice first, string email, AccountSyncMode mode = AccountSyncMode.Automatic)
    {
        var setup = await first.Engine.TurnOnAsFirstDeviceAsync(email, mode);
        await first.Engine.ConfirmRecoveryKeySavedAsync(setup.ConfirmGroupA, RecoveryKey.Group(setup.RecoveryKey, setup.ConfirmGroupA),
            setup.ConfirmGroupB, RecoveryKey.Group(setup.RecoveryKey, setup.ConfirmGroupB));
        return setup.RecoveryKey;
    }

    /// Joins `device` to the account and approves it from `approver` with the safety code shown on the new device.
    public async Task JoinAsync(SimDevice device, SimDevice approver, string email, AccountSyncMode mode = AccountSyncMode.Automatic)
    {
        var ticket = await device.Engine.TurnOnAsNewDeviceAsync(email, mode);
        await approver.Engine.ApproveWithSafetyCodeAsync(device.DeviceId, ticket.SafetyCode);
        await device.Engine.SyncAsync();
    }

    /// One exchange round: every device syncs (in order), twice, so items and keys reach everyone.
    public async Task RoundAsync()
    {
        for (var pass = 0; pass < 2; pass++)
            foreach (var d in _devices) await d.Engine.SyncAsync();
    }

    public void Dispose()
    {
        foreach (var d in _devices) d.Dispose();
        _devices.Clear();
    }
}
