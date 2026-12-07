using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.InMemory;
using Samples = ClipFox.Core.Tests.AccountSyncFilterTests.Samples;

namespace ClipFox.Core.Tests;

/// Design §14.2 cases T-C2…T-C4 (envelope), T-S1…T-S3 (filter, end to end), T-M1…T-M3 (merge), T-Q1 (limits),
/// T-H1 (hostile device), T-L1 (logs) and T-P1 (mobile rules at engine level). In-process fakes only, synthetic data only.
public class AccountSyncDataPathTests : AccountSyncTestBase
{
    // ================================================================ T-C2

    /// T-C2: envelope round trip; a 1-bit flip anywhere breaks the signature, and anywhere outside the signature also breaks
    /// AEAD. End to end: each flipped delivery is dropped quietly with a counter, no exception escapes, the clean copy then
    /// arrives exactly once.
    [Fact]
    public async Task T_C2_AnyBitFlip_IsDroppedWithCounter_NoExceptionEscapes()
    {
        using var dik = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keys = new EpochKeys(1, RandomNumberGenerator.GetBytes(32));
        var body = new ItemBody { Kind = ItemBody.KindClip, Clip = AccountSyncTrustTests.Clip(Synth.Text(70)), RosterSeq = 3, RosterHead = new string('a', 64), KnownEpoch = 1 };
        var id = Guid.NewGuid();
        var env = ItemEnvelope.Seal(body, keys, id, Guid.NewGuid(), DateTimeOffset.FromUnixTimeSeconds(1_764_000_000), d => P256.Sign(dik, d));
        var pub = P256.PublicKey(dik);
        Assert.True(ItemEnvelope.VerifySignature(env, pub));
        var back = ItemEnvelope.Open(env, keys);
        Assert.Equal(Synth.Text(70), Encoding.UTF8.GetString(back.Clip!.Formats[0].Data));
        Assert.Equal(id, ItemEnvelope.ParseHeader(env).ItemId);

        var sigStart = env.Length - ItemEnvelope.SigLength;
        for (var pos = 0; pos < env.Length; pos++)
        {
            var bad = (byte[])env.Clone();
            bad[pos] ^= (byte)(1 << (pos % 8));
            Assert.False(ItemEnvelope.VerifySignature(bad, pub), $"signature still valid after flip at {pos}");
            if (pos < sigStart)
                Assert.Throws<AccountSyncCryptoException>(() => ItemEnvelope.Open(bad, keys));   // header, wrap, nonce, ciphertext, tag
        }

        // end to end through a tampering relay
        var hub = NewHub(chaos: true);
        var chaos = (ChaosRelay)hub.Relay;
        var (win, others, _) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        chaos.AppliesTo = d => d == mac.DeviceId;
        chaos.StaleCursor = true;
        chaos.TamperEnvelope = b => b;      // set before the item exists so no clean copy slips through
        chaos.DropWhen = _ => true;
        win.AddText(Synth.Text(71));
        await win.Engine.SyncAsync();
        var len = hub.Relay.RawItems(AliceAccount).Single().Envelope.Length;
        chaos.DropWhen = null;
        int[] positions = [0, 3, 4, 5, 8, 9, 24, 25, 40, 41, 48, 49, 50, 61, 62, 109, 110, 121, 122, 400, len - 80, len - 65, len - 64, len - 1];
        foreach (var p in positions)
        {
            chaos.TamperEnvelope = b => { b[p] ^= 0x01; return b; };
            var before = mac.Engine.DroppedTotal;
            var r = await mac.Engine.SyncAsync();
            Assert.True(mac.Engine.DroppedTotal > before, $"no drop counted for a flip at {p}");
            Assert.True(r.Dropped > 0);
            Assert.False(Has(mac, Synth.Text(71)));
            Assert.Equal(AccountSyncStatus.Active, mac.Engine.Status);
        }
        chaos.TamperEnvelope = null;
        await mac.Engine.SyncAsync();
        await mac.Engine.SyncAsync();
        Assert.Equal(1, CountOf(mac, Synth.Text(71)));
    }

    // ================================================================ T-C3

    private const string FixtureDir = "account-sync";
    // RFC 9180 A.3.1 key pairs (published test keys), reused as fixed inputs for the ClipFox suite fixture
    private const string SkR = "f3ce7fdae57e1a310d87f1ebbde6f328be0a99cdbcadf4d6589cf29de4b8ffd2";
    private const string PkR = "04fe8c19ce0905191ebc298a9245792531f26f0cece2460639e8bc39cb7f706a826a779b4cf969b8a0e539c7f62fb3d30ad6aa8f80e30f1d128aafd68a2ce72ea0";
    private const string SkE = "4995788ef4b9d6132b249ce59a77281493eb39af373d236a1fe415cb0c2d7beb";
    private const string PkE = "04a92719c6195d5085104f469a8b9814d5838ff72b60501e2c4466e5e67b325ac98536d7b61a1af4b78e5b7f951c0900be863c403ce65c9bfcb9382657222d18c4";

    private static ECDiffieHellman ImportEcdh(string sk, string pk)
    {
        var p = P256.ParsePublic(Convert.FromHexString(pk));
        p.D = Convert.FromHexString(sk);
        var k = ECDiffieHellman.Create();
        k.ImportParameters(p);
        return k;
    }

    /// Deterministic values a second implementation (the Swift app) must reproduce byte for byte.
    private static SortedDictionary<string, string> DeterministicVectors()
    {
        var v = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var srk = SHA256.HashData("CF-SYNTH fixture srk"u8);
        var keys = new EpochKeys(3, srk);
        v["srk"] = Convert.ToHexStringLower(srk);
        v["epoch"] = "3";
        v["itemWrapKey"] = Convert.ToHexStringLower(keys.ItemWrapKey);
        v["dedupeKey"] = Convert.ToHexStringLower(keys.DedupeKey);
        v["metaKey"] = Convert.ToHexStringLower(keys.MetaKey);
        v["dedupeTag(aa…)"] = keys.DedupeTag(new string('a', 64));
        v["wrapAad"] = Convert.ToHexStringLower(ItemEnvelope.WrapAad(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 3));
        var rk = SHA256.HashData("CF-SYNTH fixture recovery key"u8);
        v["recoveryKeyBytes"] = Convert.ToHexStringLower(rk);
        v["recoveryKeyText"] = RecoveryKey.Format(rk);
        v["recoveryKek"] = Convert.ToHexStringLower(RecoveryKey.Kek(rk));
        v["kdf(srk,'fixture')"] = Convert.ToHexStringLower(SyncKdf2.Derive(srk, "fixture"));
        using var eph = ImportEcdh(SkE, PkE);
        var info = KeyWrap.Info("acct-fixture", "00000000-0000-4000-8000-000000000001".ToUpperInvariant(), 3);
        var (enc, ctx) = Hpke.ClipFox.SetupBaseS(Convert.FromHexString(PkR), eph, info);
        v["hpke.info"] = Convert.ToHexStringLower(info);
        v["hpke.pkR"] = PkR;
        v["hpke.skR"] = SkR;
        v["hpke.skE"] = SkE;
        v["hpke.enc"] = Convert.ToHexStringLower(enc);
        v["hpke.key"] = Convert.ToHexStringLower(ctx.Key);
        v["hpke.baseNonce"] = Convert.ToHexStringLower(ctx.BaseNonce);
        v["hpke.ct(srk)"] = Convert.ToHexStringLower(Hpke.SealCtx(ctx, 0, [], srk));
        return v;
    }

