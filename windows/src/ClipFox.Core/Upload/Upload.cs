// Upload.cs — pure, testable logic for "upload a screenshot and get a link" (no UI, no Credential Manager).
// Port of the macOS ClipFoxCore/Upload.swift. The HTTP side is UploadEngine.cs; consent + history are UploadService.cs.
// Lightshot's prnt.sc / prntscr.com server is deliberately NOT a provider: it has no public API and no terms for
// third-party clients (see windows/docs/SCREENSHOTS.md).
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClipFox.Core.Upload;

/// <summary>Upload providers, in the order shown in Settings. Stored by <see cref="UploadProviders.RawValue"/>.</summary>
public enum UploadProviderKind { Catbox, Litterbox, ZeroX0, Imgur, Custom }

public static class UploadProviders
{
    /// <summary>Provider used when the user never chose one: free, no account. The consent notice still appears first.</summary>
    public const UploadProviderKind Default = UploadProviderKind.Catbox;
    /// <summary>Stored value meaning "the user turned uploading off".</summary>
    public const string Off = "off";

    public static IReadOnlyList<UploadProviderKind> All { get; } =
        [UploadProviderKind.Catbox, UploadProviderKind.Litterbox, UploadProviderKind.ZeroX0, UploadProviderKind.Imgur, UploadProviderKind.Custom];

    public static string RawValue(UploadProviderKind k) => k switch
    {
        UploadProviderKind.Catbox => "catbox",
        UploadProviderKind.Litterbox => "litterbox",
        UploadProviderKind.ZeroX0 => "zeroX0",
        UploadProviderKind.Imgur => "imgur",
        _ => "custom",
    };

    /// <summary>Stored value → provider. Null/empty/unknown = <see cref="Default"/>; "off" = null (uploading turned off).</summary>
    public static UploadProviderKind? Parse(string? raw)
    {
        var t = (raw ?? "").Trim();
        if (t.Length == 0) return Default;
        if (string.Equals(t, Off, StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var k in All) if (string.Equals(RawValue(k), t, StringComparison.OrdinalIgnoreCase)) return k;
        return Default;
    }

    public static string Title(UploadProviderKind k) => k switch
    {
        UploadProviderKind.Catbox => "Catbox — Free, no account",
        UploadProviderKind.Litterbox => "Litterbox — Free, temporary (no account)",
        UploadProviderKind.ZeroX0 => "0x0.st",
        UploadProviderKind.Imgur => "Imgur (your own Client-ID)",
        _ => "Custom HTTPS endpoint",
    };

    public static string DisplayName(UploadProviderKind k) => k switch
    {
        UploadProviderKind.Catbox => "Catbox",
        UploadProviderKind.Litterbox => "Litterbox",
        UploadProviderKind.ZeroX0 => "0x0.st",
        UploadProviderKind.Imgur => "Imgur",
        _ => "Custom",
    };

    /// <summary>Who runs the service, for "ClipFox is not affiliated with …" (null for a custom endpoint: use its host).</summary>
    public static string? OperatorName(UploadProviderKind k) => k switch
    {
        UploadProviderKind.Catbox or UploadProviderKind.Litterbox => "catbox.moe",
        UploadProviderKind.ZeroX0 => "0x0.st",
        UploadProviderKind.Imgur => "Imgur",
        _ => null,
    };

    /// <summary>Hosts a returned link may point to (exact, lowercase). Null = any https host (custom endpoint).</summary>
    public static IReadOnlySet<string>? AllowedLinkHosts(UploadProviderKind k) => k switch
    {
        UploadProviderKind.Catbox => new HashSet<string>(StringComparer.Ordinal) { "files.catbox.moe" },
        UploadProviderKind.Litterbox => new HashSet<string>(StringComparer.Ordinal) { "litter.catbox.moe" },
        UploadProviderKind.ZeroX0 => new HashSet<string>(StringComparer.Ordinal) { "0x0.st" },
        UploadProviderKind.Imgur => new HashSet<string>(StringComparer.Ordinal) { "i.imgur.com", "imgur.com" },
        _ => null,
    };
}

/// <summary>Litterbox retention choices (the API's <c>time</c> field).</summary>
public static class LitterboxDuration
{
    public const string OneHour = "1h", TwelveHours = "12h", OneDay = "24h", ThreeDays = "72h";
    public const string Default = OneDay;
    public static IReadOnlyList<string> All { get; } = [OneHour, TwelveHours, OneDay, ThreeDays];

