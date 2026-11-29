using System.Text.Json;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

public class SettingsTests
{
    [Fact]
    public void DefaultsMatchContract()
    {
        var s = new AppSettings();
        Assert.True(s.ConnectedToClipboard);
        Assert.True(s.StartWithWindows);
        Assert.Equal(500, s.MaxEntries);
        Assert.True(s.CheckForMaxEntries);
        Assert.Equal(5, s.ExpireDays);
        Assert.False(s.CheckForExpired);
        Assert.False(s.AllowDuplicates);
        Assert.Equal(500, s.DescTextSize);
        Assert.Equal(0, s.MaxClipSizeBytes);
        Assert.Equal("", s.ExcludeApps);
        Assert.Equal(2, s.LinesPerRow);
        Assert.Equal("System", s.Theme);
        Assert.Equal("", s.Accent);
        Assert.Equal(13, s.FontSize);
        Assert.True(s.FindAsYouType);
        Assert.Equal("wildcard", s.SearchMode);
        Assert.True(s.ShowThumbnails);
        Assert.Equal("Original", s.DefaultPasteFormat);
        Assert.Equal("", s.PlainTextApps);
        Assert.Equal("[LF]", s.MultiPasteSeparator);
        Assert.True(s.MultiPasteReverse);
        Assert.True(s.UpdateOrderOnPaste);
        Assert.Equal(420, s.PopupWidth);
        Assert.Equal(520, s.PopupHeight);
        Assert.Equal("Ctrl+`", s.Hotkeys["activate"].ToString());
        Assert.Equal("PrintScreen", s.Hotkeys["captureArea"].ToString());
        Assert.Equal("Ctrl+Shift+5", s.Hotkeys["captureWindow"].ToString());
        Assert.Equal("Ctrl+Shift+3", s.Hotkeys["captureFullScreen"].ToString());
        Assert.True(s.Hotkeys.ContainsKey("textOnlyPaste"));
        Assert.Equal((500, (int?)null), s.Retention);
    }

    [Fact]
    public void RoundTripPreservesUnknownKeysAndMergesHotkeyDefaults()
    {
        var dir = TestUtil.TempDir();
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """
                {
                  // comments are tolerated
                  "maxEntries": 42,
                  "theme": "Dark",
                  "futureFeature": { "nested": [1, 2, 3] },
                  "anotherUnknown": "keep me",
                  "hotkeys": { "activate": "Ctrl+Alt+V", "custom": "Win+Shift+F12" },
                }
                """);
            var s = AppSettings.Load(path);
            Assert.Equal(42, s.MaxEntries);
            Assert.Equal("Dark", s.Theme);
            Assert.Equal(new Hotkey(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, 'V'), s.Hotkeys["activate"]);
            Assert.Equal("Shift+Win+F12", s.Hotkeys["custom"].ToString());   // canonical order
            Assert.Equal("PrintScreen", s.Hotkeys["captureArea"].ToString());   // default merged in
            Assert.Equal(path, s.FilePath);
            s.ExcludeApps = "keepass*.exe";
            s.Save();
            Assert.Empty(Directory.GetFiles(dir, ".*tmp*"));

