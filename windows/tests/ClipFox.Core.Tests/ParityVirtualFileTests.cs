using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// CF-I0 parity row F13: virtual files (FileGroupDescriptorW + FileContents). The OLE reader is a fake; descriptor
/// parsing, file-name sanitising, the caps, the cache folder and its sweep are Core and run on real files under the
/// test directory (%CLIPFOX_TEST_TMP%). https://learn.microsoft.com/windows/win32/api/shlobj_core/ns-shlobj_core-filedescriptorw
/// </summary>
public class ParityVirtualFileTests : IDisposable
{
    private readonly string _dir = FakeClipboard.NewTestDir();
    private string CacheRoot => Path.Combine(_dir, "VirtualFiles");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---------------------------------------------------------------- fixtures

    private const uint FD_ATTRIBUTES = 0x4, FD_FILESIZE = 0x40, FD_UNICODE = 0x80000000, FILE_ATTRIBUTE_DIRECTORY = 0x10;

    /// <summary>FILEGROUPDESCRIPTORW: cItems + FILEDESCRIPTORW[cItems] (592 bytes each; cFileName at offset 72, WCHAR[260]).</summary>
    internal static byte[] Descriptor(params (string Name, bool Dir, long? Size)[] items)
    {
        var b = new byte[4 + 592 * items.Length];
        BitConverter.GetBytes((uint)items.Length).CopyTo(b, 0);
        for (int i = 0; i < items.Length; i++)
        {
            int o = 4 + 592 * i;
            uint flags = FD_UNICODE | FD_ATTRIBUTES | (items[i].Size is null ? 0 : FD_FILESIZE);
            BitConverter.GetBytes(flags).CopyTo(b, o);
            BitConverter.GetBytes(items[i].Dir ? FILE_ATTRIBUTE_DIRECTORY : 0x80u).CopyTo(b, o + 36);
            if (items[i].Size is { } sz)
            {
                BitConverter.GetBytes((uint)(sz >> 32)).CopyTo(b, o + 64);
                BitConverter.GetBytes((uint)sz).CopyTo(b, o + 68);
            }
            var name = Encoding.Unicode.GetBytes(items[i].Name);
            Array.Copy(name, 0, b, o + 72, Math.Min(name.Length, 518));
        }
        return b;
    }

    private sealed class FakeContents(Dictionary<int, byte[]?> data) : IVirtualFileContents
    {
        public List<(int Index, long Cap)> Calls { get; } = new();
        public byte[]? Read(int index, long cap, out bool oversize)
        {
            Calls.Add((index, cap));
            oversize = false;
            if (!data.TryGetValue(index, out var d)) throw new InvalidOperationException("synthetic source failure");
            if (d is null) return null;
            if (d.Length > cap) { oversize = true; return null; }
            return d;
        }
    }

    private static ClipboardSnapshot ReadDescriptor(byte[] descriptor, bool enabled = true) =>
        new FakeClipboard().Add(ClipboardFormatIds.FileGroupDescriptorW, descriptor).Add(ClipboardFormatIds.FileContents, null)
            .Read(new ClipboardReadOptions { ReadVirtualFiles = enabled });

