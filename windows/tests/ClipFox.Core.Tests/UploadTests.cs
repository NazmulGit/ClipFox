using System.Text;
using ClipFox.Core.Upload;

namespace ClipFox.Core.Tests;

public class UploadTests
{
    // ── URL rules ──

    [Theory]
    [InlineData("https://example.com/upload", true)]
    [InlineData("  https://example.com/upload  ", true)]
    [InlineData("https://example.com:8443/u?x=1", true)]
    [InlineData("http://127.0.0.1:8080/u", true)]
    [InlineData("http://localhost/u", true)]
    [InlineData("http://[::1]:9000/u", true)]
    [InlineData("http://example.com/upload", false)]
    [InlineData("ftp://example.com/upload", false)]
    [InlineData("file:///C:/x.png", false)]
    [InlineData("https://user:pass@example.com/", false)]
    [InlineData("https://user@example.com/", false)]
    [InlineData("https://example.com/up#frag", false)]
    [InlineData("https://exa mple.com/", false)]
    [InlineData("https://example.com/\r\nX: y", false)]
    [InlineData("https://example.com\\@evil.com/", false)]
    [InlineData("https://", false)]
    [InlineData("example.com/upload", false)]
    [InlineData("", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("https://exämple.com/", false)]
    public void ValidateEndpoint(string url, bool ok) => Assert.Equal(ok, UploadUrlRules.ValidateEndpoint(url) is not null);

    [Fact]
    public void ValidateEndpoint_Length()
    {
        Assert.NotNull(UploadUrlRules.ValidateEndpoint("https://e.com/" + new string('a', 2048 - 14)));
        Assert.Null(UploadUrlRules.ValidateEndpoint("https://e.com/" + new string('a', 2048)));
    }

    [Theory]
    [InlineData("https://files.catbox.moe/abc.png", true)]
    [InlineData("http://files.catbox.moe/abc.png", false)]
    [InlineData("http://127.0.0.1/abc.png", false)]
    [InlineData("https://u:p@files.catbox.moe/abc.png", false)]
    [InlineData("data:image/png;base64,AAAA", false)]
    [InlineData("https://files.catbox.moe/a b.png", false)]
    [InlineData("<html>", false)]
    public void ValidateLink(string link, bool ok) => Assert.Equal(ok, UploadUrlRules.ValidateLink(link) is not null);

    [Theory]
    [InlineData(UploadProviderKind.Catbox, "https://files.catbox.moe/x.png", true)]
    [InlineData(UploadProviderKind.Catbox, "https://FILES.CATBOX.MOE/x.png", true)]
    [InlineData(UploadProviderKind.Catbox, "https://evil.example/x.png", false)]
    [InlineData(UploadProviderKind.Catbox, "https://files.catbox.moe.evil.example/x.png", false)]
    [InlineData(UploadProviderKind.Catbox, "https://files.catbox.moe:8443/x.png", false)]
    [InlineData(UploadProviderKind.Catbox, "https://litter.catbox.moe/x.png", false)]
    [InlineData(UploadProviderKind.Litterbox, "https://litter.catbox.moe/x.png", true)]
    [InlineData(UploadProviderKind.Litterbox, "https://files.catbox.moe/x.png", false)]
    [InlineData(UploadProviderKind.ZeroX0, "https://0x0.st/abc.png", true)]
    [InlineData(UploadProviderKind.ZeroX0, "https://x0x.st/abc.png", false)]
    [InlineData(UploadProviderKind.Imgur, "https://i.imgur.com/abc.png", true)]
    [InlineData(UploadProviderKind.Imgur, "https://imgur.com/abc", true)]
    [InlineData(UploadProviderKind.Imgur, "https://imgur.com.evil/abc", false)]
    [InlineData(UploadProviderKind.Custom, "https://anything.example/abc", true)]
    public void ProviderHostCheck(UploadProviderKind kind, string link, bool ok) =>
        Assert.Equal(ok, UploadUrlRules.ValidateLink(link, UploadProviders.AllowedLinkHosts(kind)) is not null);

    // ── Redirect policy ──

    static Uri U(string s) => new(s);

    [Fact]
    public void Redirects()
    {
        var from = U("https://up.example/api");
        Assert.Equal(RedirectPolicy.Decision.Follow, RedirectPolicy.Decide(from, U("https://up.example/other"), "POST"));
        Assert.Equal(RedirectPolicy.Decision.FollowStrippingCredentials, RedirectPolicy.Decide(from, U("https://cdn.example/x"), "GET"));
        Assert.Equal(RedirectPolicy.Decision.Refuse, RedirectPolicy.Decide(from, U("https://cdn.example/x"), "POST")); // 307/308 cross-host
        Assert.Equal(RedirectPolicy.Decision.Refuse, RedirectPolicy.Decide(from, U("http://up.example/x"), "GET"));
        Assert.Equal(RedirectPolicy.Decision.Refuse, RedirectPolicy.Decide(from, U("https://a:b@up.example/x"), "GET"));
        Assert.Equal(RedirectPolicy.Decision.Refuse, RedirectPolicy.Decide(from, U("file:///etc/passwd"), "GET"));
        Assert.Equal(RedirectPolicy.Decision.Refuse, RedirectPolicy.Decide(from, null, "GET"));
        Assert.Equal(RedirectPolicy.Decision.Refuse, RedirectPolicy.Decide(from, U("http://127.0.0.1/x"), "GET")); // https → http never
        Assert.Equal(RedirectPolicy.Decision.FollowStrippingCredentials, RedirectPolicy.Decide(from, U("https://up.example:444/x"), "GET")); // other port = other origin
        // loopback http → loopback http (tests only)
        Assert.Equal(RedirectPolicy.Decision.Follow, RedirectPolicy.Decide(U("http://127.0.0.1:5000/a"), U("http://127.0.0.1:5000/b"), "POST"));
        Assert.Equal(RedirectPolicy.Decision.Refuse, RedirectPolicy.Decide(U("http://127.0.0.1:5000/a"), U("http://evil.example/b"), "GET"));
    }

    [Theory]
    [InlineData(301, "POST", "GET")]
    [InlineData(302, "POST", "GET")]
    [InlineData(303, "POST", "GET")]
    [InlineData(307, "POST", "POST")]
    [InlineData(308, "POST", "POST")]
    [InlineData(303, "HEAD", "HEAD")]
    [InlineData(302, "DELETE", "DELETE")]
    public void NextMethod(int status, string method, string expected) => Assert.Equal(expected, RedirectPolicy.NextMethod(status, method));

    // ── Multipart ──

    [Fact]
    public void Multipart_Structure()
    {
        var data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 1, 2 };
        var body = MultipartForm.Build("ClipFox-0123456789abcdef", [new("reqtype", "fileupload"), new("time", "24h")], "fileToUpload",
            "../../My Shot?.png", "image/png", data);
        Assert.NotNull(body);
        var text = Encoding.Latin1.GetString(body!);
        var expected =
            "--ClipFox-0123456789abcdef\r\nContent-Disposition: form-data; name=\"reqtype\"\r\n\r\nfileupload\r\n" +
            "--ClipFox-0123456789abcdef\r\nContent-Disposition: form-data; name=\"time\"\r\n\r\n24h\r\n" +
            "--ClipFox-0123456789abcdef\r\nContent-Disposition: form-data; name=\"fileToUpload\"; filename=\"My_Shot_.png\"\r\n" +
            "Content-Type: image/png\r\n\r\n" + Encoding.Latin1.GetString(data) + "\r\n--ClipFox-0123456789abcdef--\r\n";
        Assert.Equal(expected, text);
    }

