// ShareLinks.cs — web-intent share URLs for an uploaded image link (port of the macOS ShareLinks.swift). Pure: the App
// opens the returned string with the shell on the user's click; nothing here is ever fetched.
using System.Text;

namespace ClipFox.Core.Share;

public enum ShareNetwork { X, Facebook, Pinterest, VK, Reddit, LinkedIn, WhatsApp, Telegram, Email }

public static class ShareLinks
{
    public static IReadOnlyList<ShareNetwork> All { get; } =
    [
        ShareNetwork.X, ShareNetwork.Facebook, ShareNetwork.Pinterest, ShareNetwork.VK, ShareNetwork.Reddit,
        ShareNetwork.LinkedIn, ShareNetwork.WhatsApp, ShareNetwork.Telegram, ShareNetwork.Email,
    ];

    public static string Title(ShareNetwork n) => n switch
    {
        ShareNetwork.X => "X (Twitter)",
        ShareNetwork.Facebook => "Facebook",
        ShareNetwork.Pinterest => "Pinterest",
        ShareNetwork.VK => "VK",
        ShareNetwork.Reddit => "Reddit",
        ShareNetwork.LinkedIn => "LinkedIn",
        ShareNetwork.WhatsApp => "WhatsApp",
        ShareNetwork.Telegram => "Telegram",
        _ => "Email",
    };

    /// <summary>Web-intent URL that shares <paramref name="link"/> on <paramref name="network"/>, or null when the link is
    /// not https, has no host, has userinfo or is longer than 2048 characters. Every value is percent-encoded with the
    /// RFC 3986 unreserved set.</summary>
    public static string? Url(ShareNetwork network, string link, string? title = null)
    {
        var l = CheckedLink(link);
        if (l is null) return null;
        var t = title?.Trim();
        var text = string.IsNullOrEmpty(t) ? null : t;
        return network switch
        {
            ShareNetwork.X => Make("https://x.com/intent/post", ("url", l), ("text", text)),
            ShareNetwork.Facebook => Make("https://www.facebook.com/sharer/sharer.php", ("u", l)),
            ShareNetwork.Pinterest => Make("https://www.pinterest.com/pin/create/button/", ("url", l), ("media", l), ("description", text)),
            ShareNetwork.VK => Make("https://vk.com/share.php", ("url", l), ("title", text)),
            ShareNetwork.Reddit => Make("https://www.reddit.com/submit", ("url", l), ("title", text)),
            ShareNetwork.LinkedIn => Make("https://www.linkedin.com/sharing/share-offsite/", ("url", l)),
            ShareNetwork.WhatsApp => Make("https://wa.me/", ("text", text is null ? l : text + " " + l)),
            ShareNetwork.Telegram => Make("https://t.me/share/url", ("url", l), ("text", text)),
            // Opened only on the user's click (default mail client); never fetched.
            _ => Make("mailto:", ("subject", text ?? "Screenshot"), ("body", text is null ? l : text + "\n" + l)),
        };
    }

    public static string? Url(ShareNetwork network, Uri link, string? title = null) => Url(network, link.OriginalString, title);

    /// <summary>Reverse image search for an uploaded image (Google Lens by URL).</summary>
    public static string? SimilarImageSearch(string link)
    {
        var l = CheckedLink(link);
        return l is null ? null : Make("https://lens.google.com/uploadbyurl", ("url", l));
    }

    /// <summary>https only, host present, no userinfo, no whitespace/control characters, ≤ 2048 characters.</summary>
    public static string? CheckedLink(string? link)
    {
        var s = link ?? "";
        if (s.Length == 0 || s.Length > 2048) return null;
        foreach (var c in s) if (c <= 0x20 || c == 0x7F || char.IsControl(c)) return null;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(u.Host)
            || u.UserInfo.Length > 0 || s.Contains('\\')) return null;
        var start = s.IndexOf("//", StringComparison.Ordinal) + 2;
        var end = s.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? s[start..] : s[start..end];
        if (authority.Contains('@')) return null;
        return s;
    }

    /// <summary>RFC 3986 unreserved characters stay; everything else (including <c>&amp; = # + %</c>, space and non-ASCII as
    /// UTF-8) is percent-encoded with upper-case hex.</summary>
    public static string Encode(string s)
    {
        var sb = new StringBuilder(s.Length * 3);
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.' or '_' or '~') sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    static string Make(string baseUrl, params (string Key, string? Value)[] items)
    {
        var q = string.Join("&", items.Where(i => i.Value is not null).Select(i => i.Key + "=" + Encode(i.Value!)));
        return q.Length == 0 ? baseUrl : baseUrl + "?" + q;
    }
}
