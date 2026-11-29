using System.Text;
using System.Text.Json;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// Cross-platform .dmsync compatibility with the macOS app.
///  - Fixtures/mac-snapshot.dmsync + .json were produced by the macOS Swift SyncEngine (windows/scripts/sync-compat).
///  - Fixtures/win-snapshot.dmsync + .json are produced by this C# engine (set CLIPFOX_WRITE_FIXTURES=1 to rewrite them)
///    and are verified with the Swift codec by windows/scripts/verify-sync-compat.sh.
public class SyncCompatTests
{
    /// Same passphrase as windows/scripts/sync-compat/main.swift (non-ASCII on purpose).
    internal const string FixturePassphrase = "Grüße-Füchse cross-platform 🦊";
    internal const int FixtureIterations = 100_000;

    private static string Fixture(string name) => Path.Combine(TestUtil.FixturesDir, name);

    private static SyncSnapshot ReadJson(string name) =>
        JsonSerializer.Deserialize<SyncSnapshot>(File.ReadAllBytes(Fixture(name)))!;

    private static void AssertSame(SyncSnapshot expected, SyncSnapshot actual)
    {
        Assert.Equal(expected.DeviceId, actual.DeviceId);
        Assert.Equal(expected.DeviceName, actual.DeviceName);
        Assert.Equal(expected.CreatedAt, actual.CreatedAt);
        Assert.Equal(expected.Groups.Count, actual.Groups.Count);
        for (var i = 0; i < expected.Groups.Count; i++)
        {
            Assert.Equal(expected.Groups[i].Uid, actual.Groups[i].Uid);
            Assert.Equal(expected.Groups[i].Name, actual.Groups[i].Name);
            Assert.Equal(expected.Groups[i].ParentUid, actual.Groups[i].ParentUid);
        }
        Assert.Equal(expected.Clips.Count, actual.Clips.Count);
        for (var i = 0; i < expected.Clips.Count; i++)
        {
            var e = expected.Clips[i];
            var a = actual.Clips[i];
            Assert.Equal(e.ContentHash, a.ContentHash);
            Assert.Equal(e.Date, a.Date);
            Assert.Equal(e.LastPasteDate, a.LastPasteDate);
            Assert.Equal(e.Description, a.Description);
            Assert.Equal(e.QuickPasteText, a.QuickPasteText);
            Assert.Equal(e.NeverAutoDelete, a.NeverAutoDelete);
            Assert.Equal(e.StickyTop, a.StickyTop);
            Assert.Equal(e.StickyLast, a.StickyLast);
            Assert.Equal(e.GroupUid, a.GroupUid);
            Assert.Equal(e.Formats.Select(f => f.Type), a.Formats.Select(f => f.Type));
            for (var k = 0; k < e.Formats.Count; k++) Assert.Equal(e.Formats[k].Data, a.Formats[k].Data);
        }
    }

    [Fact]
    public void DecodesMacProducedSnapshotExactly()
    {
        var blob = File.ReadAllBytes(Fixture("mac-snapshot.dmsync"));
        var header = SyncCodec.ParseHeader(blob);
        Assert.Equal(FixtureIterations, header.Iterations);
        var snap = SyncCodec.Open(blob, FixturePassphrase);
        var expected = ReadJson("mac-snapshot.json");
        AssertSame(expected, snap);
        Assert.Equal("Fixture Mac", snap.DeviceName);
        Assert.Equal(4, snap.Clips.Count);
        Assert.StartsWith("Hello from macOS 👋", snap.Clips[0].Description);
        // contentHash definition is identical on both platforms
        foreach (var c in snap.Clips)
            Assert.Equal(c.ContentHash, SyncHash.ContentHash(c.Formats.Select(f => new ClipFormat(f.Type, f.Data))));
        // NFC: the same passphrase typed decomposed opens it too
        Assert.Equal(snap.Clips.Count, SyncCodec.Open(blob, FixturePassphrase.Normalize(NormalizationForm.FormD)).Clips.Count);
        Assert.Throws<SyncException>(() => SyncCodec.Open(blob, "not the fixture passphrase"));
    }