            var raw = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
            Assert.Equal("keep me", raw.GetProperty("anotherUnknown").GetString());
            Assert.Equal(3, raw.GetProperty("futureFeature").GetProperty("nested").GetArrayLength());
            Assert.Equal("Ctrl+Alt+V", raw.GetProperty("hotkeys").GetProperty("activate").GetString());
            var again = AppSettings.Load(path);
            Assert.Equal("keepass*.exe", again.ExcludeApps);
            Assert.Equal(42, again.MaxEntries);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void MissingOrCorruptFileGivesDefaults()
    {
        var dir = TestUtil.TempDir();
        try
        {
            var missing = AppSettings.Load(Path.Combine(dir, "nope.json"));
            Assert.Equal(500, missing.MaxEntries);
            Directory.CreateDirectory(dir);
            var bad = Path.Combine(dir, "bad.json");
            File.WriteAllText(bad, "{ not json");
            var s = AppSettings.Load(bad);
            Assert.Equal(500, s.MaxEntries);
            Assert.Equal("Ctrl+`", s.Hotkeys["activate"].ToString());
            s.Save();   // repairs the file
            Assert.Equal(500, AppSettings.Load(bad).MaxEntries);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void TypedHelpers()
    {
        var s = new AppSettings { SearchMode = "regex", DefaultPasteFormat = "Markdown", CheckForExpired = true, CheckForMaxEntries = false };
        Assert.Equal(SearchQuery.Mode.Regex, s.SearchQueryMode);
        Assert.Equal(PasteFormat.Markdown, s.DefaultPasteFormatValue);
        Assert.Equal(((int?)null, (int?)5), s.Retention);
        var c = s.Clone();
        Assert.Equal("regex", c.SearchMode);
    }
}

public class HotkeyTests
{
    [Theory]
    [InlineData(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, 'S', "Ctrl+Shift+S")]
    [InlineData(HotkeyModifiers.None, 0x2C, "PrintScreen")]
    [InlineData(HotkeyModifiers.Ctrl, 0xC0, "Ctrl+`")]
    [InlineData(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win, 0x70, "Ctrl+Alt+Shift+Win+F1")]
    [InlineData(HotkeyModifiers.Win, 'V', "Win+V")]
    [InlineData(HotkeyModifiers.Alt, 0x20, "Alt+Space")]
    [InlineData(HotkeyModifiers.Ctrl, '1', "Ctrl+1")]
    [InlineData(HotkeyModifiers.Ctrl, 0xBB, "Ctrl+=")]
    [InlineData(HotkeyModifiers.Ctrl, 0xBD, "Ctrl+-")]
    [InlineData(HotkeyModifiers.Shift, 0x87, "Shift+F24")]
    [InlineData(HotkeyModifiers.Ctrl, 0x61, "Ctrl+Num1")]
    public void FormatAndParseRoundTrip(HotkeyModifiers mods, int vk, string text)
    {
        var h = new Hotkey(mods, vk);
        Assert.Equal(text, h.ToString());
        Assert.Equal(h, Hotkey.Parse(text));
    }

    [Theory]
    [InlineData("ctrl + shift + s", HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, 'S')]
    [InlineData("Control+Oem3", HotkeyModifiers.Ctrl, 0xC0)]
    [InlineData("Ctrl+Tilde", HotkeyModifiers.Ctrl, 0xC0)]
    [InlineData("PrtSc", HotkeyModifiers.None, 0x2C)]
    [InlineData("Windows+Shift+s", HotkeyModifiers.Win | HotkeyModifiers.Shift, 'S')]
    [InlineData("Alt+F4", HotkeyModifiers.Alt, 0x73)]
    [InlineData("Ctrl++", HotkeyModifiers.Ctrl, 0xBB)]
    [InlineData("Ctrl+VK41", HotkeyModifiers.Ctrl, 0x41)]
    [InlineData("Shift+Esc", HotkeyModifiers.Shift, 0x1B)]
    public void ParseAliases(string text, HotkeyModifiers mods, int vk)
    {
        Assert.Equal(new Hotkey(mods, vk), Hotkey.Parse(text));
    }

    [Theory]
    [InlineData("Ctrl+Banana")]
    [InlineData("Hyper+S")]
    [InlineData("Ctrl+VKZZ")]
    public void InvalidTextFails(string text)
    {
        Assert.False(Hotkey.TryParse(text, out _));
        Assert.Throws<FormatException>(() => Hotkey.Parse(text));
    }

    [Fact]
    public void EmptyHotkeyAndJson()
    {
        Assert.True(Hotkey.TryParse("", out var none));
        Assert.True(none.IsEmpty);
        Assert.Equal("", none.ToString());
        Assert.False(Hotkey.TryParse(null, out _));
        var json = JsonSerializer.Serialize(new Dictionary<string, Hotkey> { ["a"] = new(HotkeyModifiers.Ctrl, 0xC0) }, AppSettings.JsonOptions);
        Assert.Contains("\"a\": \"Ctrl+`\"", json);
        Assert.Equal(new Hotkey(HotkeyModifiers.Alt, 0x41), JsonSerializer.Deserialize<Hotkey>("{\"modifiers\":1,\"virtualKey\":65}"));
        Assert.Equal(default, JsonSerializer.Deserialize<Hotkey>("\"Nope+X\""));
    }
}
