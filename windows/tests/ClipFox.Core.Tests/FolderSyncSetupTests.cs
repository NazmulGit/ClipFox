using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.FolderRelay;

namespace ClipFox.Core.Tests;

/// Non-visual logic behind Settings › Sync › "Account sync (preview)" (the WPF page is compiled only, never launched).
public sealed class FolderSyncSetupTests : IDisposable
{
    private readonly string _dir = FolderTestDirs.New();

    public void Dispose() => FolderTestDirs.Delete(_dir);

    [Fact]
    public void TransportChoices_Labels_DefaultDemo_RoundTrip()
    {
        Assert.Equal(2, FolderSyncSetup.TransportChoices.Count);
        Assert.Equal("Demo (in-memory, nothing leaves this PC)", FolderSyncSetup.TransportChoices[0].Label);
        Assert.StartsWith("My own folder (", FolderSyncSetup.TransportChoices[1].Label, StringComparison.Ordinal);
        Assert.EndsWith("– ciphertext only", FolderSyncSetup.TransportChoices[1].Label, StringComparison.Ordinal);
        foreach (var provider in new[] { "Google Drive", "OneDrive", "Dropbox", "iCloud Drive", "LAN/NAS" })
            Assert.Contains(provider, FolderSyncSetup.FolderLabel, StringComparison.Ordinal);
        Assert.Equal(AccountSyncTransportKind.Demo, FolderSyncSetup.ParseTransport(null));
        Assert.Equal(AccountSyncTransportKind.Demo, FolderSyncSetup.ParseTransport("server"));
        Assert.Equal(AccountSyncTransportKind.Folder, FolderSyncSetup.ParseTransport(" Folder "));
        foreach (var k in Enum.GetValues<AccountSyncTransportKind>())
            Assert.Equal(k, FolderSyncSetup.ParseTransport(FolderSyncSetup.TransportValue(k)));
    }

    [Fact]
    public void Banner_SyncIsOffByDefault_HiddenOnlyWhenActive()
    {
        Assert.Equal(FolderSyncSetup.OffBanner, FolderSyncSetup.Banner(AccountSyncStatus.Off));
        Assert.StartsWith("Sync is OFF", FolderSyncSetup.Banner(AccountSyncStatus.Off), StringComparison.Ordinal);
        Assert.Null(FolderSyncSetup.Banner(AccountSyncStatus.Active));
        foreach (var s in Enum.GetValues<AccountSyncStatus>().Where(s => s != AccountSyncStatus.Active))
            Assert.Matches("^Sync is (OFF|STOPPED)", FolderSyncSetup.Banner(s));
        Assert.Equal(AccountSyncMode.Off, new AccountSyncSettings().Mode);   // a fresh install is Off, so the page opens with the banner
    }

