using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipFox.Core;
using static ClipFox.Core.Tests.TestUtil;

namespace ClipFox.Core.Tests;

public class SyncTests
{
    internal const string Pass = "correct horse battery";
    private const int FastIters = SyncLimits.MinIterations;   // production default is 600k
    private const double Base = 1_700_000_000;                // Nov 2023

    private static long AddClip(ClipStore s, string text, double? date = null, long parent = -1, ClipFormat[]? extra = null, string source = "test")
    {
        var r = s.AddClip([Text(text), .. extra ?? []], text, source, parent);
        Assert.Equal(AddResultKind.Inserted, r.Kind);
        if (date is { } d)
        {
            var c = s.Clip(r.Id)!;
            c.Date = DateTimeOffset.FromUnixTimeSeconds((long)d);
            c.LastPasteDate = c.Date;
            s.Update(c);
        }
        return r.Id;
    }

    private static SyncEngine Engine(ClipStore store, Action<SyncOptions>? configure = null)
    {
        var o = new SyncOptions { DeviceId = Guid.NewGuid().ToString(), DeviceName = "Test", Iterations = FastIters };
        configure?.Invoke(o);
        return new SyncEngine(store, o);
    }

    private static HashSet<string> Hashes(SyncEngine e, SyncOptions? o = null) => e.MakeSnapshot(options: o).Clips.Select(c => c.ContentHash).ToHashSet();

    internal static SyncSnapshot SampleSnapshot()
    {
        var f = new SyncFormat(ClipTypes.PlainText, "hello"u8.ToArray());
        var h = SyncHash.ContentHash([new ClipFormat(f.Type, f.Data)]);
        return new SyncSnapshot
        {
            DeviceId = Guid.NewGuid().ToString("D").ToUpperInvariant(), DeviceName = "Test PC", CreatedAt = Base,
            Groups = [new SyncGroup("g1", "Work")],
            Clips = [new SyncClip { ContentHash = h, Date = Base, LastPasteDate = Base, Description = "hello", GroupUid = "g1", Formats = [f] }],
        };
    }