    [Theory]
    [InlineData("bad\"name")]
    [InlineData("bad\r\nX-Injected: 1")]
    [InlineData("")]
    [InlineData("na me")]
    public void Multipart_RejectsUnsafeFieldNames(string field)
    {
        Assert.Null(MultipartForm.Build("ClipFox-0123456789abcdef", [], field, "a.png", "image/png", [1]));
        Assert.Null(MultipartForm.Build("ClipFox-0123456789abcdef", [new(field, "v")], "file", "a.png", "image/png", [1]));
    }

    [Fact]
    public void Multipart_RejectsBadValuesTypesAndBoundary()
    {
        Assert.Null(MultipartForm.Build("ClipFox-0123456789abcdef", [new("k", "a\r\nb")], "file", "a.png", "image/png", [1]));
        Assert.Null(MultipartForm.Build("ClipFox-0123456789abcdef", [], "file", "a.gif", "image/gif", [1]));
        Assert.Null(MultipartForm.Build("short", [], "file", "a.png", "image/png", [1]));
        Assert.Null(MultipartForm.Build("bad boundary with spaces", [], "file", "a.png", "image/png", [1]));
        Assert.Matches("^ClipFox-[0-9a-f]{32}$", MultipartForm.RandomBoundary());
        Assert.NotEqual(MultipartForm.RandomBoundary(), MultipartForm.RandomBoundary());
    }

