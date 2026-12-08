using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.FolderRelay;
using Xunit.Abstractions;

namespace ClipFox.Core.Tests;

/// Result of one peer process run (its single JSON output line).
internal sealed class PeerResult(int exitCode, string stdout, string stderr, JsonElement json)
{
    public int ExitCode { get; } = exitCode;
    public string Stdout { get; } = stdout;
    public string Stderr { get; } = stderr;
    public JsonElement Json { get; } = json;
    public bool Ok => Json.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
    public string? Str(string name) => Json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public long Num(string name) => Json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
    public string? Status => Str("status");
    public string? Error => Str("error");
    public int Pid => (int)Num("pid");
    /// pid + process start time: Windows reuses pids, so the pair identifies one OS process.
    public string ProcessKey => $"{Pid}@{Num("started")}";
    public int Counter(string code) => Json.TryGetProperty("counters", out var c) && c.TryGetProperty(code, out var v) ? v.GetInt32() : 0;
    public int Drop(string code) => Json.TryGetProperty("drops", out var c) && c.TryGetProperty(code, out var v) ? v.GetInt32() : 0;
    public int DropTotal => Json.TryGetProperty("drops", out var c) ? c.EnumerateObject().Sum(p => p.Value.GetInt32()) : 0;
    public IEnumerable<string> Log => Json.TryGetProperty("log", out var l) ? l.EnumerateArray().Select(x => x.GetString() ?? "") : [];
    public IEnumerable<uint> Epochs => Json.TryGetProperty("epochs", out var l) ? l.EnumerateArray().Select(x => x.GetUInt32()) : [];
    public override string ToString() => $"exit={ExitCode} out={Stdout.Trim()} err={Stderr.Trim()}";
}

/// Starts ClipFox.SyncPeer (built next to this test assembly by the build-order project reference) as a SEPARATE OS process.
internal static class PeerProcess
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    public static string PeerDll
    {
        get
        {
            var sep = Path.DirectorySeparatorChar;
            var dir = AppContext.BaseDirectory.Replace($"{sep}ClipFox.Core.Tests{sep}", $"{sep}ClipFox.SyncPeer{sep}");
            var dll = Path.Combine(dir, "ClipFox.SyncPeer.dll");
            if (!File.Exists(dll)) throw new FileNotFoundException("ClipFox.SyncPeer was not built next to the tests: " + dll);
            return dll;
        }
    }

    /// The dotnet host: DOTNET_HOST_PATH (set by the SDK), else DOTNET_ROOT\dotnet(.exe), else this process if it is dotnet.
    public static string Host
    {
        get
        {
            var exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h && File.Exists(h)) return h;
            if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } r && File.Exists(Path.Combine(r, exe))) return Path.Combine(r, exe);
            if (Environment.ProcessPath is { } p && Path.GetFileName(p).Equals(exe, StringComparison.OrdinalIgnoreCase)) return p;
            return exe;
        }
    }

    public static ProcessStartInfo Info(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(Host)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(PeerDll);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        return psi;
    }

    public static PeerResult Run(IEnumerable<string> args)
    {
        using var p = Process.Start(Info(args))!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(Timeout))
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("peer process timed out: " + string.Join(' ', args));
        }
        p.WaitForExit();
        var o = stdout.GetAwaiter().GetResult();
        var e = stderr.GetAwaiter().GetResult();
        var last = o.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "{}";
        JsonElement json;
        try { json = JsonDocument.Parse(last).RootElement.Clone(); }
        catch (JsonException) { json = JsonDocument.Parse("{}").RootElement.Clone(); }
        return new PeerResult(p.ExitCode, o, e, json);
    }
}