    private static List<string> AllFiles(string root) =>
        Directory.Exists(root) ? Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).ToList() : [];

    // ---------------------------------------------------------------- descriptor

    [Fact]
    public void F13_Descriptor_IsParsed()
    {
        var entries = FileGroupDescriptor.Parse(Descriptor(("folder", true, null), (@"folder\日本 🦊.txt", false, 5), ("b.bin", false, null)));
        Assert.Equal(3, entries.Count);
        Assert.True(entries[0].IsDirectory);
        Assert.Equal(@"folder\日本 🦊.txt", entries[1].Name);
        Assert.Equal(5, entries[1].Size);
        Assert.Null(entries[2].Size);
        Assert.Equal(2, entries[2].Index);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("truncated")]
    [InlineData("tiny")]
    public void F13_MalformedDescriptor_IsBounded_AndNeverThrows(string kind)
    {
        var d = Descriptor(("a.txt", false, 1), ("b.txt", false, 1));
        byte[] bad = kind switch
        {
            "count" => [.. BitConverter.GetBytes(0xFFFFFFFFu), .. d[4..]],
            "truncated" => d[..700],
            _ => [1, 0],
        };
        var entries = FileGroupDescriptor.Parse(bad);
        Assert.True(entries.Count <= 1);
    }

    [Fact]
    public void F13_OffByDefault_TheDescriptorIsNotRead()
    {
        Assert.False(new AppSettings().CaptureVirtualFiles);
        var cb = new FakeClipboard().Add(ClipboardFormatIds.FileGroupDescriptorW, Descriptor(("a.txt", false, 1))).Add(ClipboardFormatIds.FileContents, null);
        var snap = cb.Read();
        Assert.Null(snap.VirtualFiles);
        Assert.DoesNotContain(cb.RegisterFormat(ClipboardFormatIds.FileGroupDescriptorW), cb.Reads);
    }

    [Fact]
    public void F13_RealFileListWins_OverVirtualFiles()
    {
        var snap = new FakeClipboard().Add(ClipboardFormatIds.CF_HDROP, DropFiles.Build([@"C:\synthetic\real.txt"]))
            .Add(ClipboardFormatIds.FileGroupDescriptorW, Descriptor(("a.txt", false, 1)))
            .Read(new ClipboardReadOptions { ReadVirtualFiles = true });
        Assert.Null(snap.VirtualFiles);
    }

    // ---------------------------------------------------------------- names

    [Theory]
    [InlineData(@"..\..\Windows\evil.dll", @"Windows\evil.dll")]
    [InlineData(@"C:\Users\x\a.txt", @"C\Users\x\a.txt")]
    [InlineData(@"\\server\share\x.txt", @"server\share\x.txt")]
    [InlineData("a/b/../c.txt", @"a\b\c.txt")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("com1.log", "_com1.log")]
    [InlineData("LPT9", "_LPT9")]
    [InlineData("trailing dots... ", "trailing dots")]
    [InlineData("bad<>:\"|?*\u0001name.txt", "badname.txt")]
    [InlineData("日本 🦊 עברית e\u0301.txt", "日本 🦊 עברית e\u0301.txt")]
    public void F13_Names_AreSanitised(string raw, string expected) =>
        Assert.Equal(expected, string.Join('\\', VirtualFileNames.Sanitize(raw)!));

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(@"\\..\.\")]
    [InlineData("::??")]
    public void F13_NamesWithNothingLeft_AreRejected(string raw) => Assert.Null(VirtualFileNames.Sanitize(raw));

    [Fact]
    public void F13_LongNames_AreShortened_KeepingTheExtension()
    {
        var seg = VirtualFileNames.Sanitize(new string('x', 400) + ".docx")!.Single();
        Assert.True(seg.Length <= VirtualFileNames.MaxSegmentChars);
        Assert.EndsWith(".docx", seg);
        var deep = VirtualFileNames.Sanitize(string.Join('\\', Enumerable.Range(0, 30).Select(i => "d" + i)) + @"\f.txt")!;
        Assert.True(deep.Count <= VirtualFileNames.MaxDepth);
        Assert.Equal("f.txt", deep[^1]);
    }

    // ---------------------------------------------------------------- materialise

    [Fact]
    public void F13_VirtualFiles_AreCopiedToTheCache_AndPastedBackAsCfHdrop()
    {
        var snap = ReadDescriptor(Descriptor(("mail", true, null), (@"mail\attachment 日本.txt", false, 5), ("photo.png", false, null)));
        Assert.Equal(3, snap.VirtualFiles!.Count);
        var cache = new VirtualFileCache(CacheRoot);
        var reader = new FakeContents(new() { [1] = Encoding.UTF8.GetBytes("hello"), [2] = [0x89, 0x50] });
        Assert.True(cache.Materialize(snap, reader, new VirtualFileLimits()));

        var folder = Path.Combine(cache.Root, snap.VirtualFileFolder!);
        Assert.Equal([Path.Combine(folder, "mail"), Path.Combine(folder, "photo.png")], snap.Files);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(folder, "mail", "attachment 日本.txt")));

        var built = SnapshotConvert.Convert(snap, 500, null);
        Assert.Equal([ClipTypes.FileUrl, ClipTypes.VirtualFileCachePrefix + snap.VirtualFileFolder], built.Formats.Select(f => f.Type));
        Assert.True(ClipTypes.IsLocalOnly(built.Formats[1].Type));
        var payload = PasteBuilder.Build([PasteClip.Load(built.Formats)], PasteFormat.Original, null, new PasteBuildOptions())!;
        var plan = ClipboardWritePlan.Build(payload, new FakeClipboard().RegisterFormat, null);
        Assert.Equal(snap.Files, DropFiles.Parse(plan.Single(i => i.Format == ClipboardFormatIds.CF_HDROP).Data));

        // ClipFox's own paste of the cached files is not captured again.
        Assert.Equal("own write", FakeClipboard.FromPlan(payload).Read(new ClipboardReadOptions { ReadVirtualFiles = true }).IgnoreReason);
    }

    [Fact]
    public void F13_HostileNames_NeverEscapeTheCacheFolder_AndCollisionsAreDeduped()
    {
        var snap = ReadDescriptor(Descriptor((@"..\..\..\escape.txt", false, 1), (@"C:\Windows\win.ini", false, 1), ("A.TXT", false, 1), ("a.txt", false, 1), ("CON", false, 1)));
        var cache = new VirtualFileCache(CacheRoot);
        Assert.True(cache.Materialize(snap, new FakeContents(Enumerable.Range(0, 5).ToDictionary(i => i, i => (byte[]?)[(byte)i])), new VirtualFileLimits()));
        var all = AllFiles(_dir);
        var folder = Path.GetFullPath(Path.Combine(CacheRoot, snap.VirtualFileFolder!)) + Path.DirectorySeparatorChar;
        Assert.All(all.Where(File.Exists), f => Assert.StartsWith(folder, Path.GetFullPath(f)));
        Assert.Contains(snap.Files!, f => f.EndsWith("A (2).txt", StringComparison.Ordinal) || f.EndsWith("a (2).txt", StringComparison.Ordinal));
        Assert.Contains(snap.Files!, f => f.EndsWith("_CON", StringComparison.Ordinal));
        Assert.Equal(5, all.Count(File.Exists));
    }

    [Fact]
    public void F13_Caps_PerFile_Count_PerClip_AndCache()
    {
        var limits = new VirtualFileLimits { MaxFiles = 4, PerFileBytes = 10, PerClipBytes = 15, CacheBytes = 1000 };
        var items = Enumerable.Range(0, 6).Select(i => ($"f{i}.bin", false, (long?)(i == 0 ? 100 : null))).ToArray();
        var snap = ReadDescriptor(Descriptor(items));
        var reader = new FakeContents(new() { [0] = new byte[100], [1] = new byte[11], [2] = new byte[8], [3] = new byte[8], [4] = new byte[1], [5] = new byte[1] });
        var notes = new List<string>();
        Assert.True(new VirtualFileCache(CacheRoot).Materialize(snap, reader, limits, notes.Add));
        Assert.DoesNotContain(reader.Calls, c => c.Index == 0);                          // declared size over the cap: not even read
        Assert.All(reader.Calls, c => Assert.True(c.Cap <= limits.PerFileBytes));         // every read is bounded
        Assert.Equal(["f2.bin"], snap.Files!.Select(Path.GetFileName));                   // f1 oversize, f3 over the per-clip total
        Assert.Contains(reader.Calls, c => c.Index == 3 && c.Cap == 7);                  // 15 per clip - 8 already copied
        Assert.Contains(notes, n => n.Contains("more than 4"));
        Assert.True(reader.Calls.Count <= limits.MaxFiles);
    }

    [Fact]
    public void F13_FullCache_RecordsNothing()
    {
        Directory.CreateDirectory(Path.Combine(CacheRoot, "old"));
        File.WriteAllBytes(Path.Combine(CacheRoot, "old", "x.bin"), new byte[200]);
        var snap = ReadDescriptor(Descriptor(("a.txt", false, 1)));
        var notes = new List<string>();
        Assert.False(new VirtualFileCache(CacheRoot).Materialize(snap, new FakeContents(new() { [0] = [1] }), new VirtualFileLimits { CacheBytes = 100 }, notes.Add));
        Assert.Null(snap.Files);
        Assert.Contains(notes, n => n.Contains("cache is full"));
    }

    [Fact]
    public void F13_SourceFailures_SkipThatFile_AndAnEmptyResultLeavesNoFolder()
    {
        var snap = ReadDescriptor(Descriptor(("a.txt", false, null), ("b.txt", false, null)));
        Assert.False(new VirtualFileCache(CacheRoot).Materialize(snap, new FakeContents(new() { [1] = null }), new VirtualFileLimits()));
        Assert.Null(snap.Files);
        Assert.Empty(AllFiles(CacheRoot));
    }

    // ---------------------------------------------------------------- sweep

    [Fact]
    public void F13_Sweep_RemovesFoldersOfDeletedClips_KeepsReferencedLockedAndRecentOnes()
    {
        var cache = new VirtualFileCache(CacheRoot);
        foreach (var name in new[] { "keep", "locked", "orphan", "fresh" })
        {
            Directory.CreateDirectory(Path.Combine(CacheRoot, name));
            File.WriteAllText(Path.Combine(CacheRoot, name, "f.txt"), name);
        }
        var old = DateTime.UtcNow - TimeSpan.FromHours(1);
        foreach (var name in new[] { "keep", "locked", "orphan" }) Directory.SetCreationTimeUtc(Path.Combine(CacheRoot, name), old);

        using var store = new ClipStore(Path.Combine(_dir, "ClipFox.db"));
        long Clip(string folder) => store.AddClip([new ClipFormat(ClipTypes.FileUrl, Encoding.UTF8.GetBytes(FileUrls.Join([Path.Combine(CacheRoot, folder, "f.txt")]))),
            new ClipFormat(ClipTypes.VirtualFileCachePrefix + folder, Encoding.UTF8.GetBytes(folder))], folder, "test").Id;
        var keepId = Clip("keep");
        var lockedId = Clip("locked");
        store.VaultKey = new byte[32];
        Assert.Equal(1, store.Lock([lockedId]));
        store.VaultKey = null;                                         // locked and the vault closed: the type is still visible

        Assert.Equal(1, cache.Sweep(store, DateTimeOffset.UtcNow));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, "orphan")));
        Assert.True(Directory.Exists(Path.Combine(CacheRoot, "keep")));
        Assert.True(Directory.Exists(Path.Combine(CacheRoot, "locked")));
        Assert.True(Directory.Exists(Path.Combine(CacheRoot, "fresh")));   // within the grace period (capture in progress)

        store.Delete([keepId]);
        Assert.Equal(1, cache.Sweep(store, DateTimeOffset.UtcNow));
        Assert.False(Directory.Exists(Path.Combine(CacheRoot, "keep")));
    }

    [Fact]
    public void F13_Sweep_IsBounded_AndIgnoresFilesOutsideFolders()
    {
        var cache = new VirtualFileCache(CacheRoot);
        for (int i = 0; i < 10; i++) Directory.CreateDirectory(Path.Combine(CacheRoot, "o" + i));
        foreach (var d in Directory.GetDirectories(CacheRoot)) Directory.SetCreationTimeUtc(d, DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(Path.Combine(CacheRoot, "stray.txt"), "x");
        Assert.Equal(4, cache.Sweep(new HashSet<string>(), DateTimeOffset.UtcNow, maxDeletes: 4));
        Assert.Equal(6, Directory.GetDirectories(CacheRoot).Length);
        Assert.True(File.Exists(Path.Combine(CacheRoot, "stray.txt")));
        Assert.Equal(0, new VirtualFileCache(Path.Combine(_dir, "missing")).Sweep(new HashSet<string>(), DateTimeOffset.UtcNow));
    }

    [Fact]
    public void F13_StoreListsCacheReferences_WithoutTheVaultKey()
    {
        using var store = ClipStore.InMemory();
        store.AddClip([TestUtil.Text("x"), new ClipFormat(ClipTypes.VirtualFileCachePrefix + "abc", [1])], "x", "t");
        store.AddClip([TestUtil.Text("y"), new ClipFormat(ClipTypes.VirtualFileCachePrefix + "abc", [1])], "y", "t");
        Assert.Equal([ClipTypes.VirtualFileCachePrefix + "abc"], store.TypesWithPrefix(ClipTypes.VirtualFileCachePrefix));
        Assert.Empty(store.TypesWithPrefix("com.clipfox.none."));
    }
    [Fact]
    public void F13_SizeCap_NeverDropsTheCacheMarker_SoTheSweepKeepsTheFiles()
    {
        var formats = new List<ClipFormat>
        {
            new(ClipTypes.FileUrl, Encoding.UTF8.GetBytes("file:///D:/x/a.txt")),
            new(ClipTypes.VirtualFileCachePrefix + "abc", Encoding.UTF8.GetBytes("abc")),
            new(ClipTypes.Emf, new byte[100]),
        };
        Assert.True(SnapshotConvert.FitToMaxSize(formats, 40));                         // the EMF goes, the marker stays
        Assert.Equal([ClipTypes.FileUrl, ClipTypes.VirtualFileCachePrefix + "abc"], formats.Select(f => f.Type));
        // Still too large with the marker: the clip is rejected rather than stored without it (the sweep would delete its files).
        Assert.False(SnapshotConvert.FitToMaxSize(formats, 19));
        Assert.Contains(formats, f => f.Type.StartsWith(ClipTypes.VirtualFileCachePrefix, StringComparison.Ordinal));
    }
}
