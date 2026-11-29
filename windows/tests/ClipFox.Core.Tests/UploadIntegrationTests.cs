using System.Net;
using System.Net.Sockets;
using System.Text;
using ClipFox.Core.Upload;

namespace ClipFox.Core.Tests;

/// <summary>The real SocketsHttpHandler path against an HttpListener on 127.0.0.1 (never a real host).</summary>
public sealed class UploadIntegrationTests : IDisposable
{
    readonly HttpListener _listener = new();
    readonly string _base;
    readonly List<(string Method, string Path, string? ContentType, byte[] Body, string? UserAgent, string? Token, string? Cookie)> _seen = [];
    readonly CancellationTokenSource _stop = new();
    Func<HttpListenerContext, Task>? _route;

    public UploadIntegrationTests()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        _base = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(_base);
        _listener.Start();
        _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch { return; }
            using var ms = new MemoryStream();
            await ctx.Request.InputStream.CopyToAsync(ms);
            lock (_seen) _seen.Add((ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath, ctx.Request.ContentType, ms.ToArray(),
                ctx.Request.UserAgent, ctx.Request.Headers["X-Token"], ctx.Request.Headers["Cookie"]));
            try { if (_route is not null) await _route(ctx); } catch { /* client aborted */ }
            try { ctx.Response.Close(); } catch { }
        }
    }

    static async Task Write(HttpListenerContext ctx, string body, int status = 200)
    {
        ctx.Response.StatusCode = status;
        var b = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentLength64 = b.Length;
        await ctx.Response.OutputStream.WriteAsync(b);
    }

    UploadPlan CustomPlan(string path = "upload", string key = "") => UploadPlanner.Plan(new UploadConfig(UploadProviderKind.Custom)
    {
        Endpoint = _base + path, FieldName = "image", ResponseKeyPath = key, HeaderName = "X-Token", HeaderValue = "tok", UserAgent = "ClipFox/2.0.0",
    });

    [Fact]
    public async Task Upload_RoundTrip_PlainText()
    {
        _route = ctx => Write(ctx, "https://cdn.example/abc.png\n");
        var engine = new UploadEngine();
        var outcome = await engine.UploadAsync(CustomPlan(), ImageUploadService.TestPng, "My Shot.png", "image/png");
        Assert.Equal("https://cdn.example/abc.png", outcome.Link.AbsoluteUri);

        var req = Assert.Single(_seen);
        Assert.Equal("POST", req.Method);
        Assert.Equal("/upload", req.Path);
        Assert.Equal("ClipFox/2.0.0", req.UserAgent);
        Assert.Equal("tok", req.Token);
        Assert.Null(req.Cookie);
        Assert.StartsWith("multipart/form-data; boundary=ClipFox-", req.ContentType);
        var text = Encoding.Latin1.GetString(req.Body);
        Assert.Contains("Content-Disposition: form-data; name=\"image\"; filename=\"My_Shot.png\"\r\nContent-Type: image/png\r\n\r\n", text);
        Assert.Contains(Encoding.Latin1.GetString(ImageUploadService.TestPng), text);
    }

    [Fact]
    public async Task Upload_Json_And_SameHostRedirect()
    {
        _route = ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/old")
            {
                ctx.Response.StatusCode = 307;
                ctx.Response.RedirectLocation = _base + "new";
                return Task.CompletedTask;
            }
            return Write(ctx, "{\"data\":{\"link\":\"https://cdn.example/j.png\"}}");
        };
        var outcome = await new UploadEngine().UploadAsync(CustomPlan("old", "data.link"), ImageUploadService.TestPng, "a.png", "image/png");
        Assert.Equal("https://cdn.example/j.png", outcome.Link.AbsoluteUri);
        Assert.Equal(2, _seen.Count);
        Assert.Equal("/new", _seen[1].Path);
        Assert.Equal("tok", _seen[1].Token);
        Assert.Equal(_seen[0].Body, _seen[1].Body);
    }

    [Fact]
    public async Task Upload_RedirectToOtherHost307_Refused()
    {
        _route = ctx => { ctx.Response.StatusCode = 307; ctx.Response.RedirectLocation = "https://evil.invalid/steal"; return Task.CompletedTask; };
        var e = await Assert.ThrowsAsync<UploadException>(() => new UploadEngine().UploadAsync(CustomPlan(), ImageUploadService.TestPng, "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.BadResponse, e.Kind);
        Assert.Single(_seen);
    }

    [Fact]
    public async Task Upload_ResponseTooLarge()
    {
        _route = ctx => Write(ctx, new string('x', UploadLimits.MaxResponseBytes + 10));
        var e = await Assert.ThrowsAsync<UploadException>(() => new UploadEngine().UploadAsync(CustomPlan(), ImageUploadService.TestPng, "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.BadResponse, e.Kind);
    }

    [Fact]
    public async Task Upload_ServerError()
    {
        _route = ctx => Write(ctx, "denied", 403);
        var e = await Assert.ThrowsAsync<UploadException>(() => new UploadEngine().UploadAsync(CustomPlan(), ImageUploadService.TestPng, "a.png", "image/png"));
        Assert.Equal(UploadFailureKind.Server, e.Kind);
        Assert.Equal(403, e.StatusCode);
    }

    [Fact]
    public async Task Service_EndToEnd_WithConsentAndHistory()
    {
        _route = ctx => Write(ctx, "https://cdn.example/svc.png");
        var dir = Path.Combine(Path.GetTempPath(), "clipfox-upload-it-" + Guid.NewGuid().ToString("N"));
        try
        {
            var plan = CustomPlan();
            var svc = new ImageUploadService(() => new UploadConfig(UploadProviderKind.Custom) { Endpoint = _base + "upload" },
                new InMemoryConsentStore(), new UploadHistory(Path.Combine(dir, "uploads.json")));
            await Assert.ThrowsAsync<UploadException>(() => svc.UploadAsync(ImageUploadService.TestPng, "a.png", "image/png", null));
            Assert.Empty(_seen); // nothing sent without consent
            var token = svc.Consent.Confirm("127.0.0.1", remember: false);
            var entry = await svc.UploadAsync(ImageUploadService.TestPng, "a.png", "image/png", token);
            Assert.Equal("https://cdn.example/svc.png", entry.Url);
            Assert.Single(svc.History.Items);
            Assert.Single(new UploadHistory(Path.Combine(dir, "uploads.json")).Items);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
    }
}
