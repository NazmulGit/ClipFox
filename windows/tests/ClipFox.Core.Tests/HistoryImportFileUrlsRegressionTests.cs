using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// Pins FileUrls.ToPath around the host handling changed by the CS8600 fix (FileUrls.cs, nullable unescaped host).
/// Run before and after the fix: identical results prove the fix changes no behaviour. Synthetic strings only;
/// ToPath is pure string work (no file-system access).
public class HistoryImportFileUrlsRegressionTests
{
    [Theory]
    [InlineData("file://ser%76er/share/x.txt", @"\\server\share\x.txt")]          // host with percent escapes (UNC)
    [InlineData("file://SYNTHETIC-HOST/share/a%20b", @"\\SYNTHETIC-HOST\share\a b")]
    [InlineData("file://localhost/C:/x/y.txt", @"C:\x\y.txt")]                      // localhost = local path
    [InlineData("file://LOCALHOST/C:/x", @"C:\x")]
    [InlineData("file:///C:/a%20b/x", @"C:\a b\x")]                                // empty host
    [InlineData("file:////server/share/x", @"\\server\share\x")]                   // four-slash UNC
    [InlineData("file:///C:/x/y.txt", @"C:\x\y.txt")]                               // drive path
    [InlineData("file:///C|/x", @"C:\x")]
    [InlineData("file:///C:", @"C:\")]
    [InlineData("file:///Users/synthetic/b.txt", "/Users/synthetic/b.txt")]         // POSIX path
    [InlineData("file://a%zz/share", @"\\a%zz\share")]                             // '%' without two hex digits stays literal
    public void ToPath_KnownForms(string url, string expected) => Assert.Equal(expected, FileUrls.ToPath(url));

    [Theory]
    [InlineData("file://%FF/share/x")]       // invalid UTF-8 escape in the host
    [InlineData("file://ser%C3/share/x")]    // truncated UTF-8 sequence in the host
    [InlineData("file://a%00b/share/x")]     // NUL in the host
    [InlineData("file:///C:/a%00b")]         // NUL in the path
    [InlineData("file:///C:/%FF")]           // invalid escape in the path
    [InlineData("file:relative")]            // not absolute
    [InlineData("https://example.com/x")]    // not a file URL
    [InlineData("")]
    [InlineData("   ")]
    public void ToPath_Rejects(string url) => Assert.Null(FileUrls.ToPath(url));
}