    public static string Title(string raw) => Sanitize(raw) switch
    {
        OneHour => "1 hour",
        TwelveHours => "12 hours",
        ThreeDays => "3 days",
        _ => "24 hours",
    };

    /// <summary>Unknown or empty values fall back to 24 hours.</summary>
    public static string Sanitize(string? raw)
    {
        var t = (raw ?? "").Trim().ToLowerInvariant();
        return All.Contains(t) ? t : Default;
    }
}

public enum UploadFailureKind { NotConfigured, InvalidEndpoint, InvalidConfiguration, UnsupportedType, TooLarge, Cancelled, BadResponse, Server, Network, ConsentRequired }

/// <summary>Every upload error. <see cref="Exception.Message"/> is a user-facing sentence.</summary>
public sealed class UploadException : Exception
{
    public UploadFailureKind Kind { get; }
    public int StatusCode { get; }

    public UploadException(UploadFailureKind kind, string? detail = null, int statusCode = 0, Exception? inner = null)
        : base(Describe(kind, detail, statusCode), inner)
    {
        Kind = kind;
        StatusCode = statusCode;
    }

    static string Describe(UploadFailureKind kind, string? detail, int status) => kind switch
    {
        UploadFailureKind.NotConfigured => "Uploading is off or not set up. Choose a provider in Settings › Screenshots.",
        UploadFailureKind.InvalidEndpoint => "The upload address must start with https:// and must not contain a user name or password.",
        UploadFailureKind.InvalidConfiguration => detail ?? "The upload settings are not valid.",
        UploadFailureKind.UnsupportedType => "Only PNG, JPG and BMP images can be uploaded.",
        UploadFailureKind.TooLarge => "The image is larger than 25 MB. Crop it or save it as JPG first.",
        UploadFailureKind.Cancelled => "The upload was cancelled.",
        UploadFailureKind.BadResponse => "The server's answer did not contain a valid https link.",
        UploadFailureKind.Server => $"The server answered with an error (HTTP {status}).",
        UploadFailureKind.ConsentRequired => detail ?? "Upload cancelled: confirm the upload first.",
        _ => detail ?? "The upload failed.",
    };
}

public static class UploadLimits
{
    /// <summary>Largest request body we build or send.</summary>
    public const int MaxRequestBytes = 25 * 1024 * 1024;
    /// <summary>Largest response body we keep; the transfer is aborted when a server sends more.</summary>
    public const int MaxResponseBytes = 64 * 1024;
    /// <summary>Idle timeout (no bytes sent or received).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    /// <summary>Whole transfer.</summary>
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(180);
    public const int MaxUrlLength = 2048;
    public const int MaxHistory = 200;
    public const int MaxKeyPathDepth = 16;
    public const int MaxRedirects = 5;
}

// ───────────────────────────── URL validation ─────────────────────────────

public static class UploadUrlRules
{
    public static bool IsLoopbackHost(string? host)
    {
        var h = (host ?? "").Trim().Trim('[', ']').ToLowerInvariant();
        return h is "localhost" or "127.0.0.1" or "::1";
    }

    internal static bool HasControlOrSpace(string s)
    {
        foreach (var ch in s) if (ch < 0x21 || ch == 0x7F || char.IsWhiteSpace(ch) || char.IsControl(ch)) return true;
        return false;
    }