    private static ItemBody FixtureBody() => new()
    {
        Kind = ItemBody.KindClip, Clip = AccountSyncTrustTests.Clip("CF-SYNTH-TEXT-0900 fixture Grüße 🦊"), GroupName = "Fixture group",
        OriginDeviceId = "00000000-0000-4000-8000-000000000002", RosterSeq = 7, RosterHead = new string('b', 64), KnownEpoch = 3,
    };

    /// T-C3 (.NET half only): byte-exact fixtures in Fixtures/account-sync/. The deterministic vectors (KDF labels, epoch keys,
    /// recovery-key text, HPKE wrap with fixed keys) are recomputed and compared byte for byte; the CFIT envelope (random IK /
    /// nonces, ECDSA signature) is stored once and must keep opening. The Swift side of T-C3 is NOT implemented (no macOS CI).
    [Fact]
    public void T_C3_DotNetFixtures_AreByteExactAndStillOpen()
    {
        var dir = Path.Combine(TestUtil.FixturesDir, FixtureDir);
        var vectorsPath = Path.Combine(dir, "cfit-v1-vectors.json");
        var envPath = Path.Combine(dir, "cfit-v1-item.bin");
        var envMetaPath = Path.Combine(dir, "cfit-v1-item.json");
        var vectors = DeterministicVectors();
        var write = Environment.GetEnvironmentVariable("CLIPFOX_WRITE_FIXTURES") == "1";
        var jsonOptions = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        if (write || !File.Exists(vectorsPath) || !File.Exists(envPath))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(vectorsPath, JsonSerializer.Serialize(vectors, jsonOptions));
            using var dik = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var srk = Convert.FromHexString(vectors["srk"]);
            var env = ItemEnvelope.Seal(FixtureBody(), new EpochKeys(3, srk), Guid.Parse("0f1e2d3c-4b5a-4978-8695-a4b3c2d1e0f0"),
                Guid.Parse("00000000-0000-4000-8000-000000000002"), DateTimeOffset.FromUnixTimeMilliseconds(1_765_108_800_000), d => P256.Sign(dik, d));
            File.WriteAllBytes(envPath, env);
            File.WriteAllText(envMetaPath, JsonSerializer.Serialize(new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["senderDik"] = Convert.ToHexStringLower(P256.PublicKey(dik)), ["srk"] = vectors["srk"], ["epoch"] = "3",
                ["itemId"] = "0f1e2d3c-4b5a-4978-8695-a4b3c2d1e0f0", ["sender"] = "00000000-0000-4000-8000-000000000002",
                ["createdAtMs"] = "1765108800000", ["bodyJson"] = JsonSerializer.Serialize(FixtureBody()),
            }, jsonOptions));
        }

        // deterministic vectors: byte exact
        var stored = JsonSerializer.Deserialize<SortedDictionary<string, string>>(File.ReadAllText(vectorsPath))!;
        Assert.Equal(stored.Keys, vectors.Keys);
        foreach (var (k, v) in vectors) Assert.True(stored[k] == v, $"fixture value {k} changed");
        Assert.Equal(52 + 12, stored["recoveryKeyText"].Length);       // 13 groups of 4 with 12 dashes
        Assert.Equal(Convert.FromHexString(stored["recoveryKeyBytes"]), RecoveryKey.Parse(stored["recoveryKeyText"]));
        using (var r = ImportEcdh(SkR, PkR))
        {
            var info = Convert.FromHexString(stored["hpke.info"]);
            Assert.Equal(stored["srk"], Convert.ToHexStringLower(Hpke.ClipFox.Open(Convert.FromHexString(stored["hpke.enc"]), r, info, [], Convert.FromHexString(stored["hpke.ct(srk)"]))));
        }

        // stored envelope: header, signature, body
        var meta = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(envMetaPath))!;
        var blob = File.ReadAllBytes(envPath);
        var h = ItemEnvelope.ParseHeader(blob);
        Assert.Equal(3u, h.Epoch);
        Assert.Equal(Guid.Parse(meta["itemId"]), h.ItemId);
        Assert.Equal(Guid.Parse(meta["sender"]), h.Sender);
        Assert.Equal(ulong.Parse(meta["createdAtMs"], System.Globalization.CultureInfo.InvariantCulture), h.CreatedAtMs);
        Assert.Equal(0, h.Bucket);
        Assert.Equal(ItemEnvelope.HeaderLength + 1024 + ItemEnvelope.TagLength + ItemEnvelope.SigLength, blob.Length);
        Assert.Equal("CFIT"u8.ToArray(), blob[..4]);
        Assert.True(ItemEnvelope.VerifySignature(blob, Convert.FromHexString(meta["senderDik"])));
        var body = ItemEnvelope.Open(blob, new EpochKeys(3, Convert.FromHexString(meta["srk"])));
        Assert.Equal(meta["bodyJson"], JsonSerializer.Serialize(body));
        Assert.Equal("CF-SYNTH-TEXT-0900 fixture Grüße 🦊", Encoding.UTF8.GetString(body.Clip!.Formats[0].Data));
    }

    // ================================================================ T-C4

    /// T-C4: 1000 random and mutated envelopes plus 500 mutated roster chains: only the module's own exception types come
    /// out, and allocations stay under the cap (a decompression bomb stops at the 24 MiB inflate cap).
    [Fact]
    public async Task T_C4_Fuzz_EnvelopesAndRoster_NoCrash_AllocationCapped()
    {
        var rng = new SplitMix64(0xC4);
        int Next(int max) => (int)(rng.Next() % (ulong)max);
        using var dik = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = P256.PublicKey(dik);
        var keys = new EpochKeys(1, RandomNumberGenerator.GetBytes(32));
        var seed = ItemEnvelope.Seal(new ItemBody { Kind = ItemBody.KindClip, Clip = AccountSyncTrustTests.Clip(Synth.Text(80)) }, keys,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(20_000), d => P256.Sign(dik, d));
        long maxAlloc = 0;
        var opened = 0;
        var envelopes = new List<byte[]>();
        for (var i = 0; i < 1000; i++)
        {
            byte[] e;
            switch (i % 5)
            {
                case 0:   // fully random bytes, random length
                    e = new byte[Next(4096) + 1];
                    for (var j = 0; j < e.Length; j++) e[j] = (byte)rng.Next();
                    break;
                case 1:   // random body behind a valid-looking header of the right length
                    e = new byte[seed.Length];
                    for (var j = 0; j < e.Length; j++) e[j] = (byte)rng.Next();
                    seed.AsSpan(0, 50).CopyTo(e);
                    break;
                case 2:   // a few random bit flips
                    e = (byte[])seed.Clone();
                    for (var k = Next(8) + 1; k > 0; k--) e[Next(e.Length)] ^= (byte)(1 << Next(8));
                    break;
                case 3:   // truncated or extended
                    e = Next(2) == 0 ? seed[..Next(seed.Length)] : [.. seed, .. new byte[Next(2048) + 1]];
                    break;
                default:  // header fields set to extreme values
                    e = (byte[])seed.Clone();
                    e[49] = (byte)Next(256);
                    e[4] = (byte)Next(3);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(5), (uint)rng.Next());
                    break;
            }
            envelopes.Add(e);
            var before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                ItemEnvelope.ParseHeader(e);
                ItemEnvelope.VerifySignature(e, pub);
                ItemEnvelope.Open(e, keys);
                opened++;
            }
            catch (AccountSyncCryptoException) { }
            maxAlloc = Math.Max(maxAlloc, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.True(maxAlloc < 4 << 20, $"fuzz allocation {maxAlloc} bytes");
        Assert.True(opened < 10);          // essentially nothing mutated opens (flips inside the signature region still open)

        // decompression bomb: 40 MiB of JSON that deflates to a few KB, signed and sealed by a real device
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        var bomb = new byte[40 << 20];
        Array.Fill(bomb, (byte)' ');
        "{\"kind\":\"clip\",\"x\":\""u8.CopyTo(bomb);
        var evil = new MaliciousDevice(win, hub.Relay, AliceAccount);
        evil.SendRawJson(bomb, hub.Clock.UtcNow);
        var bombEnv = hub.Relay.RawItems(AliceAccount).Single().Envelope;
        var b0 = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal("INFLATE_CAP", Assert.Throws<AccountSyncCryptoException>(() => ItemEnvelope.Open(bombEnv, evil.CurrentKeys())).Code);
        var bombAlloc = GC.GetAllocatedBytesForCurrentThread() - b0;
        Assert.True(bombAlloc < 3L * ItemEnvelope.MaxInflatedBytes, $"bomb allocation {bombAlloc} bytes");
        await mac.Engine.SyncAsync();
        Assert.Equal(1, mac.Engine.DropCounters.GetValueOrDefault("INFLATE_CAP"));

        // the engine survives all 1000 fuzz envelopes delivered by a malicious relay
        foreach (var e in envelopes) hub.Relay.InjectItem(AliceAccount, e, Guid.NewGuid(), hub.Clock.UtcNow.AddDays(1));
        var res = await mac.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.Active, mac.Engine.Status);
        Assert.True(res.Dropped >= 990);
        Assert.Equal(Texts(win).Count, Texts(mac).Count);

        // roster: 500 mutated chains → RosterException only
        var chain = hub.Relay.RawRoster(AliceAccount).ToList();
        Assert.NotNull(RosterVerifier.Verify(chain, AliceAccount));
        var rejected = 0;
        for (var i = 0; i < 500; i++)
        {
            var c = chain.ToList();
            var at = Next(c.Count);
            var kind = i % 6;
            switch (kind)
            {
                case 0: { var b = (byte[])c[at].Body.Clone(); b[Next(b.Length)] ^= (byte)(1 << Next(8)); c[at] = c[at] with { Body = b }; break; }
                case 1: { var s = (byte[])c[at].Sig.Clone(); s[Next(s.Length)] ^= 1; c[at] = c[at] with { Sig = s }; break; }
                case 2: c[at] = c[at] with { Body = c[at].Body[..Next(c[at].Body.Length)] }; break;
                case 3:
                {
                    string[] junk = ["{}", "null", "[]", "{\"seq\":-1}", "{\"v\":1,\"seq\":1e400}", "{\"type\":\"add\",\"dik\":\"!!\"}", "\"x\"", "{\"kept\":\"AAAA\"}"];
                    c[at] = c[at] with { Body = Encoding.UTF8.GetBytes(junk[Next(junk.Length)]) };
                    break;
                }
                case 4: if (c.Count > 1) { var j = (at + 1) % c.Count; (c[at], c[j]) = (c[j], c[at]); } break;
                default: c.Insert(at, c[at]); break;
            }
            try { RosterVerifier.Verify(c, AliceAccount); }
            catch (RosterException) { rejected++; }
        }
        Assert.Equal(500, rejected);
    }

    // ================================================================ T-S1

    /// T-S1: hard exclusions (locked clip, copy buffer, NoCloud / CanUploadToCloudClipboard=0, received clips, file URLs,
    /// internal markers): 0 items reach the relay, automatic or manual.
    [Fact]
    public async Task T_S1_HardExclusions_ZeroItemsReachRelay()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        var s = win.Store;
        var locked = win.AddText(Synth.WithCanary(Synth.Text(100), 100));
        s.Lock([locked], RandomNumberGenerator.GetBytes(VaultCrypto.KeyByteCount));
        var copyBuffer = win.AddText(Synth.WithCanary(Synth.Text(101), 101), "copybuffer");
        var noCloud = win.AddText(Synth.WithCanary(Synth.Text(102), 102));
        s.SetNoCloud(noCloud, true);
        var fileUrl = s.AddClip([new ClipFormat(ClipTypes.FileUrl, Encoding.UTF8.GetBytes("file:///C:/Users/synth/CF-SYNTH-TEXT-0103.txt"))], "CF-SYNTH-TEXT-0103", "explorer.exe").Id;
        var marker = s.AddClip([new ClipFormat(ClipTypes.InternalMarker, [1])], "CF-SYNTH-TEXT-0104", "clipfox.exe").Id;
        // a clip received from another device is never sent back out
        mac.AddText(Synth.Text(105));
        for (var i = 0; i < 3; i++) await hub.RoundAsync();
        var received = s.ClipIdForSyncItem(hub.Relay.RawItems(AliceAccount).Single().ItemId.ToString("D"));
        Assert.NotNull(received);
        Assert.Single(hub.Relay.RawItems(AliceAccount));          // only mac's own item

        var expect = new Dictionary<long, string>
        {
            [locked] = FilterCodes.HardLocked, [copyBuffer] = FilterCodes.HardCopyBuffer, [noCloud] = FilterCodes.HardNoCloud,
            // the internal marker is treated like a file reference (SyncEngine.FileReferenceTypes contains it)
            [fileUrl] = FilterCodes.HardFileReference, [marker] = FilterCodes.HardFileReference, [received.Value] = FilterCodes.HardReceived,
        };
        foreach (var (id, code) in expect)
        {
            Assert.Equal(code, await win.Engine.SendToMyDevicesAsync(id, confirmSensitive: true));
            Assert.True(OutboundFilter.Evaluate(s, id, win.Settings, manual: true, confirmSensitive: true).IsHardExclusion);
        }
        Assert.Equal(FilterCodes.HardLocked, OutboundFilter.Evaluate(s, locked, win.Settings, manual: false).Code);
        await hub.RoundAsync();
        Assert.Single(hub.Relay.RawItems(AliceAccount));
        foreach (var n in new[] { 100, 101, 102, 103, 104 }) Assert.False(Has(mac, Synth.Text(n)) || Texts(mac).Any(t => t.Contains(Synth.Text(n), StringComparison.Ordinal)));
        Assert.Contains(win.Engine.Log.Lines, l => l == "ITEM_EXCLUDED_HARD_NO_CLOUD");
    }

    // ================================================================ T-S2

    /// T-S2: detector positives are not auto-synced; a manual send needs confirmation and then arrives flagged sensitive;
    /// the near-misses do sync automatically.
    [Fact]
    public async Task T_S2_DetectorPositivesNotAutoSynced_ManualNeedsConfirm_NearMissesSync()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        var ids = Samples.Positives().Select(p => (p.Name, p.Text, Id: win.AddText(p.Text, p.Source))).ToList();
        // the OTP near miss is "a 6-digit number copied in an editor"; a different number is used here because the same text
        // as the positive OTP would be de-duplicated into that (excluded) clip by the store
        var near = Samples.NearMisses().Select(n => (n.Name, Text: n.Name == "otp-from-editor" ? "730161" : n.Text))
            .Select(n => (n.Name, n.Text, Id: win.AddText(n.Text, "notepad.exe"))).ToList();
        await hub.RoundAsync();
        Assert.Equal(near.Count, hub.Relay.RawItems(AliceAccount).Count);
        foreach (var (name, text, id) in ids)
        {
            Assert.False(Has(mac, text), name);
            Assert.Equal(ClipSyncState.Excluded, win.Store.SyncMeta(id)!.State);
        }
        foreach (var (name, text, _) in near) Assert.True(Has(mac, text), "near miss " + name);

        foreach (var (name, text, id) in ids)
        {
            Assert.Equal(FilterCodes.NeedsConfirmation, await win.Engine.SendToMyDevicesAsync(id));
            Assert.Equal(AccountSyncMessages.SensitiveNeedsConfirmation, win.Engine.LastMessageCode);
            Assert.False(Has(mac, text));
            Assert.Equal(FilterCodes.Allowed, await win.Engine.SendToMyDevicesAsync(id, confirmSensitive: true));
        }
        await hub.RoundAsync();
        foreach (var (name, text, _) in ids)
        {
            var macId = mac.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == text).Id;
            Assert.True(mac.Engine.IsSensitiveReceived(macId), name);
        }
    }

    // ================================================================ T-S3

    private sealed record Matrix(string Name, AccountSyncMode Mode, Action<AccountSyncSettings> Configure, string[] Expected);

    /// T-S3: selective sync matrix (types × mode × app lists × groups): the relay receives exactly the expected set.
    [Fact]
    public async Task T_S3_SelectiveSyncMatrix_RelayReceivesExactlyTheExpectedSet()
    {
        Matrix[] cases =
        [
            new("defaults", AccountSyncMode.Automatic, _ => { }, ["text", "link", "rich"]),
            new("links+images, only code/notepad, group Work", AccountSyncMode.Automatic, s =>
            {
                s.SyncText = false; s.SyncImages = true; s.NeverSyncApps = ""; s.OnlySyncApps = "code.exe;notepad.exe"; s.SyncedGroups = ["Work"];
            }, ["link", "image", "work-link"]),
            new("rich on, never notepad", AccountSyncMode.Automatic, s => { s.SyncRichText = true; s.NeverSyncApps = "notepad.exe"; }, ["link", "rich", "cmd-text"]),   // replacing the list drops the cmd.exe default
            new("manual only", AccountSyncMode.ManualOnly, s => s.SyncImages = true, []),
        ];
        foreach (var m in cases)
        {
            var hub = NewHub(files: false);
            var win = hub.AddDevice("alice-win");
            m.Configure(win.Settings);
            await hub.CreateAccountAsync(win, Synth.Alice, m.Mode);
            var mac = hub.AddDevice("alice-mac", "macos");
            await hub.JoinAsync(mac, win, Synth.Alice);
            var s = win.Store;
            var work = s.CreateGroup("Work");
            var personal = s.CreateGroup("Personal");
            var labels = new Dictionary<string, string>
            {
                ["text"] = Synth.Text(300), ["link"] = Synth.Link(301), ["rich"] = Synth.Text(302), ["image"] = "CF-SYNTH-IMG-0303",
                ["cmd-text"] = Synth.Text(304), ["work-text"] = Synth.Text(305), ["work-link"] = Synth.Link(306), ["personal-link"] = Synth.Link(307),
            };
            win.AddText(labels["text"], "notepad.exe");
            win.AddText(labels["link"], "code.exe");
            s.AddClip([new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(labels["rich"])), new ClipFormat(ClipTypes.Rtf, "{\\rtf1 CF-SYNTH}"u8.ToArray())], labels["rich"], "winword.exe");
            s.AddClip([new ClipFormat(ClipTypes.Png, Synth.Png(303))], labels["image"], "notepad.exe");
            win.AddText(labels["cmd-text"], "cmd.exe");
            win.AddText(labels["work-text"], "notepad.exe", work);
            win.AddText(labels["work-link"], "notepad.exe", work);
            win.AddText(labels["personal-link"], "notepad.exe", personal);
            for (var i = 0; i < 2; i++) await hub.RoundAsync();

            var got = labels.Where(kv => Has(mac, kv.Value)).Select(kv => kv.Key).Order().ToArray();
            Assert.True(m.Expected.Order().SequenceEqual(got), $"{m.Name}: expected [{string.Join(",", m.Expected.Order())}] got [{string.Join(",", got)}]");
            Assert.Equal(m.Expected.Length, hub.Relay.RawItems(AliceAccount).Count);
            if (m.Expected.Contains("rich"))
            {
                var richOnMac = mac.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == labels["rich"]);
                var types = mac.Store.UnlockedFormats(richOnMac.Id)!.Select(f => f.Type).ToList();
                Assert.Equal(win.Settings.SyncRichText, types.Contains(ClipTypes.Rtf));
            }
        }
    }

    // ================================================================ T-M1

    /// T-M1: the same clip copied on 3 devices, plus duplicate, reordered and replayed deliveries: one local clip per device,
    /// one item on the relay, and further rounds change nothing.
    [Fact]
    public async Task T_M1_SameItemFrom3Devices_DuplicatesReorderReplay_OneLocalClip()
    {
        var hub = NewHub(chaos: true);
        var chaos = (ChaosRelay)hub.Relay;
        var (win, others, _) = await AliceAsync(hub, "alice-mac", "alice-android");
        var all = new[] { win, others[0], others[1] };
        foreach (var d in all) d.AddText(Synth.Text(400));
        await hub.RoundAsync();
        Assert.Single(hub.Relay.RawItems(AliceAccount));          // dedupe tag: the relay keeps one
        foreach (var d in all) Assert.Equal(1, CountOf(d, Synth.Text(400)));

        win.AddText(Synth.Text(401));
        win.AddText(Synth.Text(402));
        await win.Engine.SyncAsync();
        chaos.Duplicate = true;
        chaos.Reorder = true;
        chaos.StaleCursor = true;
        chaos.ReplayQueue.AddRange(hub.Relay.RawItems(AliceAccount));
        for (var i = 0; i < 3; i++) await hub.RoundAsync();
        var ipad = hub.AddDevice("alice-ipad", "ios");
        await hub.JoinAsync(ipad, win, Synth.Alice);
        for (var i = 0; i < 2; i++) await hub.RoundAsync();
        foreach (var d in all.Append(ipad))
            foreach (var n in new[] { 400, 401, 402 }) Assert.Equal(1, CountOf(d, Synth.Text(n)));
        var counts = all.Append(ipad).Select(d => Texts(d).Count).ToList();
        await hub.RoundAsync();
        Assert.Equal(counts, all.Append(ipad).Select(d => Texts(d).Count).ToList());
        Assert.Equal(3, hub.Relay.RawItems(AliceAccount).Count);
    }

    // ================================================================ T-M2

    /// T-M2: "Delete everywhere" sends a tombstone; a replay of the old item does not re-add it (90-day tombstone); Trash
    /// restore works for 7 days and not after.
    [Fact]
    public async Task T_M2_DeleteEverywhere_ReplayNotReAdded_TrashFor7Days()
    {
        var hub = NewHub(chaos: true);
        var chaos = (ChaosRelay)hub.Relay;
        var (win, others, _) = await AliceAsync(hub, "alice-mac", "alice-android");
        var (mac, android) = (others[0], others[1]);
        var id = win.AddText(Synth.Text(500));
        win.AddText(Synth.Text(501));
        await hub.RoundAsync();
        Assert.True(Has(mac, Synth.Text(500)));
        var original = hub.Relay.RawItems(AliceAccount).ToList();
        var itemId = win.Store.SyncMeta(id)!.ItemId!;

        Assert.Equal(itemId, await win.Engine.DeleteEverywhereAsync(id));
        Assert.False(Has(win, Synth.Text(500)));
        Assert.DoesNotContain(hub.Relay.RawItems(AliceAccount), i => i.ItemId.ToString("D") == itemId);   // blob deleted on the relay
        await hub.RoundAsync();
        Assert.False(Has(mac, Synth.Text(500)));
        Assert.False(Has(android, Synth.Text(500)));
        Assert.True(Has(mac, Synth.Text(501)));
        Assert.Contains(mac.Engine.Trash, t => t.ItemId == itemId);

        // the relay replays the old item (and every other old blob) for 89 days: never re-added
        chaos.ReplayQueue.AddRange(original);
        chaos.StaleCursor = true;
        await hub.RoundAsync();
        Assert.False(Has(mac, Synth.Text(500)));
        Assert.False(Has(android, Synth.Text(500)));

        // Trash: day 6 restore works (local only), day 8 it is gone
        hub.Clock.Advance(TimeSpan.FromDays(6));
        Assert.True(mac.Engine.RestoreFromTrash(itemId));
        Assert.Equal(1, CountOf(mac, Synth.Text(500)));
        Assert.False(Has(win, Synth.Text(500)));
        hub.Clock.Advance(TimeSpan.FromDays(2));
        await android.Engine.SyncAsync();
        Assert.False(android.Engine.RestoreFromTrash(itemId));
        Assert.Empty(android.Engine.Trash);

        hub.Clock.Advance(TimeSpan.FromDays(81));                  // day 89 — still within the 90-day tombstone
        await android.Engine.SyncAsync();
        Assert.False(Has(android, Synth.Text(500)));
    }

    // ================================================================ T-M3

    /// T-M3: account sync and the existing folder sync ("ClipFox Sync" folder, .dmsync) on the same clips: no duplicates
    /// (content hash), both keep working.
    [Fact]
    public async Task T_M3_CoexistsWithFolderSync_NoDuplicates()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        var cloud = Path.Combine(Dir, "cloud");
        Directory.CreateDirectory(cloud);
        var winFolder = new SyncEngine(win.Store, new SyncOptions { DeviceName = "Win", Iterations = 100_000 });
        var macFolder = new SyncEngine(mac.Store, new SyncOptions { DeviceName = "Mac", Iterations = 100_000 });
        string Pass = SyncCompatTests.FixturePassphrase;

        win.AddText(Synth.Text(600));
        win.AddText(Synth.Text(601));
        await hub.RoundAsync();                                   // account sync first
        Assert.True(winFolder.SyncNow(cloud, Pass).Ok);
        var m = macFolder.SyncNow(cloud, Pass);                   // folder sync brings the same two clips
        Assert.True(m.Ok, m.HardError);
        Assert.Equal(0, m.Merge.Imported);

        mac.AddText(Synth.Text(602));                             // folder sync first this time
        Assert.True(macFolder.SyncNow(cloud, Pass).Ok);
        var w = winFolder.SyncNow(cloud, Pass);
        Assert.Equal(1, w.Merge.Imported);
        for (var i = 0; i < 2; i++) await hub.RoundAsync();
        Assert.True(winFolder.SyncNow(cloud, Pass).Ok);
        Assert.True(macFolder.SyncNow(cloud, Pass).Ok);
        foreach (var d in new[] { win, mac })
            foreach (var n in new[] { 600, 601, 602 }) Assert.Equal(1, CountOf(d, Synth.Text(n)));
        Assert.Equal(Texts(win).Order(), Texts(mac).Order());
    }

    // ================================================================ T-Q1

    /// T-Q1: limits of design §8 with user-visible message codes: item over the size cap, account over quota (oldest removed),
    /// device limit (11th by default, 21st at the hard cap), back-fill of 1000, TTL expiry with the fake clock.
    [Fact]
    public async Task T_Q1_SizeQuotaDevicesBackfillTtl()
    {
        // size: > 16 MiB of incompressible content, and a text over the 1 MiB default text cap
        var hub = NewHub(files: false);
        var win = hub.AddDevice("alice-win");
        win.Settings.SyncImages = true;
        win.Settings.ImageItemMaxBytes = AccountSyncLimits.HardItemBytes;
        await hub.CreateAccountAsync(win, Synth.Alice);
        var big = win.Store.AddClip([new ClipFormat(ClipTypes.Png, RandomNumberGenerator.GetBytes(9 << 20)), new ClipFormat(ClipTypes.Tiff, RandomNumberGenerator.GetBytes(9 << 20))],
            "CF-SYNTH-IMG-0700", "paint.exe").Id;
        Assert.Equal(AccountSyncMessages.ItemTooLarge, await win.Engine.SendToMyDevicesAsync(big));
        Assert.Equal(AccountSyncMessages.ItemTooLarge, win.Engine.LastMessageCode);
        var longText = win.AddText(Synth.RandomText(2 << 20, 7));
        await win.Engine.SyncAsync();
        Assert.Equal(ClipSyncState.Excluded, win.Store.SyncMeta(longText)!.State);
        Assert.Equal(ClipSyncState.Excluded, win.Store.SyncMeta(big)!.State);
        Assert.Empty(hub.Relay.RawItems(AliceAccount));

        // quota: 5 items allowed, 7 sent → oldest 2 removed, message shown
        hub.Relay.SetMaxItems(AliceAccount, 5);
        for (var i = 0; i < 7; i++) win.AddText(Synth.Text(710 + i));
        var r = await win.Engine.SyncAsync();
        Assert.Equal(5, hub.Relay.RawItems(AliceAccount).Count);
        Assert.Equal(AccountSyncMessages.StorageFullOldestRemoved, r.MessageCode);
        var mac = hub.AddDevice("alice-mac", "macos");
        await hub.JoinAsync(mac, win, Synth.Alice);
        await mac.Engine.SyncAsync();
        Assert.False(Has(mac, Synth.Text(710)));
        Assert.True(Has(mac, Synth.Text(716)));

        // TTL: retention 1 day → gone from the relay after a day; a 365-day request is clamped to 90
        hub.Clock.Advance(TimeSpan.FromDays(31));                    // default 30-day items expire
        Assert.Empty(hub.Relay.RawItems(AliceAccount));
        win.Settings.RetentionDays = 1;
        win.AddText(Synth.Text(720));
        await win.Engine.SyncAsync();
        Assert.Single(hub.Relay.RawItems(AliceAccount));
        hub.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        Assert.Empty(hub.Relay.RawItems(AliceAccount));
        win.Settings.RetentionDays = 365;
        win.AddText(Synth.Text(721));
        await win.Engine.SyncAsync();
        Assert.True(hub.Relay.RawItems(AliceAccount).Single().ExpiresAt <= hub.Clock.UtcNow.AddDays(AccountSyncLimits.HardMaxRetentionDays));

        // devices: default limit 10 → the 11th is refused with a message
        for (var i = 2; i < 10; i++) await hub.JoinAsync(hub.AddDevice($"alice-dev{i}"), win, Synth.Alice);
        Assert.Equal(10, win.Engine.Roster!.ActiveCount);
        var eleventh = hub.AddDevice("alice-dev10");
        var t = await eleventh.Engine.TurnOnAsNewDeviceAsync(Synth.Alice, AccountSyncMode.Automatic);
        Assert.Equal(AccountSyncMessages.DeviceLimit, (await Assert.ThrowsAsync<AccountSyncException>(() => win.Engine.ApproveWithSafetyCodeAsync(eleventh.DeviceId, t.SafetyCode))).Code);
        Assert.Equal(AccountSyncMessages.DeviceLimit, win.Engine.LastMessageCode);
        // raised to the hard cap of 20 → the 21st is refused (client, verifier and relay all enforce 20)
        win.Settings.MaxDevices = 50;
        win.Settings.Normalize();
        Assert.Equal(AccountSyncLimits.HardMaxDevices, win.Settings.MaxDevices);
        await win.Engine.ApproveWithSafetyCodeAsync(eleventh.DeviceId, t.SafetyCode);
        for (var i = 11; i < 20; i++) await hub.JoinAsync(hub.AddDevice($"alice-dev{i}"), win, Synth.Alice);
        Assert.Equal(20, win.Engine.Roster!.ActiveCount);
        var d21 = hub.AddDevice("alice-dev20");
        var t21 = await d21.Engine.TurnOnAsNewDeviceAsync(Synth.Alice, AccountSyncMode.Automatic);
        Assert.Equal(AccountSyncMessages.DeviceLimit, (await Assert.ThrowsAsync<AccountSyncException>(() => win.Engine.ApproveWithSafetyCodeAsync(d21.DeviceId, t21.SafetyCode))).Code);

        // back-fill: 1200 existing clips, back-fill 1000 → exactly the newest 1000 are offered
        var hub2 = NewHub(files: false);
        var bob = hub2.AddDevice("bob-win");
        bob.Settings.BackfillCount = 1000;
        for (var i = 0; i < 1200; i++) bob.AddText(Synth.Text(2000 + i));
        await hub2.CreateAccountAsync(bob, Synth.Bob);
        await bob.Engine.SyncAsync();
        var bobAccount = FakeIdentityProvider.AccountIdFor(Synth.Bob);
        Assert.Equal(1000, hub2.Relay.RawItems(bobAccount).Count);
        Assert.Equal(1000, bob.Engine.SentCount);
        Assert.Equal(ClipSyncState.Local, bob.Store.SyncMeta(bob.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == Synth.Text(2000)).Id)!.State);
        Assert.Equal(ClipSyncState.Sent, bob.Store.SyncMeta(bob.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == Synth.Text(3199)).Id)!.State);
    }

    // ================================================================ T-H1

    /// T-H1: a device with valid keys sends hostile payloads (HTML script, path strings, control characters, bad dates,
    /// 40 formats, a huge description, a lying content hash, no formats, file references only). What is stored equals what
    /// today's SyncValidator.Sanitize produces for the same clip; the rest is dropped with a counter.
    [Fact]
    public async Task T_H1_MaliciousDevicePayloads_MatchSyncValidator()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        var evil = new MaliciousDevice(win, hub.Relay, AliceAccount);
        var now = hub.Clock.UtcNow;

        static SyncClip Hostile(string desc, List<SyncFormat> formats, double date = 1_764_000_000, double paste = 1_764_000_000) => new()
        {
            ContentHash = SyncHash.ContentHash(formats.Select(f => (f.Type, f.Data))), Date = date, LastPasteDate = paste,
            Description = desc, QuickPasteText = "", Formats = formats,
        };
        SyncFormat Text(string s) => new(ClipTypes.PlainText, Encoding.UTF8.GetBytes(s));

        var kept = new List<(string Name, Guid Id, SyncClip Clip, string? Group)>
        {
            ("html-script", Guid.Empty, Hostile("CF-SYNTH-TEXT-0801", [new(ClipTypes.Html, "<script>alert('cf-synth')</script>"u8.ToArray()), Text("CF-SYNTH-TEXT-0801")]), null),
            ("path-strings", Guid.Empty, Hostile("..\\..\\Windows\\System32\0\u0007CF-SYNTH-TEXT-0802", [Text("CF-SYNTH-TEXT-0802 ../../etc/passwd")]), "../../etc/passwd\0\u0001"),
            ("bad-dates", Guid.Empty, Hostile("CF-SYNTH-TEXT-0803", [Text("CF-SYNTH-TEXT-0803")], date: 1e300, paste: -5), null),
            ("40-formats", Guid.Empty, Hostile("CF-SYNTH-TEXT-0804", [Text("CF-SYNTH-TEXT-0804"), .. Enumerable.Range(0, 39).Select(i => new SyncFormat($"org.cfsynth.t{i}", [(byte)i, 1]))]), null),
            ("huge-description", Guid.Empty, Hostile(new string('d', 200_000), [Text("CF-SYNTH-TEXT-0805")]), null),
        };
        for (var i = 0; i < kept.Count; i++)
        {
            var (name, _, clip, group) = kept[i];
            var id = evil.Send(new ItemBody { Kind = ItemBody.KindClip, Clip = clip, GroupName = group }, now);
            kept[i] = (name, id, clip, group);
        }
        var lying = Hostile("CF-SYNTH-TEXT-0806", [Text("CF-SYNTH-TEXT-0806")]);
        lying.ContentHash = new string('e', 64);
        evil.Send(new ItemBody { Kind = ItemBody.KindClip, Clip = lying }, now);
        evil.Send(new ItemBody { Kind = ItemBody.KindClip, Clip = new SyncClip { ContentHash = new string('f', 64), Formats = null! } }, now);
        evil.Send(new ItemBody { Kind = ItemBody.KindClip, Clip = Hostile("CF-SYNTH-TEXT-0807", [new(ClipTypes.FileUrl, "file:///C:/Windows/win.ini"u8.ToArray())]) }, now);
        evil.Send(new ItemBody { Kind = "exec" }, now);

        await mac.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.Active, mac.Engine.Status);
        Assert.Equal(1, mac.Engine.DropCounters.GetValueOrDefault("HASH_MISMATCH"));
        // "formats": null is refused by the body parser (SyncClip.Formats is JSON-required) or by the engine's own check
        Assert.Equal(1, mac.Engine.DropCounters.GetValueOrDefault("BODY_BAD") + mac.Engine.DropCounters.GetValueOrDefault("BODY_NO_CLIP"));
        Assert.Equal(1, mac.Engine.DropCounters.GetValueOrDefault("NO_SYNCABLE_FORMAT"));
        Assert.Equal(1, mac.Engine.DropCounters.GetValueOrDefault("KIND_UNKNOWN"));
        Assert.False(Has(mac, "CF-SYNTH-TEXT-0806"));
        Assert.False(Has(mac, "CF-SYNTH-TEXT-0807"));

        foreach (var (name, id, clip, group) in kept)
        {
            var snap = new SyncSnapshot
            {
                DeviceId = win.DeviceId, DeviceName = "", CreatedAt = now.ToUnixTimeMilliseconds() / 1000.0,
                Groups = group is null ? [] : [new SyncGroup("g1", group)], Clips = [CloneWithGroup(clip, group is null ? null : "g1")],
            };
            var expected = SyncValidator.Sanitize(snap, now);
            var exp = Assert.Single(expected.Clips);
            var localId = mac.Store.ClipIdForSyncItem(id.ToString("D"));
            Assert.True(localId is not null, name);
            var c = mac.Store.Clip(localId!.Value)!;
            Assert.True(exp.Description == c.Text, $"{name}: description");
            Assert.Equal((long)exp.Date, c.Date.ToUnixTimeSeconds());
            Assert.Equal((long)exp.LastPasteDate, c.LastPasteDate.ToUnixTimeSeconds());
            Assert.Equal(exp.Formats.Select(f => f.Type).Order(), mac.Store.UnlockedFormats(c.Id)!.Select(f => f.Type).Order());
            if (exp.GroupUid is not null)
                Assert.Equal(expected.Groups.Single().Name, mac.Store.Clip(c.ParentId)!.Text);
            else if (group is not null)
                Assert.Equal(ClipConstants.TopLevelParent, c.ParentId);
        }
    }

    private static SyncClip CloneWithGroup(SyncClip c, string? groupUid) => new()
    {
        ContentHash = c.ContentHash, Date = c.Date, LastPasteDate = c.LastPasteDate, Description = c.Description, QuickPasteText = c.QuickPasteText,
        NeverAutoDelete = c.NeverAutoDelete, StickyTop = c.StickyTop, StickyLast = c.StickyLast, GroupUid = groupUid,
        Formats = c.Formats.Select(f => new SyncFormat(f.Type, f.Data)).ToList(),
    };

    // ================================================================ T-L1

    /// T-L1: a scenario that exercises every path with canary-tagged and sensitive content (sync, exclusions, manual sensitive
    /// send, drops from a tampering relay, tombstones, revoke + re-encrypt, recovery, a refused join, possible tampering), then
    /// searches all client logs, drop counters, message codes, the relay log and everything the relay stores: 0 hits.
    /// (The same scan also runs at the end of every other account-sync engine test via AccountSyncTestBase.Dispose.)
    [Fact]
    public async Task T_L1_NoCanaryOrSensitiveSampleInAnyLog()
    {
        var hub = NewHub(chaos: true);
        var chaos = (ChaosRelay)hub.Relay;
        var (win, others, rk) = await AliceAsync(hub, "alice-mac", "alice-android");
        var (mac, android) = (others[0], others[1]);
        for (var i = 0; i < 5; i++) win.AddText(Synth.WithCanary(Synth.Text(900 + i), 900 + i));
        foreach (var (_, text, source) in Samples.Positives()) win.AddText(Synth.WithCanary(text, 950), source);
        var nc = win.AddText(Synth.WithCanary(Synth.Text(910), 910));
        win.Store.SetNoCloud(nc, true);
        win.AddText(Synth.WithCanary(Synth.Text(911), 911), "copybuffer");
        await hub.RoundAsync();
        var card = win.Store.Clips(new ClipFilter { Limit = 0 }).First(c => c.Text.StartsWith(Samples.Card, StringComparison.Ordinal)).Id;
        await win.Engine.SendToMyDevicesAsync(card);
        await win.Engine.SendToMyDevicesAsync(card, confirmSensitive: true);
        chaos.AppliesTo = d => d == mac.DeviceId;
        chaos.TamperEnvelope = b => { b[200] ^= 4; return b; };
        android.AddText(Synth.WithCanary(Synth.Text(920), 920));
        await hub.RoundAsync();
        chaos.TamperEnvelope = null;
        await hub.RoundAsync();
        var del = win.Store.Clips(new ClipFilter { Limit = 0 }).First(c => c.Text.StartsWith(Synth.Text(900), StringComparison.Ordinal)).Id;
        await win.Engine.DeleteEverywhereAsync(del);
        await hub.RoundAsync();
        await win.Engine.RevokeAsync(android.DeviceId, reencryptHistory: true);
        await hub.RoundAsync();
        var fresh = hub.AddDevice("alice-new");
        await fresh.Engine.JoinWithRecoveryKeyAsync(Synth.Alice, rk, AccountSyncMode.Automatic);
        await fresh.Engine.SyncAsync();
        Assert.Contains(Texts(fresh), t => t.Contains(Synth.Text(901), StringComparison.Ordinal));
        var mallory = hub.AddDevice("mallory-pc");
        var tk = await mallory.Engine.TurnOnAsNewDeviceAsync(Synth.Alice, AccountSyncMode.Automatic);
        await Assert.ThrowsAsync<AccountSyncException>(() => win.Engine.ApproveWithSafetyCodeAsync(mallory.DeviceId, "0000 0000 0000 0000 0000 0000"));
        chaos.RollbackRoster[mac.DeviceId] = hub.Relay.RawRoster(AliceAccount).Take(2).ToList();
        await mac.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.PossibleTampering, mac.Engine.Status);
        Assert.NotNull(tk);

        // settings files written by the engine's owner contain no content either
        var settingsPath = Path.Combine(Dir, "account-sync-settings.json");
        win.Settings.Save(settingsPath);
        var settingsText = File.ReadAllText(settingsPath);

        var hits = LeakScan(hub);
        foreach (var n in ContentNeedles.Concat(LogOnlyNeedles)) if (settingsText.Contains(n, StringComparison.OrdinalIgnoreCase)) hits.Add("settings: " + n);
        Assert.True(hits.Count == 0, string.Join("; ", hits));
        // the scan really looked at something
        Assert.True(hub.Devices.Sum(d => d.Engine.Log.Lines.Count) > 50);
        Assert.True(hub.Relay.RawDump().Count > 10);
        Assert.Contains(mac.Engine.Log.Lines, l => l.StartsWith("ROSTER_TAMPER_", StringComparison.Ordinal));
    }

    // ================================================================ T-P1

    /// T-P1 (engine level, fakes): a simulated mobile device never reads the clipboard without a user action (sync rounds,
    /// Share input and invalid gestures do not read it); a received item is written to the clipboard only on a tap, with the
    /// remote-device flag, and with sensitive / localOnly / expiry for sensitive items.
    [Fact]
    public async Task T_P1_MobileClipboardOnlyOnUserAction_FlagsOnWrite()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-android");
        var android = others[0];
        var clip = new FakeMobileClipboard();
        var bridge = new MobileClipboardBridge(android.Store, clip, android.Engine);

        win.AddText(Synth.Text(1001));
        for (var i = 0; i < 5; i++) await hub.RoundAsync();
        Assert.Equal(0, clip.Reads);
        Assert.Equal(0, clip.Writes);

        Assert.Null(bridge.AddFromClipboard(default));
        Assert.Null(bridge.AddFromClipboard(UserGesture.Tap()));
        Assert.Equal(0, clip.Reads);
        var shared = bridge.AddFromShare(Synth.Text(1002));
        Assert.NotNull(shared);
        Assert.Equal(0, clip.Reads);
        var pasted = bridge.AddFromClipboard(UserGesture.PasteButton());
        Assert.NotNull(pasted);
        Assert.Equal(1, clip.Reads);
        await hub.RoundAsync();
        Assert.True(Has(win, Synth.Text(1002)));
        Assert.True(Has(win, clip.Content!));
        Assert.Equal(1, clip.Reads);

        // a 6-digit code on mobile is a one-time code: not auto-synced
        var otp = bridge.AddFromShare(Samples.Otp)!.Value;
        await hub.RoundAsync();
        Assert.Equal(ClipSyncState.Excluded, android.Store.SyncMeta(otp)!.State);
        Assert.False(Has(win, Samples.Otp));

        var received = android.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == Synth.Text(1001)).Id;
        Assert.False(bridge.TapToCopy(received, default));
        Assert.False(bridge.TapToCopy(received, UserGesture.PasteButton()));
        Assert.Equal(0, clip.Writes);
        Assert.True(bridge.TapToCopy(received, UserGesture.Tap()));
        Assert.Equal(1, clip.Writes);
        Assert.Equal(Synth.Text(1001), clip.LastWritten);
        Assert.Equal(ClipboardWriteFlags.IsRemoteDevice, clip.LastFlags);
        Assert.Null(clip.LastExpiry);

        var sensitive = win.AddText(Samples.AwsDocKey);
        Assert.Equal(FilterCodes.Allowed, await win.Engine.SendToMyDevicesAsync(sensitive, confirmSensitive: true));
        await hub.RoundAsync();
        var rs = android.Store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == Samples.AwsDocKey).Id;
        Assert.True(bridge.TapToCopy(rs, UserGesture.Tap()));
        Assert.Equal(ClipboardWriteFlags.IsRemoteDevice | ClipboardWriteFlags.IsSensitive | ClipboardWriteFlags.LocalOnly | ClipboardWriteFlags.Expires, clip.LastFlags);
        Assert.Equal(MobileClipboardBridge.SensitiveExpiry, clip.LastExpiry);
        Assert.Equal(1, clip.Reads);
    }
}