    [Theory]
    [InlineData("shot.png", "image/png", "shot.png")]
    [InlineData("shot.png", "image/jpeg", "shot.jpg")]
    [InlineData("C:\\Users\\me\\Pictures\\a b.bmp", "image/bmp", "a_b.bmp")]
    [InlineData("../../etc/passwd", "image/png", "passwd.png")]
    [InlineData(".hidden", "image/png", "hidden.png")]
    [InlineData("...", "image/png", "screenshot.png")]
    [InlineData("", "image/png", "screenshot.png")]
    [InlineData("名前.png", "image/png", "screenshot.png")]
    [InlineData("a\"; name=\"x.png", "image/png", "a___name__x.png")]
    public void SanitizeFilename(string input, string mime, string expected) => Assert.Equal(expected, MultipartForm.SanitizeFilename(input, mime));

    [Fact]
    public void SanitizeFilename_Length() => Assert.Equal(new string('a', 48) + ".png", MultipartForm.SanitizeFilename(new string('a', 100) + ".png", "image/png"));

    // ── Response parsing ──

    [Theory]
    [InlineData("{\"data\":{\"link\":\"https://i.imgur.com/a.png\"}}", "data.link", "https://i.imgur.com/a.png")]
    [InlineData("{\"data\":[{\"link\":\"x\"},{\"link\":\"y\"}]}", "data.1.link", "y")]
    [InlineData("{\"data\":{\"link\":5}}", "data.link", null)]
    [InlineData("{\"data\":{}}", "data.link", null)]
    [InlineData("not json", "data.link", null)]
    [InlineData("{\"a\":\"b\"}", "a..b", null)]
    [InlineData("\"https://x.example\"", "a", null)]
    public void JsonKeyPath(string json, string path, string? expected) => Assert.Equal(expected, UploadResponse.StringInJson(Encoding.UTF8.GetBytes(json), path));

    [Fact]
    public void JsonKeyPath_DepthAndSize()
    {
        Assert.Null(UploadResponse.StringInJson("{}"u8, string.Join('.', Enumerable.Repeat("a", 17))));
        var big = Encoding.UTF8.GetBytes("{\"a\":\"" + new string('x', UploadLimits.MaxResponseBytes) + "\"}");
        Assert.Null(UploadResponse.StringInJson(big, "a"));
    }

    [Fact]
    public void FirstLine()
    {
        Assert.Equal("https://files.catbox.moe/x.png", UploadResponse.FirstLine("\n\n  https://files.catbox.moe/x.png  \r\nmore"u8));
        Assert.Null(UploadResponse.FirstLine("   \n \r\n"u8));
        Assert.Null(UploadResponse.FirstLine(new byte[] { 0xFF, 0xFE, 0x00 }));
    }

    // ── Planner ──