    /// Encrypts arbitrary compressed bytes with the container format (for bomb / garbage-payload tests).
    private static byte[] SealRaw(byte[] compressed, string passphrase = Pass, int iterations = FastIters)
    {
        var salt = Enumerable.Repeat((byte)7, 16).ToArray();
        var nonce = Enumerable.Repeat((byte)9, 12).ToArray();
        var header = new byte[40];
        "DMSYNC1"u8.CopyTo(header);
        header[7] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), (uint)iterations);
        salt.CopyTo(header, 12);
        nonce.CopyTo(header, 28);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, iterations, HashAlgorithmName.SHA256, 32);
        var ct = new byte[compressed.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, compressed, ct, tag, header);
        return [.. header, .. ct, .. tag];
    }

    private static string Json(SyncSnapshot s) => JsonSerializer.Serialize(s);

    // MARK: container

    [Fact]
    public void RoundTrip()
    {
        var snap = SampleSnapshot();
        var blob = SyncCodec.Seal(snap, Pass, FastIters);
        Assert.Equal("DMSYNC1"u8.ToArray(), blob[..7]);
        Assert.Equal(1, blob[7]);
        Assert.Equal((uint)FastIters, BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(8)));
        Assert.DoesNotContain("hello", Encoding.Latin1.GetString(blob));
        var back = SyncCodec.Open(blob, Pass);
        Assert.Equal(Json(snap), Json(back));
        // contract API (600k iterations)
        Assert.Equal(Json(snap), Json(SyncEngine.Decode(SyncEngine.Encode(snap, Pass), Pass)));
    }

    [Fact]
    public void PlaintextIsRawDeflateJson()
    {
        var snap = SampleSnapshot();
        var blob = SyncCodec.Seal(snap, Pass, FastIters);
        var h = SyncCodec.ParseHeader(blob);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Pass), h.Salt, h.Iterations, HashAlgorithmName.SHA256, 32);
        var plain = new byte[blob.Length - 56];
        using (var gcm = new AesGcm(key, 16)) gcm.Decrypt(h.Nonce, blob.AsSpan(40, plain.Length), blob.AsSpan(blob.Length - 16), plain, blob.AsSpan(0, 40));
        Assert.NotEqual(0x78, plain[0]);   // no zlib header
        using var z = new DeflateStream(new MemoryStream(plain), CompressionMode.Decompress);
        using var doc = JsonDocument.Parse(z);
        var root = doc.RootElement;
        foreach (var k in new[] { "deviceID", "deviceName", "createdAt", "groups", "clips" }) Assert.True(root.TryGetProperty(k, out _), k);
        var clip = root.GetProperty("clips")[0];
        foreach (var k in new[] { "contentHash", "date", "lastPasteDate", "description", "quickPasteText", "neverAutoDelete", "stickyTop", "stickyLast", "groupUID", "formats" })
            Assert.True(clip.TryGetProperty(k, out _), k);
        Assert.Equal("aGVsbG8=", clip.GetProperty("formats")[0].GetProperty("base64").GetString());
        Assert.Equal(ClipTypes.PlainText, clip.GetProperty("formats")[0].GetProperty("type").GetString());
        Assert.False(root.GetProperty("groups")[0].TryGetProperty("parentUID", out _));   // nil optionals are omitted, like Swift
    }

    [Fact]
    public void WrongPassphraseFails()
    {
        var blob = SyncCodec.Seal(SampleSnapshot(), Pass, FastIters);
        Assert.Equal(SyncException.Reason.WrongPassphraseOrCorrupt, Assert.Throws<SyncException>(() => SyncCodec.Open(blob, "wrong passphrase!!")).Kind);
        Assert.Equal(SyncException.Reason.PassphraseTooShort, Assert.Throws<SyncException>(() => SyncCodec.Open(blob, "short")).Kind);
        Assert.Equal(SyncException.Reason.PassphraseTooShort, Assert.Throws<SyncException>(() => SyncCodec.Seal(SampleSnapshot(), "short")).Kind);
    }

    [Fact]
    public void TamperedHeaderOrCiphertextFails()
    {
        var blob = SyncCodec.Seal(SampleSnapshot(), Pass, FastIters);
        foreach (var i in new[] { 15, 30, 45, blob.Length - 1 })
        {
            var t = (byte[])blob.Clone();
            t[i] ^= 0x40;
            Assert.Equal(SyncException.Reason.WrongPassphraseOrCorrupt, Assert.Throws<SyncException>(() => SyncCodec.Open(t, Pass)).Kind);
        }
        var badMagic = (byte[])blob.Clone(); badMagic[0] = (byte)'X';
        Assert.Equal(SyncException.Reason.NotASnapshot, Assert.Throws<SyncException>(() => SyncCodec.Open(badMagic, Pass)).Kind);
        var badVersion = (byte[])blob.Clone(); badVersion[7] = 2;
        Assert.Equal(SyncException.Reason.UnsupportedVersion, Assert.Throws<SyncException>(() => SyncCodec.Open(badVersion, Pass)).Kind);
        Assert.Equal(SyncException.Reason.NotASnapshot, Assert.Throws<SyncException>(() => SyncCodec.Open(blob[..50], Pass)).Kind);
    }

    [Fact]
    public void IterationCountIsCheckedBeforeDerivation()
    {
        var blob = SyncCodec.Seal(SampleSnapshot(), Pass, FastIters);
        foreach (var iters in new uint[] { 1, 99_999, 2_000_001, uint.MaxValue })
        {
            var t = (byte[])blob.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(t.AsSpan(8), iters);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(SyncException.Reason.BadIterations, Assert.Throws<SyncException>(() => SyncCodec.Open(t, Pass)).Kind);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1));
        }
        Assert.Throws<SyncException>(() => SyncCodec.Seal(SampleSnapshot(), Pass, 50_000));
    }

    [Fact]
    public void DecompressionBombIsRejected()
    {
        var zeros = new byte[4 * 1024 * 1024];
        var bomb = SyncCodec.Deflate(zeros);
        var blob = SealRaw(bomb);
        Assert.Equal(SyncException.Reason.TooLarge, Assert.Throws<SyncException>(() => SyncCodec.Open(blob, Pass, maxDecompressedBytes: 1024 * 1024)).Kind);
    }

    [Fact]
    public void GarbagePayloadsAreMalformedNotCrashes()
    {
        foreach (var payload in new[] { "not deflate at all"u8.ToArray(), SyncCodec.Deflate("{\"x\":1}"u8.ToArray()), SyncCodec.Deflate("[]"u8.ToArray()), Array.Empty<byte>() })
            Assert.IsType<SyncException>(Record.Exception(() => SyncCodec.Open(SealRaw(payload), Pass)));
        var noId = SyncCodec.Deflate(Encoding.UTF8.GetBytes("{\"deviceID\":\"nope\",\"deviceName\":\"x\",\"createdAt\":1,\"groups\":[],\"clips\":[]}"));
        Assert.Equal(SyncException.Reason.Malformed, Assert.Throws<SyncException>(() => SyncCodec.Open(SealRaw(noId), Pass)).Kind);
    }

    [Fact]
    public void FuzzNeverCrashes()
    {
        var rng = new SplitMix64(0x5EED);
        var valid = SyncCodec.Seal(SampleSnapshot(), Pass, FastIters);
        for (var n = 0; n < 1000; n++)
        {
            byte[] input;
            switch (n % 4)
            {
                case 0:
                    input = new byte[(int)(rng.Next() % 200)];
                    for (var i = 0; i < input.Length; i++) input[i] = (byte)rng.Next();
                    break;
                case 1:
                    input = (byte[])valid.Clone();
                    for (var i = 40; i < input.Length; i++) input[i] = (byte)rng.Next();
                    break;
                case 2:
                    input = valid[..(int)(rng.Next() % (ulong)valid.Length)];
                    break;
                default:
                    input = (byte[])valid.Clone();
                    var pos = 12 + (int)(rng.Next() % (ulong)(input.Length - 12));
                    input[pos] ^= (byte)(1 << (int)(rng.Next() % 8));
                    break;
            }
            var e = Record.Exception(() => SyncCodec.Open(input, Pass));
            Assert.IsType<SyncException>(e);
        }
    }

    [Fact]
    public void UtiValidation()
    {
        Assert.True(SyncUti.IsValid("public.utf8-plain-text"));
        Assert.True(SyncUti.IsValid("com.apple.flat-rtfd"));
        Assert.False(SyncUti.IsValid(""));
        Assert.False(SyncUti.IsValid("a/b"));
        Assert.False(SyncUti.IsValid("CF_UNICODE TEXT"));
        Assert.False(SyncUti.IsValid(new string('a', 129)));
    }

    [Fact]
    public void ValidatorDropsHostileContent()
    {
        var good = SampleSnapshot();
        var f = new SyncFormat(ClipTypes.PlainText, "x"u8.ToArray());
        var h2 = new string('b', 64);
        var s = new SyncSnapshot
        {
            DeviceId = good.DeviceId.ToLowerInvariant(),
            DeviceName = "Evil\0\nName" + new string('n', 100),
            CreatedAt = double.NaN,
            Groups =
            [
                new SyncGroup("a", "A", "b"), new SyncGroup("b", "B", "a"),     // cycle
                new SyncGroup("bad uid!", "x"), new SyncGroup("c", "\0\u0007"), // invalid uid / empty name after cleaning
                new SyncGroup("a", "dup"),
            ],
            Clips =
            [
                good.Clips[0],
                good.Clips[0],                                                     // duplicate hash
                new SyncClip { ContentHash = "NOTAHASH", Formats = [f] },
                new SyncClip { ContentHash = h2, Date = 1e300, LastPasteDate = -5, Description = "d\0esc\u0001", GroupUid = "zzz",
                    StickyTop = true, StickyLast = true, Formats = [new SyncFormat("bad type", [1]), new SyncFormat("ok.type", []), f] },
                new SyncClip { ContentHash = new string('c', 64), Formats = [new SyncFormat("a/b", [1])] },   // no valid formats
            ],
        };
        var now = DateTimeOffset.FromUnixTimeSeconds((long)Base + 1000);
        var o = SyncValidator.Sanitize(s, now);
        Assert.Equal(good.DeviceId, o.DeviceId);
        Assert.Equal(64, o.DeviceName.Length);
        Assert.StartsWith("EvilName", o.DeviceName);
        Assert.Equal(Base + 1000, o.CreatedAt);
        Assert.Equal(["a", "b"], o.Groups.Select(g => g.Uid));
        Assert.All(o.Groups, g => Assert.Null(g.ParentUid));                  // cycle broken on both
        Assert.Equal(2, o.Clips.Count);
        var c = o.Clips[1];
        Assert.Equal(Base + 1000 + 2 * 86_400, c.Date);
        Assert.Equal(c.Date, c.LastPasteDate);
        Assert.Equal("desc", c.Description);
        Assert.Null(c.GroupUid);
        Assert.True(c.StickyTop);
        Assert.False(c.StickyLast);
        Assert.Equal([ClipTypes.PlainText], c.Formats.Select(x => x.Type));
        s.Clips = Enumerable.Repeat(good.Clips[0], SyncLimits.MaxClips + 1).ToList();
        Assert.Throws<SyncException>(() => SyncValidator.Sanitize(s, now));
    }

    [Fact]
    public void HashIgnoresFormatOrderAndMatchesDefinition()
    {
        var a = new ClipFormat("t1", "x"u8.ToArray());
        var b = new ClipFormat("t2", "y"u8.ToArray());
        Assert.Equal(SyncHash.ContentHash([a, b]), SyncHash.ContentHash([b, a]));
        Assert.NotEqual(SyncHash.ContentHash([a]), SyncHash.ContentHash([b]));
        // SHA256(sorted hex(SHA256(type|0x00|data)) concatenated)
        var inner = Convert.ToHexStringLower(SHA256.HashData([.. "t1"u8, 0, .. "x"u8]));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inner))), SyncHash.ContentHash([a]));
    }

    // MARK: engine

    [Fact]
    public void MergeBothWaysConvergesAndPreservesMetadata()
    {
        using var a = ClipStore.InMemory();
        using var b = ClipStore.InMemory();
        var ea = Engine(a); var eb = Engine(b);
        AddClip(a, "alpha", Base + 100);
        var g = a.CreateGroup("Work");
        var beta = AddClip(a, "beta", Base + 200, g);
        a.MakeTopSticky(beta, true);
        var gamma = AddClip(a, "gamma", Base + 50);
        var gc = a.Clip(gamma)!; gc.DontAutoDelete = true; gc.QuickPasteText = "qp"; gc.Shortcut = 12345; a.Update(gc);
        AddClip(b, "delta", Base + 300);

        var sa = ea.MakeSnapshot();
        Assert.Equal(3, sa.Clips.Count);
        Assert.Equal([Base + 200, Base + 100, Base + 50], sa.Clips.Select(c => c.Date));
        var m1 = eb.Merge(sa);
        Assert.Equal(3, m1.Imported);
        Assert.Equal(1, m1.GroupsCreated);
        var m2 = ea.Merge(eb.MakeSnapshot());
        Assert.Equal(1, m2.Imported);
        Assert.Equal(Hashes(ea), Hashes(eb));
        Assert.Equal(4, Hashes(ea).Count);

        var all = b.Clips(new ClipFilter { Limit = 0 });
        var bBeta = all.Single(c => c.Text == "beta");
        Assert.Equal((long)Base + 200, bBeta.Date.ToUnixTimeSeconds());
        var grp = b.Clip(bBeta.ParentId)!;
        Assert.True(grp.IsGroup);
        Assert.Equal("Work", grp.Text);
        Assert.NotEqual(ClipConstants.StickySentinel, bBeta.StickyClipGroupOrder);
        var bGamma = all.Single(c => c.Text == "gamma");
        Assert.True(bGamma.DontAutoDelete);
        Assert.Equal("qp", bGamma.QuickPasteText);
        Assert.Equal(0, bGamma.Shortcut);
        var ordered = b.Clips(new ClipFilter { Limit = 0 }).Where(c => c.StickyClipOrder == ClipConstants.StickySentinel).OrderByDescending(c => c.ClipOrder).Select(c => c.Text);
        Assert.Equal("delta", ordered.First());

        var before = b.Count(new ClipFilter { Limit = 0 });
        var again = eb.Merge(sa);
        Assert.Equal(0, again.Imported);
        Assert.Equal(3, again.AlreadyPresent);
        Assert.Equal(before, b.Count(new ClipFilter { Limit = 0 }));
        Assert.Single(b.Groups());
    }

    [Fact]
    public void LockedAndCopyBufferClipsAreNeverSynced()
    {
        using var a = ClipStore.InMemory();
        var key = VaultCrypto.NewKey();
        a.VaultKey = key;
        var secret = AddClip(a, "top secret");
        AddClip(a, "visible");
        AddClip(a, "buffer one", source: "copybuffer");
        Assert.Equal(1, a.Lock([secret], key));
        var e = Engine(a);
        var snap = e.MakeSnapshot();
        Assert.Equal(["visible"], snap.Clips.Select(c => c.Description));
        Assert.DoesNotContain("secret", Encoding.Latin1.GetString(SyncCodec.Seal(snap, Pass, FastIters)));
        a.VaultKey = null;
        Assert.Single(e.MakeSnapshot().Clips);
    }

    [Fact]
    public void TombstonesStopDeletedClipsComingBack()
    {
        using var a = ClipStore.InMemory();
        using var b = ClipStore.InMemory();
        var ea = Engine(a); var eb = Engine(b);
        AddClip(a, "one", Base + 1);
        AddClip(a, "two", Base + 2);
        var sa = ea.MakeSnapshot();
        Assert.Equal(2, eb.Merge(sa).Imported);
        long Two() => b.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text == "two").Id;
        b.Delete([Two()]);
        var r = eb.Merge(sa);
        Assert.Equal(0, r.Imported);
        Assert.Equal(1, r.Tombstoned);
        Assert.Equal(1, b.Count(new ClipFilter { Limit = 0 }));
        Assert.Equal(1, eb.Merge(sa, honourTombstones: false).Imported);
        b.Delete([Two()]);
        eb.Merge(sa);
        Assert.Equal(1, eb.Merge(sa, now: DateTimeOffset.UtcNow.AddDays(91)).Imported);
        b.Delete([Two()]);
        eb.Merge(sa);
        AddClip(b, "two");
        var r2 = eb.Merge(sa);
        Assert.Equal(0, r2.Imported);
        Assert.Equal(0, r2.Tombstoned);
    }

    [Fact]
    public void ImportedClipKeepsItsHashWhenFormatsWereFiltered()
    {
        using var a = ClipStore.InMemory();
        using var b = ClipStore.InMemory();
        var ea = Engine(a); var eb = Engine(b);
        var png = new ClipFormat(ClipTypes.Png, Enumerable.Repeat((byte)0x89, 5000).ToArray());
        AddClip(a, "pic and text", extra: [png]);
        var noImages = new SyncOptions { IncludeImages = false };
        var slim = ea.MakeSnapshot(options: noImages);
        Assert.Single(slim.Clips);
        Assert.Equal([ClipTypes.PlainText], slim.Clips[0].Formats.Select(f => f.Type));
        eb.Merge(slim);
        var back = eb.MakeSnapshot();
        Assert.Equal(slim.Clips.Select(c => c.ContentHash), back.Clips.Select(c => c.ContentHash));
        Assert.Equal(0, ea.Merge(back).Imported);
        a.AddClip([png], "png", "x");
        Assert.Equal(ea.MakeSnapshot(options: noImages).Clips.Count + 1, ea.MakeSnapshot().Clips.Count);
        AddClip(a, "rich", extra: [new ClipFormat(ClipTypes.Rtf, "{\\rtf1 x}"u8.ToArray())]);
        Assert.All(ea.MakeSnapshot(options: new SyncOptions { IncludeRichFormats = false }).Clips.SelectMany(c => c.Formats), f => Assert.NotEqual(ClipTypes.Rtf, f.Type));
    }

    [Fact]
    public void CapsAreRespected()
    {
        using var a = ClipStore.InMemory();
        var ea = Engine(a);
        for (var i = 0; i < 10; i++) AddClip(a, new string((char)('a' + i), 1000), Base + i);
        var s = ea.MakeSnapshot(options: new SyncOptions { MaxTotalBytes = 3500 });
        Assert.Equal([Base + 9, Base + 8, Base + 7], s.Clips.Select(c => c.Date));
        Assert.Equal(2, ea.MakeSnapshot(options: new SyncOptions { MaxClips = 2 }).Clips.Count);
        Assert.Empty(ea.MakeSnapshot(options: new SyncOptions { PerFormatBytes = 500 }).Clips);
        using var b = ClipStore.InMemory();
        var m = Engine(b).Merge(ea.MakeSnapshot(), maxNewClips: 4);
        Assert.Equal(4, m.Imported);
        Assert.Equal(6, m.Limited);
        Assert.Equal([Base + 6, Base + 7, Base + 8, Base + 9], b.Clips(new ClipFilter { Limit = 0 }).Select(c => (double)c.Date.ToUnixTimeSeconds()).Order());
    }

    [Fact]
    public void FileReferencesAreNeverSynced()
    {
        using var a = ClipStore.InMemory();
        AddClip(a, "files", extra: [new ClipFormat(ClipTypes.FileUrl, "file:///C:/secret.txt"u8.ToArray())]);
        var snap = Engine(a).MakeSnapshot();
        Assert.Equal([ClipTypes.PlainText], snap.Clips.Single().Formats.Select(f => f.Type));
        using var b = ClipStore.InMemory();
        var hostile = SampleSnapshot();
        hostile.Clips[0].Formats.Add(new SyncFormat(ClipTypes.FileUrl, "file:///etc/passwd"u8.ToArray()));
        Engine(b).Merge(hostile);
        var id = b.Clips(new ClipFilter()).Single().Id;
        Assert.DoesNotContain(b.Formats(id), f => f.Type == ClipTypes.FileUrl);
    }

    [Fact]
    public void FolderSyncBetweenTwoDevicesAndStatePersists()
    {
        var root = TempDir();
        var cloud = Path.Combine(root, "My Drive");
        Directory.CreateDirectory(cloud);
        try
        {
            using var a = ClipStore.InMemory();
            using var b = ClipStore.InMemory();
            var stateA = Path.Combine(root, "stateA");
            var ea = Engine(a, o => { o.DeviceName = "PC A"; o.StateDirectory = stateA; o.BackupKeep = 2; });
            var eb = Engine(b, o => o.DeviceName = "PC B");
            AddClip(a, "from A", Base + 10);
            AddClip(b, "from B", Base + 20);
            var r1 = ea.SyncNow(cloud, Pass);
            Assert.Null(r1.HardError);
            Assert.True(r1.Pushed);
            Assert.NotNull(r1.BackupFile);
            var syncDir = Path.Combine(cloud, SyncFolder.DirectoryName);
            Assert.True(File.Exists(Path.Combine(syncDir, SyncFolder.DeviceFileName(ea.DeviceId))));
            var r2 = eb.SyncNow(cloud, Pass);
            Assert.Equal(1, r2.Merge.Imported);
            Assert.Equal(["PC B", "PC A"], r2.Devices.Select(d => d.DeviceName));
            Assert.True(r2.Devices[0].IsThisDevice);
            var r3 = ea.SyncNow(cloud, Pass);
            Assert.Equal(1, r3.Merge.Imported);
            Assert.True(r3.Pushed);
            var r4 = ea.SyncNow(cloud, Pass);
            Assert.True(r4.PushSkippedUnchanged);
            Assert.Equal(0, r4.Merge.Imported);
            Assert.Equal(["from A", "from B"], Texts(a).Order());
            Assert.Equal(["from A", "from B"], Texts(b).Order());
            Assert.True(File.Exists(Path.Combine(stateA, SyncEngine.IndexFileName)));

            // wrong passphrase on the other device: reported, not fatal
            var bad = Engine(ClipStore.InMemory()).SyncNow(cloud, "a different passphrase");
            Assert.Null(bad.HardError);
            Assert.Contains(bad.Devices, d => d.Status == SyncDeviceInfo.DeviceStatus.WrongPassphrase);

            // state survives a restart: deleting a clip on A after restart tombstones it
            var ea2 = Engine(a, o => { o.DeviceId = ea.DeviceId; o.StateDirectory = stateA; });
            var fromB = a.Clips(new ClipFilter()).Single(c => c.Text == "from B").Id;
            a.Delete([fromB]);
            var r5 = ea2.SyncNow(cloud, Pass);
            Assert.Equal(1, r5.Merge.Tombstoned);
            Assert.Single(Texts(a));
            Assert.True(ea2.HasRemoteChanges(SyncFolder.Open(cloud)) == false);
            Assert.Equal(SyncException.Reason.FolderMissing, Assert.Throws<SyncException>(() => SyncFolder.Open(Path.Combine(root, "nope"))).Kind);
            Assert.NotNull(ea.SyncNow(Path.Combine(root, "nope"), Pass).HardError);
            Assert.NotNull(ea.SyncNow(cloud, "short").HardError);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void LegacyNamedFolderIsRenamedOnce()
    {
        var root = TempDir();
        try
        {
            var legacy = Path.Combine(root, SyncFolder.LegacyDirectoryName);
            var current = Path.Combine(root, SyncFolder.DirectoryName);
            Directory.CreateDirectory(legacy);
            File.WriteAllText(Path.Combine(legacy, "device-00000000-0000-0000-0000-000000000001.dmsync"), "x");
            // Pure resolution points at the legacy folder until Open renames it.
            Assert.Equal(legacy, SyncFolder.SyncDirectory(root));
            Assert.Equal(current, SyncFolder.Open(root).Path);
            Assert.False(Directory.Exists(legacy));
            Assert.True(File.Exists(Path.Combine(current, "device-00000000-0000-0000-0000-000000000001.dmsync")));
            Assert.Equal(current, SyncFolder.SyncDirectory(root));
            Assert.Equal(current, SyncFolder.Open(root).Path);

            // Both exist: the current name wins and the legacy folder is left untouched.
            Directory.CreateDirectory(legacy);
            Assert.Equal(current, SyncFolder.SyncDirectory(root));
            Assert.Equal(current, SyncFolder.Open(root).Path);
            Assert.True(Directory.Exists(legacy));

            // No legacy folder: "ClipFox Sync" is created.
            var other = Path.Combine(root, "other");
            Directory.CreateDirectory(other);
            Assert.Equal(Path.Combine(other, SyncFolder.DirectoryName), SyncFolder.SyncDirectory(other));
            Assert.Equal(Path.Combine(other, SyncFolder.DirectoryName), SyncFolder.Open(other).Path);

            // The user picked a sync folder itself: used as is, never renamed.
            Assert.Equal(legacy, SyncFolder.SyncDirectory(legacy));
            Assert.Equal(legacy, SyncFolder.Open(legacy).Path);
            Assert.True(Directory.Exists(legacy));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void FolderIgnoresStrangeFilesAndSymlinks()
    {
        var root = TempDir();
        try
        {
            var folder = SyncFolder.Open(Directory.CreateDirectory(root).FullName);
            var id = Guid.NewGuid().ToString("D").ToUpperInvariant();
            File.WriteAllText(Path.Combine(folder.Path, "device-not-a-uuid.dmsync"), "x");
            File.WriteAllText(Path.Combine(folder.Path, ".device-" + id + ".dmsync"), "x");
            File.WriteAllText(Path.Combine(folder.Path, "notes.txt"), "x");
            Directory.CreateDirectory(Path.Combine(folder.Path, "device-" + Guid.NewGuid().ToString("D") + ".dmsync"));
            File.WriteAllText(Path.Combine(folder.Path, "device-" + id.ToLowerInvariant() + ".dmsync"), "x");
            if (!OperatingSystem.IsWindows())
                File.CreateSymbolicLink(Path.Combine(folder.Path, "device-" + Guid.NewGuid().ToString("D") + ".dmsync"), "/etc/hosts");
            var files = folder.DeviceFiles();
            Assert.Single(files);
            Assert.Equal(id, files[0].DeviceId);
            Assert.Throws<SyncException>(() => folder.Write([1], "../evil.dmsync"));
            Assert.Throws<SyncException>(() => folder.Write([1], "x.txt"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void RollingBackupsAreCreatedAndPruned()
    {
        var root = TempDir();
        try
        {
            Directory.CreateDirectory(root);
            using var a = ClipStore.InMemory();
            AddClip(a, "x");
            var e = Engine(a, o => o.DeviceName = "My PC");
            var folder = SyncFolder.Open(root);
            var day = DateTimeOffset.UtcNow;
            for (var i = 0; i < 5; i++) e.Backup(folder, Pass, 3, day.AddDays(i));
            Assert.Null(e.Backup(folder, Pass, 3, day.AddDays(4)));   // one per day
            var names = Directory.GetFiles(folder.Path, "backup-*").Select(Path.GetFileName).Order().ToList();
            Assert.Equal(3, names.Count);
            Assert.All(names, n => Assert.EndsWith("-My-PC.dmsync", n));
            var restored = ClipStore.InMemory();
            var m = Engine(restored).Restore(Path.Combine(folder.Path, names[^1]!), Pass);
            Assert.Equal(1, m.Imported);
            Assert.Equal("PC", SyncEngine.BackupSafeName("\u00e9\u00e9"[..0]));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