    [Fact]
    public void Consent_NamesTheFolderCarrier_AndTheLimits()
    {
        var folder = FolderSyncSetup.ConsentLines(AccountSyncTransportKind.Folder, "G:\\My Drive");
        Assert.Contains("G:\\My Drive", folder[0], StringComparison.Ordinal);
        Assert.Contains("the folder you chose", folder[0], StringComparison.Ordinal);
        Assert.Contains("only encrypted files", folder[0], StringComparison.Ordinal);
        Assert.DoesNotContain(folder, l => l.Contains("server", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(folder, l => l.Contains("cannot read or forge", StringComparison.Ordinal));
        Assert.Contains(folder, l => l.Contains("cannot be recovered", StringComparison.Ordinal));
        Assert.Contains(folder, l => l.Contains("Paste or Share", StringComparison.Ordinal));
        Assert.Contains("no folder chosen yet", FolderSyncSetup.ConsentLines(AccountSyncTransportKind.Folder, " ")[0], StringComparison.Ordinal);
        Assert.Contains("nothing leaves this PC", FolderSyncSetup.ConsentLines(AccountSyncTransportKind.Demo, null)[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Suggestions_FromCloudFolders_DedupedAndLabelled()
    {
        var s = FolderSyncSetup.Suggestions([("Google Drive", "G:\\My Drive"), ("OneDrive", "D:\\OneDrive"), ("Google Drive", "g:\\my drive"), ("Box", " ")]);
        Assert.Equal(2, s.Count);
        Assert.Equal(("Google Drive — G:\\My Drive", "G:\\My Drive"), s[0]);
        Assert.Equal("D:\\OneDrive", s[1].Path);
    }

    [Fact]
    public void ValidateFolder_Codes()
    {
        var priv = Path.Combine(_dir, "appdata");
        var shared = Path.Combine(_dir, "cloud");
        Directory.CreateDirectory(priv);
        Directory.CreateDirectory(shared);
        Assert.Equal(FolderSyncSetup.FolderEmpty, FolderSyncSetup.ValidateFolder("  ", priv));
        Assert.Equal(FolderSyncSetup.FolderNotAbsolute, FolderSyncSetup.ValidateFolder("relative\\dir", priv));
        Assert.Equal(FolderSyncSetup.FolderNotFound, FolderSyncSetup.ValidateFolder(Path.Combine(_dir, "missing"), priv));
        Assert.Equal(FolderSyncSetup.FolderInsideAppData, FolderSyncSetup.ValidateFolder(priv, priv));
        Assert.Equal(FolderSyncSetup.FolderInsideAppData, FolderSyncSetup.ValidateFolder(Path.Combine(priv, "sub"), priv));
        Assert.Equal(FolderSyncSetup.FolderInsideAppData, FolderSyncSetup.ValidateFolder(_dir, priv));     // app data inside the shared folder
        Assert.Equal(FolderSyncSetup.FolderOk, FolderSyncSetup.ValidateFolder(shared, priv));
        Assert.Equal(FolderSyncSetup.FolderOk, FolderSyncSetup.ValidateFolder("\"" + shared + "\\\"", priv));
        Assert.Equal(FolderSyncSetup.FolderIsLink, FolderSyncSetup.ValidateFolder(shared, priv, isLink: _ => true));
        Assert.Equal(FolderSyncSetup.FolderOk, FolderSyncSetup.ValidateFolder("\\\\nas\\share", priv, directoryExists: _ => true, isLink: _ => false));
        Assert.Equal(FolderSyncSetup.FolderNotFound, FolderSyncSetup.ValidateFolder("\\\\nas\\share", priv, directoryExists: _ => false));
        foreach (var c in new[] { FolderSyncSetup.FolderEmpty, FolderSyncSetup.FolderNotAbsolute, FolderSyncSetup.FolderNotFound, FolderSyncSetup.FolderIsLink, FolderSyncSetup.FolderInsideAppData })
            Assert.False(string.IsNullOrEmpty(FolderSyncSetup.FolderMessage(c)));
        Assert.Equal("", FolderSyncSetup.FolderMessage(FolderSyncSetup.FolderOk));
    }

    [Fact]
    public void Caps_Clamp_AndMapToTransportOptions()
    {
        Assert.Equal(250, FolderSyncSetup.ClampSizeCapMb(0));
        Assert.Equal(100, FolderSyncSetup.ClampSizeCapMb(120));
        Assert.Equal(250, FolderSyncSetup.ClampSizeCapMb(10_000));
        Assert.Equal(25, FolderSyncSetup.ClampSizeCapMb(3));
        Assert.Equal(AccountSyncLimits.DefaultMaxItems, FolderSyncSetup.ClampItemCap(-1));
        Assert.Equal(5000, FolderSyncSetup.ClampItemCap(99_999));
        Assert.Equal(500, FolderSyncSetup.ClampItemCap(7));
        var o = FolderSyncSetup.Options(50, 1000, _dir);
        Assert.Equal(50L << 20, o.MaxAccountBytes);
        Assert.Equal(1000, o.MaxItems);
        Assert.Equal(_dir, o.PrivateStateDirectory);
        Assert.True(FolderSyncSetup.Options(int.MaxValue, int.MaxValue, _dir).MaxAccountBytes <= AccountSyncLimits.DefaultAccountBytes);
    }

    [Fact]
    public void StatusLine_CodesAndCountsOnly()
    {
        var line = FolderSyncSetup.StatusLine(AccountSyncStatus.Active, "STORAGE_FULL_OLDEST_REMOVED", 3, 4, 1,
            new Dictionary<string, int> { ["ROSTER_FORK"] = 0, ["ITEM_NOT_READY"] = 2, ["FILE_TOO_LARGE"] = 1 });
        Assert.Equal("On · last message: STORAGE_FULL_OLDEST_REMOVED · sent 3, received 4, dropped 1 · folder: FILE_TOO_LARGE=1, ITEM_NOT_READY=2", line);
        Assert.Equal("Off · sent 0, received 0, dropped 0", FolderSyncSetup.StatusLine(AccountSyncStatus.Off, null, 0, 0, 0, null));
        foreach (var s in Enum.GetValues<AccountSyncStatus>()) Assert.False(string.IsNullOrEmpty(FolderSyncSetup.StatusText(s)));
    }

    [Fact]
    public void DeviceRows_RevokeOnlyOtherActiveDevices_WhenActive()
    {
        var t = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var devices = new[]
        {
            new DeviceInfo("A", "CF-DEVNAME-A", "windows", t, "A", true, true, false),
            new DeviceInfo("B", "CF-DEVNAME-B", "windows", t, "A", true, false, false),
            new DeviceInfo("C", "CF-DEVNAME-C", "macos", t, "A", false, false, true),
        };
        var rows = FolderSyncSetup.DeviceRows(devices, AccountSyncStatus.Active);
        Assert.Equal([false, true, false], rows.Select(r => r.CanRevoke));
        Assert.EndsWith("(this device)", rows[0].Title, StringComparison.Ordinal);
        Assert.Contains("removed", rows[2].Description, StringComparison.Ordinal);
        Assert.Contains("via recovery key", rows[2].Description, StringComparison.Ordinal);
        Assert.All(FolderSyncSetup.DeviceRows(devices, AccountSyncStatus.PossibleTampering), r => Assert.False(r.CanRevoke));
    }

    [Fact]
    public void PendingRows_ApproveDenyOnlyWhenActive_ApproveNeedsTypedSafetyCode()
    {
        var t = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var pending = new[] { new PendingJoin("B", "CF-DEVNAME-B", "windows", "1234 5678 9012 3456 7890 1234", t) };
        var active = FolderSyncSetup.PendingRows(pending, AccountSyncStatus.Active, t.AddMinutes(5), expiryByTransport: true).Single();
        Assert.True(active.CanApprove && active.CanDeny);
        Assert.Contains("1234 5678 9012 3456 7890 1234", active.Description, StringComparison.Ordinal);
        Assert.Contains("first saw it", active.Description, StringComparison.Ordinal);
        Assert.Contains("10 min", FolderSyncSetup.PendingRows(pending, AccountSyncStatus.Active, t.AddMinutes(5), false).Single().Description, StringComparison.Ordinal);
        var stopped = FolderSyncSetup.PendingRows(pending, AccountSyncStatus.PossibleTampering, t, true).Single();
        Assert.False(stopped.CanApprove || stopped.CanDeny);
        Assert.True(FolderSyncSetup.LooksLikeSafetyCode("1234 5678 9012 3456 7890 1234"));
        Assert.True(FolderSyncSetup.LooksLikeSafetyCode("123456789012345678901234"));
        Assert.False(FolderSyncSetup.LooksLikeSafetyCode("1234 5678"));
        Assert.False(FolderSyncSetup.LooksLikeSafetyCode("1234 5678 9012 3456 7890 123a"));
        Assert.False(FolderSyncSetup.LooksLikeSafetyCode(null));
    }

    [Fact]
    public void HardExclusions_Listed()
    {
        Assert.Contains(FolderSyncSetup.HardExclusions, e => e.Contains("Locked notes", StringComparison.Ordinal));
        Assert.Contains(FolderSyncSetup.HardExclusions, e => e.Contains("CanUploadToCloudClipboard", StringComparison.Ordinal));
        Assert.Contains(FolderSyncSetup.HardExclusions, e => e.Contains("Copy buffers", StringComparison.Ordinal));
    }

    [Fact]
    public void DeviceIdentity_Stable_Private_RefusesSharedFolder()
    {
        var priv = Path.Combine(_dir, "priv");
        var root = Path.Combine(_dir, "shared", FolderNames.DirectoryName);
        var a = FolderSyncSetup.LoadOrCreateDevice(priv, "CF-DEVNAME-A", root);
        Assert.Matches("^[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}$", a.DeviceId);
        Assert.Equal(a, FolderSyncSetup.LoadOrCreateDevice(priv, "other", root));
        File.WriteAllText(Path.Combine(priv, FolderSyncSetup.DeviceFileName), "{\"DeviceId\":\"not-a-guid\"}");
        Assert.NotEqual(a.DeviceId, FolderSyncSetup.LoadOrCreateDevice(priv, "CF-DEVNAME-A", root).DeviceId);
        Assert.Throws<InvalidOperationException>(() => FolderSyncSetup.LoadOrCreateDevice(Path.Combine(root, "x"), "n", root));
        Assert.False(Directory.Exists(root));
        Assert.Empty(Directory.GetFiles(priv, "*.tmp-*"));
    }
}
