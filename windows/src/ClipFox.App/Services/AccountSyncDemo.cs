using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.InMemory;

namespace ClipFox.App.Services;

/// <summary>
/// DEMO ONLY for Settings › Sync › "Account sync (preview)" (shown when app-settings.json has "AccountSyncPreview": true).
/// Everything runs in this process on the in-memory LoopbackHub: an in-memory relay, in-memory key stores and in-memory
/// clip stores holding synthetic clips. It never touches the real clip history or the clipboard, opens no socket, writes
/// no file, and is gone when ClipFox exits. There is no ClipFox sync server (production blockers B1–B13).
/// </summary>
internal sealed class AccountSyncDemo : IDisposable
{
    public const string DemoEmail = "alice@clipfox.test";
    public const string DemoLabel = "Demo mode: no server, nothing leaves this PC";

    private static AccountSyncDemo? _current;
    public static AccountSyncDemo Current => _current ??= new AccountSyncDemo();

    public static void Reset()
    {
        _current?.Dispose();
        _current = null;
    }

    private int _clipCounter;
    private int _deviceCounter;

    public LoopbackHub Hub { get; } = new();                 // no directory: in-memory stores only
    public SimDevice ThisPc { get; }
    /// Simulated devices waiting for approval: device id → the safety code shown on that device's own screen.
    public Dictionary<string, (SimDevice Device, string CodeOnDevice)> Waiting { get; } = new(StringComparer.Ordinal);
    /// Shown once after Turn on / Rotate recovery key, then cleared.
    public RecoveryKeySetup? PendingRecoveryKey { get; set; }

    private AccountSyncDemo()
    {
        ThisPc = Hub.AddDevice("This PC (demo)", "windows");
    }

    public AccountSyncEngine Engine => ThisPc.Engine;
    public AccountSyncSettings Settings => ThisPc.Settings;

    public async Task<RecoveryKeySetup> TurnOnAsync(AccountSyncMode mode)
    {
        var setup = await Engine.TurnOnAsFirstDeviceAsync(DemoEmail, mode);
        PendingRecoveryKey = setup;
        return setup;
    }

    /// A simulated device signs in to the same (fake) account and asks to join; returns its safety code.
    public async Task<string> SimulateJoinRequestAsync(string platform)
    {
        var n = ++_deviceCounter;
        var d = Hub.AddDevice($"Demo {platform} {n}", platform);
        var ticket = await d.Engine.TurnOnAsNewDeviceAsync(DemoEmail, AccountSyncMode.Automatic);
        Waiting[d.DeviceId] = (d, ticket.SafetyCode);
        return ticket.SafetyCode;
    }

    /// Adds a synthetic clip on this PC (never the real clipboard) and runs one exchange round.
    public async Task<long> AddSyntheticClipAsync()
    {
        var n = Interlocked.Increment(ref _clipCounter);
        var id = ThisPc.AddText($"CF-SYNTH-TEXT-{n:D4} (demo clip)", "demo.exe");
        await RoundAsync();
        return id;
    }

    public Task RoundAsync() => Hub.RoundAsync();

    /// Synthetic clip count on each other approved device (to show that a clip arrived).
    public IEnumerable<(string Name, int Clips)> OtherDeviceCounts() =>
        Hub.Devices.Where(d => d != ThisPc && d.Engine.Status == AccountSyncStatus.Active)
            .Select(d => (d.Name, d.Store.Clips(new Core.ClipFilter { Limit = 0 }).Count));

    public void Dispose() => Hub.Dispose();
}