    [Fact]
    public void MacSnapshotMergesIntoWindowsStore()
    {
        var snap = SyncCodec.Open(File.ReadAllBytes(Fixture("mac-snapshot.dmsync")), FixturePassphrase);
        using var store = ClipStore.InMemory();
        var engine = new SyncEngine(store, new SyncOptions { Iterations = FixtureIterations });
        var m = engine.Merge(snap);
        Assert.Equal(4, m.Imported);
        Assert.Equal(2, m.GroupsCreated);
        var hello = store.Clips(new ClipFilter { Limit = 0 }).Single(c => c.Text.StartsWith("Hello from macOS", StringComparison.Ordinal));
        Assert.True(hello.DontAutoDelete);
        Assert.Equal("hi", hello.QuickPasteText);
        Assert.NotEqual(ClipConstants.StickySentinel, hello.StickyClipGroupOrder);
        Assert.Equal("Sub group", store.Clip(hello.ParentId)!.Text);
        // pushing back from Windows keeps the Mac's hashes, so the Mac imports nothing new
        Assert.Equal(snap.Clips.Select(c => c.ContentHash).Order(), engine.MakeSnapshot().Clips.Select(c => c.ContentHash).Order());
    }

    internal static SyncSnapshot WindowsSnapshot()
    {
        SyncClip Clip(List<SyncFormat> formats, double date, double last, string desc, string qp = "", bool keep = false,
            bool top = false, bool lastSticky = false, string? group = null) => new()
        {
            ContentHash = SyncHash.ContentHash(formats.Select(f => new ClipFormat(f.Type, f.Data))),
            Date = date, LastPasteDate = last, Description = desc, QuickPasteText = qp, NeverAutoDelete = keep,
            StickyTop = top, StickyLast = lastSticky, GroupUid = group, Formats = formats,
        };
        var text = "Hello from Windows 🪟 — Grüße, naïve café, 日本語 \"quotes\" </script> \\ backslash";
        var sb = new StringBuilder();
        var rng = new SplitMix64(99);
        string[] words = ["clip", "fox", "sync", "notes", "Windows", "paste", "board", "tray", "hotkey", "ünïcödé", "中文"];
        while (Encoding.UTF8.GetByteCount(sb.ToString()) < 70_000) sb.Append(words[rng.Next() % (ulong)words.Length]).Append(rng.Next() % 9 == 0 ? "\r\n" : " ");
        var png = new byte[900];
        for (var i = 0; i < png.Length; i++) png[i] = (byte)(rng.Next() >> 13);
        var longText = sb.ToString();
        return new SyncSnapshot
        {
            DeviceId = "A1B2C3D4-E5F6-4711-8899-AABBCCDDEEFF",
            DeviceName = "Fixture PC",
            CreatedAt = 1_764_100_000.75,
            Groups = [new SyncGroup("g3", "Projects"), new SyncGroup("g7", "Nested", "g3")],
            Clips =
            [
                Clip([new(ClipTypes.PlainText, Encoding.UTF8.GetBytes(text)), new(ClipTypes.Html, "<p><i>Hello</i> from Windows</p>"u8.ToArray())],
                    1_764_090_000, 1_764_095_000.5, text, "win", keep: true, top: true, group: "g7"),
                Clip([new(ClipTypes.Png, png)], 1_764_080_000, 1_764_080_000, "PNG Image", lastSticky: true),
                Clip([new(ClipTypes.PlainText, "tab\there\r\nnew line"u8.ToArray()), new(ClipTypes.Rtf, "{\\rtf1\\ansi tab\\tab here\\par}"u8.ToArray())],
                    1_764_070_000, 1_764_070_500, "tab\there\r\nnew line", group: "g3"),
                Clip([new(ClipTypes.PlainText, Encoding.UTF8.GetBytes(longText))], 1_764_060_000, 1_764_060_000, longText[..500]),
            ],
        };
    }

    [Fact]
    public void WindowsFixtureIsCurrentAndDecodes()
    {
        var dmsync = Fixture("win-snapshot.dmsync");
        var json = Fixture("win-snapshot.json");
        var snap = WindowsSnapshot();
        if (Environment.GetEnvironmentVariable("CLIPFOX_WRITE_FIXTURES") == "1" || !File.Exists(dmsync))
        {
            var blob = SyncCodec.Seal(snap, FixturePassphrase, FixtureIterations);
            var decoded = SyncCodec.Open(blob, FixturePassphrase);
            File.WriteAllBytes(dmsync, blob);
            File.WriteAllText(json, JsonSerializer.Serialize(decoded, new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
        }
        var fromFile = SyncCodec.Open(File.ReadAllBytes(dmsync), FixturePassphrase);
        AssertSame(snap, fromFile);
        AssertSame(ReadJson("win-snapshot.json"), fromFile);
    }
}
