using System.Globalization;
using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// Clipboard format coverage (capture → store → paste) with an in-memory fake clipboard and synthetic data only.
/// Formats: https://learn.microsoft.com/windows/win32/dataxchg/standard-clipboard-formats ,
/// CF_HDROP / DROPFILES: https://learn.microsoft.com/windows/win32/shell/clipboard#cf_hdrop ,
/// CF_HTML: https://learn.microsoft.com/windows/win32/dataxchg/html-clipboard-format
/// </summary>
public class ClipboardFormatTests
{
    private static readonly byte[] Png1x1 = DibCodec.EncodePng(1, 1, [0x10, 0x20, 0x30, 0xFF]);

    private static byte[] Dib1x1()
    {
        var b = new byte[44];
        BitConverter.GetBytes(40).CopyTo(b, 0);
        BitConverter.GetBytes(1).CopyTo(b, 4);
        BitConverter.GetBytes(1).CopyTo(b, 8);
        BitConverter.GetBytes((short)1).CopyTo(b, 12);
        BitConverter.GetBytes((short)32).CopyTo(b, 14);
        b[40] = 0x30; b[41] = 0x20; b[42] = 0x10; b[43] = 0xFF;
        return b;
    }

    private static byte[] AnsiDropFiles(byte[] namesWithNuls)
    {
        var b = new byte[20 + namesWithNuls.Length];
        BitConverter.GetBytes(20u).CopyTo(b, 0);
        BitConverter.GetBytes(0).CopyTo(b, 16);      // fWide = 0: ANSI code page
        namesWithNuls.CopyTo(b, 20);
        return b;
    }

    // ---------------------------------------------------------------- text / rich / mixed (regression)

