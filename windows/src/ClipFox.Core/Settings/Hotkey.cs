// Global hotkey value: modifier flags + Win32 virtual-key code. Text form: "Ctrl+Shift+S", "PrintScreen", "Ctrl+`".
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core;

[Flags]
public enum HotkeyModifiers { None = 0, Alt = 1, Ctrl = 2, Shift = 4, Win = 8 }   // same bits as Win32 MOD_*

[JsonConverter(typeof(HotkeyJsonConverter))]
public readonly record struct Hotkey(HotkeyModifiers Modifiers, int VirtualKey)
{
    public static Hotkey None => default;
    public bool IsEmpty => VirtualKey == 0;

    // Virtual-key name table (Win32 VK_* codes).
    private static readonly Dictionary<int, string> Names = BuildNames();
    private static readonly Dictionary<string, int> Codes = BuildCodes();

    private static Dictionary<int, string> BuildNames()
    {
        var d = new Dictionary<int, string>
        {
            [0x08] = "Backspace", [0x09] = "Tab", [0x0C] = "Clear", [0x0D] = "Enter", [0x13] = "Pause", [0x14] = "CapsLock",
            [0x1B] = "Esc", [0x20] = "Space", [0x21] = "PageUp", [0x22] = "PageDown", [0x23] = "End", [0x24] = "Home",
            [0x25] = "Left", [0x26] = "Up", [0x27] = "Right", [0x28] = "Down", [0x2C] = "PrintScreen", [0x2D] = "Insert",
            [0x2E] = "Delete", [0x5D] = "Apps", [0x6A] = "Num*", [0x6B] = "Num+", [0x6D] = "Num-", [0x6E] = "Num.", [0x6F] = "Num/",
            [0x90] = "NumLock", [0x91] = "ScrollLock",
            [0xBA] = ";", [0xBB] = "=", [0xBC] = ",", [0xBD] = "-", [0xBE] = ".", [0xBF] = "/", [0xC0] = "`",
            [0xDB] = "[", [0xDC] = "\\", [0xDD] = "]", [0xDE] = "'", [0xE2] = "OEM102",
        };
        for (var c = '0'; c <= '9'; c++) d[c] = c.ToString();
        for (var c = 'A'; c <= 'Z'; c++) d[c] = c.ToString();
        for (var i = 0; i <= 9; i++) d[0x60 + i] = "Num" + i;
        for (var i = 1; i <= 24; i++) d[0x6F + i] = "F" + i;
        return d;
    }

    private static Dictionary<string, int> BuildCodes()
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in Names) d[v] = k;
        void Alias(string name, int vk) => d[name] = vk;
        Alias("Oem3", 0xC0); Alias("Tilde", 0xC0); Alias("Grave", 0xC0); Alias("Backtick", 0xC0); Alias("OemTilde", 0xC0);
        Alias("Return", 0x0D); Alias("Escape", 0x1B); Alias("Del", 0x2E); Alias("Ins", 0x2D); Alias("PgUp", 0x21); Alias("PgDn", 0x22);
        Alias("Next", 0x22); Alias("Prior", 0x21); Alias("PrtSc", 0x2C); Alias("PrtScn", 0x2C); Alias("Print", 0x2C); Alias("Snapshot", 0x2C);
        Alias("Oem1", 0xBA); Alias("OemSemicolon", 0xBA); Alias("OemPlus", 0xBB); Alias("Plus", 0xBB); Alias("OemComma", 0xBC); Alias("Comma", 0xBC);
        Alias("OemMinus", 0xBD); Alias("Minus", 0xBD); Alias("OemPeriod", 0xBE); Alias("Period", 0xBE); Alias("Oem2", 0xBF); Alias("OemQuestion", 0xBF);
        Alias("Slash", 0xBF); Alias("Oem4", 0xDB); Alias("OemOpenBrackets", 0xDB); Alias("Oem5", 0xDC); Alias("OemPipe", 0xDC); Alias("Backslash", 0xDC);
        Alias("Oem6", 0xDD); Alias("OemCloseBrackets", 0xDD); Alias("Oem7", 0xDE); Alias("OemQuotes", 0xDE); Alias("Quote", 0xDE);
        Alias("+", 0xBB); Alias("Back", 0x08); Alias("Capital", 0x14); Alias("Menu", 0x5D);
        for (var i = 0; i <= 9; i++) { Alias("D" + i, '0' + i); Alias("NumPad" + i, 0x60 + i); }
        return d;
    }

    public static string KeyName(int vk) =>
        Names.TryGetValue(vk, out var n) ? n : "VK" + vk.ToString("X2", CultureInfo.InvariantCulture);

    public override string ToString()
    {
        if (VirtualKey == 0) return "";
        var parts = new List<string>(5);
        if (Modifiers.HasFlag(HotkeyModifiers.Ctrl)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(KeyName(VirtualKey));
        return string.Join("+", parts);
    }

    /// Parses "Ctrl+Shift+S", "ctrl + alt + f5", "PrintScreen", "Ctrl+`", "Ctrl+Oem3", "Win+Shift+VK41". Throws FormatException.
    public static Hotkey Parse(string text) =>
        TryParse(text, out var h) ? h : throw new FormatException($"Not a hotkey: \"{text}\"");

    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        hotkey = default;
        if (text is null) return false;
        var t = text.Trim();
        if (t.Length == 0 || t.Equals("None", StringComparison.OrdinalIgnoreCase)) return true;   // empty hotkey
        // Split on '+', but a trailing "+" (or "++") means the plus key itself.
        var tokens = new List<string>();
        var cur = new System.Text.StringBuilder();
        for (var i = 0; i < t.Length; i++)
        {
            var c = t[i];
            if (c == '+' && cur.ToString().Trim().Length > 0) { tokens.Add(cur.ToString().Trim()); cur.Clear(); continue; }
            cur.Append(c);
        }
        if (cur.ToString().Trim().Length > 0) tokens.Add(cur.ToString().Trim());
        if (tokens.Count == 0) return false;
        var mods = HotkeyModifiers.None;
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            switch (tokens[i].ToLowerInvariant())
            {
                case "ctrl" or "control" or "ctl" or "strg": mods |= HotkeyModifiers.Ctrl; break;
                case "alt" or "option" or "opt": mods |= HotkeyModifiers.Alt; break;
                case "shift": mods |= HotkeyModifiers.Shift; break;
                case "win" or "windows" or "super" or "meta" or "cmd" or "lwin": mods |= HotkeyModifiers.Win; break;
                default: return false;
            }
        }
        var key = tokens[^1];
        int vk;
        if (Codes.TryGetValue(key, out var code)) vk = code;
        else if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) vk = char.ToUpperInvariant(key[0]);
        else if (key.StartsWith("VK", StringComparison.OrdinalIgnoreCase) &&
                 int.TryParse(key.AsSpan(2).TrimStart('_').ToString().Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)
                 && hex is > 0 and < 256) vk = hex;
        else return false;
        hotkey = new Hotkey(mods, vk);
        return true;
    }
}

/// Serialises a Hotkey as its text form ("Ctrl+Shift+S"; "" for none). Also reads {"modifiers":n,"virtualKey":n}.
public sealed class HotkeyJsonConverter : JsonConverter<Hotkey>
{
    public override Hotkey Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return Hotkey.TryParse(reader.GetString(), out var h) ? h : default;
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            int Get(string name) => doc.RootElement.EnumerateObject()
                .FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.Number } v ? v.GetInt32() : 0;
            return new Hotkey((HotkeyModifiers)(Get("modifiers") & 0xF), Get("virtualKey"));
        }
        reader.Skip();
        return default;
    }

    public override void Write(Utf8JsonWriter writer, Hotkey value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}
