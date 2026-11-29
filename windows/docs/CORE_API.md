# ClipFox for Windows: architecture and contracts

ClipFox for Windows is the Windows edition of ClipFox (macOS). Same brand, same data model, **same sync format**
(`.dmsync`), so the Mac and Windows apps can share history through a cloud folder.

- `src/ClipFox.Core` (net10.0, cross-platform, unit-tested on macOS and Windows): storage, search, transforms,
  paste formats, vault crypto, sync engine, Windows-Ditto import, upload engine, share links, beautify layout.
- `src/ClipFox.App` (net10.0-windows10.0.19041.0, WPF + WinForms NotifyIcon, PerMonitorV2 DPI): tray app, clipboard
  listener, global hotkeys, Quick Paste popup, paste, settings, vault UI, sync UI, sticky notes, screenshots.
- `tests/ClipFox.Core.Tests` (xUnit).
- Build anywhere: `dotnet build windows/ClipFox.slnx` (EnableWindowsTargeting). Run/verify on Windows (CI: windows-latest).

## Ownership (parallel agents; never edit another owner's files)
| Owner | Paths |
|---|---|
| Core agent | `src/ClipFox.Core/**` except `Upload/`, `Share/`, `Beautify/`; `tests/**` except `*Upload*`, `*Share*`, `*Beautify*` tests; `.github/workflows/windows.yml`; `installer/**`; `scripts/**` under windows/ |
| App agent | `src/ClipFox.App/**` except `Screenshot/**`; `src/ClipFox.App/Services/AppServices.cs` (replaces stub) |
| Screenshot agent | `src/ClipFox.App/Screenshot/**`; `src/ClipFox.Core/Upload/**`, `Share/**`, `Beautify/**` and their tests |

## Core API (Core agent implements exactly; others code against it)
Namespace `ClipFox.Core`. Mirrors the macOS `ClipStore` (see ../docs/ARCHITECTURE.md and ../docs/kb/data-model.md).

```csharp
public static class ClipTypes {            // identical strings to macOS so sync/export interoperate
    public const string PlainText = "public.utf8-plain-text", Rtf = "public.rtf", Html = "public.html",
        Png = "public.png", Jpeg = "public.jpeg", Gif = "com.compuserve.gif", FileUrl = "public.file-url"; // file-url = "\n"-joined file:/// URLs
}
public sealed record ClipFormat(long Id, string Type, byte[] Data);
public sealed class Clip {
    public long Id; public DateTimeOffset Date; public string Text = ""; public int Shortcut; public bool GlobalShortcut;
    public bool DontAutoDelete; public int Crc; public bool IsGroup; public long ParentId = -1; public string QuickPasteText = "";
    public double ClipOrder, ClipGroupOrder; public DateTimeOffset LastPasteDate;
    public double StickyClipOrder = Ditto.StickySentinel, StickyClipGroupOrder = Ditto.StickySentinel;
    public string SourceApp = ""; public bool IsLocked;
    public bool IsSticky { get; } public bool WasPasted { get; }
}
public static class Ditto { public const double StickySentinel = -2147483647; public const long TopLevelParent = -1; }
public sealed class ClipFilter { public long? ParentId; public bool ShowAllClipsInMainList = true; public bool ShowGroupsInMainList;
    public SearchQuery? Search; public int Limit = 500; public int Offset; }
public enum AddResultKind { Inserted, DuplicateBumped, Rejected }
public readonly record struct AddResult(AddResultKind Kind, long Id);
public sealed class AddOptions { public bool AllowDuplicates, AllowBackToBackDuplicates, MakeTopSticky, MakeLastSticky, ReplaceTopSticky; }

public sealed class ClipStore : IDisposable {            // thread-safe (internal lock); bound parameters only
    public ClipStore(string path);                       // creates folder + file with user-only ACL, WAL, schema v2 (same as macOS)
    public static ClipStore InMemory();
    public event EventHandler? Changed;                  // raised after any mutation (any thread)
    public AddResult AddClip(IReadOnlyList<ClipFormat> formats, string description, string sourceApp, long parentId = -1, AddOptions? options = null);
    public IReadOnlyList<Clip> Clips(ClipFilter filter); public int Count(ClipFilter filter); public Clip? Clip(long id);
    public IReadOnlyList<ClipFormat> Formats(long clipId); public IReadOnlyList<(string Type, int Size)> FormatTypes(long clipId);
    public byte[]? Data(long clipId, string type); public IReadOnlyList<Clip> Groups();
    public void Update(Clip clip); public void ReplaceFormats(long clipId, IReadOnlyList<ClipFormat> formats, string? description);
    public int Delete(IEnumerable<long> ids);            // skips locked; groups reparent children
    public long CreateGroup(string name, long parentId = -1); public void Move(IEnumerable<long> ids, long toGroup);
    public void MarkPasted(long id, bool moveToTop);
    public void MoveToTop(long id); public void MoveToBottom(long id); public void MoveUp(long id, long? inGroup); public void MoveDown(long id, long? inGroup);
    public void MakeTopSticky(long id, bool inGroup); public void MakeLastSticky(long id, bool inGroup); public void RemoveSticky(long id); public void ReplaceTopSticky(long id, bool inGroup);
    public int ApplyRetention(int? maxEntries, int? expireDays); public int DeleteNonUsedClips(); public int DeleteAll(); public void Vacuum();
    public (int Clips, int Groups, int Formats, long DatabaseBytes) Stats();
    // Vault (locked notes): AES-256-GCM per format with AAD "clip|<id>|<type>", description in lockedText; placeholder "Locked note"
    public byte[]? VaultKey { get; set; }                // set while unlocked; null = locked
    public int Lock(IEnumerable<long> ids); public int RemoveLock(IEnumerable<long> ids); public int LockedCount(); public int DeleteLocked(IEnumerable<long> ids);
}
public sealed class SearchQuery { public enum Mode { Wildcard, Contains, Regex }
    public SearchQuery(string raw, Mode mode = Mode.Wildcard); public bool SearchDescription = true, SearchFullText, SearchQuickPaste, CaseInsensitive = true; }
public enum TextTransform { PlainText, UpperCase, LowerCase, Capitalize, SentenceCase, InvertCase, TrimWhiteSpace, CamelCase, AsciiOnly,
    RemoveLineFeeds, AddOneLineFeed, AddTwoLineFeeds, AddCurrentTime, Typoglycemia, Slugify }
public static class TextTransforms { public static string Title(TextTransform t); public static string Apply(TextTransform t, string s); }
public static class MultiPaste { public static string Join(IEnumerable<string> parts, string separator, bool reverse); } // "[LF]" "[CR]" "[TAB]"
public enum PasteFormat { Original, PlainText, RichText, Markdown, HtmlSource }
public static class HtmlToMarkdown { public static string Convert(string html); }   // port of macOS HTMLToMarkdown
public static class CfHtml { public static string Wrap(string htmlFragment); public static string? ExtractFragment(string cfHtml); } // Windows "HTML Format"

public sealed class AppSettings {                        // JSON at %APPDATA%\ClipFox\settings.json (Load/Save; unknown keys preserved)
    public static AppSettings Load(string path); public void Save();
    // fields (with defaults): ConnectedToClipboard=true, StartWithWindows=true, MaxEntries=500, CheckForMaxEntries=true, ExpireDays=5,
    // CheckForExpired=false, AllowDuplicates=false, DescTextSize=500, MaxClipSizeBytes=0, ExcludeApps="", LinesPerRow=2, Theme="System",
    // Accent="", FontSize=13, FindAsYouType=true, SearchMode="wildcard", ShowThumbnails=true, DefaultPasteFormat="Original",
    // PlainTextApps="", MultiPasteSeparator="[LF]", MultiPasteReverse=true, UpdateOrderOnPaste=true, PopupWidth=420, PopupHeight=520,
    // Hotkeys: Dictionary<string, Hotkey> ("activate" = Ctrl+Oem3 (`), "textOnlyPaste", "captureArea" = PrintScreen, "captureWindow" = Ctrl+Shift+5,
    // "captureFullScreen" = Ctrl+Shift+3), Screenshot*, Upload*, Sync*, Vault* fields as the owners need (owners add fields in partial class files
    // named AppSettings.<Area>.cs inside their own folders).
}
public readonly record struct Hotkey(HotkeyModifiers Modifiers, int VirtualKey) { public override string ToString(); } // "Ctrl+Shift+S"
[Flags] public enum HotkeyModifiers { None = 0, Alt = 1, Ctrl = 2, Shift = 4, Win = 8 }

