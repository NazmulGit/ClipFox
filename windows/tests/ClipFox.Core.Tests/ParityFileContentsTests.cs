using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// CF-I0 parity row C11: the opt-in "copy file contents" setting. Copied text files also become text, a single copied
/// image file also becomes an image. Core logic through a fake file reader (no real files are read).
/// </summary>
public class ParityFileContentsTests
{
    private sealed class FakeFiles(Dictionary<string, byte[]> files) : ILocalFileReader
    {
        public readonly List<(string Path, long Cap)> Calls = new();
        public byte[]? Read(string path, long cap, out bool oversize)
        {
            Calls.Add((path, cap));
            oversize = false;
            if (!files.TryGetValue(path, out var b)) return null;
            if (b.Length > cap) { oversize = true; return null; }
            return b;
        }
    }

    private static ClipboardSnapshot Snap(params string[] files) => new() { Files = [.. files] };

    private static readonly byte[] Png = DibCodec.EncodePng(1, 1, [1, 2, 3, 255]);

    [Fact]
    public void C11_Setting_DefaultsOff_AndOldSettingsLoad()
    {
        Assert.False(new AppSettings().CopyFileContents);
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"MaxClipSizeBytes\":0}")!;
        Assert.False(old.CopyFileContents);
    }

    [Fact]
    public void C11_TextFile_BecomesText_FilesAreKept()
    {
        var text = "héllo 日本 😀 مرحبا e\u0301\nline 2";
        var fs = new FakeFiles(new() { [@"D:\x\a.txt"] = Encoding.UTF8.GetBytes(text) });
        var snap = Snap(@"D:\x\a.txt");
        Assert.True(FileContentsCapture.Apply(snap, fs, new FileContentsOptions()));
        Assert.Equal(text, snap.Text);
        Assert.Equal([@"D:\x\a.txt"], snap.Files);
        var built = SnapshotConvert.Convert(snap, 500, null);
        Assert.Equal([ClipTypes.PlainText, ClipTypes.FileUrl], built.Formats.Select(f => f.Type));
    }

    [Fact]
    public void C11_ByteOrderMarks_AreDecoded()
    {
        var fs = new FakeFiles(new()
        {
            [@"D:\u8.txt"] = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("eight")],
            [@"D:\u16.txt"] = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("sixteen 😀")],
            [@"D:\be.txt"] = [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("big")],
        });
        var snap = Snap(@"D:\u8.txt", @"D:\u16.txt", @"D:\be.txt");
        Assert.True(FileContentsCapture.Apply(snap, fs, new FileContentsOptions()));
        Assert.Equal("eight\nsixteen 😀\nbig", snap.Text);
    }

    [Fact]
    public void C11_BinaryOrInvalidUtf8_IsNotText()
    {
        var fs = new FakeFiles(new() { [@"D:\a.bin"] = [0x41, 0x00, 0x42], [@"D:\b.txt"] = [0x41, 0xC3, 0x28] });
        var snap = Snap(@"D:\a.bin", @"D:\b.txt");
        Assert.False(FileContentsCapture.Apply(snap, fs, new FileContentsOptions()));
        Assert.Null(snap.Text);
    }

    [Fact]
    public void C11_SingleImageFile_BecomesAnImageCandidate()
    {
        var fs = new FakeFiles(new() { [@"D:\p.png"] = Png });
        var snap = Snap(@"D:\p.png");
        Assert.True(FileContentsCapture.Apply(snap, fs, new FileContentsOptions()));
        var c = Assert.Single(snap.Images);
        Assert.Equal(ImageKind.Png, c.Kind);
        Assert.Equal(Png, c.Data);
        Assert.Null(snap.Text);
    }

    [Fact]
    public void C11_BmpFile_IsPassedOnAsDib()
    {
        var dib = new byte[44];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(1).CopyTo(dib, 4);
        BitConverter.GetBytes(1).CopyTo(dib, 8);
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);
        BitConverter.GetBytes((short)32).CopyTo(dib, 14);
        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes(54).CopyTo(bmp, 10);
        dib.CopyTo(bmp, 14);
        var snap = Snap(@"D:\i.bmp");
        Assert.True(FileContentsCapture.Apply(snap, new FakeFiles(new() { [@"D:\i.bmp"] = bmp }), new FileContentsOptions()));
        var c = Assert.Single(snap.Images);
        Assert.Equal(ImageKind.Dib, c.Kind);
        Assert.Equal(dib, c.Data);
    }

    [Fact]
    public void C11_TwoImageFiles_AreNotGuessed()
    {
        var fs = new FakeFiles(new() { [@"D:\1.png"] = Png, [@"D:\2.png"] = Png });
        var snap = Snap(@"D:\1.png", @"D:\2.png");
        Assert.False(FileContentsCapture.Apply(snap, fs, new FileContentsOptions()));
        Assert.Empty(snap.Images);
    }

    [Fact]
    public void C11_UncNetworkAndRelativePaths_AreNeverRead()
    {
        var fs = new FakeFiles(new() { [@"\\server\share\a.txt"] = "x"u8.ToArray(), [@"Z:\a.txt"] = "x"u8.ToArray(), ["a.txt"] = "x"u8.ToArray() });
        var snap = Snap(@"\\server\share\a.txt", @"Z:\a.txt", "a.txt", @"\\?\UNC\server\share\b.txt");
        Assert.False(FileContentsCapture.Apply(snap, fs, new FileContentsOptions { IsLocal = p => !p.StartsWith("Z:", StringComparison.OrdinalIgnoreCase) }));
        Assert.Empty(fs.Calls);
    }

    [Fact]
    public void C11_Caps_FileCountTextSizeAndTotal()
    {
        var many = Enumerable.Range(0, 17).Select(i => $@"D:\{i}.txt").ToArray();
        var fs = new FakeFiles(many.ToDictionary(p => p, _ => "x"u8.ToArray()));
        var notes = new List<string>();
        Assert.False(FileContentsCapture.Apply(Snap(many), fs, new FileContentsOptions(), notes.Add));
        Assert.Empty(fs.Calls);
        Assert.Contains(notes, n => n.Contains("16"));

        var o = new FileContentsOptions { MaxTextBytes = 4, MaxImageBytes = 8, MaxTotalBytes = 10 };
        fs = new FakeFiles(new() { [@"D:\big.txt"] = "12345"u8.ToArray(), [@"D:\a.txt"] = "abc"u8.ToArray(), [@"D:\b.txt"] = "defg"u8.ToArray(), [@"D:\c.txt"] = "hijk"u8.ToArray() });
        var snap = Snap(@"D:\big.txt", @"D:\a.txt", @"D:\b.txt", @"D:\c.txt");
        Assert.True(FileContentsCapture.Apply(snap, fs, o));
        Assert.Equal("abc\ndefg", snap.Text);                                            // big.txt over the text cap; c.txt over the total
        Assert.All(fs.Calls, c => Assert.True(c.Cap <= 8));
    }

    [Fact]
    public void C11_ExistingTextAndImages_AreKept()
    {
        var fs = new FakeFiles(new() { [@"D:\a.txt"] = "file"u8.ToArray() });
        var snap = Snap(@"D:\a.txt");
        snap.Text = "already";
        FileContentsCapture.Apply(snap, fs, new FileContentsOptions());
        Assert.Equal("already", snap.Text);
    }

    [Fact]
    public void C11_OwnPaste_IsNotReadAgain()
    {
        var fs = new FakeFiles(new() { [@"D:\a.txt"] = "file"u8.ToArray() });
        var snap = FakeClipboard.FromPlan(new PastePayload { Files = [@"D:\a.txt"] }).Read();
        Assert.Equal("own write", snap.IgnoreReason);
        Assert.False(FileContentsCapture.Apply(snap, fs, new FileContentsOptions()));
        Assert.Empty(fs.Calls);
    }
}
