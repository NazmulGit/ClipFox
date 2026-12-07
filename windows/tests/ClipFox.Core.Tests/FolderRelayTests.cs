using System.Security.Cryptography;
using System.Text;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.FolderRelay;
using Xunit.Abstractions;

namespace ClipFox.Core.Tests;

/// In-process (fast) folder-relay tests: several simulated devices, each with its own FolderRelayTransport, store, keys and
/// clock, sharing only a folder under D:/tmp/clipfox-i2-tests/<guid>. Every test ends with the FR-12 leak / layout scan of the
/// shared folder (Dispose). The two-process proof of the same scenarios is FolderRelayProcessTests.
public sealed class FolderRelayTests(ITestOutputHelper output) : IDisposable
{
    private readonly List<FolderHub> _hubs = [];

    private FolderHub Hub()
    {
        var h = new FolderHub();
        _hubs.Add(h);
        return h;
    }

    public void Dispose()
    {
        var leaks = _hubs.SelectMany(h => FolderLeakScan.Scan(h, h.Devices.Select(d => d.Name))).ToList();
        foreach (var h in _hubs) h.Dispose();
        Assert.True(leaks.Count == 0, "FR-12 leak scan: " + string.Join("; ", leaks.Take(20)));
    }

    internal static string T(int n) => Synth.WithCanary(Synth.Text(n), n);
    private static AccountSession S(FolderDevice d) => new(d.Transport.AccountId!, "test", true);
    private static string ItemsDir(FolderHub h, FolderDevice d) => Path.Combine(h.Root, FolderNames.DevicesDir, d.DeviceId, FolderNames.ItemsDir);
    private static string RosterDir(FolderHub h) => Path.Combine(h.Root, FolderNames.RosterDir);
    private static int Counter(FolderDevice d, string code) => d.Engine.TransportCounters.GetValueOrDefault(code);
    private static int Drops(FolderDevice d, string code) => d.Engine.DropCounters.GetValueOrDefault(code);

