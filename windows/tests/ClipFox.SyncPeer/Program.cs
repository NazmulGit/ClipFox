// TEST-ONLY device process for the folder-relay two-process tests. One run = one command of one simulated device, then the
// process exits; the next run resumes from the device's private directory (engine state, key file, SQLite store), so every
// step is also a restart. Prints ONE JSON line (codes, counts and ids only) and exits 0, or 3 on a refused command.
//
// usage: ClipFox.SyncPeer --private <dir> --shared <chosen folder> --now <unix ms> [--offset-hours <h>] [--name <label>]
//                         [--max-items <n>] [--max-bytes <n>] [--max-files <n>] [--retention <days>] <command> [args...]
using System.Text;
using System.Text.Json;
using ClipFox.Core;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.FolderRelay;

namespace ClipFox.SyncPeer;

internal sealed class FixedClock(DateTimeOffset now) : ISyncClock
{
    public DateTimeOffset UtcNow => now;
}

internal sealed class DeviceFile
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("D").ToUpperInvariant();
    public string Name { get; set; } = "";
}

internal static class Program
{
    private const string Label = "alice@clipfox.test";   // engine API "email" = a label only; the folder relay ignores it

    private static int Main(string[] argv)
    {
        var output = new Dictionary<string, object?>(StringComparer.Ordinal);
        int code;
        try { code = RunAsync(argv, output).GetAwaiter().GetResult(); }
        catch (AccountSyncException e) { output["ok"] = false; output["error"] = e.Code; code = 3; }
        catch (RelayException e) { output["ok"] = false; output["error"] = e.Code; code = 3; }
        catch (RosterException e) { output["ok"] = false; output["error"] = e.Code; code = 3; }
        Console.Out.WriteLine(JsonSerializer.Serialize(output));
        Console.Out.Flush();
        return code;
    }