    static Uri? ParseAbsolute(string t)
    {
        if (t.Length == 0 || t.Length > UploadLimits.MaxUrlLength || HasControlOrSpace(t)) return null;
        // Non-ASCII hosts/paths are refused outright: they make "the host the user sees" ambiguous.
        foreach (var ch in t) if (ch > 0x7E) return null;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u)) return null;
        if (string.IsNullOrEmpty(u.Host) || u.UserInfo.Length > 0 || t.Contains('\\', StringComparison.Ordinal)) return null;
        // The authority (between "//" and the next / ? #) must not carry userinfo in any spelling.
        var start = t.IndexOf("//", StringComparison.Ordinal);
        if (start < 0) return null;
        start += 2;
        var end = t.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? t[start..] : t[start..end];
        if (authority.Contains('@', StringComparison.Ordinal) || authority.Length == 0) return null;
        return u;
    }

    /// <summary>Endpoint the user typed: https only (http only for loopback), host present, no userinfo, no fragment,
    /// no whitespace/control characters, ≤ 2048 characters.</summary>
    public static Uri? ValidateEndpoint(string? s)
    {
        var t = (s ?? "").Trim();
        var u = ParseAbsolute(t);
        if (u is null || t.Contains('#', StringComparison.Ordinal)) return null;
        if (u.Scheme == Uri.UriSchemeHttps) return u;
        if (u.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(u.Host)) return u;
        return null;
    }

    /// <summary>A link the server returned: https only, host present, no userinfo, ≤ 2048 characters.</summary>
    public static Uri? ValidateLink(string? s)
    {
        var t = (s ?? "").Trim();
        var u = ParseAbsolute(t);
        if (u is null || u.Scheme != Uri.UriSchemeHttps) return null;
        return u;
    }

    /// <summary><see cref="ValidateLink(string?)"/> plus: the link's host must be one of <paramref name="allowedHosts"/>
    /// (exact, case-insensitive) when given.</summary>
    public static Uri? ValidateLink(string? s, IReadOnlySet<string>? allowedHosts)
    {
        var u = ValidateLink(s);
        if (u is null || allowedHosts is null) return u;
        return allowedHosts.Contains(u.Host.ToLowerInvariant()) && u.IsDefaultPort ? u : null;
    }
}

/// <summary>What to do when the server answers with a redirect (redirects are followed manually).</summary>
public static class RedirectPolicy
{
    public enum Decision { Follow, FollowStrippingCredentials, Refuse }

    static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    /// <summary>
    /// The target must be https without userinfo (plain http only loopback → loopback, for tests). The same origin is
    /// followed with all headers. A different host is followed only without the Authorization/custom header, and only
    /// when the follow-up request does not re-send the body (<paramref name="method"/> GET/HEAD); a 307/308 to another
    /// host would re-send the image to a host the user never agreed to, so it is refused.
    /// </summary>
    public static Decision Decide(Uri? from, Uri? to, string? method = "GET")
    {
        if (to is null || !to.IsAbsoluteUri || string.IsNullOrEmpty(to.Host) || to.UserInfo.Length > 0
            || to.OriginalString.Length > UploadLimits.MaxUrlLength) return Decision.Refuse;
        var httpsOk = to.Scheme == Uri.UriSchemeHttps;
        var loopbackOk = to.Scheme == Uri.UriSchemeHttp && from is not null && from.Scheme == Uri.UriSchemeHttp
                         && UploadUrlRules.IsLoopbackHost(from.Host) && UploadUrlRules.IsLoopbackHost(to.Host);
        if (!httpsOk && !loopbackOk) return Decision.Refuse;
        if (from is not null && from.Scheme == Uri.UriSchemeHttps && to.Scheme != Uri.UriSchemeHttps) return Decision.Refuse;
        if (from is not null && SameOrigin(from, to)) return Decision.Follow;
        var m = (method ?? "GET").ToUpperInvariant();
        return m is "GET" or "HEAD" ? Decision.FollowStrippingCredentials : Decision.Refuse;
    }

    /// <summary>Method of the follow-up request (RFC 9110 + browser behaviour): 303 → GET; 301/302 turn POST into GET;
    /// 307/308 keep the method (and body).</summary>
    public static string NextMethod(int status, string method)
    {
        var m = method.ToUpperInvariant();
        if (status == 303) return m == "HEAD" ? "HEAD" : "GET";
        if ((status == 301 || status == 302) && m == "POST") return "GET";
        return m;
    }

