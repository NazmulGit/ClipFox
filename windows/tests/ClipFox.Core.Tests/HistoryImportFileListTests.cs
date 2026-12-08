using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ClipFox.Core;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// History import of file lists stored as CF_HDROP (DROPFILES + paths) -> public.file-url (CF-D02). Only the path list
/// is stored; the listed files are never opened, stat'ed or probed. Synthetic paths only.
public class HistoryImportFileListTests : HistoryImportTestBase
{
    /// DROPFILES header (pFiles, pt, fNC, fWide) + payload.
    internal static byte[] DropFilesRaw(uint offset, bool wide, byte[] payload, int headerSize = 20)
    {
        var b = new byte[headerSize + payload.Length];
        BitConverter.GetBytes(offset).CopyTo(b, 0);
        BitConverter.GetBytes(wide ? 1 : 0).CopyTo(b, 16);
        payload.CopyTo(b, headerSize);
        return b;
    }

    internal static byte[] Ansi(params string[] paths) =>
        DropFilesRaw(20, false, HtmlToMarkdown.Windows1252.GetBytes(string.Concat(paths.Select(p => p + "\0")) + "\0"));

    private (ImportSummary S, ClipStore Store) Run(params (string Text, byte[] Drop)[] rows)
    {
        using var f = new SourceFixture(Dir);
        foreach (var (text, drop) in rows)
        {
            var id = f.Row(text);
            f.Data(id, "CF_HDROP", drop);
        }
        f.Dispose();
        var store = ClipStore.InMemory();
        return (HistoryImport.ImportDetailed(f.Path, store, new ImportOptions()), store);
    }

    private static string Urls(ClipStore store, long id) => Encoding.UTF8.GetString(store.Data(id, ClipTypes.FileUrl)!);

    // ---- mapping