    [Fact]
    public void UnicodeText_IsCapturedAndCutAtFirstNul()
    {
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_UNICODETEXT, Encoding.Unicode.GetBytes("héllo 日本\0junk")).Read();
        Assert.Equal("héllo 日本", snap.Text);
        Assert.Null(snap.IncompleteReason(true));
    }

    [Fact]
    public void MixedCopy_KeepsEveryRepresentation()
    {
        var html = CfHtml.WrapBytes("<b>bold</b>");
        var cb = new FakeClipboard().Text("bold")
            .Add(ClipboardFormatIds.Rtf, Encoding.ASCII.GetBytes(@"{\rtf1 \b bold\b0}" + "\0"))
            .Add(ClipboardFormatIds.Html, html)
            .Add(ClipboardFormatIds.Png, Png1x1)
            .Add(ClipboardFormatIds.CF_DIB, Dib1x1());
        var snap = cb.Read();
        Assert.Equal("bold", snap.Text);
        Assert.NotNull(snap.Rtf);
        Assert.Equal((byte)'}', snap.Rtf![^1]);                       // trailing NUL trimmed
        Assert.Equal("<b>bold</b>", CfHtml.ExtractFragment(snap.HtmlCf!));
        var img = Assert.Single(snap.Images);                          // a complete PNG stops the image chain
        Assert.Equal("PNG", img.Source);
        Assert.DoesNotContain(ClipboardFormatIds.CF_DIB, cb.Reads);
    }

    [Fact]
    public void ReadRichOff_SkipsRtfAndHtml()
    {
        var snap = new FakeClipboard().Text("t").Add(ClipboardFormatIds.Rtf, [1]).Add(ClipboardFormatIds.Html, [1]).Read(new ClipboardReadOptions { ReadRich = false });
        Assert.Null(snap.Rtf);
        Assert.Null(snap.HtmlCf);
    }

    [Fact]
    public void HtmlOnlyAndRtfOnly_AreRead()
    {
        Assert.NotNull(new FakeClipboard().Add(ClipboardFormatIds.Html, CfHtml.WrapBytes("<i>x</i>")).Read().HtmlCf);
        Assert.NotNull(new FakeClipboard().Add(ClipboardFormatIds.Rtf, Encoding.ASCII.GetBytes(@"{\rtf1 x}")).Read().Rtf);
    }

    [Fact]
    public void DibOnly_IsReadWhenNoPng()
    {
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_DIBV5, null).Add(ClipboardFormatIds.CF_DIB, Dib1x1()).Read();
        Assert.Equal("CF_DIB", Assert.Single(snap.Images).Source);
    }

    // ---------------------------------------------------------------- exclusion markers and copy loops (regression)

    [Theory]
    [InlineData(ClipboardFormatIds.InternalMarker, "own write")]
    [InlineData(ClipboardFormatIds.ExcludeFromMonitor, "ExcludeClipboardContentFromMonitorProcessing")]
    [InlineData(ClipboardFormatIds.ViewerIgnore, "Clipboard Viewer Ignore")]
    public void IgnoreMarkers_StopBeforeAnyContentIsRead(string marker, string reason)
    {
        var cb = new FakeClipboard().Text("secret-synthetic").Dword(marker, 1);
        var snap = cb.Read();
        Assert.Equal(reason, snap.IgnoreReason);
        Assert.Null(snap.Text);
        Assert.DoesNotContain(ClipboardFormatIds.CF_UNICODETEXT, cb.Reads);
    }

    [Fact]
    public void ClipFoxOwnPaste_IsNotRecapturedEvenWithFilesAndImages()
    {
        var cb = new FakeClipboard().Add(ClipboardFormatIds.CF_HDROP, DropFiles.Build([@"C:\synthetic\a.txt"]))
            .Add(ClipboardFormatIds.Png, Png1x1).Dword(ClipboardFormatIds.InternalMarker, 1);
        var snap = cb.Read();
        Assert.True(snap.HasMarker);
        Assert.Null(snap.Files);
        Assert.Empty(snap.Images);
    }

    [Fact]
    public void CanIncludeInClipboardHistoryZero_IsRecordedByDefault_SkippedWhenStrict()
    {
        var lax = new FakeClipboard().Text("t").Dword(ClipboardFormatIds.CanIncludeInHistory, 0).Read();
        Assert.True(lax.NoHistory);
        Assert.Null(lax.IgnoreReason);
        Assert.Equal("t", lax.Text);
        var strict = new FakeClipboard().Text("t").Dword(ClipboardFormatIds.CanIncludeInHistory, 0).Read(new ClipboardReadOptions { SkipNoHistory = true });
        Assert.NotNull(strict.IgnoreReason);
        var allowed = new FakeClipboard().Text("t").Dword(ClipboardFormatIds.CanIncludeInHistory, 1).Read(new ClipboardReadOptions { SkipNoHistory = true });
        Assert.False(allowed.NoHistory);
        Assert.Null(allowed.IgnoreReason);
    }

    [Fact]
    public void ExplicitTextOnlyPaste_CanStillReadIgnoredContent()
    {
        var snap = new FakeClipboard().Text("t").Dword(ClipboardFormatIds.ExcludeFromMonitor, 1).Read(new ClipboardReadOptions { StopAtIgnoreMarkers = false });
        Assert.NotNull(snap.IgnoreReason);
        Assert.Equal("t", snap.Text);
    }

    // ---------------------------------------------------------------- delayed rendering and size caps (regression)

    [Fact]
    public void DelayedRenderedFormatsNotReady_AreReportedIncomplete()
    {
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_UNICODETEXT, null).Read();
        Assert.NotNull(snap.IncompleteReason(true));
        var img = new FakeClipboard().Text("t").Add(ClipboardFormatIds.Png, null).Read();
        Assert.Contains("image", img.IncompleteReason(true));
    }

    [Fact]
    public void OversizeText_IsFlaggedNotTruncated()
    {
        var snap = new FakeClipboard().Text(new string('x', 600)).Read(new ClipboardReadOptions { MaxTotalBytes = 1000 });
        Assert.Null(snap.Text);
        Assert.True(snap.SkippedOversize);
        Assert.Null(snap.IncompleteReason(true));
    }

    [Fact]
    public void UnknownCustomFormatOnly_IsNotContent()
    {
        var snap = new FakeClipboard().Add("Synthetic Custom Format", [1, 2, 3]).Read();
        Assert.Null(snap.IncompleteReason(true));
        Assert.Null(snap.Text);
        Assert.False(snap.ImageListed);
    }

    // ---------------------------------------------------------------- CF_HDROP file lists

    [Fact]
    public void FileDrop_WideUnicodeLongUncAndDirectories()
    {
        string[] files = [@"C:\synthetic\Ünïcödé 日本\a.txt", @"\\server\share\dir\", @"C:\synthetic\" + new string('d', 300) + @"\f.txt", @"C:\synthetic\folder"];
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_HDROP, DropFiles.Build(files)).Read();
        Assert.Equal(files, snap.Files);
    }

    [Fact]
    public void FileDrop_AnsiList_UsesTheAnsiCodePageNotUtf8()
    {
        // "C:\café\naïve.txt" in Windows-1252 (é = 0xE9, ï = 0xEF), as an fWide = 0 DROPFILES block.
        var names = HtmlToMarkdown.Windows1252.GetBytes("C:\\caf\u00e9\\na\u00efve.txt\0C:\\b.txt\0\0");
        var parsed = DropFiles.Parse(AnsiDropFiles(names));
        Assert.Equal(["C:\\caf\u00e9\\na\u00efve.txt", "C:\\b.txt"], parsed);
    }

    [Fact]
    public void FileDrop_ManyFiles_AreNotSilentlyTruncated()
    {
        var files = Enumerable.Range(0, 12_000).Select(i => $@"C:\synthetic\f{i:D5}.txt").ToList();
        Assert.Equal(12_000, DropFiles.Parse(DropFiles.Build(files))!.Count);
    }

    [Fact]
    public void FileDrop_LargerThan4MiB_IsCaptured()
    {
        // 20 000 files with ~120-char paths ≈ 4.8 MB of UTF-16: a "select all" in a big folder.
        var files = Enumerable.Range(0, 20_000).Select(i => $@"C:\synthetic\{new string('p', 100)}\file{i:D5}.txt").ToList();
        var block = DropFiles.Build(files);
        Assert.True(block.Length > 4 * 1024 * 1024);
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_HDROP, block).Read();
        Assert.Equal(20_000, snap.Files?.Count);
        Assert.Null(snap.IncompleteReason(true));
    }

    [Fact]
    public void FileDrop_OverTheUserSizeLimit_IsReportedAsOversize()
    {
        var block = DropFiles.Build(Enumerable.Range(0, 100).Select(i => $@"C:\synthetic\f{i}.txt").ToList());
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_HDROP, block).Read(new ClipboardReadOptions { MaxTotalBytes = 1024 });
        Assert.Null(snap.Files);
        Assert.True(snap.SkippedOversize);
    }

    // ---------------------------------------------------------------- file URLs (stored ClipTypes.FileUrl, pasted back as CF_HDROP)

    public static TheoryData<string> RoundTripPaths => new()
    {
        @"C:\dir\a b.txt", @"C:\dir\a#b.txt", @"C:\dir\100%.txt", @"C:\dir\a%20b.txt", @"C:\Ünï\日本.txt",
        @"\\server\share\x.txt", @"\\server\share\dir\", @"C:\dir\", @"C:\dir\a;b,c&d=e[1]{2}^`~'!$(x)+@.txt",
        @"C:\" + new string('e', 250) + @"\" + new string('f', 200) + ".txt",
        // Gaps found on 2026-12-07:
        @"C:\dir\%E6%97%A5.txt",                                       // a name that looks percent-encoded
        @"C:\dir\%zz%4.txt", @"C:\😀 emoji\x.txt", @"c:\lower\x.txt",
    };

    [Theory]
    [InlineData(@"\\?\C:\long\f.txt", @"C:\long\f.txt")]
    [InlineData(@"\\?\UNC\server\share\f.txt", @"\\server\share\f.txt")]
    [InlineData(@"\\.\C:\dev\f.txt", @"C:\dev\f.txt")]
    public void FileUrl_ExtendedLengthPaths_AreKeptWithoutThePrefix(string path, string expected)
    {
        var url = FileUrls.FromPath(path);
        Assert.NotNull(url);
        Assert.Equal(expected, FileUrls.ToPath(url!));
        var deep = path + @"\" + new string('d', 300) + ".txt";        // longer than MAX_PATH
        Assert.Equal(expected + @"\" + new string('d', 300) + ".txt", FileUrls.ToPath(FileUrls.FromPath(deep)!));
    }

    [Theory]
    [InlineData("relative\\x.txt")]
    [InlineData("")]
    [InlineData("C:x.txt")]
    public void FileUrl_PathsThatAreNotAbsolute_AreSkipped(string path) => Assert.Null(FileUrls.FromPath(path));

    [Theory]
    [InlineData("file:///C|/x.txt", @"C:\x.txt")]
    [InlineData("file:/C:/x.txt", @"C:\x.txt")]
    [InlineData("file:////server/share/x%20y.txt", @"\\server\share\x y.txt")]
    [InlineData("file://///server/share/x.txt", @"\\server\share\x.txt")]
    [InlineData("FILE:///C:/x.txt?q=1#frag", @"C:\x.txt")]
    [InlineData("file:///Users/synthetic/a%20b.txt", "/Users/synthetic/a b.txt")]
    [InlineData("file:///C:/bad%FF.txt", null)]
    [InlineData("http://example.com/x", null)]
    public void FileUrl_ToPath_Variants(string url, string? expected) => Assert.Equal(expected, FileUrls.ToPath(url));

    [Theory]
    [MemberData(nameof(RoundTripPaths))]
    public void FileUrl_RoundTripsThePath(string path)
    {
        var url = FileUrls.FromPath(path);
        Assert.NotNull(url);
        Assert.StartsWith("file:", url);
        Assert.DoesNotContain('\\', url);
        Assert.Equal(path, FileUrls.ToPath(url!));
    }

    [Fact]
    public void FileUrl_FilesOnlyCopyWithExtendedPaths_IsNotLost()
    {
        var joined = FileUrls.Join([@"\\?\C:\synthetic\a.txt", @"\\?\UNC\server\share\b.txt"]);
        Assert.Equal([@"C:\synthetic\a.txt", @"\\server\share\b.txt"], FileUrls.Split(joined));
    }

    [Fact]
    public void FileUrl_ReadsUrlsStoredByEarlierVersionsAndTheMacApp()
    {
        // Written by ClipFox for Windows 2.0.2 (System.Uri) and by the macOS app (URL.absoluteString).
        const string stored = "file:///C:/dir/a%20b.txt\nfile:///C:/%C3%9Cn%C3%AF/%E6%97%A5%E6%9C%AC.txt\nfile://server/share/x.txt\n" +
                              "file:///C:/dir/a%23b.txt\nfile:///C:/dir/a%2520b.txt\nfile://localhost/C:/dir/l.txt\n\nnot a url\nhttps://example.com/x\n";
        Assert.Equal([@"C:\dir\a b.txt", @"C:\Ünï\日本.txt", @"\\server\share\x.txt", @"C:\dir\a#b.txt", @"C:\dir\a%20b.txt", @"C:\dir\l.txt"],
            FileUrls.Split(stored));
    }

    [Fact]
    public void FileUrl_OrdinaryPathsAreEncodedExactlyAsBefore()
    {
        // Same bytes as 2.0.2 wrote, so duplicate detection and sync see the same content.
        Assert.Equal("file:///C:/dir/a%20b.txt", FileUrls.FromPath(@"C:\dir\a b.txt"));
        Assert.Equal("file:///C:/%C3%9Cn%C3%AF/%E6%97%A5%E6%9C%AC.txt", FileUrls.FromPath(@"C:\Ünï\日本.txt"));
        Assert.Equal("file://server/share/x.txt", FileUrls.FromPath(@"\\server\share\x.txt"));
        Assert.Equal("file:///C:/dir/a;b,c&d=e%3F.txt", FileUrls.FromPath(@"C:\dir\a;b,c&d=e?.txt"));
        Assert.Equal("file:///C:/dir/x%7By%7D[z]%5E%60~'!.txt", FileUrls.FromPath(@"C:\dir\x{y}[z]^`~'!.txt"));
    }

    [Fact]
    public void FileUrl_MatchesSystemUriForOrdinaryPaths()
    {
        // 2.0.2 used System.Uri; for every path it handled correctly the new encoder must write the same bytes.
        const string alphabet = "abcXYZ019 -_.~!$&'()+,;=@[]{}^`#äöüßéñ日本語中文한국😀";
        var rng = new Random(20261207);
        for (int n = 0; n < 2000; n++)
        {
            var sb = new StringBuilder(rng.Next(2) == 0 ? @"C:\" : @"\\host-" + rng.Next(100) + @"\share\");
            int segments = rng.Next(1, 4);
            for (int s = 0; s < segments; s++)
            {
                if (s > 0) sb.Append('\\');
                var e = StringInfo.GetTextElementEnumerator(alphabet);
                var elements = new List<string>();
                while (e.MoveNext()) elements.Add((string)e.Current);
                int len = rng.Next(1, 12);
                for (int k = 0; k < len; k++) sb.Append(elements[rng.Next(elements.Count)]);
                if (sb[^1] is ' ' or '.') sb.Append('x');
            }
            var path = sb.ToString();
            Assert.Equal(new Uri(path).AbsoluteUri, FileUrls.FromPath(path));
            Assert.Equal(path, FileUrls.ToPath(FileUrls.FromPath(path)!));
        }
    }

    [Fact]
    public void UpgradeFrom202_StoredFileClipsPasteBackAndRecaptureIsADuplicate()
    {
        // A history written by 2.0.2 (schema 2, unchanged on this branch): file URLs encoded by System.Uri.
        var dir = TestUtil.TempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "ClipFox.db");
        string[] files = [@"C:\synthetic\a b.txt", @"\\server\share\Ünï 日本.txt"];
        var oldBytes = Encoding.UTF8.GetBytes(string.Join("\n", files.Select(f => new Uri(f).AbsoluteUri)));
        try
        {
            long id;
            using (var s = new ClipStore(path))
                id = s.AddClip([new ClipFormat(ClipTypes.FileUrl, oldBytes)], "Copied File(s) - a b.txt", "explorer.exe").Id;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            using var reopened = new ClipStore(path);
            Assert.Equal(ClipStore.SchemaVersion, reopened.RawScalar("PRAGMA user_version"));
            var stored = reopened.Data(id, ClipTypes.FileUrl)!;
            Assert.Equal(files, FileUrls.Split(Encoding.UTF8.GetString(stored)));
            // Copying the same files again after the upgrade writes identical bytes, so it bumps the old clip.
            var again = reopened.AddClip([new ClipFormat(ClipTypes.FileUrl, Encoding.UTF8.GetBytes(FileUrls.Join(files)))], "Copied File(s) - a b.txt", "explorer.exe");
            Assert.Equal(AddResultKind.DuplicateBumped, again.Kind);
            Assert.Equal(id, again.Id);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---------------------------------------------------------------- CF_HTML

    /// <summary>CF_HTML whose offsets were written as character counts instead of UTF-8 byte counts (a known producer bug).</summary>
    private static byte[] CfHtmlWithCharOffsets(string fragment)
    {
        const string tpl = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        int header = string.Format(CultureInfo.InvariantCulture, tpl, 0, 0, 0, 0).Length;
        var pre = "<html><head><title>Café — ünïcode</title></head><body>\r\n<!--StartFragment-->";
        var post = "<!--EndFragment-->\r\n</body></html>";
        int sf = header + pre.Length, ef = sf + fragment.Length, eh = ef + post.Length;
        var doc = string.Format(CultureInfo.InvariantCulture, tpl, header, eh, sf, ef) + pre + fragment + post;
        return Encoding.UTF8.GetBytes(doc);
    }

    [Fact]
    public void CfHtml_ByteOffsets_NonAscii_RoundTrip()
    {
        const string frag = "<p>naïve café — 日本語 ✓</p>";
        Assert.Equal(frag, CfHtml.ExtractFragment(CfHtml.WrapBytes(frag)));
    }

    [Fact]
    public void CfHtml_CharacterOffsets_FallBackToTheFragmentMarkers()
    {
        const string frag = "<p>naïve café — 日本語</p>";
        Assert.Equal(frag, CfHtml.ExtractFragment(CfHtmlWithCharOffsets(frag)));
    }

    [Fact]
    public void CfHtml_CorrectOffsets_WithNestedMarkerComments_AreKept()
    {
        // The copied HTML itself contains marker comments (e.g. pasted Word markup): correct offsets must win.
        const string frag = "<p>a</p><!--StartFragment-->inner<!--EndFragment--><p>tail ü</p>";
        Assert.Equal(frag, CfHtml.ExtractFragment(CfHtml.WrapBytes(frag)));
    }

    [Fact]
    public void CfHtml_CharacterOffsets_WithNestedMarkers_UseTheOuterMarkers()
    {
        const string frag = "<p>ü</p><!--StartFragment-->inner<!--EndFragment--><p>tail ü</p>";
        Assert.Equal(frag, CfHtml.ExtractFragment(CfHtmlWithCharOffsets(frag)));
    }

    [Fact]
    public void CfHtml_OffsetsThatSkipWhitespaceNextToMarkers_AreKept()
    {
        const string tpl = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        int header = string.Format(CultureInfo.InvariantCulture, tpl, 0, 0, 0, 0).Length;
        var pre = Encoding.UTF8.GetBytes("<html><body><!--StartFragment-->  ");
        var body = Encoding.UTF8.GetBytes("<b>é</b>");
        var post = Encoding.UTF8.GetBytes("\r\n<!--EndFragment--></body></html>");
        int sf = header + pre.Length, ef = sf + body.Length, eh = ef + post.Length;
        var doc = Encoding.ASCII.GetBytes(string.Format(CultureInfo.InvariantCulture, tpl, header, eh, sf, ef)).Concat(pre).Concat(body).Concat(post).ToArray();
        Assert.Equal("<b>é</b>", CfHtml.ExtractFragment(doc));
    }

    [Fact]
    public void CfHtml_OffsetsWithoutMarkers_StillUsed()
    {
        const string body = "<b>x</b>";
        var hdr = "Version:0.9\r\nStartHTML:0000000105\r\nEndHTML:0000000113\r\nStartFragment:0000000105\r\nEndFragment:0000000113\r\n";
        Assert.Equal(105, hdr.Length);
        Assert.Equal(body, CfHtml.ExtractFragment(Encoding.UTF8.GetBytes(hdr + body)));
    }

    // ---------------------------------------------------------------- other image formats

    private static readonly byte[] SyntheticGif = Convert.FromBase64String("R0lGODlhAQABAIAAAP///wAAACwAAAAAAQABAAACAkQBADs=");
    private static readonly byte[] SyntheticTiff = [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]; // header + empty IFD

    [Theory]
    [InlineData("GIF")]
    [InlineData("image/gif")]
    public void GifOnlyCopy_IsAnImageCandidate(string name)
    {
        var snap = new FakeClipboard().Add(name, SyntheticGif).Read();
        Assert.True(snap.ImageListed);
        Assert.Equal(name, Assert.Single(snap.Images).Source);
    }

    [Fact]
    public void TiffOnlyCopy_IsAnImageCandidate()
    {
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_TIFF, SyntheticTiff).Read();
        Assert.True(snap.ImageListed);
        Assert.Equal("CF_TIFF", Assert.Single(snap.Images).Source);
    }

    [Fact]
    public void GifIsOnlyAFallback_WhenPngIsPresent()
    {
        var cb = new FakeClipboard().Add(ClipboardFormatIds.Png, Png1x1).Add("GIF", SyntheticGif);
        Assert.Equal("PNG", Assert.Single(cb.Read().Images).Source);
    }
}