    public static bool IsRedirect(int status) => status is 301 or 302 or 303 or 307 or 308;
}

// ───────────────────────────── Multipart ─────────────────────────────

public static class MultipartForm
{
    public static readonly IReadOnlySet<string> AllowedMimeTypes = new HashSet<string>(StringComparer.Ordinal) { "image/png", "image/jpeg", "image/bmp" };

    public static string? FileExtension(string mime) => mime.ToLowerInvariant() switch
    {
        "image/png" => "png",
        "image/jpeg" => "jpg",
        "image/bmp" => "bmp",
        _ => null,
    };

    public static string RandomBoundary() => "ClipFox-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    static bool IsTokenChar(char c) => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '-' or '_' or '.';

    /// <summary><c>[A-Za-z0-9_.-]{1,64}</c> — safe inside a quoted header parameter (no CR/LF, quotes or semicolons).</summary>
    public static bool IsSafeToken(string? s) => !string.IsNullOrEmpty(s) && s.Length <= 64 && s.All(IsTokenChar);

    /// <summary>Last path component only, <c>[A-Za-z0-9._-]</c>, no leading dot, ≤ 48 characters of stem, extension
    /// forced to the MIME type.</summary>
    public static string SanitizeFilename(string? name, string mimeType)
    {
        var ext = FileExtension(mimeType) ?? "png";
        var last = (name ?? "").Split('/', '\\').LastOrDefault(p => p.Length > 0) ?? "";
        var stem = last;
        var dot = stem.LastIndexOf('.');
        if (dot > 0) stem = stem[..dot];
        var sb = new StringBuilder(stem.Length);
        foreach (var c in stem) sb.Append(IsTokenChar(c) ? c : '_');
        var cleaned = sb.ToString().TrimStart('.');
        if (cleaned.Length > 48) cleaned = cleaned[..48];
        if (cleaned.Length == 0 || cleaned.All(c => c is '_' or '.')) cleaned = "screenshot";
        return cleaned + "." + ext;
    }

    static readonly System.Text.RegularExpressions.Regex BoundaryRx = new("^[A-Za-z0-9-]{8,70}$");

    /// <summary>Builds a <c>multipart/form-data</c> body: plain <paramref name="fields"/> first, then the file part.
    /// Returns null when a name/value could inject headers, the boundary is malformed or the MIME type is not allowed.</summary>
    public static byte[]? Build(string boundary, IReadOnlyList<KeyValuePair<string, string>> fields, string fileField,
                                string filename, string mimeType, ReadOnlySpan<byte> data)
    {
        if (!AllowedMimeTypes.Contains(mimeType.ToLowerInvariant()) || !IsSafeToken(fileField) || !BoundaryRx.IsMatch(boundary)) return null;
        foreach (var (k, v) in fields)
            if (!IsSafeToken(k) || v.Any(c => c < 0x20 || c == 0x7F) || v.Contains(boundary, StringComparison.Ordinal)) return null;
        using var ms = new MemoryStream(data.Length + 1024);
        void Add(string s) { var b = Encoding.UTF8.GetBytes(s); ms.Write(b, 0, b.Length); }
        foreach (var (k, v) in fields) Add($"--{boundary}\r\nContent-Disposition: form-data; name=\"{k}\"\r\n\r\n{v}\r\n");
        Add($"--{boundary}\r\nContent-Disposition: form-data; name=\"{fileField}\"; filename=\"{SanitizeFilename(filename, mimeType)}\"\r\n");
        Add($"Content-Type: {mimeType.ToLowerInvariant()}\r\n\r\n");
        ms.Write(data);
        Add($"\r\n--{boundary}--\r\n");
        return ms.ToArray();
    }
}

// ───────────────────────────── Response parsing ─────────────────────────────