    private static async Task<int> RunAsync(string[] argv, Dictionary<string, object?> output)
    {
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        var rest = new List<string>();
        for (var i = 0; i < argv.Length; i++)
        {
            if (argv[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < argv.Length) { opts[argv[i][2..]] = argv[++i]; continue; }
            rest.AddRange(argv[i..]);
            break;
        }
        var priv = opts["private"];
        var shared = opts["shared"];
        var now = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(opts["now"], System.Globalization.CultureInfo.InvariantCulture))
                  + TimeSpan.FromHours(double.Parse(opts.GetValueOrDefault("offset-hours", "0"), System.Globalization.CultureInfo.InvariantCulture));
        var cmd = rest.Count > 0 ? rest[0] : "status";
        var args = rest.Skip(1).ToList();
        Directory.CreateDirectory(priv);

        var devPath = Path.Combine(priv, "device.json");
        var dev = File.Exists(devPath) ? JsonSerializer.Deserialize<DeviceFile>(File.ReadAllText(devPath))! : new DeviceFile { Name = opts.GetValueOrDefault("name", "CF-DEVNAME-PEER") };
        File.WriteAllText(devPath, JsonSerializer.Serialize(dev));

        var clock = new FixedClock(now);
        var settingsPath = Path.Combine(priv, AccountSyncSettings.FileName);
        var settings = AccountSyncSettings.Load(settingsPath);
        if (opts.TryGetValue("retention", out var ret)) settings.RetentionDays = int.Parse(ret, System.Globalization.CultureInfo.InvariantCulture);
        var o = new FolderRelayOptions { PrivateStateDirectory = priv };
        if (opts.TryGetValue("max-items", out var mi)) o.MaxItems = int.Parse(mi, System.Globalization.CultureInfo.InvariantCulture);
        if (opts.TryGetValue("max-bytes", out var mb)) o.MaxAccountBytes = long.Parse(mb, System.Globalization.CultureInfo.InvariantCulture);
        if (opts.TryGetValue("max-files", out var mf)) o.MaxFilesPerDeviceDir = int.Parse(mf, System.Globalization.CultureInfo.InvariantCulture);
        if (cmd == "pause-sync")
        {
            // FR-10: stop between "temp written and flushed" and "rename" of an ITEM file and wait to be killed
            o.BeforeRenameHook = tmp =>
            {
                if (!tmp.Contains(Path.DirectorySeparatorChar + FolderNames.ItemsDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
                Console.Out.WriteLine("PAUSED");
                Console.Out.Flush();
                Thread.Sleep(Timeout.Infinite);
            };
        }

        var transport = new FolderRelayTransport(shared, clock, o);
        using var store = new ClipStore(Path.Combine(priv, "clips.db"));
        using var keys = new FileDeviceKeyStore(priv, NoProtection.Instance, transport.Root);
        var state = new FileAccountSyncStateStore(Path.Combine(priv, FileAccountSyncStateStore.FileName));
        var engine = new AccountSyncEngine(store, settings, keys, transport, new FolderIdentityProvider(transport) { CreateAccountIfMissing = cmd == "create" },
            clock, new AccountSyncDeviceOptions { DeviceId = dev.DeviceId, Name = dev.Name }, state);
        output["device"] = dev.DeviceId;
        output["pid"] = Environment.ProcessId;
        output["started"] = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

        var resumed = false;
        if (cmd is not ("create" or "join" or "dmsync")) resumed = await engine.ResumeAsync(Label);
        output["resumed"] = resumed;

        long Add(string text, string app = "cf-synth-app-peer.exe") =>
            store.AddClip([new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(text))], text.Length > 500 ? text[..500] : text, app, ClipConstants.TopLevelParent).Id;
        AccountSyncMode Mode(int i) => args.Count > i && args[i] == "manual" ? AccountSyncMode.ManualOnly : AccountSyncMode.Automatic;

        switch (cmd)
        {
            case "create":
            {
                var setup = await engine.TurnOnAsFirstDeviceAsync(Label, Mode(0));
                await engine.ConfirmRecoveryKeySavedAsync(setup.ConfirmGroupA, RecoveryKey.Group(setup.RecoveryKey, setup.ConfirmGroupA),
                    setup.ConfirmGroupB, RecoveryKey.Group(setup.RecoveryKey, setup.ConfirmGroupB));
                output["account"] = transport.AccountId;
                break;
            }
            case "join":
                output["safetyCode"] = (await engine.TurnOnAsNewDeviceAsync(Label, Mode(0))).SafetyCode;
                break;
            case "pending":
                output["pending"] = (await engine.PendingJoinsAsync()).Select(p => new Dictionary<string, string> { ["device"] = p.DeviceId, ["code"] = p.SafetyCode }).ToList();
                break;
            case "approve":
                await engine.ApproveWithSafetyCodeAsync(args[0], args[1]);
                break;
            case "deny":
                await engine.DenyAsync(args[0]);
                break;
            case "revoke":
                await engine.RevokeAsync(args[0]);
                break;
            case "rotate":
                await engine.RotateKeysAsync();
                break;
            case "add":
                output["clip"] = Add(args[0], args.Count > 1 ? args[1] : "cf-synth-app-peer.exe");
                break;
            case "add-locked":
            {
                var id = Add(args[0]);
                store.Lock([id], System.Security.Cryptography.RandomNumberGenerator.GetBytes(VaultCrypto.KeyByteCount));
                break;
            }
            case "add-copybuffer":
                Add(args[0], "copybuffer");
                break;
            case "add-nocloud":
                store.SetNoCloud(Add(args[0]), true);
                break;
            case "send":
                output["result"] = await engine.SendToMyDevicesAsync(Add(args[0]), confirmSensitive: args.Count > 2 && args[2] == "confirm",
                    targetDeviceId: args.Count > 1 && args[1] != "-" ? args[1] : null);
                break;
            case "sync":
            case "pause-sync":
            {
                var n = args.Count > 0 ? int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture) : 1;
                for (var i = 0; i < n; i++) await engine.SyncAsync();
                break;
            }
            case "has":
                output["count"] = store.Clips(new ClipFilter { Limit = 0 }).Count(c => c.Text == args[0]);
                break;
            case "forge-item":
            {
                // a (revoked) device writing into its own folder directory with its real key and newest SRK it holds
                var epoch = engine.KnownEpochs.Max();
                var srk = keys.GetSecret(dev.DeviceId, "srk-" + epoch)!;
                var data = Encoding.UTF8.GetBytes(args[0]);
                var clip = new SyncClip
                {
                    ContentHash = SyncHash.ContentHash([(ClipTypes.PlainText, data)]), Date = now.ToUnixTimeSeconds(), LastPasteDate = now.ToUnixTimeSeconds(),
                    Description = args[0], Formats = [new SyncFormat(ClipTypes.PlainText, data)],
                };
                var itemId = Guid.NewGuid();
                var env = ItemEnvelope.Seal(new ItemBody { Kind = ItemBody.KindClip, Clip = clip }, new EpochKeys(epoch, srk), itemId, Guid.ParseExact(dev.DeviceId, "D"), now,
                    d => keys.Sign(dev.DeviceId, d));
                await transport.PutItemAsync(new AccountSession(transport.AccountId!, "peer", true), env, itemId, "", now.AddDays(30), false);
                output["forgedEpoch"] = epoch;
                break;
            }
            case "try-decrypt-all":
            {
                // FR-2 / FR-6: with every key this device process holds, try to open every item and every wrap in the folder
                int opened = 0, failed = 0, openedNewEpoch = 0, wrapsOpened = 0;
                var minEpoch = uint.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture);
                var held = engine.KnownEpochs.Select(e => new EpochKeys(e, keys.GetSecret(dev.DeviceId, "srk-" + e)!)).ToList();
                foreach (var f in Directory.EnumerateFiles(transport.Root, "*.cfit", SearchOption.AllDirectories))
                {
                    var env = File.ReadAllBytes(f);
                    var h = ItemEnvelope.ParseHeader(env);
                    var ok = false;
                    foreach (var k in held.Concat(held.Select(k2 => new EpochKeys(h.Epoch, keys.GetSecret(dev.DeviceId, "srk-" + k2.Epoch)!))))
                    {
                        try { ItemEnvelope.Open(env, k); ok = true; break; } catch (AccountSyncCryptoException) { }
                    }
                    if (ok) { opened++; if (h.Epoch >= minEpoch) openedNewEpoch++; } else failed++;
                }
                foreach (var f in Directory.EnumerateFiles(transport.Root, "*.cfkw", SearchOption.AllDirectories))
                {
                    var parts = FolderContainer.Decode(File.ReadAllBytes(f), "CFKW", 8192);
                    if (parts is not [var body, var sig]) continue;
                    var w = new KeyWrap(body, sig).Parse();
                    if (w.Epoch < minEpoch) continue;
                    try { keys.OpenHpke(dev.DeviceId, w.Enc, w.Ct, KeyWrap.Info(w.AccountId, dev.DeviceId, w.Epoch), []); wrapsOpened++; }
                    catch (Exception e) when (e is AccountSyncCryptoException or System.Security.Cryptography.CryptographicException) { }
                }
                output["opened"] = opened;
                output["failed"] = failed;
                output["openedNewEpoch"] = openedNewEpoch;
                output["wrapsOpenedNewEpoch"] = wrapsOpened;
                break;
            }
            case "dmsync":
            {
                var dm = new SyncEngine(store, new SyncOptions { DeviceId = dev.DeviceId, DeviceName = dev.Name, StateDirectory = Path.Combine(priv, "dmsync") });
                var r = dm.SyncNow(shared, args[0], now);
                output["dmsyncError"] = r.HardError is null ? null : "HARD_ERROR";
                break;
            }
            case "status":
                break;
            default:
                throw new AccountSyncException("UNKNOWN_COMMAND");
        }
        settings.Save(settingsPath);
        output["ok"] = true;
        output["status"] = engine.Status.ToString();
        output["headSeq"] = engine.Roster?.HeadSeq ?? 0;
        output["epochs"] = engine.KnownEpochs.ToList();
        output["sent"] = engine.SentCount;
        output["received"] = engine.ReceivedCount;
        output["message"] = engine.LastMessageCode;
        output["drops"] = engine.DropCounters;
        output["counters"] = engine.TransportCounters;
        output["log"] = engine.Log.Lines;
        return 0;
    }
}
