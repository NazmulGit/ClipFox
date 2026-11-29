// App settings: a JSON POCO at %APPDATA%\ClipFox\settings.json. Partial class — other owners add their fields in
// AppSettings.<Area>.cs files (public get/set properties with defaults are serialised automatically, camelCase).
// Unknown keys (from newer versions or other editions) are preserved on save. Saves are atomic (temp file + rename).
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core;

public sealed partial class AppSettings
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// %APPDATA%\ClipFox (on macOS/Linux test runs: the platform's ApplicationData folder).
    public static string DefaultDirectory =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipFox");

    public static string DefaultPath => System.IO.Path.Combine(DefaultDirectory, "settings.json");

    /// File this instance loads from / saves to.
    [JsonIgnore] public string FilePath { get; set; } = DefaultPath;

    /// Keys this version doesn't know; written back unchanged.
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    // MARK: general / capture
    public bool ConnectedToClipboard { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public int MaxEntries { get; set; } = 500;
    public bool CheckForMaxEntries { get; set; } = true;
    public int ExpireDays { get; set; } = 5;
    public bool CheckForExpired { get; set; }
    public bool AllowDuplicates { get; set; }
    public int DescTextSize { get; set; } = 500;
    /// 0 = no limit.
    public long MaxClipSizeBytes { get; set; }
    /// ";"-separated wildcards on process name / app name whose copies are ignored.
    public string ExcludeApps { get; set; } = "";
    public List<CopyRule> CopyRules { get; set; } = [];

    // MARK: appearance / popup
    public int LinesPerRow { get; set; } = 2;
    /// "System", "Light" or "Dark".
    public string Theme { get; set; } = "System";
    /// "" = system accent, else "#RRGGBB".
    public string Accent { get; set; } = "";
    public double FontSize { get; set; } = 13;
    public bool FindAsYouType { get; set; } = true;
    /// "wildcard", "contains" or "regex".
    public string SearchMode { get; set; } = "wildcard";
    public bool ShowThumbnails { get; set; } = true;
    public double PopupWidth { get; set; } = 420;
    public double PopupHeight { get; set; } = 520;

    // MARK: paste
    /// PasteFormat name: "Original", "PlainText", "RichText", "Markdown", "HtmlSource".
    public string DefaultPasteFormat { get; set; } = "Original";
    /// ";"-separated wildcards of apps that always get plain text.
    public string PlainTextApps { get; set; } = "";
    public string MultiPasteSeparator { get; set; } = "[LF]";
    public bool MultiPasteReverse { get; set; } = true;
    public bool UpdateOrderOnPaste { get; set; } = true;
    public string SlugifySeparator { get; set; } = "-";

    // MARK: hotkeys
    /// Named global hotkeys. Missing names fall back to DefaultHotkeys on load; an empty hotkey means "not set".
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, Hotkey> Hotkeys { get; set; } = NewDefaultHotkeys();

    public static IReadOnlyDictionary<string, Hotkey> DefaultHotkeys { get; } = NewDefaultHotkeys();

    private static Dictionary<string, Hotkey> NewDefaultHotkeys() => new()
    {
        ["activate"] = new Hotkey(HotkeyModifiers.Ctrl, 0xC0),                               // Ctrl+`
        ["textOnlyPaste"] = Hotkey.None,                                                     // not set by default
        ["captureArea"] = new Hotkey(HotkeyModifiers.None, 0x2C),                            // PrintScreen
        ["captureWindow"] = new Hotkey(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, '5'),   // Ctrl+Shift+5
        ["captureFullScreen"] = new Hotkey(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, '3'),// Ctrl+Shift+3
    };

    public Hotkey GetHotkey(string name) => Hotkeys.TryGetValue(name, out var h) ? h : default;

    // MARK: load / save

    /// Loads settings; a missing or unreadable file gives defaults (bound to `path`, so Save writes there).
    public static AppSettings Load(string path)
    {
        AppSettings? s = null;
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.Length <= 16 * 1024 * 1024)
                    s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(path), JsonOptions);
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { s = null; }
        s ??= new AppSettings();
        s.FilePath = path;
        s.Hotkeys ??= NewDefaultHotkeys();
        foreach (var (k, v) in DefaultHotkeys) s.Hotkeys.TryAdd(k, v);
        s.CopyRules ??= [];
        return s;
    }

    public static AppSettings Load() => Load(DefaultPath);

    public void Save() => Save(FilePath);

    /// Atomic save: temp file in the same folder, flushed, then renamed over the destination.
    public void Save(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var dir = System.IO.Path.GetDirectoryName(full)!;
        if (!Directory.Exists(dir)) ClipStore.CreatePrivateDirectory(dir);
        var tmp = System.IO.Path.Combine(dir, "." + System.IO.Path.GetFileName(full) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            ClipStore.RestrictToUser(tmp, false);
            File.Move(tmp, full, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }

    public AppSettings Clone()
    {
        var c = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions), JsonOptions)!;
        c.FilePath = FilePath;
        return c;
    }

    // MARK: typed helpers

    public SearchQuery.Mode SearchQueryMode => SearchMode?.ToLowerInvariant() switch
    {
        "contains" => SearchQuery.Mode.Contains,
        "regex" => SearchQuery.Mode.Regex,
        _ => SearchQuery.Mode.Wildcard,
    };

    public PasteFormat DefaultPasteFormatValue => PasteFormats.Parse(DefaultPasteFormat);

    /// Retention arguments for ClipStore.ApplyRetention (null = rule off).
    public (int? MaxEntries, int? ExpireDays) Retention =>
        (CheckForMaxEntries && MaxEntries > 0 ? MaxEntries : null, CheckForExpired && ExpireDays > 0 ? ExpireDays : null);
}
