using System.Net;
using System.Text;
using ClipFox.Core.Upload;

namespace ClipFox.Core.Tests;

/// <summary>Engine behaviour with a fake HttpMessageHandler: never touches the network.</summary>
public class UploadEngineTests
{
    sealed record Seen(string Method, Uri Url, Dictionary<string, string> Headers, byte[]? Body, string? ContentType);

    sealed class FakeHandler(Func<Seen, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            byte[]? body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
            var seen = new Seen(request.Method.Method, request.RequestUri!, headers, body, request.Content?.Headers.ContentType?.ToString());
            Requests.Add(seen);
            return respond(seen, Requests.Count - 1);
        }
    }

    static HttpResponseMessage Text(string s, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(s) };

    static HttpResponseMessage Redirect(int code, string location)
    {
        var r = new HttpResponseMessage((HttpStatusCode)code);
        r.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return r;
    }

    static readonly byte[] Png = ImageUploadService.TestPng;

    static (UploadEngine, FakeHandler) Engine(Func<Seen, int, HttpResponseMessage> respond)
    {
        var h = new FakeHandler(respond);
        return (new UploadEngine(() => h), h);
    }

    [Fact]
    public async Task Catbox_SendsExactMultipartAndParsesLink()
    {
        var (engine, h) = Engine((_, _) => Text("https://files.catbox.moe/abc123.png\n"));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox) { UserAgent = "ClipFox/2.0.0" });
        var progress = new List<double>();
        var outcome = await engine.UploadAsync(plan, Png, "Shot 1.png", "image/png", new SyncProgress(progress.Add));

        Assert.Equal("https://files.catbox.moe/abc123.png", outcome.Link.AbsoluteUri);
        var req = Assert.Single(h.Requests);
        Assert.Equal("POST", req.Method);
        Assert.Equal("https://catbox.moe/user/api.php", req.Url.AbsoluteUri);
        Assert.Equal("ClipFox/2.0.0", req.Headers["User-Agent"]);
        Assert.False(req.Headers.ContainsKey("Cookie"));
        Assert.StartsWith("multipart/form-data; boundary=", req.ContentType);
        var boundary = req.ContentType!["multipart/form-data; boundary=".Length..].Trim('"');
        var text = Encoding.Latin1.GetString(req.Body!);
        Assert.StartsWith($"--{boundary}\r\nContent-Disposition: form-data; name=\"reqtype\"\r\n\r\nfileupload\r\n", text);
        Assert.Contains($"--{boundary}\r\nContent-Disposition: form-data; name=\"fileToUpload\"; filename=\"Shot_1.png\"\r\nContent-Type: image/png\r\n\r\n", text);
        Assert.EndsWith($"\r\n--{boundary}--\r\n", text);
        Assert.Contains(Encoding.Latin1.GetString(Png), text);
        Assert.Equal(1.0, progress.Last());
    }

    sealed class SyncProgress(Action<double> a) : IProgress<double> { public void Report(double v) => a(v); }

    [Fact]
    public async Task WrongHostInResponse_IsBadResponse()
    {
        var (engine, _) = Engine((_, _) => Text("https://evil.example/abc.png"));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        var e = await Assert.ThrowsAsync<UploadException>(() => engine.UploadAsync(plan, Png, "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.BadResponse, e.Kind);
    }

    [Fact]
    public async Task ServerError()
    {
        var (engine, _) = Engine((_, _) => Text("nope", HttpStatusCode.InternalServerError));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.ZeroX0));
        var e = await Assert.ThrowsAsync<UploadException>(() => engine.UploadAsync(plan, Png, "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.Server, e.Kind);
        Assert.Equal(500, e.StatusCode);
    }

    [Fact]
    public async Task ResponseCap_ByContentLengthAndByStream()
    {
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        var (e1, _) = Engine((_, _) => Text(new string('a', UploadLimits.MaxResponseBytes + 1)));
        Assert.Equal(UploadFailureKind.BadResponse, (await Assert.ThrowsAsync<UploadException>(() => e1.UploadAsync(plan, Png, "a.png", "image/png"))).Kind);

        // No Content-Length: a streamed body that grows past the cap.
        var (e2, _) = Engine((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new EndlessStream()) });
        Assert.Equal(UploadFailureKind.BadResponse, (await Assert.ThrowsAsync<UploadException>(() => e2.UploadAsync(plan, Png, "a.png", "image/png"))).Kind);
    }

    sealed class EndlessStream : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) { Array.Fill(buffer, (byte)'a', offset, count); return count; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    [Fact]
    public async Task RequestCap_NothingSent()
    {
        var (engine, h) = Engine((_, _) => Text("https://files.catbox.moe/a.png"));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        var e = await Assert.ThrowsAsync<UploadException>(() => engine.UploadAsync(plan, new byte[UploadLimits.MaxRequestBytes + 1], "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.TooLarge, e.Kind);
        Assert.Equal(UploadFailureKind.UnsupportedType,
            (await Assert.ThrowsAsync<UploadException>(() => engine.UploadAsync(plan, Png, "a.gif", "image/gif"))).Kind);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task Redirect_CrossHost307_Refused_NoBodyResent()
    {
        var (engine, h) = Engine((_, i) => i == 0 ? Redirect(307, "https://evil.example/steal") : Text("https://files.catbox.moe/a.png"));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        var e = await Assert.ThrowsAsync<UploadException>(() => engine.UploadAsync(plan, Png, "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.BadResponse, e.Kind);
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task Redirect_SameHost307_ResendsBodyWithHeaders()
    {
        var (engine, h) = Engine((_, i) => i == 0 ? Redirect(308, "/v2/image") : Text("{\"data\":{\"link\":\"https://i.imgur.com/z.png\"}}"));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Imgur) { ImgurClientId = "abc" });
        var outcome = await engine.UploadAsync(plan, Png, "a.png", "image/png");
        Assert.Equal("https://i.imgur.com/z.png", outcome.Link.AbsoluteUri);
        Assert.Equal(2, h.Requests.Count);
        Assert.Equal("https://api.imgur.com/v2/image", h.Requests[1].Url.AbsoluteUri);
        Assert.Equal("POST", h.Requests[1].Method);
        Assert.Equal("Client-ID abc", h.Requests[1].Headers["Authorization"]);
        Assert.Equal(h.Requests[0].Body, h.Requests[1].Body);
    }

    [Fact]
    public async Task Redirect_CrossHost303_FollowedAsGetWithoutCredentials()
    {
        var (engine, h) = Engine((_, i) => i == 0 ? Redirect(303, "https://cdn.example/result") : Text("{\"data\":{\"link\":\"https://i.imgur.com/q.png\"}}"));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Imgur) { ImgurClientId = "abc" });
        await engine.UploadAsync(plan, Png, "a.png", "image/png");
        Assert.Equal(2, h.Requests.Count);
        Assert.Equal("GET", h.Requests[1].Method);
        Assert.Null(h.Requests[1].Body);
        Assert.False(h.Requests[1].Headers.ContainsKey("Authorization"));
        Assert.True(h.Requests[1].Headers.ContainsKey("User-Agent"));
    }

    [Theory]
    [InlineData("http://catbox.moe/plain")]
    [InlineData("https://user:pw@catbox.moe/x")]
    [InlineData("file:///C:/Windows/win.ini")]
    public async Task Redirect_Unsafe_Refused(string location)
    {
        var (engine, h) = Engine((_, i) => i == 0 ? Redirect(302, location) : Text("https://files.catbox.moe/a.png"));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        var e = await Assert.ThrowsAsync<UploadException>(() => engine.UploadAsync(plan, Png, "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.BadResponse, e.Kind);
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task Redirect_Loop_Stops()
    {
        var (engine, h) = Engine((_, i) => Redirect(302, $"https://catbox.moe/hop{i}"));
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        await Assert.ThrowsAsync<UploadException>(() => engine.UploadAsync(plan, Png, "a.png", "image/png"));
        Assert.Equal(UploadLimits.MaxRedirects + 1, h.Requests.Count);
    }

    [Fact]
    public async Task Cancellation()
    {
        var gate = new TaskCompletionSource();
        var h = new BlockingHandler();
        var engine = new UploadEngine(() => h);
        using var cts = new CancellationTokenSource();
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        var task = engine.UploadAsync(plan, Png, "a.png", "image/png", null, cts.Token);
        cts.Cancel();
        Assert.Equal(UploadFailureKind.Cancelled, (await Assert.ThrowsAsync<UploadException>(() => task)).Kind);
    }

    [Fact]
    public async Task IdleTimeout_IsNetworkError()
    {
        var h = new BlockingHandler();
        var engine = new UploadEngine(() => h) { IdleTimeout = TimeSpan.FromMilliseconds(200) };
        var plan = UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Catbox));
        var e = await Assert.ThrowsAsync<UploadException>(() => engine.UploadAsync(plan, Png, "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.Network, e.Kind);
    }

    sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task Delete_SendsDelete()
    {
        var (engine, h) = Engine((_, _) => Text("{\"success\":true}"));
        var ok = await engine.DeleteAsync(UploadPlanner.ImgurDeleteUrl("abc")!, new Dictionary<string, string> { ["Authorization"] = "Client-ID x", ["User-Agent"] = "ClipFox/2" });
        Assert.True(ok);
        Assert.Equal("DELETE", h.Requests[0].Method);
        var (engine2, _) = Engine((_, _) => Text("no", HttpStatusCode.Forbidden));
        Assert.False(await engine2.DeleteAsync(UploadPlanner.ImgurDeleteUrl("abc")!, new Dictionary<string, string>()));
        Assert.False(await engine2.DeleteAsync(new Uri("http://example.com/x"), new Dictionary<string, string>()));
    }

    [Fact]
    public void DefaultHandler_PolicyFlags()
    {
        using var h = UploadEngine.CreateDefaultHandler();
        Assert.False(h.AllowAutoRedirect);
        Assert.False(h.UseCookies);
        Assert.Equal(DecompressionMethods.None, h.AutomaticDecompression);
        Assert.Equal(TimeSpan.FromSeconds(30), h.ConnectTimeout);
    }
}