    [Fact]
    public void WideList_IsStoredAsFileUrls_AndRoundTrips()
    {
        string[] paths = [@"C:\SYNTHETIC\a.txt", @"D:\SYNTHETIC dir\b c.png", @"E:\SYNTHETIC\%41.txt"];
        var (s, store) = Run(("", DropFiles.Build(paths)));
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            var c = store.Clips(new ClipFilter { Limit = 0 }).Single();
            Assert.Equal([ClipTypes.FileUrl], store.Formats(c.Id).Select(x => x.Type));
            Assert.Equal("file:///C:/SYNTHETIC/a.txt\nfile:///D:/SYNTHETIC%20dir/b%20c.png\nfile:///E:/SYNTHETIC/%2541.txt", Urls(store, c.Id));
            Assert.Equal(paths, FileUrls.Split(Urls(store, c.Id)));
            Assert.Equal(paths, Urls(store, c.Id).Split('\n').Select(u => FileUrls.ToPath(u)));
            Assert.Equal("Copied File(s) - a.txt, b c.png, %41.txt", c.Text);
            Assert.Equal(HistoryImport.ImportedSourceApp, c.SourceApp);
        }
    }

    [Fact]
    public void NarrowAnsiList_IsDecodedAsWindows1252()
    {
        var (s, store) = Run(("SYNTHETIC-ANSI", Ansi(@"C:\SYNTHETIC\café.txt", @"C:\SYNTHETIC\b.txt")));
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            var c = store.Clips(new ClipFilter { Limit = 0 }).Single();
            Assert.Equal([@"C:\SYNTHETIC\café.txt", @"C:\SYNTHETIC\b.txt"], FileUrls.Split(Urls(store, c.Id)));
        }
    }

    [Fact]
    public void UncPaths_AreKept()
    {
        var (_, store) = Run(("SYNTHETIC-UNC", DropFiles.Build([@"\\synthetic-server\share\dir\f.txt", @"\\?\UNC\synthetic-server\share\g.txt"])));
        using (store)
        {
            var c = store.Clips(new ClipFilter { Limit = 0 }).Single();
            Assert.Equal("file://synthetic-server/share/dir/f.txt\nfile://synthetic-server/share/g.txt", Urls(store, c.Id));
            Assert.Equal([@"\\synthetic-server\share\dir\f.txt", @"\\synthetic-server\share\g.txt"], FileUrls.Split(Urls(store, c.Id)));
        }
    }

    [Fact]
    public void TextAndFiles_KeepBoth_InCaptureOrder()
    {
        using var f = new SourceFixture(Dir);
        var id = f.Row("SYNTHETIC-BOTH");
        f.Data(id, "CF_HDROP", DropFiles.Build([@"C:\SYNTHETIC\x.txt"]));
        f.Data(id, "CF_UNICODETEXT", Utf16(@"C:\SYNTHETIC\x.txt"));
        f.Data(id, "CF_HDROP", DropFiles.Build([@"C:\SYNTHETIC\other.txt"]));
        f.Dispose();
        using var store = ClipStore.InMemory();
        var s = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        var c = store.Clips(new ClipFilter { Limit = 0 }).Single();
        Assert.Equal([ClipTypes.PlainText, ClipTypes.FileUrl], store.Formats(c.Id).Select(x => x.Type));
        Assert.Equal("file:///C:/SYNTHETIC/x.txt", Urls(store, c.Id));
        Assert.Equal(1, s.FormatsSkippedByReason[ImportSkipReasons.Redundant]);
    }

    // ---- hostile DROPFILES

    public static TheoryData<string> BadLists => ["offset-0", "offset-19", "offset-at-length", "offset-past-length", "offset-ffffffff", "offset-negative-int",
        "too-short", "empty-list", "control-char", "newline-in-path", "relative-only", "entry-cap"];

    private static byte[] BadList(string kind)
    {
        var wide = Encoding.Unicode.GetBytes(@"C:\SYNTHETIC\a.txt" + "\0\0");
        return kind switch
        {
            "offset-0" => DropFilesRaw(0, true, wide),
            "offset-19" => DropFilesRaw(19, true, wide),
            "offset-at-length" => DropFilesRaw((uint)(20 + wide.Length), true, wide),
            "offset-past-length" => DropFilesRaw(10_000, true, wide),
            "offset-ffffffff" => DropFilesRaw(0xFFFFFFFF, true, wide),
            "offset-negative-int" => DropFilesRaw(0x80000000, true, wide),
            "too-short" => [20, 0, 0, 0, 1],
            "empty-list" => DropFilesRaw(20, true, [0, 0, 0, 0]),
            "control-char" => DropFiles.Build([@"C:\SYNTHETIC\a" + "\u0001" + "b.txt"]),
            "newline-in-path" => DropFiles.Build([@"C:\SYNTHETIC\a.txt", "C:\\SYNTHETIC\\b\nfile:///C:/injected.txt"]),
            "relative-only" => DropFiles.Build([@"SYNTHETIC\relative.txt", "x.txt"]),
            _ => DropFilesRaw(20, true, Encoding.Unicode.GetBytes(string.Concat(Enumerable.Repeat("C:\\a\0", DropFiles.MaxEntries + 5)) + "\0")),
        };
    }

    [Theory]
    [MemberData(nameof(BadLists))]
    public void MalformedFileLists_AreSkipped_NotFatal(string kind)
    {
        var (s, store) = Run(("SYNTHETIC-" + kind, BadList(kind)), ("SYNTHETIC-GOOD", DropFiles.Build([@"C:\SYNTHETIC\good.txt"])));
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            // A list of DropFiles.MaxEntries entries is bigger than MaxFileListBytes: the size cap stops it before parsing.
            Assert.Equal(1, s.SkippedByReason[kind == "entry-cap" ? ImportSkipReasons.BlobTooLarge : ImportSkipReasons.MalformedFileList]);
            Assert.Equal("SYNTHETIC-GOOD", store.Clips(new ClipFilter { Limit = 0 }).Single().Text);
            HistoryImportHardeningTests.AssertContentFree(s.ToUserMessage());
        }
    }

    [Fact]
    public void EntryCapList_IsRejectedByTheParserToo()
    {
        Assert.True(BadList("entry-cap").Length > WindowsFormatMapping.MaxFileListBytes);
        Assert.Null(WindowsFormatMapping.ConvertFileList(BadList("entry-cap")));   // second line of defence
    }

    [Fact]
    public void OddLengthWidePayload_AndMissingTerminator_AreParsedSafely()
    {
        var odd = DropFilesRaw(20, true, [.. Encoding.Unicode.GetBytes(@"C:\SYNTHETIC\odd.txt" + "\0\0"), 0x41]);
        var unterminated = DropFilesRaw(20, true, Encoding.Unicode.GetBytes(@"C:\SYNTHETIC\open.txt"));
        var (s, store) = Run(("SYNTHETIC-ODD", odd), ("SYNTHETIC-OPEN", unterminated));
        using (store)
        {
            Assert.Equal(2, s.ClipsImported);
            var all = store.Clips(new ClipFilter { Limit = 0 });
            Assert.Equal([@"C:\SYNTHETIC\odd.txt"], FileUrls.Split(Urls(store, all.Single(c => c.Text == "SYNTHETIC-ODD").Id)));
            Assert.Equal([@"C:\SYNTHETIC\open.txt"], FileUrls.Split(Urls(store, all.Single(c => c.Text == "SYNTHETIC-OPEN").Id)));
        }
    }

    // ---- the listed files are never touched

    [Fact]
    public void ListedPaths_AreNeverAccessed()
    {
        // A missing drive and an unresolvable UNC host: any stat / open would fail or wait for the network.
        string[] paths = [@"Q:\SYNTHETIC-NOPE\missing.txt", @"\\synthetic-no-such-host.invalid\share\x.txt"];
        var sw = Stopwatch.StartNew();
        var (s, store) = Run(("SYNTHETIC-UNREACHABLE", DropFiles.Build(paths)));
        sw.Stop();
        using (store)
        {
            Assert.Equal(1, s.ClipsImported);
            Assert.Equal(paths, FileUrls.Split(Urls(store, store.Clips(new ClipFilter { Limit = 0 }).Single().Id)));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"import took {sw.Elapsed}");
        }
    }

    /// Additional evidence: no file-system API appears in the import code except where the chosen database is opened
    /// (SourceDatabase.cs), and the conversion helpers it calls for file lists are pure string code.
    [Fact]
    public void ImportSources_HaveNoFileSystemCalls_OutsideTheSourceOpener()
    {
        var core = Path.Combine(TestUtil.FixturesDir, "..", "..", "..", "src", "ClipFox.Core");
        var fs = new Regex(@"\b(File|Directory|FileInfo|DirectoryInfo|FileStream|DriveInfo|FileSystemInfo)\s*[.(]|\bnew\s+(FileInfo|DirectoryInfo|FileStream|DriveInfo)\b");
        var checkedFiles = new[] { "Import/HistoryImport.cs", "Import/WindowsFormatMapping.cs", "Import/ImportOptions.cs", "Import/ImportSummary.cs",
            "Clipboard/DropFiles.cs", "Clipboard/FileUrls.cs" };
        foreach (var rel in checkedFiles)
        {
            var lines = File.ReadAllLines(Path.Combine(core, rel));
            for (var n = 0; n < lines.Length; n++)
            {
                var code = lines[n].Split("//")[0];
                Assert.False(fs.IsMatch(code), $"{rel}:{n + 1} uses a file-system API: {lines[n].Trim()}");
            }
        }
        // The opener touches only the chosen path and its own -wal / -shm names.
        var opener = File.ReadAllLines(Path.Combine(core, "Import/SourceDatabase.cs")).Select(l => l.Split("//")[0]).Where(l => fs.IsMatch(l)).ToList();
        Assert.All(opener, l => Assert.Matches(@"File\.Exists\(path( \+ ""-(wal|shm)"")?\)|new FileStream\(path,", l));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(core, "Import"), "*.cs"));
    }

    // ---- idempotency

    [Fact]
    public void SecondImport_AddsNoFileClips_AtTopLevelOrInGroups()
    {
        using var f = new SourceFixture(Dir);
        var g = f.Group("SYNTHETIC-FILES");
        var a = f.Row("SYNTHETIC-TOP"); f.Data(a, "CF_HDROP", DropFiles.Build([@"C:\SYNTHETIC\1.txt"]));
        var b = f.Row("SYNTHETIC-IN-GROUP", parent: g); f.Data(b, "CF_HDROP", DropFiles.Build([@"C:\SYNTHETIC\2.txt", @"C:\SYNTHETIC\3.txt"]));
        f.Dispose();
        using var store = ClipStore.InMemory();
        Assert.Equal(2, HistoryImport.ImportDetailed(f.Path, store, new ImportOptions()).ClipsImported);
        var second = HistoryImport.ImportDetailed(f.Path, store, new ImportOptions());
        Assert.Equal(0, second.ClipsImported);
        Assert.Equal(2, second.Duplicates);
        Assert.Equal(2, store.Count(new ClipFilter { Limit = 0 }));
    }
}