/// TWO-PROCESS proof for the folder relay (FR-1 … FR-14): every device step runs in its own OS process (ClipFox.SyncPeer)
/// with its own SQLite store, private key file, engine state and clock offset, sharing ONLY the folder under
/// D:/tmp/clipfox-i2-tests/<guid>/shared. Synthetic payloads only. Each test ends with the FR-12 leak / layout scan.
public sealed class FolderRelayProcessTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = FolderTestDirs.New();
    private long _now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private readonly HashSet<string> _pids = [];
    private readonly List<string> _names = [];
    private int _runs;
    private bool _scanned;

    private string Shared => Path.Combine(_dir, "shared");
    private string Root => FolderRelayTransport.ResolveRoot(Shared);

    private sealed record Dev(string Name, string Private, double OffsetHours, string[] Extra);

    private Dev NewDev(string letter, double offsetHours = 0, params string[] extra)
    {
        Directory.CreateDirectory(Shared);
        var name = "CF-DEVNAME-" + letter;
        _names.Add(name);
        return new Dev(name, Path.Combine(_dir, "private-" + letter), offsetHours, extra);
    }

    private void Advance(TimeSpan by) => _now += (long)by.TotalMilliseconds;

    private PeerResult Run(Dev d, params string[] cmd)
    {
        _now += 1_000;
        var args = new List<string>
        {
            "--private", d.Private, "--shared", Shared, "--now", _now.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--offset-hours", d.OffsetHours.ToString(System.Globalization.CultureInfo.InvariantCulture), "--name", d.Name,
        };
        args.AddRange(d.Extra);
        args.AddRange(cmd);
        var r = PeerProcess.Run(args);
        _runs++;
        Assert.NotEqual(Environment.ProcessId, r.Pid);
        if (r.Pid > 0) _pids.Add(r.ProcessKey);
        return r;
    }

    private PeerResult Ok(Dev d, params string[] cmd)
    {
        var r = Run(d, cmd);
        Assert.True(r.ExitCode == 0 && r.Ok, $"{d.Name} {string.Join(' ', cmd)}: {r}");
        return r;
    }

    private string DeviceId(Dev d) => Ok(d, "status").Str("device")!;

    private static string T(int n) => FolderRelayTests.T(n);

    private int Has(Dev d, string text) => (int)Ok(d, "has", text).Num("count");

    /// A creates, B (separate process) joins, A (separate process) approves with the safety code shown by B.
    private (string A, string B) Pair(Dev a, Dev b)
    {
        Ok(a, "create");
        Join(b, a);
        return (DeviceId(a), DeviceId(b));
    }

    private void Join(Dev joiner, Dev approver)
    {
        var code = Ok(joiner, "join").Str("safetyCode")!;
        var id = DeviceId(joiner);
        var pending = Ok(approver, "pending").Json.GetProperty("pending").EnumerateArray().ToList();
        Assert.Contains(pending, p => p.GetProperty("device").GetString() == id && p.GetProperty("code").GetString() == code);
        Ok(approver, "approve", id, code);
        Assert.Equal("Active", Ok(joiner, "sync").Status);
    }

    private List<string> ItemFiles(string? deviceId = null) =>
        Directory.Exists(Root) ? Directory.EnumerateFiles(Root, "*.cfit", SearchOption.AllDirectories)
            .Where(f => deviceId is null || f.Contains(Path.DirectorySeparatorChar + deviceId + Path.DirectorySeparatorChar)).ToList() : [];

    private (string Account, SignedRosterEntry Head, long Seq) RosterHead()
    {
        var t = new FolderRelayTransport(Shared, new ClipFox.Core.AccountSync.InMemory.FakeClock());
        var acct = t.EnsureAccount(false);
        var chain = t.GetRosterAsync(new AccountSession(acct, "t", true), 0).GetAwaiter().GetResult();
        return (acct, chain[^1], chain.Count);
    }

    private void Scan()
    {
        _scanned = true;
        var leaks = FolderLeakScan.Scan(Root, _names);
        Assert.True(leaks.Count == 0, "FR-12 leak scan: " + string.Join("; ", leaks.Take(20)));
    }

    public void Dispose()
    {
        output.WriteLine($"peer process runs: {_runs}, distinct OS process ids: {_pids.Count}");
        try
        {
            if (!_scanned && Directory.Exists(Root)) Scan();
            Assert.True(_runs == 0 || _pids.Count == _runs, $"every step must be its own process ({_pids.Count} pids for {_runs} runs)");
        }
        finally { FolderTestDirs.Delete(_dir); }
    }

    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void FR1_Process_CreateJoinApprove_ItemsFlowBothWays()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        Assert.False(Directory.Exists(Root));
        Ok(a, "create");
        var code = Ok(b, "join").Str("safetyCode")!;
        var bId = DeviceId(b);
        Assert.True(File.Exists(Path.Combine(Root, FolderNames.DevicesDir, bId, FolderNames.JoinFile)));
        // wrong code first: refused, nothing changes
        var wrong = Run(a, "approve", bId, "0000 0000 0000 0000 0000 0000");
        Assert.Equal(AccountSyncMessages.SafetyCodeMismatch, wrong.Error);
        Ok(a, "approve", bId, code);
        Assert.Equal("Active", Ok(b, "sync").Status);
        Ok(a, "add", T(1));
        Ok(a, "sync");
        Ok(b, "sync", "2");
        Assert.Equal(1, Has(b, T(1)));
        Ok(b, "add", T(2));
        Ok(b, "sync");
        Ok(a, "sync", "2");
        Assert.Equal(1, Has(a, T(2)));
        Assert.Equal(1, Has(b, T(1)));
        Assert.False(File.Exists(Path.Combine(Root, FolderNames.DevicesDir, bId, FolderNames.JoinFile)));
        Scan();
    }

    [Fact]
    public void FR2_Process_RevokeRotate_RevokedProcessCannotDecrypt_ItsWritesIgnored()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        var c = NewDev("C");
        var (_, bId) = Pair(a, b);
        Join(c, a);
        Ok(a, "add", T(10));
        Ok(a, "sync");
        Ok(b, "sync", "2");
        Assert.Equal(1, Has(b, T(10)));
        Ok(a, "revoke", bId);
        Ok(a, "add", T(11));
        Ok(a, "sync");
        Ok(c, "sync", "2");
        Assert.Equal(1, Has(c, T(11)));
        var rb = Ok(b, "sync", "2");
        Assert.Equal("RemovedFromSync", rb.Status);
        Assert.Equal(0, Has(b, T(11)));
        Assert.DoesNotContain(2u, rb.Epochs);
        // B's own process, with every key it still holds (SRK_1, its device keys): nothing written after rotation opens
        var d = Ok(b, "try-decrypt-all", "2");
        Assert.Equal(0, d.Num("openedNewEpoch"));
        Assert.Equal(0, d.Num("wrapsOpenedNewEpoch"));
        Assert.True(d.Num("failed") >= 1);
        // B writes into its own directory with its real key: A and C ignore it
        Ok(b, "forge-item", T(12));
        var ra = Ok(a, "sync", "2");
        Assert.Equal(0, Has(a, T(12)));
        Assert.True(ra.Counter("REVOKED_DEVICE_FILE_IGNORED") >= 1, ra.ToString());
        Ok(c, "sync");
        Assert.Equal(0, Has(c, T(12)));
        Scan();
    }

    [Fact]
    public void FR3_Process_ForgedRosterEntries_Dropped_Counted()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        Pair(a, b);
        var (acct, head, seq) = RosterHead();
        var headEntry = head.Parse();
        using var mal = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var malDek = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var malId = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var forged = SignedRosterEntry.Create(new RosterEntry
        {
            AccountId = acct, Seq = seq + 1, PrevHash = head.Hash, Type = RosterTypes.Add, Signer = Guid.NewGuid().ToString("D").ToUpperInvariant(),
            DeviceId = malId, Dik = P256.PublicKey(mal), Dek = P256.PublicKey(malDek), Epoch = headEntry.Epoch, CreatedAtMs = 1,
        }, x => P256.Sign(mal, x));
        void Write(SignedRosterEntry se, long s, string? hash = null) =>
            File.WriteAllBytes(Path.Combine(Root, FolderNames.RosterDir, FolderNames.Roster(s, hash ?? se.Hash)), FolderContainer.Encode("CFRE", se.Body, se.Sig, se.CoSig ?? []));
        Write(forged, seq + 1);
        var sig = (byte[])head.Sig.Clone();
        sig[3] ^= 0x08;
        Write(new SignedRosterEntry(head.Body, sig), seq);              // bad signature claiming the head's seq
        Write(head, seq + 1, new string('c', 64));                       // name claims a hash the content does not have
        var ra = Ok(a, "sync");
        var rb = Ok(b, "sync");
        Assert.Equal("Active", ra.Status);
        Assert.Equal("Active", rb.Status);
        Assert.Equal(seq, ra.Num("headSeq"));
        Assert.True(rb.Counter("ROSTER_ENTRY_INVALID") >= 2, rb.ToString());
        Assert.True(rb.Counter("ROSTER_NAME_HASH_MISMATCH") >= 1, rb.ToString());
        // the next real entry at the forged seq is fine
        var c = NewDev("C");
        Join(c, a);
        Ok(a, "add", T(20));
        Ok(a, "sync");
        Ok(c, "sync", "2");
        Assert.Equal(1, Has(c, T(20)));
        // clean the hostile roster files (they hold public keys only) so the strict layout scan below stays meaningful
        File.Delete(Path.Combine(Root, FolderNames.RosterDir, FolderNames.Roster(seq + 1, new string('c', 64))));
        Scan();
    }

    [Fact]
    public void FR4_Process_ReplayedOldRoster_RollbackRejected()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        var c = NewDev("C");
        var (_, bId) = Pair(a, b);
        Join(c, a);
        var rosterDir = Path.Combine(Root, FolderNames.RosterDir);
        var snapshot = Directory.GetFiles(rosterDir).Select(Path.GetFileName).ToHashSet();
        Ok(a, "revoke", bId);
        Ok(c, "sync", "2");                                              // C persists the new head
        foreach (var f in Directory.GetFiles(rosterDir).Where(f => !snapshot.Contains(Path.GetFileName(f)))) File.Delete(f);
        var rc = Ok(c, "sync");
        Assert.Equal("PossibleTampering", rc.Status);
        Assert.Contains(rc.Log, l => l.Contains("ROSTER_ROLLBACK", StringComparison.Ordinal));
        Assert.Equal("PossibleTampering", Ok(a, "sync").Status);
        Assert.Equal(AccountSyncMessages.PossibleTampering, Ok(a, "send", T(30)).Str("result"));
        Scan();
    }

    [Fact]
    public void FR5_Process_TamperTruncationWrongKey_NoCrash_Counted()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        var c = NewDev("C");
        var (aId, _) = Pair(a, b);
        Ok(a, "add", T(40));
        Ok(a, "sync");
        var f1 = ItemFiles(aId).Single();
        var bytes = File.ReadAllBytes(f1);
        bytes[ItemEnvelope.HeaderLength + 30] ^= 0x02;
        File.WriteAllBytes(f1, bytes);
        var r1 = Ok(b, "sync");
        Assert.True(r1.Drop("SIGNATURE_BAD") >= 1, r1.ToString());
        Assert.Equal(0, Has(b, T(40)));
        Ok(a, "add", T(41));
        Ok(a, "sync");
        var f2 = ItemFiles(aId).Order(StringComparer.Ordinal).Last();
        var full = File.ReadAllBytes(f2);
        File.WriteAllBytes(f2, full[..(full.Length / 3)]);
        Ok(a, "add", T(42));
        Ok(a, "sync");
        PeerResult last = null!;
        for (var i = 0; i < 5; i++) last = Ok(b, "sync");                // each run is a new process: the retry count lives in memory,
        Assert.Equal("Active", last.Status);                             // so the cursor stays before the partial file (never past it)
        Assert.Equal(0, Has(b, T(41)));
        // a tampered wrap: the new device gets no key, nothing crashes
        var code = Ok(c, "join").Str("safetyCode")!;
        var cId = DeviceId(c);
        Ok(a, "approve", cId, code);
        foreach (var w in Directory.GetFiles(Path.Combine(Root, FolderNames.DevicesDir, aId, FolderNames.WrapsDir), cId + "-*"))
        {
            var wb = File.ReadAllBytes(w);
            wb[^5] ^= 0x10;
            File.WriteAllBytes(w, wb);
        }
        var rc = Ok(c, "sync", "2");
        Assert.Empty(rc.Epochs);
        Assert.True(rc.Drop("WRAP_SIGNATURE_BAD") >= 1, rc.ToString());
        Scan();
    }

    [Fact]
    public void FR6_Process_OfflineDeviceDuringRotation_ComesBack()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        var c = NewDev("C");
        var (_, bId) = Pair(a, b);
        Join(c, a);
        Ok(b, "sync");
        // C never runs while A revokes B and rotates
        Ok(a, "revoke", bId);
        Ok(a, "add", T(50));
        Ok(a, "sync");
        var rc = Ok(c, "sync", "2");
        Assert.Contains(2u, rc.Epochs);
        Assert.Equal(1, Has(c, T(50)));
        Assert.Equal("Active", rc.Status);
        Ok(b, "sync");
        Assert.Equal(0, Has(b, T(50)));
        Assert.Equal(0, Ok(b, "try-decrypt-all", "2").Num("openedNewEpoch"));
        Ok(c, "add", T(51));
        Ok(c, "sync");
        Ok(a, "sync", "2");
        Assert.Equal(1, Has(a, T(51)));
        Scan();
    }

    [Fact]
    public void FR7_Process_HostileFiles_Ignored_NoCrash()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        var (aId, _) = Pair(a, b);
        Ok(a, "add", T(60));
        Ok(a, "sync");
        var items = Path.Combine(Root, FolderNames.DevicesDir, aId, FolderNames.ItemsDir);
        var planted = new List<string>();
        var exp = DateTimeOffset.FromUnixTimeMilliseconds(_now).AddDays(9).ToUnixTimeSeconds();
        var big = Path.Combine(items, FolderNames.Item(800, Guid.NewGuid(), exp));
        using (var fs = new FileStream(big, FileMode.CreateNew)) fs.SetLength(ItemEnvelope.MaxEnvelopeBytes + 10);
        planted.Add(big);
        foreach (var (name, data) in new (string, byte[])[]
                 {
                     (FolderNames.Item(801, Guid.NewGuid(), exp), []), ("CF-SYNTH-TEXT-0061.cfit", [1]), ("..cfit", [1]), (".tmp-OTHER-" + Guid.NewGuid().ToString("N"), [1]),
                     (FolderNames.Item(802, Guid.NewGuid(), exp) + ".old", [1]),
                 })
        {
            var p = Path.Combine(items, name);
            File.WriteAllBytes(p, data);
            planted.Add(p);
        }
        for (var i = 0; i < 300; i++) { var p = Path.Combine(items, $"zz-{i:D4}.junk"); File.WriteAllBytes(p, [0]); planted.Add(p); }
        Ok(a, "add", T(61));
        Ok(a, "sync");
        // the zero-byte item 801 looks half-synced: it is "not ready" for PartialRetryRounds (3) rounds of ONE process, then
        // counted as corrupt and passed (the retry count is in memory: see OPEN_ISSUES, short-lived processes)
        var rb = Ok(b, "sync", "4");
        Assert.Equal("Active", rb.Status);
        Assert.True(rb.Counter("ITEM_NOT_READY") >= 1, rb.ToString());
        Assert.Equal(1, Has(b, T(60)));
        Assert.Equal(1, Has(b, T(61)));
        Assert.True(rb.Counter("FILE_TOO_LARGE") >= 1, rb.ToString());
        Assert.True(rb.Counter("NAME_REJECTED") >= 3, rb.ToString());
        Assert.All(planted, p => Assert.True(File.Exists(p), p));      // nobody deleted files it does not own
        foreach (var p in planted) File.Delete(p);
        Scan();
    }

    [Fact]
    public void FR8_Process_ItemCap_Ttl_ByteQuota()
    {
        var a = NewDev("A", 0, "--max-items", "3", "--retention", "1");
        var b = NewDev("B", 0, "--max-bytes", "2500");
        var (aId, bId) = Pair(a, b);
        PeerResult r = null!;
        for (var i = 0; i < 5; i++) { Ok(a, "add", T(70 + i)); r = Ok(a, "sync"); }
        Assert.Equal(3, ItemFiles(aId).Count);
        Assert.Equal(AccountSyncMessages.StorageFullOldestRemoved, r.Str("message"));
        // B's byte quota (2 500 bytes: 2 text envelopes) is already used by A's 3 files: B cannot delete them, so it refuses
        Ok(b, "add", T(80));
        var rb = Ok(b, "sync");
        Assert.True(rb.Counter("FOLDER_FULL") >= 1, rb.ToString());
        Assert.Equal(3, ItemFiles(aId).Count);
        Assert.Empty(ItemFiles(bId));
        // TTL: A's retention is 1 day; two days later A's next run prunes its own items
        Advance(TimeSpan.FromDays(2));
        var pr = Ok(a, "sync");
        Assert.Empty(ItemFiles(aId));
        Assert.True(pr.Counter("PRUNED_EXPIRED") >= 3, pr.ToString());
        Scan();
    }

    [Theory]
    [InlineData(72)]
    [InlineData(-72)]
    public void FR9_Process_ClockSkew_PlusMinus3Days(double hours)
    {
        var a = NewDev("A");
        var b = NewDev("B", hours);
        var c = NewDev("C", -hours);
        Pair(a, b);
        Join(c, b);                                                      // approved by the skewed device
        Ok(a, "add", T(90));
        Ok(b, "add", T(91));
        Ok(c, "add", T(92));
        foreach (var d in new[] { a, b, c }) Ok(d, "sync");
        foreach (var d in new[] { a, b, c }) Ok(d, "sync", "2");
        foreach (var d in new[] { a, b, c })
            foreach (var n in new[] { 90, 91, 92 }) Assert.Equal(1, Has(d, T(n)));
        Scan();
    }

    [Fact]
    public async Task FR10_Process_KillWriterBetweenTempAndRename()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        var (aId, _) = Pair(a, b);
        Ok(a, "add", T(100));
        _now += 1_000;
        var args = new List<string> { "--private", a.Private, "--shared", Shared, "--now", _now.ToString(System.Globalization.CultureInfo.InvariantCulture), "--name", a.Name, "pause-sync" };
        using (var p = Process.Start(PeerProcess.Info(args))!)
        {
            using var cts = new CancellationTokenSource(PeerProcess.Timeout);
            var line = await p.StandardOutput.ReadLineAsync(cts.Token);   // throws on timeout: the peer never reached the pause point
            Assert.Equal("PAUSED", line);
            _pids.Add($"{p.Id}@{p.StartTime.ToUniversalTime().Ticks}");
            _runs++;
            p.Kill(entireProcessTree: true);
            p.WaitForExit();
        }
        var items = Path.Combine(Root, FolderNames.DevicesDir, aId, FolderNames.ItemsDir);
        Assert.Single(Directory.GetFiles(items, ".tmp-*"));
        Assert.Empty(Directory.GetFiles(items, "*.cfit"));
        var rb = Ok(b, "sync");
        Assert.Equal("Active", rb.Status);
        Assert.Equal(0, Has(b, T(100)));
        var ra = Ok(a, "sync");                                          // next run: cleans its own stale temp, sends the clip
        Assert.Empty(Directory.GetFiles(items, ".tmp-*"));
        Assert.True(ra.Counter("OWN_TEMP_CLEANED") >= 1, ra.ToString());
        Ok(b, "sync");
        Assert.Equal(1, Has(b, T(100)));
        Scan();
    }

    [Fact]
    public void FR11_Process_Restart_NoDuplicates_RolledBackRosterRejected()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        Pair(a, b);
        Ok(a, "add", T(110));
        Ok(a, "sync");
        for (var i = 0; i < 4; i++) Assert.True(Ok(b, "sync").Json.GetProperty("resumed").GetBoolean());
        Assert.Equal(1, Has(b, T(110)));
        Ok(b, "add", T(111));
        Ok(b, "sync");
        for (var i = 0; i < 3; i++) Ok(a, "sync");
        Assert.Equal(1, Has(a, T(111)));
        Assert.Equal(1, Has(a, T(110)));
        Ok(a, "rotate");
        var head = Ok(b, "sync").Num("headSeq");
        File.Delete(Directory.GetFiles(Path.Combine(Root, FolderNames.RosterDir), $"{head:D10}-*.cfre").Single());
        var rb = Ok(b, "status");                                        // restart: resume checks the persisted head
        Assert.Equal("PossibleTampering", rb.Status);
        Assert.Contains(rb.Log, l => l.Contains("ROSTER_ROLLBACK", StringComparison.Ordinal));
        Scan();
    }

    [Fact]
    public void FR13_Process_SensitiveAndNoCloudNeverWritten()
    {
        var a = NewDev("A");
        var b = NewDev("B");
        Pair(a, b);
        Ok(a, "add", T(120));
        Ok(a, "sync");
        var before = ItemFiles().Count;
        Ok(a, "add-locked", T(121));
        Ok(a, "add-copybuffer", T(122));
        Ok(a, "add-nocloud", T(123));
        Ok(a, "add", AccountSyncFilterTests.Samples.Card + " CF-SYNTH-TEXT-0124");
        Ok(a, "add", AccountSyncFilterTests.Samples.Pem);
        Ok(a, "sync", "2");
        Assert.Equal(before, ItemFiles().Count);
        Assert.Equal(FilterCodes.NeedsConfirmation, Ok(a, "send", AccountSyncFilterTests.Samples.Card + " CF-SYNTH-TEXT-0125").Str("result"));
        Assert.Equal(before, ItemFiles().Count);
        Ok(b, "sync");
        Assert.Equal(0, Has(b, T(121)) + Has(b, T(122)) + Has(b, T(123)));
        Scan();
    }

    [Fact]
    public void FR14_Process_CoexistsWithDmsync_Dedupe()
    {
        const string pass = "CF synthetic passphrase 0002";
        var a = NewDev("A");
        var b = NewDev("B");
        var (_, bId) = Pair(a, b);
        Ok(a, "add", T(130));
        Assert.Null(Ok(a, "dmsync", pass).Str("dmsyncError"));
        Ok(a, "sync");
        Assert.Null(Ok(b, "dmsync", pass).Str("dmsyncError"));
        Ok(b, "sync", "2");
        Assert.Equal(1, Has(b, T(130)));
        Ok(a, "add", T(131));
        Ok(a, "sync");
        Ok(b, "sync");
        Ok(a, "dmsync", pass);
        Ok(b, "dmsync", pass);
        Assert.Equal(1, Has(b, T(131)));
        Assert.Equal(1, Has(a, T(130)));
        var dm = Path.Combine(Shared, SyncFolder.DirectoryName);
        Assert.All(Directory.GetFiles(dm), f => Assert.Matches("^device-[0-9A-F-]{36}\\.dmsync$", Path.GetFileName(f)));
        Assert.Empty(Directory.GetDirectories(dm));
        Assert.Empty(ItemFiles(bId));                                     // no echo of the clip B already had
        Scan();
    }
}