public static class UploadResponse
{
    /// <summary>Follows a dotted key path through JSON objects; numeric parts index arrays (<c>data.0.link</c>).
    /// Null for a missing key, wrong type, too-deep path, oversize body or invalid JSON.</summary>
    public static string? StringInJson(ReadOnlySpan<byte> body, string keyPath)
    {
        var parts = (keyPath ?? "").Split('.');
        if (parts.Length == 0 || parts.Length > UploadLimits.MaxKeyPathDepth || parts.Any(p => p.Length == 0)
            || body.Length > UploadLimits.MaxResponseBytes) return null;
        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 64, CommentHandling = JsonCommentHandling.Disallow });
            using var doc = JsonDocument.ParseValue(ref reader);
            var cur = doc.RootElement;
            foreach (var p in parts)
            {
                if (cur.ValueKind == JsonValueKind.Object && cur.TryGetProperty(p, out var v)) cur = v;
                else if (cur.ValueKind == JsonValueKind.Array && int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var i)
                         && i >= 0 && i < cur.GetArrayLength()) cur = cur[i];
                else return null;
            }
            return cur.ValueKind == JsonValueKind.String ? cur.GetString() : null;
        }
        catch (JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>First non-empty line of a UTF-8 plain-text body.</summary>
    public static string? FirstLine(ReadOnlySpan<byte> body)
    {
        if (body.Length > UploadLimits.MaxResponseBytes) return null;
        string s;
        try { s = new UTF8Encoding(false, true).GetString(body); } catch (DecoderFallbackException) { return null; }
        foreach (var line in s.Split('\n'))
        {
            var t = line.Trim(' ', '\t', '\r', '﻿');
            if (t.Length > 0) return t;
        }
        return null;
    }
}

// ───────────────────────────── Provider configuration → request plan ─────────────────────────────

/// <summary>Everything needed to build a request. Secrets (<see cref="HeaderValue"/>, <see cref="ImgurClientId"/>) are
/// passed in by the caller (read from Credential Manager) and never stored by this layer.</summary>
public sealed class UploadConfig
{
    public UploadProviderKind Kind { get; set; }
    public string Endpoint { get; set; } = "";
    public string FieldName { get; set; } = "file";
    public string ResponseKeyPath { get; set; } = "";
    public string HeaderName { get; set; } = "";
    public string HeaderValue { get; set; } = "";
    public string ImgurClientId { get; set; } = "";
    public int ZeroExpiresHours { get; set; }
    public bool ZeroSecret { get; set; }
    public string LitterboxTime { get; set; } = LitterboxDuration.Default;
    public string UserAgent { get; set; } = UploadPlanner.DefaultUserAgent;
    public UploadConfig(UploadProviderKind kind) { Kind = kind; }
}

public enum UploadResponseFormat { PlainText, Json }

public sealed class UploadPlan
{
    public required Uri Url { get; init; }
    public required IReadOnlyDictionary<string, string> Headers { get; init; }
    /// <summary>Headers that belong to the original host only (stripped on a cross-host redirect).</summary>
    public required IReadOnlyList<string> SecretHeaderNames { get; init; }
    public required string FieldName { get; init; }
    public required IReadOnlyList<KeyValuePair<string, string>> ExtraFields { get; init; }
    public UploadResponseFormat Format { get; init; }
    public string LinkPath { get; init; } = "";
    public string? DeletePath { get; init; }
    public UploadProviderKind Kind { get; init; }

    public IReadOnlySet<string>? AllowedLinkHosts => UploadProviders.AllowedLinkHosts(Kind);
    public string Host => Url.Host.ToLowerInvariant();
    /// <summary>"ClipFox is not affiliated with …".</summary>
    public string OperatorName => UploadProviders.OperatorName(Kind) ?? Host;
    public string DisplayName => Kind == UploadProviderKind.Custom ? (Host.Length == 0 ? "Custom" : $"Custom ({Host})") : UploadProviders.DisplayName(Kind);
}

public sealed record UploadOutcome(Uri Link, string? DeleteToken);

public static class UploadPlanner
{
    public static readonly Uri ImgurUploadUrl = new("https://api.imgur.com/3/image");
    public static readonly Uri ZeroX0Url = new("https://0x0.st");
    public static readonly Uri CatboxUrl = new("https://catbox.moe/user/api.php");
    public static readonly Uri LitterboxUrl = new("https://litterbox.catbox.moe/resources/internals/api.php");