    [Fact]
    public void Plan_Catbox_IsDefaultAndExact()
    {
        Assert.Equal(UploadProviderKind.Catbox, UploadProviders.Default);
        Assert.Equal(UploadProviderKind.Catbox, UploadProviders.Parse(null));
        Assert.Equal(UploadProviderKind.Catbox, UploadProviders.Parse("nonsense"));
        Assert.Null(UploadProviders.Parse("off"));
        var p = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox) { UserAgent = "ClipFox/2.0.0" });
        Assert.Equal("https://catbox.moe/user/api.php", p.Url.AbsoluteUri);
        Assert.Equal("fileToUpload", p.FieldName);
        Assert.Equal([new("reqtype", "fileupload")], p.ExtraFields);
        Assert.Equal("ClipFox/2.0.0", p.Headers["User-Agent"]);
        Assert.Equal(UploadResponseFormat.PlainText, p.Format);
        Assert.Equal("catbox.moe", p.Host);
        Assert.Equal("catbox.moe", p.OperatorName);
        Assert.Contains("Free, no account", UploadProviders.Title(UploadProviderKind.Catbox));
    }

    [Theory]
    [InlineData("1h", "1h")]
    [InlineData("12H", "12h")]
    [InlineData("72h", "72h")]
    [InlineData("1w", "24h")]
    [InlineData("", "24h")]
    public void Plan_Litterbox(string time, string expected)
    {
        var p = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Litterbox) { LitterboxTime = time });
        Assert.Equal("https://litterbox.catbox.moe/resources/internals/api.php", p.Url.AbsoluteUri);
        Assert.Equal([new("reqtype", "fileupload"), new("time", expected)], p.ExtraFields);
        Assert.Equal("fileToUpload", p.FieldName);
    }

    [Fact]
    public void Plan_ZeroX0()
    {
        var p = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.ZeroX0) { ZeroExpiresHours = 99999, ZeroSecret = true });
        Assert.Equal("https://0x0.st/", p.Url.AbsoluteUri);
        Assert.Equal([new("expires", "8760"), new("secret", "")], p.ExtraFields);
        Assert.Empty(UploadPlanner.Plan(new UploadConfig(UploadProviderKind.ZeroX0)).ExtraFields);
    }

    [Fact]
    public void Plan_Imgur()
    {
        Assert.Equal(UploadFailureKind.NotConfigured, Assert.Throws<UploadException>(() => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Imgur))).Kind);
        Assert.Equal(UploadFailureKind.InvalidConfiguration,
            Assert.Throws<UploadException>(() => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Imgur) { ImgurClientId = "abc\r\nX: y" })).Kind);
        var p = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Imgur) { ImgurClientId = " abc123 " });
        Assert.Equal("Client-ID abc123", p.Headers["Authorization"]);
        Assert.Equal(["Authorization"], p.SecretHeaderNames);
        Assert.Equal("image", p.FieldName);
        Assert.Equal(UploadResponseFormat.Json, p.Format);
        Assert.Equal("data.link", p.LinkPath);
        Assert.Equal("data.deletehash", p.DeletePath);
        var outcome = UploadPlanner.Parse("{\"data\":{\"link\":\"https://i.imgur.com/x.png\",\"deletehash\":\"DeL123\"}}"u8, p);
        Assert.Equal(new UploadOutcome(new Uri("https://i.imgur.com/x.png"), "DeL123"), outcome);
        var badToken = UploadPlanner.Parse("{\"data\":{\"link\":\"https://i.imgur.com/x.png\",\"deletehash\":\"../x\"}}"u8, p);
        Assert.Null(badToken!.DeleteToken);
        Assert.Equal("https://api.imgur.com/3/image/DeL123", UploadPlanner.ImgurDeleteUrl("DeL123")!.AbsoluteUri);
        Assert.Null(UploadPlanner.ImgurDeleteUrl("../../x"));
    }

    [Fact]
    public void Plan_Custom()
    {
        Assert.Equal(UploadFailureKind.NotConfigured, Assert.Throws<UploadException>(() => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Custom))).Kind);
        Assert.Equal(UploadFailureKind.InvalidEndpoint,
            Assert.Throws<UploadException>(() => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Custom) { Endpoint = "http://example.com" })).Kind);
        Assert.Equal(UploadFailureKind.InvalidConfiguration,
            Assert.Throws<UploadException>(() => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Custom) { Endpoint = "https://x.example", FieldName = "a b" })).Kind);
        foreach (var bad in new[] { "Host", "Content-Length", "Cookie", "User-Agent", "Transfer-Encoding", "X Bad", "X:Bad", "" })
        {
            if (bad.Length == 0) continue;
            Assert.Throws<UploadException>(() => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Custom)
                { Endpoint = "https://x.example", HeaderName = bad, HeaderValue = "v" }));
        }
        Assert.Throws<UploadException>(() => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Custom)
            { Endpoint = "https://x.example", HeaderName = "X-Token", HeaderValue = "a\r\nInjected: 1" }));
        Assert.Throws<UploadException>(() => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Custom)
            { Endpoint = "https://x.example", HeaderName = "X-Token", HeaderValue = new string('a', 5000) }));

        var p = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Custom)
            { Endpoint = "https://up.example/api", FieldName = "img", ResponseKeyPath = "data.url", HeaderName = "X-Token", HeaderValue = "s3cret" });
        Assert.Equal("s3cret", p.Headers["X-Token"]);
        Assert.Equal(["X-Token"], p.SecretHeaderNames);
        Assert.Equal("img", p.FieldName);
        Assert.Equal(UploadResponseFormat.Json, p.Format);
        Assert.Equal("Custom (up.example)", p.DisplayName);
        Assert.Equal("up.example", p.OperatorName);
        // Custom accepts any https host.
        Assert.NotNull(UploadPlanner.Parse("{\"data\":{\"url\":\"https://cdn.other.example/a.png\"}}"u8, p));
        Assert.Null(UploadPlanner.Parse("{\"data\":{\"url\":\"http://cdn.other.example/a.png\"}}"u8, p));
    }

    [Fact]
    public void Parse_EnforcesProviderHost()
    {
        var p = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        Assert.NotNull(UploadPlanner.Parse("https://files.catbox.moe/abc.png\n"u8, p));
        Assert.Null(UploadPlanner.Parse("https://evil.example/abc.png"u8, p));
        Assert.Null(UploadPlanner.Parse("<html>error</html>"u8, p));
    }

    [Fact]
    public void UserAgent()
    {
        Assert.StartsWith("ClipFox/", UploadPlanner.DefaultUserAgent);
        Assert.Equal("ClipFox/2.0X", UploadPlanner.SanitizedUserAgent("ClipFox/2.0\r\nX"));
        Assert.Equal("ClipFox", UploadPlanner.SanitizedUserAgent("\u0001"));
    }

    [Fact]
    public void ConsentText_NamesHostAndAffiliation()
    {
        var p = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Litterbox));
        var t = ImageUploadService.ConsentText(p, "1h");
        Assert.Contains("Uploading sends this image to litterbox.catbox.moe. Anyone with the link can view it.", t);
        Assert.Contains("ClipFox is not affiliated with catbox.moe.", t);
        Assert.Contains("1 hour", t);
    }

    [Fact]
    public void NoLightshotServer()
    {
        foreach (var k in UploadProviders.All)
        {
            var c = new UploadConfig(k) { ImgurClientId = "abc", Endpoint = "https://x.example" };
            var host = UploadPlanner.Plan(c).Host;
            Assert.DoesNotContain("prnt", host);
            Assert.DoesNotContain("prntscr", host);
            Assert.DoesNotContain("lightshot", host);
        }
    }

    // ── File names ──

    [Fact]
    public void FileNameTemplate()
    {
        var d = new DateTime(2026, 11, 24, 16, 5, 9, 123);
        Assert.Equal("Screenshot 2026-11-24 at 16.05.09", ScreenshotFileName.Format(null, d));
        Assert.Equal("Shot 26 Nov Tuesday 04 PM 123", ScreenshotFileName.Format("'Shot' yy MMM EEEE hh a SSS", d));
        Assert.Equal("it's 2026", ScreenshotFileName.Format("'it''s' yyyy", d));
        Assert.Equal("a-b-c-d-e", ScreenshotFileName.Format("'a/b\\c:d|e'", d));
        Assert.Equal("Screenshot", ScreenshotFileName.Sanitize("..."));
        Assert.Equal("_CON", ScreenshotFileName.Sanitize("CON"));
        Assert.Equal("_nul.txt", ScreenshotFileName.Sanitize("nul.txt"));
        Assert.Equal("name", ScreenshotFileName.Sanitize("~.name. . "));
        Assert.Equal(180, ScreenshotFileName.Sanitize(new string('x', 400)).Length);
    }

    [Fact]
    public void UniquePath_NeverOverwrites()
    {
        var existing = new HashSet<string> { Path.Combine("d", "S.png"), Path.Combine("d", "S 2.png") };
        Assert.Equal(Path.Combine("d", "S 3.png"), ScreenshotFileName.UniquePath("d", "S", "png", existing.Contains));
        Assert.Equal(Path.Combine("d", "T.jpg"), ScreenshotFileName.UniquePath("d", "T", ".jpg", existing.Contains));
    }

    [Fact]
    public void FormatsAndClamps()
    {
        Assert.Equal("jpg", ScreenshotFormats.Sanitize("JPEG"));
        Assert.Equal("png", ScreenshotFormats.Sanitize("gif"));
        Assert.Equal("image/bmp", ScreenshotFormats.MimeType("bmp"));
        Assert.Equal(0.6, ScreenshotFormats.ClampJpegQuality(0.1));
        Assert.Equal(0.9, ScreenshotFormats.ClampJpegQuality(double.NaN));
        Assert.Equal(0, ScreenshotFormats.SanitizeDelay(7));
        Assert.Equal(5, ScreenshotFormats.SanitizeDelay(5));
        Assert.Equal("editor", ScreenshotActions.Sanitize("bogus", "editor"));
        Assert.Equal("upload", ScreenshotActions.Sanitize("UPLOAD", "copy"));
    }
}
