using System.Net;
using ClipFox.Core.Upload;

namespace ClipFox.Core.Tests;

public sealed class UploadServiceTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "clipfox-upload-" + Guid.NewGuid().ToString("N"));
    string HistoryPath => Path.Combine(_dir, "sub", "uploads.json");

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    sealed class OkHandler(string body) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    (ImageUploadService, OkHandler, InMemoryConsentStore) Service(UploadProviderKind kind = UploadProviderKind.Catbox, string body = "https://files.catbox.moe/x.png")
    {
        var h = new OkHandler(body);
        var store = new InMemoryConsentStore();
        var current = kind;
        var svc = new ImageUploadService(() => new UploadConfig(current) { ImgurClientId = "abc" }, store, new UploadHistory(HistoryPath), new UploadEngine(() => h));
        return (svc, h, store);
    }

    // ── Consent gate ──

    [Fact]
    public void Gate_OneShotToken()
    {
        var store = new InMemoryConsentStore();
        var gate = new UploadConsentGate(store);
        Assert.True(gate.NeedsPrompt("catbox.moe"));
        Assert.False(gate.TryConsume("catbox.moe", null));
        var t = gate.Confirm("Catbox.moe", remember: false);
        Assert.True(gate.NeedsPrompt("catbox.moe")); // not remembered
        Assert.False(gate.TryConsume("0x0.st", t)); // wrong host (and the token is now void)
        Assert.False(gate.TryConsume("catbox.moe", t));
        var t2 = gate.Confirm("catbox.moe", remember: false);
        Assert.True(gate.TryConsume("catbox.moe", t2));
        Assert.True(t2.IsUsed);
        Assert.False(gate.TryConsume("catbox.moe", t2)); // one upload per confirmation
    }

    [Fact]
    public void Gate_NewerConfirmationVoidsOlderToken()
    {
        var gate = new UploadConsentGate(new InMemoryConsentStore());
        var old = gate.Confirm("catbox.moe", false);
        var fresh = gate.Confirm("catbox.moe", false);
        Assert.False(gate.TryConsume("catbox.moe", old));
        Assert.True(gate.TryConsume("catbox.moe", fresh));
    }

    [Fact]
    public void Gate_Remember_And_Reset_And_Decline()
    {
        var store = new InMemoryConsentStore();
        var gate = new UploadConsentGate(store);
        gate.Confirm("catbox.moe", remember: true);
        Assert.False(gate.NeedsPrompt("CATBOX.MOE"));
        Assert.True(gate.TryConsume("catbox.moe", null));
        Assert.True(gate.TryConsume("catbox.moe", null)); // remembered: every upload
        gate.ResetRemembered();
        Assert.True(gate.NeedsPrompt("catbox.moe"));
        var t = gate.Confirm("catbox.moe", false);
        gate.Decline();
        Assert.False(gate.TryConsume("catbox.moe", t));
    }

    [Fact]
    public async Task Service_RefusesWithoutConsent_NothingSent()
    {
        var (svc, h, _) = Service();
        var e = await Assert.ThrowsAsync<UploadException>(() => svc.UploadAsync(ImageUploadService.TestPng, "a.png", "image/png", null));
        Assert.Equal(UploadFailureKind.ConsentRequired, e.Kind);
        Assert.Contains("catbox.moe", e.Message);
        Assert.Equal(0, h.Calls);
    }

    [Fact]
    public async Task Service_TokenForOtherHost_Refused()
    {
        var (svc, h, _) = Service();
        var t = svc.Consent.Confirm("0x0.st", false);
        await Assert.ThrowsAsync<UploadException>(() => svc.UploadAsync(ImageUploadService.TestPng, "a.png", "image/png", t));
        Assert.Equal(0, h.Calls);
    }

    [Fact]
    public async Task Service_UploadsOncePerToken_AndRecordsHistory()
    {
        var (svc, h, _) = Service();
        var t = svc.Consent.Confirm(svc.CurrentPlan().Host, false);
        var entry = await svc.UploadAsync(ImageUploadService.TestPng, "a.png", "image/png", t);
        Assert.Equal("https://files.catbox.moe/x.png", entry.Url);
        Assert.Equal("Catbox", entry.Provider);
        Assert.Equal("catbox", entry.ProviderKind);
        Assert.Equal(1, h.Calls);
        await Assert.ThrowsAsync<UploadException>(() => svc.UploadAsync(ImageUploadService.TestPng, "a.png", "image/png", t));
        Assert.Equal(1, h.Calls);
        Assert.Single(svc.History.Items);
    }

    [Fact]
    public void Service_Off_IsNotConfigured()
    {
        var svc = new ImageUploadService(() => null, new InMemoryConsentStore(), new UploadHistory(HistoryPath));
        Assert.Equal(UploadFailureKind.NotConfigured, Assert.Throws<UploadException>(() => svc.CurrentPlan()).Kind);
        Assert.Null(svc.TryCurrentPlan(out var err));
        Assert.NotNull(err);
    }

    [Fact]
    public async Task Service_ImgurDelete()
    {
        var (svc, h, _) = Service(UploadProviderKind.Imgur, "{\"data\":{\"link\":\"https://i.imgur.com/x.png\",\"deletehash\":\"Hash1\"}}");
        var t = svc.Consent.Confirm("api.imgur.com", false);
        var entry = await svc.UploadAsync(ImageUploadService.TestPng, "a.png", "image/png", t);
        Assert.Equal("Hash1", entry.DeleteToken);
        Assert.False(await svc.DeleteAsync(entry, null)); // no Client-ID
        Assert.True(await svc.DeleteAsync(entry, "abc"));
        Assert.Empty(svc.History.Items);
        Assert.False(await svc.DeleteAsync(new UploadedImage { Url = "https://files.catbox.moe/a.png", ProviderKind = "catbox" }, "abc"));
    }

    // ── History ──

    [Fact]
    public void History_Persists_Newest_First_Capped()
    {
        var h = new UploadHistory(HistoryPath, limit: 3);
        for (var i = 0; i < 5; i++) h.Add(new UploadedImage { Url = $"https://files.catbox.moe/{i}.png", Provider = "Catbox", ProviderKind = "catbox" });
        var reloaded = new UploadHistory(HistoryPath, limit: 3).Items;
        Assert.Equal(["https://files.catbox.moe/4.png", "https://files.catbox.moe/3.png", "https://files.catbox.moe/2.png"], reloaded.Select(e => e.Url));
        Assert.True(h.Remove(reloaded[0].Id));
        Assert.Equal(2, new UploadHistory(HistoryPath).Items.Count);
        h.Clear();
        Assert.Empty(new UploadHistory(HistoryPath).Items);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(HistoryPath)!, "*.tmp"));
    }

    [Fact]
    public void History_DefaultLimitIs200()
    {
        Assert.Equal(200, UploadLimits.MaxHistory);
        var h = new UploadHistory(HistoryPath);
        for (var i = 0; i < 205; i++) h.Add(new UploadedImage { Url = $"https://files.catbox.moe/{i}.png" });
        Assert.Equal(200, new UploadHistory(HistoryPath).Items.Count);
        Assert.EndsWith(Path.Combine("ClipFox", "uploads.json"), UploadHistory.DefaultPath);
    }

    [Fact]
    public void History_CorruptOrHostileFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        File.WriteAllText(HistoryPath, "{ not json");
        Assert.Empty(new UploadHistory(HistoryPath).Items);
        File.WriteAllText(HistoryPath, "[{\"url\":\"javascript:alert(1)\"},{\"url\":\"https://files.catbox.moe/ok.png\",\"deleteToken\":\"../../x\"}]");
        var items = new UploadHistory(HistoryPath).Items;
        var only = Assert.Single(items);
        Assert.Equal("https://files.catbox.moe/ok.png", only.Url);
        Assert.Null(only.DeleteToken);
    }

    [Fact]
    public void History_FileIsPrivate()
    {
        new UploadHistory(HistoryPath).Add(new UploadedImage { Url = "https://files.catbox.moe/a.png" });
        if (OperatingSystem.IsWindows())
        {
            var acl = new FileInfo(HistoryPath).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            var rules = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            foreach (System.Security.AccessControl.FileSystemAccessRule r in rules) Assert.Equal(me, r.IdentityReference);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(HistoryPath));
        }
    }
}