    public static string DefaultUserAgent
    {
        get
        {
            var v = typeof(UploadPlanner).Assembly.GetName().Version;
            return v is null ? "ClipFox/2.0" : $"ClipFox/{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
        }
    }

    static readonly HashSet<string> ForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "content-type", "transfer-encoding", "connection", "cookie", "set-cookie", "user-agent",
        "expect", "upgrade", "te", "trailer", "proxy-authorization", "proxy-connection", "keep-alive",
    };

    static KeyValuePair<string, string> KV(string k, string v) => new(k, v);

    static Dictionary<string, string> UaHeaders(string ua) => new(StringComparer.OrdinalIgnoreCase) { ["User-Agent"] = ua };

    /// <summary>Plan for <paramref name="c"/>, or throws <see cref="UploadException"/> with the reason there is none.</summary>
    public static UploadPlan Plan(UploadConfig c)
    {
        var ua = SanitizedUserAgent(c.UserAgent);
        switch (c.Kind)
        {
            case UploadProviderKind.Catbox:
                return new UploadPlan
                {
                    Url = CatboxUrl, Headers = UaHeaders(ua), SecretHeaderNames = [], FieldName = "fileToUpload",
                    ExtraFields = [KV("reqtype", "fileupload")], Format = UploadResponseFormat.PlainText, Kind = c.Kind,
                };
            case UploadProviderKind.Litterbox:
                return new UploadPlan
                {
                    Url = LitterboxUrl, Headers = UaHeaders(ua), SecretHeaderNames = [], FieldName = "fileToUpload",
                    ExtraFields = [KV("reqtype", "fileupload"), KV("time", LitterboxDuration.Sanitize(c.LitterboxTime))],
                    Format = UploadResponseFormat.PlainText, Kind = c.Kind,
                };
            case UploadProviderKind.Imgur:
            {
                var id = (c.ImgurClientId ?? "").Trim();
                if (id.Length == 0) throw new UploadException(UploadFailureKind.NotConfigured);
                if (id.Length > 64 || !id.All(char.IsAsciiLetterOrDigit))
                    throw new UploadException(UploadFailureKind.InvalidConfiguration, "The Imgur Client-ID should be letters and digits only.");
                var h = UaHeaders(ua);
                h["Authorization"] = "Client-ID " + id;
                return new UploadPlan
                {
                    Url = ImgurUploadUrl, Headers = h, SecretHeaderNames = ["Authorization"], FieldName = "image", ExtraFields = [],
                    Format = UploadResponseFormat.Json, LinkPath = "data.link", DeletePath = "data.deletehash", Kind = c.Kind,
                };
            }
            case UploadProviderKind.ZeroX0:
            {
                var extra = new List<KeyValuePair<string, string>>();
                if (c.ZeroExpiresHours > 0) extra.Add(KV("expires", Math.Min(c.ZeroExpiresHours, 24 * 365).ToString(CultureInfo.InvariantCulture)));
                if (c.ZeroSecret) extra.Add(KV("secret", ""));
                return new UploadPlan
                {
                    Url = ZeroX0Url, Headers = UaHeaders(ua), SecretHeaderNames = [], FieldName = "file", ExtraFields = extra,
                    Format = UploadResponseFormat.PlainText, Kind = c.Kind,
                };
            }
            default:
            {
                var trimmed = (c.Endpoint ?? "").Trim();
                if (trimmed.Length == 0) throw new UploadException(UploadFailureKind.NotConfigured);
                var url = UploadUrlRules.ValidateEndpoint(trimmed) ?? throw new UploadException(UploadFailureKind.InvalidEndpoint);
                var field = string.IsNullOrWhiteSpace(c.FieldName) ? "file" : c.FieldName.Trim();
                if (!MultipartForm.IsSafeToken(field))
                    throw new UploadException(UploadFailureKind.InvalidConfiguration, "The form field name may use letters, digits, “.”, “-” and “_” only.");
                var headers = UaHeaders(ua);
                var secret = new List<string>();
                var hn = (c.HeaderName ?? "").Trim();
                var hv = c.HeaderValue ?? "";
                if (hn.Length > 0 && hv.Length > 0)
                {
                    if (!IsHeaderToken(hn) || ForbiddenHeaders.Contains(hn))
                        throw new UploadException(UploadFailureKind.InvalidConfiguration, "That header name is not allowed.");
                    if (!IsSafeHeaderValue(hv))
                        throw new UploadException(UploadFailureKind.InvalidConfiguration, "The header value is too long or contains line breaks or control characters.");
                    headers[hn] = hv;
                    secret.Add(hn);
                }
                else if (hn.Length == 0 && hv.Length > 0)
                {
                    throw new UploadException(UploadFailureKind.InvalidConfiguration, "Enter a header name for the stored header value.");
                }
                var key = (c.ResponseKeyPath ?? "").Trim();
                return new UploadPlan
                {
                    Url = url, Headers = headers, SecretHeaderNames = secret, FieldName = field, ExtraFields = [],
                    Format = key.Length == 0 ? UploadResponseFormat.PlainText : UploadResponseFormat.Json, LinkPath = key, Kind = c.Kind,
                };
            }
        }
    }

    /// <summary>Plan or null (no exception), with the error message in <paramref name="error"/>.</summary>
    public static UploadPlan? TryPlan(UploadConfig c, out UploadException? error)
    {
        try { error = null; return Plan(c); }
        catch (UploadException e) { error = e; return null; }
    }

    /// <summary>Link (and delete token) for a plan; the link must also be on one of the provider's hosts.</summary>
    public static UploadOutcome? Parse(ReadOnlySpan<byte> body, UploadPlan plan) =>
        Parse(body, plan.Format, plan.LinkPath, plan.DeletePath, plan.AllowedLinkHosts);

    public static UploadOutcome? Parse(ReadOnlySpan<byte> body, UploadResponseFormat format, string linkPath, string? deletePath,
                                       IReadOnlySet<string>? allowedHosts)
    {
        if (format == UploadResponseFormat.PlainText)
        {
            var url = UploadUrlRules.ValidateLink(UploadResponse.FirstLine(body), allowedHosts);
            return url is null ? null : new UploadOutcome(url, null);
        }
        var s = UploadResponse.StringInJson(body, linkPath);
        var link = UploadUrlRules.ValidateLink(s, allowedHosts);
        if (link is null) return null;
        string? token = null;
        if (!string.IsNullOrEmpty(deletePath) && UploadResponse.StringInJson(body, deletePath) is { } t && IsSafeDeleteToken(t)) token = t;
        return new UploadOutcome(link, token);
    }

    public static bool IsSafeDeleteToken(string? s) => !string.IsNullOrEmpty(s) && s.Length <= 64 && s.All(char.IsAsciiLetterOrDigit);

    /// <summary>Imgur anonymous delete: <c>DELETE https://api.imgur.com/3/image/&lt;deletehash&gt;</c>.</summary>
    public static Uri? ImgurDeleteUrl(string? deleteToken) =>
        IsSafeDeleteToken(deleteToken) ? new Uri("https://api.imgur.com/3/image/" + deleteToken) : null;

    /// <summary>RFC 9110 token.</summary>
    public static bool IsHeaderToken(string? s)
    {
        const string extra = "!#$%&'*+-.^_`|~";
        return !string.IsNullOrEmpty(s) && s.Length <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || extra.Contains(c));
    }

    /// <summary>No CR/LF/NUL or other control characters (tab allowed), printable ASCII/Latin-1 only, ≤ 4096 bytes.</summary>
    public static bool IsSafeHeaderValue(string? v) =>
        !string.IsNullOrEmpty(v) && Encoding.UTF8.GetByteCount(v) <= 4096 && v.All(c => c == '\t' || (c >= 0x20 && c != 0x7F && c <= 0xFF));

    public static string SanitizedUserAgent(string? s)
    {
        var t = new string((s ?? "").Where(c => c >= 0x20 && c < 0x7F).Take(100).ToArray()).Trim();
        return t.Length == 0 ? "ClipFox" : t;
    }
}