    internal static (byte[] Env, Guid Id) Forge(string senderId, Func<byte[], byte[]> sign, EpochKeys keys, string text, DateTimeOffset now)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var clip = new SyncClip
        {
            ContentHash = SyncHash.ContentHash([(ClipTypes.PlainText, data)]), Date = now.ToUnixTimeSeconds(), LastPasteDate = now.ToUnixTimeSeconds(),
            Description = text, Formats = [new SyncFormat(ClipTypes.PlainText, data)],
        };
        var id = Guid.NewGuid();
        return (ItemEnvelope.Seal(new ItemBody { Kind = ItemBody.KindClip, Clip = clip, OriginDeviceId = senderId }, keys, id, Guid.ParseExact(senderId, "D"), now, sign), id);
    }

    private static EpochKeys KeysOf(FolderDevice d, uint epoch) => new(epoch, d.Keys.GetSecret(d.DeviceId, "srk-" + epoch)!);

    private static void WriteRoster(FolderHub h, SignedRosterEntry se, long seq, string? nameHash = null) =>
        File.WriteAllBytes(Path.Combine(RosterDir(h), FolderNames.Roster(seq, nameHash ?? se.Hash)), FolderContainer.Encode("CFRE", se.Body, se.Sig, se.CoSig ?? []));

    private async Task<(FolderHub Hub, FolderDevice A, FolderDevice B)> PairAsync(AccountSyncSettings? sa = null, AccountSyncSettings? sb = null,
        FolderRelayOptions? oa = null, FolderRelayOptions? ob = null, bool persistentB = false, AccountSyncMode modeA = AccountSyncMode.Automatic)
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A", settings: sa, options: oa);
        var b = hub.AddDevice("CF-DEVNAME-B", settings: sb, options: ob, persistent: persistentB);
        await hub.CreateAccountAsync(a, modeA);
        await hub.JoinAsync(b, a);
        await hub.RoundAsync();
        return (hub, a, b);
    }

    // ------------------------------------------------------------------------------------------------ FR-1

    [Fact]
    public async Task FR1_CreateJoinApprove_ItemsFlowBothWays()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        var b = hub.AddDevice("CF-DEVNAME-B");
        Assert.False(Directory.Exists(hub.Root));                        // nothing before Turn on
        await hub.CreateAccountAsync(a);
        Assert.True(File.Exists(Path.Combine(hub.Root, FolderNames.AccountFile)));
        Assert.Equal(AccountSyncStatus.Active, a.Engine.Status);
        await hub.JoinAsync(b, a);
        Assert.Equal(AccountSyncStatus.Active, b.Engine.Status);
        Assert.Equal(a.Transport.AccountId, b.Transport.AccountId);

        a.AddText(T(1));
        b.AddText(T(2));
        await hub.RoundAsync();
        Assert.True(b.Has(T(1)));
        Assert.True(a.Has(T(2)));
        Assert.Equal(1, b.CountOf(T(1)));
        Assert.Equal(1, a.CountOf(T(2)));
        Assert.Equal(2, a.Engine.Devices().Count(d => d.Active));
        Assert.False(File.Exists(Path.Combine(hub.Root, FolderNames.DevicesDir, b.DeviceId, FolderNames.JoinFile)));   // removed after approval
        Assert.False(a.Engine.TransportInfo!.SupportsServerSessions);
        Assert.False(a.Engine.TransportInfo!.EnforcesQuotasServerSide);
        Assert.True(a.Engine.TransportInfo!.JoinExpiryByTransport);
    }

    [Fact]
    public async Task FR1_WrongSafetyCode_Refused_DenyBlocksRejoin()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        var b = hub.AddDevice("CF-DEVNAME-B");
        await hub.CreateAccountAsync(a);
        await b.Engine.TurnOnAsNewDeviceAsync(FolderHub.Label, AccountSyncMode.Automatic);
        var e = await Assert.ThrowsAsync<AccountSyncException>(() => a.Engine.ApproveWithSafetyCodeAsync(b.DeviceId, "0000 0000 0000 0000 0000 0000"));
        Assert.Equal(AccountSyncMessages.SafetyCodeMismatch, e.Code);
        Assert.Single(await a.Engine.PendingJoinsAsync());
        await a.Engine.DenyAsync(b.DeviceId);
        Assert.Empty(await a.Engine.PendingJoinsAsync());
        await b.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.AwaitingApproval, b.Engine.Status);
        // the denied device cannot post again
        var c = hub.AddDevice("CF-DEVNAME-B2");
        var t = new FolderRelayTransport(hub.Shared, b.Clock);
        await t.RegisterDeviceAsync(S(a), b.DeviceId);
        var join = (await a.Transport.PendingJoinsAsync(S(a))).Count;
        Assert.Equal(0, join);
        var ex = await Assert.ThrowsAsync<AccountSyncException>(() => c.Engine.ApproveWithSafetyCodeAsync(b.DeviceId, "1"));   // c is not active
        Assert.Equal("SYNC_OFF", ex.Code);
    }

    [Fact]
    public async Task FR1_PendingJoinTtl_15Minutes_FromFirstSeen_AndMax3()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        await hub.CreateAccountAsync(a);
        var joiners = Enumerable.Range(0, 4).Select(i => hub.AddDevice("CF-DEVNAME-J" + i)).ToList();
        for (var i = 0; i < 3; i++) await joiners[i].Engine.TurnOnAsNewDeviceAsync(FolderHub.Label, AccountSyncMode.Automatic);
        var fourth = await Assert.ThrowsAsync<RelayException>(() => joiners[3].Engine.TurnOnAsNewDeviceAsync(FolderHub.Label, AccountSyncMode.Automatic));
        Assert.Equal("PENDING_LIMIT", fourth.Code);
        Assert.Equal(3, (await a.Engine.PendingJoinsAsync()).Count);
        hub.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Empty(await a.Engine.PendingJoinsAsync());
        var e = await Assert.ThrowsAsync<AccountSyncException>(() => a.Engine.ApproveWithSafetyCodeAsync(joiners[0].DeviceId, "1"));
        Assert.Equal(AccountSyncMessages.JoinExpired, e.Code);
    }

    // ------------------------------------------------------------------------------------------------ FR-2

    [Fact]
    public async Task FR2_Revoke_Rotate_RevokedCannotDecryptNewItems_AndItsWritesAreIgnored()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        var b = hub.AddDevice("CF-DEVNAME-B");
        var c = hub.AddDevice("CF-DEVNAME-C");
        await hub.CreateAccountAsync(a);
        await hub.JoinAsync(b, a);
        await hub.JoinAsync(c, a);
        a.AddText(T(10));
        await hub.RoundAsync();
        Assert.True(b.Has(T(10)));

        await a.Engine.RevokeAsync(b.DeviceId);
        Assert.Equal(2u, a.Engine.Roster!.Epoch);
        a.AddText(T(11));
        await hub.RoundAsync();
        Assert.True(c.Has(T(11)));
        Assert.False(b.Has(T(11)));
        Assert.Equal(AccountSyncStatus.RemovedFromSync, b.Engine.Status);

        // B keeps its old keys (SRK_1) but never got SRK_2
        Assert.NotNull(b.Keys.GetSecret(b.DeviceId, "srk-1"));
        Assert.Null(b.Keys.GetSecret(b.DeviceId, "srk-2"));
        var bKeys = new[] { KeysOf(b, 1) };
        var afterRotation = 0;
        foreach (var f in Directory.EnumerateFiles(hub.Root, "*.cfit", SearchOption.AllDirectories))
        {
            var env = File.ReadAllBytes(f);
            var h = ItemEnvelope.ParseHeader(env);
            if (h.Epoch < 2) continue;
            afterRotation++;
            foreach (var k in bKeys) Assert.ThrowsAny<AccountSyncCryptoException>(() => ItemEnvelope.Open(env, k));
            Assert.ThrowsAny<AccountSyncCryptoException>(() => ItemEnvelope.Open(env, new EpochKeys(h.Epoch, b.Keys.GetSecret(b.DeviceId, "srk-1")!)));
        }
        Assert.True(afterRotation >= 1);
        // no wrap in the folder opens with B's device key for epoch 2
        foreach (var f in Directory.EnumerateFiles(hub.Root, "*.cfkw", SearchOption.AllDirectories))
        {
            var parts = FolderContainer.Decode(File.ReadAllBytes(f), "CFKW", 8192)!;
            var w = new KeyWrap(parts[0], parts[1]).Parse();
            if (w.Epoch < 2) continue;
            Assert.NotEqual(b.DeviceId, w.ToDeviceId);
            Assert.ThrowsAny<Exception>(() => b.Keys.OpenHpke(b.DeviceId, w.Enc, w.Ct, KeyWrap.Info(w.AccountId, b.DeviceId, w.Epoch), []));
        }
        // B (as a hostile client) still writes into its own folder, signed with its real key under the old epoch: ignored
        var (env2, id2) = Forge(b.DeviceId, d => b.Keys.Sign(b.DeviceId, d), KeysOf(b, 1), T(12), b.Clock.UtcNow);
        await b.Transport.PutItemAsync(S(b), env2, id2, "", b.Clock.UtcNow.AddDays(30), false);
        await hub.RoundAsync(a, c);
        Assert.False(a.Has(T(12)));
        Assert.False(c.Has(T(12)));
        Assert.True(Counter(a, "REVOKED_DEVICE_FILE_IGNORED") >= 1);
        Assert.Equal("NOT_ACTIVE", await b.Engine.SendToMyDevicesAsync(b.AddText(T(13))));
    }

    // ------------------------------------------------------------------------------------------------ FR-3

    [Fact]
    public async Task FR3_ForgedRosterEntries_Dropped_Counted_SyncContinues()
    {
        var (hub, a, b) = await PairAsync();
        var st = a.Engine.Roster!;
        using var mal = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var malDek = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var malId = Guid.NewGuid().ToString("D").ToUpperInvariant();
        // 1) valid-looking add, signed by a key the roster does not trust
        var forged = SignedRosterEntry.Create(new RosterEntry
        {
            AccountId = st.AccountId, Seq = st.HeadSeq + 1, PrevHash = st.HeadHash, Type = RosterTypes.Add, Signer = Guid.NewGuid().ToString("D").ToUpperInvariant(),
            DeviceId = malId, Dik = P256.PublicKey(mal), Dek = P256.PublicKey(malDek), Epoch = st.Epoch, CreatedAtMs = a.Clock.UtcNow.ToUnixTimeMilliseconds(),
        }, d => P256.Sign(mal, d));
        WriteRoster(hub, forged, st.HeadSeq + 1);
        // 2) self-signed "recovery" add without the recovery co-signature
        var selfSigned = SignedRosterEntry.Create(new RosterEntry
        {
            AccountId = st.AccountId, Seq = st.HeadSeq + 1, PrevHash = st.HeadHash, Type = RosterTypes.Add, Signer = malId, DeviceId = malId,
            Dik = P256.PublicKey(mal), Dek = P256.PublicKey(malDek), Epoch = st.Epoch, CreatedAtMs = 1,
        }, d => P256.Sign(mal, d));
        WriteRoster(hub, selfSigned, st.HeadSeq + 1);
        // 3) a real entry with a flipped signature byte, under its new hash, at the real seq
        var realFile = Directory.GetFiles(RosterDir(hub), $"{st.HeadSeq:D10}-*.cfre").Single();
        var parts = FolderContainer.Decode(File.ReadAllBytes(realFile), "CFRE", SignedRosterEntry.MaxBodyBytes)!;
        var sig = (byte[])parts[1].Clone();
        sig[5] ^= 0x40;
        var badSig = new SignedRosterEntry(parts[0], sig);
        WriteRoster(hub, badSig, st.HeadSeq);
        // 4) a file whose name claims a hash its content does not have
        WriteRoster(hub, new SignedRosterEntry(parts[0], parts[1]), st.HeadSeq + 1, new string('a', 64));

        await hub.RoundAsync();
        Assert.Equal(AccountSyncStatus.Active, a.Engine.Status);
        Assert.Equal(AccountSyncStatus.Active, b.Engine.Status);
        Assert.Equal(st.HeadSeq, a.Engine.Roster!.HeadSeq);
        Assert.False(a.Engine.Roster!.Devices.ContainsKey(malId));
        Assert.True(Counter(a, "ROSTER_ENTRY_INVALID") >= 3, string.Join(",", a.Engine.TransportCounters));
        Assert.True(Counter(a, "ROSTER_NAME_HASH_MISMATCH") >= 1);
        // the real next entry at the same seq as the forged ones is accepted (the forged branch is provably invalid: no fork)
        var c = hub.AddDevice("CF-DEVNAME-C");
        await hub.JoinAsync(c, a);
        a.AddText(T(20));
        await hub.RoundAsync();
        Assert.True(c.Has(T(20)));
        Assert.True(b.Has(T(20)));
        Assert.Equal(AccountSyncStatus.Active, b.Engine.Status);
    }

    [Fact]
    public async Task FR3_ValidFork_TwoTrustedEntriesAtOneSeq_StopsSync_PossibleTampering()
    {
        var (hub, a, b) = await PairAsync();
        // B (trusted) and A both append a valid entry at the same seq: the folder cannot order them; nobody picks a branch
        var st = a.Engine.Roster!;
        var rotate = SignedRosterEntry.Create(new RosterEntry
        {
            AccountId = st.AccountId, Seq = st.HeadSeq + 1, PrevHash = st.HeadHash, Type = RosterTypes.Rotate, Signer = b.DeviceId, Epoch = st.Epoch + 1, CreatedAtMs = 2,
        }, d => b.Keys.Sign(b.DeviceId, d));
        WriteRoster(hub, rotate, st.HeadSeq + 1);
        await a.Engine.RotateKeysAsync().ContinueWith(_ => { });   // A's own append now races with B's entry
        var other = SignedRosterEntry.Create(new RosterEntry
        {
            AccountId = st.AccountId, Seq = st.HeadSeq + 1, PrevHash = st.HeadHash, Type = RosterTypes.Rotate, Signer = a.DeviceId, Epoch = st.Epoch + 1, CreatedAtMs = 3,
        }, d => a.Keys.Sign(a.DeviceId, d));
        WriteRoster(hub, other, st.HeadSeq + 1);
        await hub.RoundAsync();
        Assert.Equal(AccountSyncStatus.PossibleTampering, a.Engine.Status);
        Assert.Equal(AccountSyncStatus.PossibleTampering, b.Engine.Status);
        Assert.True(Counter(a, "ROSTER_FORK") >= 1);
        Assert.Contains(a.Engine.Log.Lines, l => l.StartsWith("ROSTER_TAMPER_ROSTER_FORK", StringComparison.Ordinal));
        var before = hub.ItemFiles().Count;
        a.AddText(T(21));
        await hub.RoundAsync();
        Assert.Equal(before, hub.ItemFiles().Count);                    // sending stopped
    }

    // ------------------------------------------------------------------------------------------------ FR-4

    [Fact]
    public async Task FR4_ReplayedOldRoster_AfterRevocation_Rejected()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        var b = hub.AddDevice("CF-DEVNAME-B");
        var c = hub.AddDevice("CF-DEVNAME-C", persistent: true);
        await hub.CreateAccountAsync(a);
        await hub.JoinAsync(b, a);
        await hub.JoinAsync(c, a);
        await hub.RoundAsync();
        var oldHead = a.Engine.Roster!.HeadSeq;
        var snapshot = Directory.GetFiles(RosterDir(hub)).ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);

        await a.Engine.RevokeAsync(b.DeviceId);
        await hub.RoundAsync(a, c);
        Assert.Equal(oldHead + 2, c.Engine.Roster!.HeadSeq);

        // restoring copies of the earlier entries changes nothing (same names = same entries)
        foreach (var (name, bytes) in snapshot) File.WriteAllBytes(Path.Combine(RosterDir(hub), name!), bytes);
        await hub.RoundAsync(a, c);
        Assert.Equal(AccountSyncStatus.Active, a.Engine.Status);

        // rollback: the folder is put back to the old roster (newer entries removed)
        foreach (var f in Directory.GetFiles(RosterDir(hub)).Where(f => !snapshot.ContainsKey(Path.GetFileName(f)))) File.Delete(f);
        await hub.RoundAsync(a, c);
        Assert.Equal(AccountSyncStatus.PossibleTampering, a.Engine.Status);
        Assert.Equal(AccountSyncStatus.PossibleTampering, c.Engine.Status);
        Assert.Contains(c.Engine.Log.Lines, l => l.Contains("ROSTER_ROLLBACK", StringComparison.Ordinal));
        // and across a restart (persisted head)
        Assert.True(await hub.RestartAsync(c));
        await c.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.PossibleTampering, c.Engine.Status);
        // B, revoked, is NOT re-trusted by anyone
        Assert.Equal(AccountSyncMessages.PossibleTampering, await a.Engine.SendToMyDevicesAsync(a.AddText(T(30))));
    }

    // ------------------------------------------------------------------------------------------------ FR-5

    [Fact]
    public async Task FR5_TamperedAndTruncatedItems_RejectedWithoutCrash_Counted()
    {
        var (hub, a, b) = await PairAsync(sa: new AccountSyncSettings(), ob: new FolderRelayOptions { PartialRetryRounds = 2 });
        // bit flip inside the ciphertext of an item
        a.AddText(T(40));
        await a.Engine.SyncAsync();
        var f1 = Directory.GetFiles(ItemsDir(hub, a)).Single();
        var bytes = File.ReadAllBytes(f1);
        bytes[ItemEnvelope.HeaderLength + 20] ^= 0x01;
        File.WriteAllBytes(f1, bytes);
        await b.Engine.SyncAsync();
        Assert.False(b.Has(T(40)));
        Assert.True(Drops(b, "SIGNATURE_BAD") >= 1);

        // truncated item: "not ready" for a bounded number of rounds, then corrupt; later items still arrive
        a.AddText(T(41));
        await a.Engine.SyncAsync();
        var f2 = Directory.GetFiles(ItemsDir(hub, a)).OrderBy(x => x, StringComparer.Ordinal).Last();
        var full = File.ReadAllBytes(f2);
        File.WriteAllBytes(f2, full[..(full.Length / 2)]);
        a.AddText(T(42));
        await a.Engine.SyncAsync();
        for (var i = 0; i < 4; i++) await b.Engine.SyncAsync();
        Assert.False(b.Has(T(41)));
        Assert.True(b.Has(T(42)));
        Assert.True(Counter(b, "ITEM_NOT_READY") >= 1);
        Assert.True(Counter(b, "ITEM_CORRUPT") >= 1);

        // wrong key: signed by A's real key but sealed with a key that is not the account's SRK
        var (env, id) = Forge(a.DeviceId, d => a.Keys.Sign(a.DeviceId, d), new EpochKeys(1, RandomNumberGenerator.GetBytes(32)), T(43), a.Clock.UtcNow);
        await a.Transport.PutItemAsync(S(a), env, id, "", a.Clock.UtcNow.AddDays(30), false);
        var dropsBefore = b.Engine.DroppedTotal;
        await b.Engine.SyncAsync();
        Assert.False(b.Has(T(43)));
        Assert.True(b.Engine.DroppedTotal > dropsBefore);

        // item from another account (other folder) copied into this folder under its own device directory: never read
        var other = Hub();
        var x = other.AddDevice("CF-DEVNAME-X");
        await other.CreateAccountAsync(x);
        x.AddText(T(44));
        await x.Engine.SyncAsync();
        var xItem = Directory.GetFiles(ItemsDir(other, x)).Single();
        var foreignDir = Path.Combine(hub.Root, FolderNames.DevicesDir, x.DeviceId, FolderNames.ItemsDir);
        Directory.CreateDirectory(foreignDir);
        File.Copy(xItem, Path.Combine(foreignDir, Path.GetFileName(xItem)));
        // ... and the same envelope renamed into A's directory (sender in the header is not A): corrupt, skipped
        File.Copy(xItem, Path.Combine(ItemsDir(hub, a), FolderNames.Item(999, ItemEnvelope.ParseHeader(File.ReadAllBytes(xItem)).ItemId, a.Clock.UtcNow.AddDays(9).ToUnixTimeSeconds())));
        await b.Engine.SyncAsync();
        Assert.False(b.Has(T(44)));
        Assert.True(Counter(b, "UNKNOWN_DEVICE_DIR") >= 1);
        Assert.Equal(AccountSyncStatus.Active, b.Engine.Status);

        // tampered key wrap: the new device cannot get the key, nothing crashes
        var c = hub.AddDevice("CF-DEVNAME-C");
        var ticket = await c.Engine.TurnOnAsNewDeviceAsync(FolderHub.Label, AccountSyncMode.Automatic);
        await a.Engine.ApproveWithSafetyCodeAsync(c.DeviceId, ticket.SafetyCode);
        foreach (var w in Directory.GetFiles(Path.Combine(hub.Root, FolderNames.DevicesDir, a.DeviceId, FolderNames.WrapsDir), c.DeviceId + "-*"))
        {
            var wb = File.ReadAllBytes(w);
            wb[wb.Length - 10] ^= 0x10;                                  // inside the signature
            File.WriteAllBytes(w, wb);
        }
        await c.Engine.SyncAsync();
        await c.Engine.SyncAsync();
        Assert.Empty(c.Engine.KnownEpochs);
        Assert.True(Drops(c, "WRAP_SIGNATURE_BAD") >= 1);
        Assert.False(c.Has(T(42)));

        // truncated roster file of an entry this device already verified = withheld entry: possible tampering, no crash
        await b.Engine.SyncAsync();
        var last = Directory.GetFiles(RosterDir(hub)).OrderBy(x2 => x2, StringComparer.Ordinal).Last();
        var rb = File.ReadAllBytes(last);
        File.WriteAllBytes(last, rb[..(rb.Length / 2)]);
        await b.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.PossibleTampering, b.Engine.Status);
        Assert.True(Counter(b, "ROSTER_FILE_UNREADABLE") >= 1);
        // clean the foreign copies (they contain another account's ciphertext only; removed so the layout scan stays strict)
        Directory.Delete(Path.Combine(hub.Root, FolderNames.DevicesDir, x.DeviceId), true);
    }

    [Fact]
    public async Task FR5_TrustedItemFromFutureEpoch_IsWithheldRoster_PossibleTampering()
    {
        var (hub, a, b) = await PairAsync();
        var (env, id) = Forge(a.DeviceId, d => a.Keys.Sign(a.DeviceId, d), new EpochKeys(7, RandomNumberGenerator.GetBytes(32)), T(45), a.Clock.UtcNow);
        await a.Transport.PutItemAsync(S(a), env, id, "", a.Clock.UtcNow.AddDays(30), false);
        await b.Engine.SyncAsync();
        Assert.False(b.Has(T(45)));
        Assert.Equal(AccountSyncStatus.PossibleTampering, b.Engine.Status);   // engine rule: a trusted sender on an unknown epoch = withheld rotate
    }

    // ------------------------------------------------------------------------------------------------ FR-6

    [Fact]
    public async Task FR6_OfflineDeviceDuringRotation_ComesBack_GetsNewKey_RevokedStaysOut()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        var b = hub.AddDevice("CF-DEVNAME-B");
        var c = hub.AddDevice("CF-DEVNAME-C");
        await hub.CreateAccountAsync(a);
        await hub.JoinAsync(b, a);
        await hub.JoinAsync(c, a);
        await hub.RoundAsync();
        // C is offline (never runs) while A revokes B and rotates
        await a.Engine.RevokeAsync(b.DeviceId);
        a.AddText(T(50));
        await a.Engine.SyncAsync();
        await b.Engine.SyncAsync();
        Assert.Null(c.Keys.GetSecret(c.DeviceId, "srk-2"));
        // C comes back
        await c.Engine.SyncAsync();
        await c.Engine.SyncAsync();
        Assert.NotNull(c.Keys.GetSecret(c.DeviceId, "srk-2"));
        Assert.True(c.Has(T(50)));
        Assert.Equal(AccountSyncStatus.Active, c.Engine.Status);
        Assert.False(b.Has(T(50)));
        Assert.Null(b.Keys.GetSecret(b.DeviceId, "srk-2"));
        // C writes, A reads; B still cannot
        c.AddText(T(51));
        await hub.RoundAsync();
        Assert.True(a.Has(T(51)));
        Assert.False(b.Has(T(51)));
    }

    // ------------------------------------------------------------------------------------------------ FR-7

    [Fact]
    public async Task FR7_HostileFiles_IgnoredOrBounded_NoCrash_BoundedMemory()
    {
        var (hub, a, b) = await PairAsync(ob: new FolderRelayOptions { MaxScanEntriesPerDir = 80, PartialRetryRounds = 1 });
        a.AddText(T(60));
        await a.Engine.SyncAsync();
        var items = ItemsDir(hub, a);
        var planted = new List<string>();
        string Plant(string dir, string name, byte[] data)
        {
            Directory.CreateDirectory(dir);
            var p = Path.Combine(dir, name);
            File.WriteAllBytes(p, data);
            planted.Add(p);
            return p;
        }
        var exp = a.Clock.UtcNow.AddDays(9).ToUnixTimeSeconds();
        // oversized (sparse) file with a valid item name: never read
        var big = Path.Combine(items, FolderNames.Item(900, Guid.NewGuid(), exp));
        using (var fs = new FileStream(big, FileMode.CreateNew)) fs.SetLength(ItemEnvelope.MaxEnvelopeBytes + 1);
        planted.Add(big);
        // zero-byte file with a valid name, temp file of another device, wrong extensions, non-opaque / traversal-looking names
        Plant(items, FolderNames.Item(901, Guid.NewGuid(), exp), []);
        var otherTemp = Plant(items, ".tmp-" + b.DeviceId + "x-" + Guid.NewGuid().ToString("N"), [1, 2, 3]);
        Plant(items, FolderNames.Item(902, Guid.NewGuid(), exp) + ".bak", [1]);
        Plant(items, "0000000903-notahex-00000000000.cfit", [1]);
        Plant(items, "readme.txt", [1]);
        Plant(items, "..cfit", [1]);
        Plant(items, "%2e%2e%5cescape.cfit", [1]);
        Plant(Path.Combine(hub.Root, FolderNames.DevicesDir), "not-a-device-dir.cfit", [1]);
        Plant(Path.Combine(hub.Root, FolderNames.DevicesDir, "evil"), "x.cfit", [1]);
        Plant(Path.Combine(hub.Root, FolderNames.RosterDir), $"{99:D10}-{new string('b', 64)}.cfre", [0x43, 0x46, 0x52, 0x45, 1, 9, 9, 9]);
        // a directory where an item file is expected
        var dirAsFile = Path.Combine(items, FolderNames.Item(904, Guid.NewGuid(), exp));
        Directory.CreateDirectory(dirAsFile);
        // huge directory (the reader's listing cap is 80 entries in this test)
        for (var i = 0; i < 150; i++) Plant(items, $"zz-junk-{i:D4}.dat", [1]);
        // symbolic link with a valid item name (skipped when the OS refuses to create it without elevation / developer mode)
        var link = Path.Combine(items, FolderNames.Item(905, Guid.NewGuid(), exp));
        var linkCreated = false;
        try
        {
            File.CreateSymbolicLink(link, Directory.GetFiles(items, "*.cfit").First(f => f != big));
            linkCreated = true;
            planted.Add(link);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            output.WriteLine("FR-7 SKIPPED PART: symbolic link not created (" + e.GetType().Name + "): the OS refuses it without elevation or developer mode.");
        }
        a.AddText(T(61));
        await a.Engine.SyncAsync();

        var alloc = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 3; i++) await b.Engine.SyncAsync();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - alloc;
        output.WriteLine($"FR-7 allocated during 3 hostile rounds: {allocated} bytes; link created: {linkCreated}");
        Assert.True(allocated < ItemEnvelope.MaxEnvelopeBytes, $"allocated {allocated}");   // the oversized file was never read
        Assert.Equal(AccountSyncStatus.Active, b.Engine.Status);
        Assert.Equal(AccountSyncStatus.Active, a.Engine.Status);
        Assert.True(b.Has(T(60)));
        var counters = b.Engine.TransportCounters;
        output.WriteLine("FR-7 counters: " + string.Join(", ", counters.Select(kv => kv.Key + "=" + kv.Value)));
        Assert.True(counters.GetValueOrDefault("FILE_TOO_LARGE") >= 1);
        Assert.True(counters.GetValueOrDefault("NAME_REJECTED") >= 3);
        Assert.True(counters.GetValueOrDefault("SCAN_CAP_DIR") >= 1);
        Assert.True(counters.GetValueOrDefault("NOT_A_FILE") >= 1);
        Assert.True(counters.GetValueOrDefault("ITEM_CORRUPT") + counters.GetValueOrDefault("ITEM_NOT_READY") >= 1);
        if (linkCreated) Assert.True(counters.GetValueOrDefault("LINK_IGNORED") >= 1);
        // nobody deleted files it does not own (the other device's temp file is still there)
        Assert.True(File.Exists(otherTemp));
        Assert.All(planted, p => Assert.True(File.Exists(p) || new FileInfo(p).LinkTarget is not null, p));
        // cleanup of the planted hostile files (the layout scan at the end stays strict for everything else)
        foreach (var p in planted) File.Delete(p);
        Directory.Delete(dirAsFile);
        Directory.Delete(Path.Combine(hub.Root, FolderNames.DevicesDir, "evil"), true);
        Assert.True(b.Has(T(61)) || Counter(b, "SCAN_CAP_DIR") >= 1);
    }

    [Fact]
    public void FR7_ContainerAndNames_RejectGarbage()
    {
        Assert.Null(FolderContainer.Decode([], "CFRE", 10));
        Assert.Null(FolderContainer.Decode("CFRE"u8.ToArray(), "CFRE", 10));
        var ok = FolderContainer.Encode("CFKW", [1, 2], [3]);
        Assert.Equal(2, FolderContainer.Decode(ok, "CFKW", 10)!.Count);
        Assert.Null(FolderContainer.Decode(ok, "CFRE", 10));               // wrong magic
        Assert.Null(FolderContainer.Decode(ok[..^1], "CFKW", 10));         // truncated
        Assert.Null(FolderContainer.Decode(ok, "CFKW", 1));                // part over the cap
        var lying = (byte[])ok.Clone();
        lying[9] = 0xFF;                                                    // length field larger than the file
        Assert.Null(FolderContainer.Decode(lying, "CFKW", 1 << 20));
        Assert.DoesNotMatch(FolderNames.ItemFile, "0000000001-" + new string('a', 32) + "-00000000001.cfit.tmp");
        Assert.DoesNotMatch(FolderNames.DeviceDir, "..\\x");
        Assert.False(FolderNames.IsKnownName("devices/X/items", "../a.cfit"));
        Assert.Equal(Path.Combine("D:\\x", FolderNames.DirectoryName), FolderRelayTransport.ResolveRoot("D:\\x\\"));
        Assert.Equal(Path.Combine("D:\\x", FolderNames.DirectoryName), FolderRelayTransport.ResolveRoot(Path.Combine("D:\\x", SyncFolder.DirectoryName)));
        Assert.Equal(Path.Combine("D:\\x", FolderNames.DirectoryName), FolderRelayTransport.ResolveRoot(Path.Combine("D:\\x", FolderNames.DirectoryName)));
    }

    // ------------------------------------------------------------------------------------------------ FR-8

    [Fact]
    public async Task FR8_ItemCap_TrimsOldestFirst_WithMessageCode()
    {
        var o = new FolderRelayOptions { MaxItems = 5 };
        var (hub, a, b) = await PairAsync(oa: o);
        for (var i = 0; i < 7; i++) { a.AddText(T(70 + i)); await a.Engine.SyncAsync(); }
        var files = Directory.GetFiles(ItemsDir(hub, a)).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(5, files.Count);
        Assert.Equal(AccountSyncMessages.StorageFullOldestRemoved, a.Engine.LastMessageCode);
        Assert.Contains(a.Engine.Log.Lines, l => l.StartsWith("RELAY_TRIMMED_OLDEST", StringComparison.Ordinal));
        var seqs = files.Select(f => long.Parse(f![..10], System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(seqs.Max() - 4, seqs.Min());                        // the 5 newest remain
    }

    [Fact]
    public async Task FR8_Ttl_OwnerPrunes_ReadersIgnoreExpired_WithGrace()
    {
        var (hub, a, b) = await PairAsync(sa: new AccountSyncSettings { RetentionDays = 1 });
        a.AddText(T(80));
        await a.Engine.SyncAsync();
        Assert.Single(Directory.GetFiles(ItemsDir(hub, a)));
        hub.Clock.Advance(TimeSpan.FromHours(30));                      // expired for A, inside B's 24 h grace
        await b.Engine.SyncAsync();
        Assert.True(b.Has(T(80)));
        var c = hub.AddDevice("CF-DEVNAME-C");
        await hub.JoinAsync(c, a);
        a.AddText(T(81));
        await a.Engine.SyncAsync();                                     // A prunes its expired item
        Assert.Single(Directory.GetFiles(ItemsDir(hub, a)));
        Assert.True(Counter(a, "PRUNED_EXPIRED") >= 1);
        // a reader that first sees an item past expiry + grace ignores it (A is not pruning this time)
        hub.Clock.Advance(TimeSpan.FromHours(49));
        await c.Engine.SyncAsync();
        Assert.False(c.Has(T(81)));
        Assert.True(Counter(c, "ITEM_EXPIRED_SKIPPED") >= 1);
    }

    [Fact]
    public async Task FR8_ByteQuota_Enforced_PruneTouchesOnlyOwnFiles()
    {
        // each text envelope is 1 226 bytes (1 KiB bucket + header + tag + signature): 3 fit in 4 000 bytes
        var o = new FolderRelayOptions { MaxAccountBytes = 4_000 };
        var (hub, a, b) = await PairAsync(oa: o, ob: new FolderRelayOptions { MaxAccountBytes = 4_000 });
        for (var i = 0; i < 4; i++) { a.AddText(T(90 + i)); await a.Engine.SyncAsync(); }
        Assert.Equal(3, Directory.GetFiles(ItemsDir(hub, a)).Length);
        Assert.Equal(AccountSyncMessages.StorageFullOldestRemoved, a.Engine.LastMessageCode);
        var aFiles = Directory.GetFiles(ItemsDir(hub, a)).ToHashSet();
        // B cannot make room by deleting A's files: it refuses to grow the folder
        b.AddText(T(95));
        await b.Engine.SyncAsync();
        Assert.True(aFiles.SetEquals(Directory.GetFiles(ItemsDir(hub, a))));
        Assert.False(Directory.Exists(ItemsDir(hub, b)) && Directory.GetFiles(ItemsDir(hub, b)).Length > 0);
        Assert.True(Counter(b, "FOLDER_FULL") >= 1);
        Assert.Contains(b.Engine.Log.Lines, l => l == "SYNC_ROUND_FAILED_FOLDER_FULL");
    }

    [Fact]
    public async Task FR8_PerDeviceFileCap_And_DeleteRequestsHonouredByOwnerOnly()
    {
        var (hub, a, b) = await PairAsync(oa: new FolderRelayOptions { MaxFilesPerDeviceDir = 2 });
        for (var i = 0; i < 4; i++) { a.AddText(T(100 + i)); await a.Engine.SyncAsync(); }
        Assert.Equal(2, Directory.GetFiles(ItemsDir(hub, a)).Length);
        // B sends an item; A deletes it everywhere: A writes a delete request, only B (the owner) removes B's file
        var bid = b.AddText(T(110));
        await hub.RoundAsync();
        var localOnA = a.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == T(110)).Id;
        var bFile = Directory.GetFiles(ItemsDir(hub, b)).Single();
        await a.Engine.DeleteEverywhereAsync(localOnA);
        Assert.True(File.Exists(bFile));                                 // A did not touch B's file
        Assert.Single(Directory.GetFiles(Path.Combine(hub.Root, FolderNames.DevicesDir, a.DeviceId, FolderNames.DeletesDir)));
        await b.Engine.SyncAsync();
        Assert.False(File.Exists(bFile));                                // the owner honoured it
        Assert.True(Counter(b, "DELETE_REQUEST_HONOURED") >= 1);
        Assert.False(b.Has(T(110)));                                     // the tombstone removed it on B too (to B's Trash)
        await a.Engine.SyncAsync();
        Assert.Empty(Directory.GetFiles(Path.Combine(hub.Root, FolderNames.DevicesDir, a.DeviceId, FolderNames.DeletesDir)));   // request cleaned
        _ = bid;
    }

    // ------------------------------------------------------------------------------------------------ FR-9

    [Theory]
    [InlineData(3)]
    [InlineData(-3)]
    public async Task FR9_ClockSkew_PlusMinus3Days_StillSyncs(int days)
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        var b = hub.AddDevice("CF-DEVNAME-B", TimeSpan.FromDays(days));
        var c = hub.AddDevice("CF-DEVNAME-C", TimeSpan.FromDays(-days));
        await hub.CreateAccountAsync(a);
        await hub.JoinAsync(b, a);
        await hub.JoinAsync(c, b);                                      // approved by the skewed device
        a.AddText(T(120));
        b.AddText(T(121));
        c.AddText(T(122));
        await hub.RoundAsync();
        foreach (var d in new[] { a, b, c })
            foreach (var n in new[] { 120, 121, 122 }) Assert.True(d.Has(T(n)), $"{d.Name} misses {n}");
        Assert.All(new[] { a, b, c }, d => Assert.Equal(AccountSyncStatus.Active, d.Engine.Status));
    }

    // ------------------------------------------------------------------------------------------------ FR-10

    private sealed class SimulatedCrashException : Exception;

    [Fact]
    public async Task FR10_CrashBetweenTempAndRename_ReadersSeeNothing_NextRunCleansOwnTemp()
    {
        var hub = Hub();
        var armed = false;
        var o = new FolderRelayOptions
        {
            BeforeRenameHook = p => { if (armed && p.Contains(Path.DirectorySeparatorChar + FolderNames.ItemsDir + Path.DirectorySeparatorChar)) throw new SimulatedCrashException(); },
        };
        var a = hub.AddDevice("CF-DEVNAME-A", options: o, persistent: true);
        var b = hub.AddDevice("CF-DEVNAME-B");
        await hub.CreateAccountAsync(a);
        await hub.JoinAsync(b, a);
        a.AddText(T(130));
        armed = true;
        await Assert.ThrowsAsync<SimulatedCrashException>(() => a.Engine.SyncAsync());
        var temps = Directory.GetFiles(ItemsDir(hub, a), ".tmp-*");
        Assert.Single(temps);
        Assert.Empty(Directory.GetFiles(ItemsDir(hub, a), "*.cfit"));
        await b.Engine.SyncAsync();
        Assert.False(b.Has(T(130)));
        Assert.Equal(AccountSyncStatus.Active, b.Engine.Status);
        armed = false;
        Assert.True(await hub.RestartAsync(a));                         // "next run"
        Assert.Empty(Directory.GetFiles(ItemsDir(hub, a), ".tmp-*"));
        await a.Engine.SyncAsync();
        await b.Engine.SyncAsync();
        Assert.Equal(1, b.CountOf(T(130)));
    }

    // ------------------------------------------------------------------------------------------------ FR-11

    [Fact]
    public async Task FR11_Restart_Resumes_NoDuplicates_RejectsRolledBackRoster()
    {
        var (hub, a, b) = await PairAsync(persistentB: true);
        a.AddText(T(140));
        await hub.RoundAsync();
        Assert.Equal(1, b.CountOf(T(140)));
        Assert.True(await hub.RestartAsync(b));
        Assert.Equal(AccountSyncStatus.Active, b.Engine.Status);
        Assert.Contains(b.Engine.Log.Lines, l => l.StartsWith("STATE_RESUMED", StringComparison.Ordinal));
        await hub.RoundAsync();
        await hub.RoundAsync();
        Assert.Equal(1, b.CountOf(T(140)));
        Assert.Equal(1, a.CountOf(T(140)));
        a.AddText(T(141));
        await hub.RoundAsync();
        Assert.Equal(1, b.CountOf(T(141)));
        b.AddText(T(142));
        await hub.RoundAsync();
        Assert.True(a.Has(T(142)));
        // roster moves on, B persists the new head; then the folder is rolled back while B is not running
        await a.Engine.RotateKeysAsync();
        await b.Engine.SyncAsync();
        var head = b.Engine.Roster!.HeadSeq;
        File.Delete(Directory.GetFiles(RosterDir(hub), $"{head:D10}-*.cfre").Single());
        Assert.True(await hub.RestartAsync(b));
        Assert.Equal(AccountSyncStatus.PossibleTampering, b.Engine.Status);
        Assert.Contains(b.Engine.Log.Lines, l => l.Contains("ROSTER_ROLLBACK", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------------------------------------ FR-12

    [Fact]
    public async Task FR12_NoPlaintextInFolder_AfterFullFlow_OnlyAllowedFileKinds()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A", settings: new AccountSyncSettings { SyncImages = true, SyncRichText = true });
        var b = hub.AddDevice("CF-DEVNAME-B");
        var c = hub.AddDevice("CF-DEVNAME-C");
        await hub.CreateAccountAsync(a);
        await hub.JoinAsync(b, a);
        await hub.JoinAsync(c, a);
        for (var i = 0; i < 5; i++) a.AddText(T(150 + i), "cf-synth-app-a.exe");
        a.Store.AddClip([new ClipFormat(ClipTypes.ImageTypes.First(), Synth.Png(3, 200))], "CF-SYNTH-IMG-0001", "cf-synth-app-a.exe");
        b.AddText(Synth.Link(1), "cf-synth-app-b.exe");
        await hub.RoundAsync();
        await a.Engine.SendToMyDevicesAsync(a.AddText(T(160)), targetDeviceId: c.DeviceId);
        await a.Engine.RevokeAsync(b.DeviceId);
        await a.Engine.RotateRecoveryKeyAsync();
        c.AddText(T(161));
        await hub.RoundAsync();
        Assert.True(c.Has(T(160)));
        var dump = hub.Dump();
        Assert.Contains(dump, f => f.Name.EndsWith(".cfit", StringComparison.Ordinal));
        Assert.Contains(dump, f => f.Name.EndsWith(".cfre", StringComparison.Ordinal));
        Assert.Contains(dump, f => f.Name.EndsWith(".cfkw", StringComparison.Ordinal));
        Assert.Contains(dump, f => f.Name == FolderNames.RecoveryFile);
        Assert.DoesNotContain(dump, f => f.Name == FolderNames.JoinFile);    // every join request was removed after approval
        var leaks = FolderLeakScan.Scan(hub, hub.Devices.Select(d => d.Name), [Synth.Link(1), "cf-synth-app", ".exe"]);
        Assert.True(leaks.Count == 0, string.Join("; ", leaks));
        // file names are opaque: only ids, numbers and random hex
        Assert.All(dump, f => Assert.True(FolderNames.IsKnownName(f.Rel, f.Name), f.Rel + "/" + f.Name));
        // and the engine / transport logs and counters hold codes only
        foreach (var d in hub.Devices)
            foreach (var line in d.Engine.Log.Lines.Concat(d.Engine.TransportCounters.Keys))
                Assert.DoesNotContain(FolderLeakScan.Needles.Concat(hub.Devices.Select(x => x.Name)), n => line.Contains(n, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------------------------------------ FR-13

    [Fact]
    public async Task FR13_SensitiveAndNoCloudClips_NeverWrittenToTheFolder()
    {
        var (hub, a, b) = await PairAsync();
        a.AddText(T(170));
        await hub.RoundAsync();
        var before = hub.ItemFiles().Count;
        var locked = a.AddText(T(171));
        a.Store.Lock([locked], RandomNumberGenerator.GetBytes(VaultCrypto.KeyByteCount));
        var copyBuffer = a.AddText(T(172), "copybuffer");
        var noCloud = a.AddText(T(173));
        a.Store.SetNoCloud(noCloud, true);
        var card = a.AddText(AccountSyncFilterTests.Samples.Card + " CF-SYNTH-TEXT-0174");
        var pem = a.AddText(AccountSyncFilterTests.Samples.Pem);
        await hub.RoundAsync();
        await hub.RoundAsync();
        Assert.Equal(before, hub.ItemFiles().Count);
        // manual "send to my devices" of hard exclusions is refused; the sensitive ones need confirmation
        Assert.Equal(FilterCodes.HardLocked, await a.Engine.SendToMyDevicesAsync(locked));
        Assert.Equal(FilterCodes.HardCopyBuffer, await a.Engine.SendToMyDevicesAsync(copyBuffer));
        Assert.Equal(FilterCodes.HardNoCloud, await a.Engine.SendToMyDevicesAsync(noCloud));
        Assert.Equal(FilterCodes.NeedsConfirmation, await a.Engine.SendToMyDevicesAsync(card));
        Assert.Equal(FilterCodes.NeedsConfirmation, await a.Engine.SendToMyDevicesAsync(pem));
        Assert.Equal(before, hub.ItemFiles().Count);
        Assert.False(b.Has(T(171)) || b.Has(T(172)) || b.Has(T(173)));
    }

    [Fact]
    public void FR13_NoNetworkCode_InAccountSyncSources()
    {
        var root = RepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "windows", "src", "ClipFox.Core", "AccountSync"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "windows", "src", "ClipFox.App"), "AccountSync*.cs", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "windows", "src", "ClipFox.App", "UI"), "SettingsWindow.AccountSync*.cs"))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "windows", "tests", "ClipFox.SyncPeer"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
            .ToList();
        Assert.Contains(files, f => f.EndsWith("FolderRelayTransport.cs", StringComparison.Ordinal));
        Assert.Contains(files, f => f.EndsWith("AccountSyncFolderMode.cs", StringComparison.Ordinal));
        Assert.Contains(files, f => f.EndsWith("SettingsWindow.AccountSync.cs", StringComparison.Ordinal));
        string[] forbidden = ["HttpClient", "System.Net", "Socket", "TcpClient", "UdpClient", "WebSocket", "Dns.", "WebRequest", "NetworkStream", "HttpListener", "System.Web"];
        var hits = new List<string>();
        foreach (var f in files)
        {
            foreach (var raw in File.ReadLines(f))
            {
                var code = raw;
                var c = code.IndexOf("//", StringComparison.Ordinal);
                if (c >= 0) code = code[..c];
                foreach (var t in forbidden)
                    if (code.Contains(t, StringComparison.Ordinal)) hits.Add($"{Path.GetFileName(f)}: {t}");
            }
        }
        Assert.True(hits.Count == 0, string.Join("; ", hits));
        Assert.True(files.Count >= 12, "scanned " + files.Count);
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows", "ClipFox.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    // ------------------------------------------------------------------------------------------------ FR-14

    [Fact]
    public async Task FR14_CoexistsWithDmsyncFolderSync_InSameParent_DedupeByContentHash()
    {
        var (hub, a, b) = await PairAsync();
        const string pass = "CF synthetic passphrase 0001";
        var dmA = new SyncEngine(a.Store, new SyncOptions { DeviceId = a.DeviceId, DeviceName = "CF-DEVNAME-A", StateDirectory = Path.Combine(a.PrivateDir, "dmsync") });
        var dmB = new SyncEngine(b.Store, new SyncOptions { DeviceId = b.DeviceId, DeviceName = "CF-DEVNAME-B", StateDirectory = Path.Combine(b.PrivateDir, "dmsync") });
        var dmsyncDir = Path.Combine(hub.Shared, SyncFolder.DirectoryName);

        // path 1: .dmsync first, then account sync
        a.AddText(T(180));
        Assert.Null(dmA.SyncNow(hub.Shared, pass, hub.Clock.UtcNow).HardError);
        await a.Engine.SyncAsync();
        Assert.Null(dmB.SyncNow(hub.Shared, pass, hub.Clock.UtcNow).HardError);
        Assert.True(b.Has(T(180)));
        await b.Engine.SyncAsync();
        await b.Engine.SyncAsync();
        Assert.Equal(1, b.CountOf(T(180)));

        // path 2: account sync first, then .dmsync
        a.AddText(T(181));
        await hub.RoundAsync();
        Assert.Equal(1, b.CountOf(T(181)));
        var accountFiles = hub.Dump().ToDictionary(f => f.Rel + "/" + f.Name, f => Convert.ToHexString(SHA256.HashData(f.Bytes)));
        Assert.Null(dmA.SyncNow(hub.Shared, pass, hub.Clock.UtcNow).HardError);
        Assert.Null(dmB.SyncNow(hub.Shared, pass, hub.Clock.UtcNow).HardError);
        Assert.Equal(1, b.CountOf(T(181)));
        Assert.Equal(1, a.CountOf(T(181)));
        Assert.Equal(1, a.CountOf(T(180)));
        // the .dmsync run did not touch the account-sync folder ...
        var after = hub.Dump().ToDictionary(f => f.Rel + "/" + f.Name, f => Convert.ToHexString(SHA256.HashData(f.Bytes)));
        Assert.Equal(accountFiles.OrderBy(k => k.Key).ToList(), after.OrderBy(k => k.Key).ToList());
        // ... and an account-sync round does not touch the .dmsync folder (which holds device-*.dmsync files only)
        var dm = Directory.GetFiles(dmsyncDir).ToDictionary(f => f, f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
        Assert.All(dm.Keys, f => Assert.Matches("^device-[0-9A-F-]{36}\\.dmsync$", Path.GetFileName(f)));
        await hub.RoundAsync();
        Assert.Equal(dm, Directory.GetFiles(dmsyncDir).ToDictionary(f => f, f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))));
        Assert.False(Directory.Exists(Path.Combine(dmsyncDir, FolderNames.DirectoryName)));
        Assert.Empty(Directory.GetDirectories(dmsyncDir));
        // no echo: B did not send the clip it already had back as a new item
        Assert.False(Directory.Exists(ItemsDir(hub, b)) && Directory.GetFiles(ItemsDir(hub, b)).Length > 0);
    }

    // ------------------------------------------------------------------------------------------------ manual share + selective sync

    [Fact]
    public async Task Selective_GroupAndTypeAndAppAllowlists_OverFolder()
    {
        var sa = new AccountSyncSettings { SyncImages = false, SyncedGroups = ["CF-GROUP-OK"], NeverSyncApps = "cf-synth-app-never.exe" };
        var (hub, a, b) = await PairAsync(sa: sa);
        var ok = a.Store.CreateGroup("CF-GROUP-OK");
        var no = a.Store.CreateGroup("CF-GROUP-NO");
        a.AddText(T(200), parent: ok);
        a.AddText(T(201), parent: no);
        a.AddText(T(202));                                                // outside any group
        a.Store.AddClip([new ClipFormat(ClipTypes.ImageTypes.First(), Synth.Png(9))], "CF-SYNTH-IMG-0002", "test.exe");
        a.AddText(T(203), "cf-synth-app-never.exe");
        await hub.RoundAsync();
        Assert.True(b.Has(T(200)));
        Assert.False(b.Has(T(201)));
        Assert.True(b.Has(T(202)));
        Assert.False(b.Has("CF-SYNTH-IMG-0002"));
        Assert.False(b.Has(T(203)));
        Assert.Contains(a.Engine.Log.Lines, l => l == "ITEM_EXCLUDED_" + FilterCodes.GroupNotSynced);
        Assert.Contains(a.Engine.Log.Lines, l => l == "ITEM_EXCLUDED_" + FilterCodes.TypeExcluded);
        Assert.Contains(a.Engine.Log.Lines, l => l == "ITEM_EXCLUDED_" + FilterCodes.AppExcluded);
        // "only sync from" list
        a.Settings.NeverSyncApps = "";
        a.Settings.OnlySyncApps = "cf-synth-app-only.exe";
        a.AddText(T(204), "cf-synth-app-only.exe");
        a.AddText(T(205), "cf-synth-app-other.exe");
        await hub.RoundAsync();
        Assert.True(b.Has(T(204)));
        Assert.False(b.Has(T(205)));
    }

    [Fact]
    public async Task Manual_SendToOneDevice_ToAll_SensitiveNeedsConfirmation_ManualOnlySendsNothingAutomatically()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        var b = hub.AddDevice("CF-DEVNAME-B");
        var c = hub.AddDevice("CF-DEVNAME-C");
        await hub.CreateAccountAsync(a, AccountSyncMode.ManualOnly);
        await hub.JoinAsync(b, a);
        await hub.JoinAsync(c, a);
        a.AddText(T(210));
        await hub.RoundAsync();
        Assert.Empty(hub.ItemFiles(a));                                  // Manual only: nothing automatic
        Assert.False(b.Has(T(210)));

        Assert.Equal(FilterCodes.Allowed, await a.Engine.SendToMyDevicesAsync(a.AddText(T(211)), targetDeviceId: b.DeviceId));
        await hub.RoundAsync();
        Assert.True(b.Has(T(211)));
        Assert.False(c.Has(T(211)));
        Assert.Contains(c.Engine.Log.Lines, l => l == "ITEM_FOR_OTHER_DEVICE");

        Assert.Equal(FilterCodes.Allowed, await a.Engine.SendToMyDevicesAsync(a.AddText(T(212))));
        await hub.RoundAsync();
        Assert.True(b.Has(T(212)));
        Assert.True(c.Has(T(212)));

        var card = a.AddText(AccountSyncFilterTests.Samples.Card + " CF-SYNTH-TEXT-0213");
        Assert.Equal(FilterCodes.NeedsConfirmation, await a.Engine.SendToMyDevicesAsync(card));
        Assert.Equal(AccountSyncMessages.SensitiveNeedsConfirmation, a.Engine.LastMessageCode);
        Assert.Equal(FilterCodes.Allowed, await a.Engine.SendToMyDevicesAsync(card, confirmSensitive: true));
        await hub.RoundAsync();
        var onB = b.Store.Clips(new ClipFilter { Limit = 0 }).Single(x => x.Text.EndsWith("CF-SYNTH-TEXT-0213", StringComparison.Ordinal)).Id;
        Assert.True(b.Engine.IsSensitiveReceived(onB));
        // hard exclusions stay excluded even when sent by hand
        var locked = a.AddText(T(214));
        a.Store.Lock([locked], RandomNumberGenerator.GetBytes(VaultCrypto.KeyByteCount));
        Assert.Equal(FilterCodes.HardLocked, await a.Engine.SendToMyDevicesAsync(locked, confirmSensitive: true));
        Assert.Equal(FilterCodes.HardCopyBuffer, await a.Engine.SendToMyDevicesAsync(a.AddText(T(215), "copybuffer"), confirmSensitive: true));
    }

    [Fact]
    public async Task Off_MakesZeroFolderWrites_FolderNotCreatedBeforeTurnOn()
    {
        var hub = Hub();
        var a = hub.AddDevice("CF-DEVNAME-A");
        a.AddText(T(220));
        var r = await a.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.Off, r.Status);
        Assert.Equal(FilterCodes.ModeOff, await a.Engine.SendToMyDevicesAsync(a.AddText(T(221))));
        Assert.False(Directory.Exists(hub.Root));
        Assert.Empty(Directory.GetFileSystemEntries(hub.Shared));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(a.PrivateDir), p => !p.EndsWith(".db", StringComparison.Ordinal) && !p.Contains(".db-", StringComparison.Ordinal));
        // after Turn on, then Off again: no further writes at all
        var b = hub.AddDevice("CF-DEVNAME-B");
        await hub.CreateAccountAsync(a);
        await hub.JoinAsync(b, a);
        await hub.RoundAsync();
        a.Settings.SetMode(AccountSyncMode.Off);
        var snapshot = Directory.EnumerateFiles(hub.Root, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => File.GetLastWriteTimeUtc(f).Ticks);
        a.AddText(T(222));
        await a.Engine.SyncAsync();
        Assert.Equal(FilterCodes.ModeOff, await a.Engine.SendToMyDevicesAsync(a.AddText(T(223))));
        var now = Directory.EnumerateFiles(hub.Root, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => File.GetLastWriteTimeUtc(f).Ticks);
        Assert.Equal(snapshot.OrderBy(k => k.Key).ToList(), now.OrderBy(k => k.Key).ToList());
    }

    // ------------------------------------------------------------------------------------------------ key store / state store

    [Fact]
    public void KeyStore_RefusesSharedFolder_AndRoundTripsThroughTheProtector()
    {
        var hub = Hub();
        Assert.Throws<ArgumentException>(() => new FileDeviceKeyStore(Path.Combine(hub.Root, "keys"), NoProtection.Instance, hub.Root));
        Assert.Throws<ArgumentException>(() => new FileDeviceKeyStore(hub.Root, NoProtection.Instance, hub.Root));
        var priv = Path.Combine(hub.Dir, "private-keys");
        var flip = new XorProtector();
        var id = Guid.NewGuid().ToString("D").ToUpperInvariant();
        byte[] pub;
        using (var k = new FileDeviceKeyStore(priv, flip, hub.Root))
        {
            pub = k.GetOrCreate(id).Dik;
            k.PutSecret(id, "srk-1", [1, 2, 3]);
        }
        Assert.Equal(0, File.ReadAllBytes(Path.Combine(priv, FileDeviceKeyStore.FileName)).AsSpan().IndexOf("srk-1"u8) >= 0 ? 1 : 0);   // protected on disk
        using (var k2 = new FileDeviceKeyStore(priv, flip, hub.Root))
        {
            Assert.Equal(pub, k2.GetOrCreate(id).Dik);
            Assert.Equal(new byte[] { 1, 2, 3 }, k2.GetSecret(id, "srk-1"));
            var sig = k2.Sign(id, [9]);
            Assert.True(P256.Verify(pub, [9], sig));
            k2.Destroy(id);
        }
        Assert.False(File.Exists(Path.Combine(priv, FileDeviceKeyStore.FileName)));
    }

    private sealed class XorProtector : ISecretProtector
    {
        public string Label => "xor (test)";
        public byte[] Protect(byte[] p) => p.Select(x => (byte)(x ^ 0x5A)).ToArray();
        public byte[] Unprotect(byte[] b) => Protect(b);
    }
}
