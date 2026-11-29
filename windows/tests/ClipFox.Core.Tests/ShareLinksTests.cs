using ClipFox.Core.Share;

namespace ClipFox.Core.Tests;

public class ShareLinksTests
{
    const string Link = "https://files.catbox.moe/abc.png";
    const string Enc = "https%3A%2F%2Ffiles.catbox.moe%2Fabc.png";

    [Theory]
    [InlineData(ShareNetwork.X, "https://x.com/intent/post?url=" + Enc)]
    [InlineData(ShareNetwork.Facebook, "https://www.facebook.com/sharer/sharer.php?u=" + Enc)]
    [InlineData(ShareNetwork.Pinterest, "https://www.pinterest.com/pin/create/button/?url=" + Enc + "&media=" + Enc)]
    [InlineData(ShareNetwork.VK, "https://vk.com/share.php?url=" + Enc)]
    [InlineData(ShareNetwork.Reddit, "https://www.reddit.com/submit?url=" + Enc)]
    [InlineData(ShareNetwork.LinkedIn, "https://www.linkedin.com/sharing/share-offsite/?url=" + Enc)]
    [InlineData(ShareNetwork.WhatsApp, "https://wa.me/?text=" + Enc)]
    [InlineData(ShareNetwork.Telegram, "https://t.me/share/url?url=" + Enc)]
    [InlineData(ShareNetwork.Email, "mailto:?subject=Screenshot&body=" + Enc)]
    public void ExactUrls(ShareNetwork n, string expected) => Assert.Equal(expected, ShareLinks.Url(n, Link));

    [Fact]
    public void WithTitle_EncodesEverythingReserved()
    {
        var title = "A&B=C #1 + ünï/?";
        const string t = "A%26B%3DC%20%231%20%2B%20%C3%BCn%C3%AF%2F%3F";
        Assert.Equal($"https://x.com/intent/post?url={Enc}&text={t}", ShareLinks.Url(ShareNetwork.X, Link, title));
        Assert.Equal($"https://wa.me/?text={t}%20{Enc}", ShareLinks.Url(ShareNetwork.WhatsApp, Link, title));
        Assert.Equal($"mailto:?subject={t}&body={t}%0A{Enc}", ShareLinks.Url(ShareNetwork.Email, Link, title));
        Assert.Equal($"https://www.pinterest.com/pin/create/button/?url={Enc}&media={Enc}&description={t}", ShareLinks.Url(ShareNetwork.Pinterest, Link, title));
        Assert.Equal($"https://www.reddit.com/submit?url={Enc}", ShareLinks.Url(ShareNetwork.Reddit, Link, "   "));
    }

    [Fact]
    public void LinkWithQueryIsEncodedAsOneValue()
    {
        var s = ShareLinks.Url(ShareNetwork.Facebook, "https://e.example/a?x=1&y=2#f");
        Assert.Equal("https://www.facebook.com/sharer/sharer.php?u=https%3A%2F%2Fe.example%2Fa%3Fx%3D1%26y%3D2%23f", s);
    }

    [Theory]
    [InlineData("http://files.catbox.moe/a.png")]
    [InlineData("https://user:pw@files.catbox.moe/a.png")]
    [InlineData("https://u@e.example/a")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/x")]
    [InlineData("https://")]
    [InlineData("https://e.example/a b")]
    [InlineData("https://e.example/\r\n")]
    [InlineData("")]
    public void RejectsUnsafeLinks(string link)
    {
        foreach (var n in ShareLinks.All) Assert.Null(ShareLinks.Url(n, link));
        Assert.Null(ShareLinks.SimilarImageSearch(link));
    }

    [Fact]
    public void RejectsLongLinks()
    {
        var ok = "https://e.example/" + new string('a', 2048 - 18);
        Assert.NotNull(ShareLinks.Url(ShareNetwork.X, ok));
        Assert.Null(ShareLinks.Url(ShareNetwork.X, ok + "a"));
    }

    [Fact]
    public void SimilarSearch_GoogleLens() =>
        Assert.Equal("https://lens.google.com/uploadbyurl?url=" + Enc, ShareLinks.SimilarImageSearch(Link));

    [Fact]
    public void Encode_Unreserved()
    {
        Assert.Equal("AZaz09-._~", ShareLinks.Encode("AZaz09-._~"));
        Assert.Equal("%21%2A%27%28%29%3B%3A%40%26%3D%2B%24%2C%2F%3F%25%23%5B%5D%20", ShareLinks.Encode("!*'();:@&=+$,/?%#[] "));
        Assert.Equal("%F0%9F%98%80", ShareLinks.Encode("😀"));
    }

    [Fact]
    public void AllNetworksTitled()
    {
        Assert.Equal(9, ShareLinks.All.Count);
        Assert.Equal(ShareLinks.All.Count, ShareLinks.All.Select(ShareLinks.Title).Distinct().Count());
        Assert.Equal("X (Twitter)", ShareLinks.Title(ShareNetwork.X));
        Assert.NotNull(ShareLinks.Url(ShareNetwork.X, new Uri(Link)));
    }
}
