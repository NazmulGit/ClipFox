// UploadEngine.cs — the HttpClient side of uploads (port of the macOS UploadEngine.swift). Kept in Core so the real
// network code path is covered by tests against a 127.0.0.1 HttpListener and fake handlers.
// A fresh SocketsHttpHandler per request: no cookies, no automatic redirects (followed manually by RedirectPolicy),
// no decompression, 30 s idle / 180 s total timeout, 25 MB request cap, 64 KB response cap.
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;

namespace ClipFox.Core.Upload;

public sealed class UploadEngine
{
    readonly Func<HttpMessageHandler> _handlerFactory;

    /// <summary>Idle timeout: the transfer fails when no byte moves for this long.</summary>
    public TimeSpan IdleTimeout { get; init; } = UploadLimits.Timeout;
    public TimeSpan TotalTimeout { get; init; } = UploadLimits.TotalTimeout;

    /// <param name="handlerFactory">Tests pass a fake handler; production uses <see cref="CreateDefaultHandler"/>.</param>
    public UploadEngine(Func<HttpMessageHandler>? handlerFactory = null)
    {
        _handlerFactory = handlerFactory ?? (() => CreateDefaultHandler());
    }

    public static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = UploadLimits.Timeout,
        MaxResponseHeadersLength = 64, // KB
        PreAuthenticate = false,
        Credentials = null,
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ResponseDrainTimeout = TimeSpan.FromSeconds(1),
    };

    /// <summary>Uploads <paramref name="data"/> as described by <paramref name="plan"/>. Throws <see cref="UploadException"/>.</summary>
    public async Task<UploadOutcome> UploadAsync(UploadPlan plan, byte[] data, string filename, string mimeType,
                                                 IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!MultipartForm.AllowedMimeTypes.Contains((mimeType ?? "").ToLowerInvariant())) throw new UploadException(UploadFailureKind.UnsupportedType);
        if (data is null || data.Length == 0) throw new UploadException(UploadFailureKind.InvalidConfiguration, "There is no image to upload.");
        if (data.Length > UploadLimits.MaxRequestBytes) throw new UploadException(UploadFailureKind.TooLarge);
        if (UploadUrlRules.ValidateEndpoint(plan.Url.OriginalString) is null) throw new UploadException(UploadFailureKind.InvalidEndpoint);
        var boundary = MultipartForm.RandomBoundary();
        var body = MultipartForm.Build(boundary, plan.ExtraFields, plan.FieldName, filename, mimeType!, data)
                   ?? throw new UploadException(UploadFailureKind.InvalidConfiguration, "The upload form could not be built.");
        if (body.Length > UploadLimits.MaxRequestBytes) throw new UploadException(UploadFailureKind.TooLarge);

        var response = await SendAsync(plan.Url, "POST", plan.Headers, plan.SecretHeaderNames, body, boundary, progress, cancellationToken)
            .ConfigureAwait(false);
        return UploadPlanner.Parse(response, plan) ?? throw new UploadException(UploadFailureKind.BadResponse);
    }

    /// <summary>Imgur anonymous delete (or any DELETE). True on HTTP 2xx; false on any failure.</summary>
    public async Task<bool> DeleteAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken = default)
    {
        if (UploadUrlRules.ValidateEndpoint(url.OriginalString) is null) return false;
        try
        {
            var secret = headers.Keys.Where(k => !k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)).ToList();
            await SendAsync(url, "DELETE", headers, secret, null, null, null, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (UploadException) { return false; }
    }

    async Task<byte[]> SendAsync(Uri url, string method, IReadOnlyDictionary<string, string> planHeaders, IReadOnlyList<string> secretHeaders,
                                 byte[]? body, string? boundary, IProgress<double>? progress, CancellationToken ct)
    {
        foreach (var (k, v) in planHeaders)
            if (!UploadPlanner.IsHeaderToken(k) || !UploadPlanner.IsSafeHeaderValue(v))
                throw new UploadException(UploadFailureKind.InvalidConfiguration, "A request header contains characters that are not allowed.");

        var headers = new Dictionary<string, string>(planHeaders, StringComparer.OrdinalIgnoreCase);
        using var total = new CancellationTokenSource(TotalTimeout);
        using var idle = new CancellationTokenSource(IdleTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, total.Token, idle.Token);
        void Activity() { try { idle.CancelAfter(IdleTimeout); } catch (ObjectDisposedException) { } }

        using var client = new HttpClient(_handlerFactory(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        var current = url;
        var sendBody = body is not null;
        try
        {
            for (var hop = 0; hop <= UploadLimits.MaxRedirects; hop++)
            {
                using var req = new HttpRequestMessage(new HttpMethod(method), current);
                req.Version = HttpVersion.Version11;
                req.VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
                foreach (var (k, v) in headers)
                    if (!req.Headers.TryAddWithoutValidation(k, v))
                        throw new UploadException(UploadFailureKind.InvalidConfiguration, "A request header could not be set.");
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                if (sendBody && body is not null && boundary is not null)
                    req.Content = new ProgressContent(body, boundary, progress, Activity);

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                Activity();
                var status = (int)resp.StatusCode;
                if (RedirectPolicy.IsRedirect(status))
                {
                    var loc = resp.Headers.Location ?? throw new UploadException(UploadFailureKind.BadResponse);
                    Uri target;
                    try { target = loc.IsAbsoluteUri ? loc : new Uri(current, loc); }
                    catch (UriFormatException) { throw new UploadException(UploadFailureKind.BadResponse); }
                    var next = RedirectPolicy.NextMethod(status, method);
                    switch (RedirectPolicy.Decide(current, target, next))
                    {
                        case RedirectPolicy.Decision.Refuse:
                            throw new UploadException(UploadFailureKind.BadResponse);
                        case RedirectPolicy.Decision.FollowStrippingCredentials:
                            foreach (var h in secretHeaders) headers.Remove(h);
                            headers.Remove("Authorization");
                            break;
                    }
                    if (!next.Equals(method, StringComparison.OrdinalIgnoreCase) || next is "GET" or "HEAD") sendBody = false;
                    method = next;
                    current = target;
                    continue;
                }
                var data = await ReadCappedAsync(resp, Activity, linked.Token).ConfigureAwait(false);
                if (status is < 200 or > 299) throw new UploadException(UploadFailureKind.Server, statusCode: status);
                return data;
            }
            throw new UploadException(UploadFailureKind.BadResponse); // too many redirects
        }
        catch (UploadException) { throw; }
        catch (OperationCanceledException e)
        {
            if (ct.IsCancellationRequested) throw new UploadException(UploadFailureKind.Cancelled, inner: e);
            throw new UploadException(UploadFailureKind.Network,
                total.IsCancellationRequested ? "The upload took longer than 3 minutes." : "The server did not answer within 30 seconds.", inner: e);
        }
        catch (HttpRequestException e)
        {
            throw new UploadException(UploadFailureKind.Network, Describe(e), inner: e);
        }
        catch (IOException e)
        {
            throw new UploadException(UploadFailureKind.Network, "The connection was interrupted.", inner: e);
        }
    }

    static async Task<byte[]> ReadCappedAsync(HttpResponseMessage resp, Action activity, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is long len && len > UploadLimits.MaxResponseBytes)
            throw new UploadException(UploadFailureKind.BadResponse);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        while (true)
        {
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n <= 0) break;
            activity();
            if (ms.Length + n > UploadLimits.MaxResponseBytes) throw new UploadException(UploadFailureKind.BadResponse);
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    static string Describe(HttpRequestException e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            if (x is AuthenticationException) return "The server's certificate could not be verified.";
        return e.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "Could not find the server. Are you offline?",
            HttpRequestError.ConnectionError => "Could not connect to the server.",
            HttpRequestError.SecureConnectionError => "A secure connection to the server could not be made.",
            _ => "The upload failed: " + e.Message,
        };
    }

    /// <summary>Request body written in 64 KB chunks so progress and the idle timeout can follow the transfer.</summary>
    sealed class ProgressContent : HttpContent
    {
        readonly byte[] _body;
        readonly IProgress<double>? _progress;
        readonly Action _activity;

        public ProgressContent(byte[] body, string boundary, IProgress<double>? progress, Action activity)
        {
            _body = body;
            _progress = progress;
            _activity = activity;
            var ct = new MediaTypeHeaderValue("multipart/form-data");
            ct.Parameters.Add(new NameValueHeaderValue("boundary", boundary));
            Headers.ContentType = ct;
            Headers.ContentLength = body.Length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            const int chunk = 64 * 1024;
            for (var off = 0; off < _body.Length; off += chunk)
            {
                var n = Math.Min(chunk, _body.Length - off);
                await stream.WriteAsync(_body.AsMemory(off, n), cancellationToken).ConfigureAwait(false);
                _activity();
                _progress?.Report(Math.Min(1.0, (off + n) / (double)_body.Length));
            }
        }

        protected override bool TryComputeLength(out long length) { length = _body.Length; return true; }
    }
}