public static class VaultCrypto { public static byte[] NewKey(); public static byte[] Seal(byte[] data, byte[] key, byte[] aad);
    public static byte[] Open(byte[] sealedData, byte[] key, byte[] aad); public static byte[] Pbkdf2(string password, byte[] salt, int iterations = 600_000);
    public static byte[] Wrap(byte[] dataKey, byte[] kek); public static byte[] Unwrap(byte[] wrapped, byte[] kek); }

// Byte-compatible with macOS SyncEngine (.dmsync: "DMSYNC1" | ver | iterations | salt | nonce | AES-GCM(raw-DEFLATE(JSON)), header as AAD)
public sealed class SyncEngine { public SyncEngine(ClipStore store, SyncOptions options);
    public SyncResult SyncNow(string folder, string passphrase);            // write own device file, merge others (additive, tombstones)
    public static SyncSnapshot Decode(byte[] file, string passphrase); public static byte[] Encode(SyncSnapshot s, string passphrase); }
public static class CloudFolders { public static IReadOnlyList<(string Name, string Path)> Detect(); } // Google Drive, OneDrive, Dropbox, iCloud Drive, Box
public static class WindowsDittoImport { public static (int Imported, int Skipped) Import(string dittoDbPath, ClipStore into); } // %APPDATA%\Ditto\Ditto.db
```

## App contracts (stubs exist; owners replace bodies, keep signatures)
- `ClipFox.App.Services.AppServices` (App agent): `Store`, `Settings`, `Hotkeys` (`bool Register(string name, Hotkey key, Action handler)`,
  `void Unregister(string name)`), `Paste` (`PasteImage(byte[] png)`, `CopyImage(byte[] png)` — puts PNG + DIB on the clipboard tagged as ClipFox's own write),
  `ShowMessage(string text)`, `ShowSettings(string? tab)`, `AddScreenshotToHistory(byte[] png, int width, int height)`.
- `ClipFox.App.Screenshot.ScreenshotService` (Screenshot agent): `static void Initialize()`, `CaptureArea()`, `CaptureWindow()`,
  `CaptureFullScreen()`, `RegisterHotkeys()`; `ClipFox.App.Screenshot.ScreenshotSettingsPage : UserControl` (embedded as the "Screenshots" settings tab).
- Self-test: `ClipFox.exe --self-test` (App agent) exercises store/clipboard/hotkey/screen-capture APIs headlessly and exits 0/1 (used by CI).
