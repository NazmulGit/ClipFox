# ClipFox for Windows: the app (`src/ClipFox.App`)

WPF tray application (net10.0-windows10.0.19041.0, PerMonitorV2, WinForms only for `NotifyIcon`). It mirrors the
macOS app (docs/FEATURES.md, docs/ARCHITECTURE.md) with Windows keyboard conventions (Ctrl instead of ⌘).
Core logic (store, search, vault crypto, sync, transforms, history import, DIB decoding) lives in `ClipFox.Core`
(CORE_API.md).

Built and published from macOS (`EnableWindowsTargeting`), **never run during development**. Everything below that
touches Win32 needs a manual pass on Windows (see the checklist at the end); `ClipFox.exe --self-test` covers the
headless parts in CI.

## Structure

| Path | Role |
|---|---|
| `Program.cs` | `Main`: `--self-test` (before anything touches %APPDATA%), single instance, crash handlers, WinForms visual styles, `App.Run` |
| `App.xaml(.cs)` | Startup wiring, hotkey registration, history-import offer, first run, exit/cleanup. `App.xaml` is a *Page* (no `StartupUri`); `ShutdownMode=OnExplicitShutdown` |
| `Infrastructure/` | `Paths` (data/log/temp folders, user-only ACL, atomic writes), `Log` (no clip contents, 7-day rotation, crash reports), `SingleInstance` (mutex + event), `StartupRegistration` (HKCU Run) |
| `Interop/Native.cs` | All P/Invoke declarations (clipboard, global memory, windows/focus, SendInput, monitors/DPI, hotkeys, DWM, GDI) |
| `Interop/MessageWindow.cs` | Hidden, never-shown top-level tool window (`HwndSource`, WS_POPUP + WS_EX_TOOLWINDOW/NOACTIVATE) shared by the clipboard listener and hotkeys |
| `Interop/Focus.cs` (`WinFocus`) | Foreground restore (AttachThreadInput + ALT tap), release held modifiers, Ctrl+V via SendInput, caret position, work areas, DPI |
| `Services/AppServices.cs` | Service locator (public surface used by the screenshot code): `Store`, `Settings`, `Hotkeys`, `Paste` (`CopyImage`/`PasteImage`), `Secrets`, `ShowMessage`, `ShowSettings`, `AddScreenshotToHistory`; plus `Ui`, `SettingsChanged`, `SaveSettings`, popup auto-hide suppression |
| `Services/ClipboardIO.cs` | Raw Win32 clipboard read/write with retries, registered formats, ignore markers, DROPFILES, backup/restore (self-test) |
| `Services/ClipboardMonitor.cs` | `AddClipboardFormatListener` + sequence-number polling → debounce → read and convert on an STA worker → Copy Rules → `AddClip` → retention |
| `Services/StaWorker.cs` | Dedicated STA thread with its own dispatcher and hidden window (clipboard reads, image conversion) |
| `Services/CaptureDiagnostics.cs` | Last 30 capture decisions (format names + outcome, never contents) for Settings › Advanced and the log |
| `Services/PasteService.cs` | Paste formats, transforms, multi-paste, plain-text apps, locked-note unlock, send Ctrl+V; `IPasteService` |
| `Services/HotkeyService.cs` | `RegisterHotKey` (MOD_NOREPEAT) on the message window; `IHotkeyService`; failure tracking; per-clip shortcut encoding (HOTKEYF style, shared with imported databases) |
| `Services/VaultService.cs`, `WindowsAuth.cs` | Locked notes: DPAPI + Windows Hello / Windows password, or PBKDF2 ClipFox password; auto-lock; reset |
| `Services/SyncService.cs` | Core `SyncEngine` on a timer, passphrase in Credential Manager (`ClipFox/sync`) |
| `Services/SecretStore.cs` | `ISecretStore` over Credential Manager (`ClipFox/<name>`), exposed as `AppServices.Secrets` |
| `Services/ImageConvert.cs`, `ImageCaches.cs` | Capped PNG/DIB conversions, thumbnails (LRU), source-app icons |
| `Services/RichText.cs` | RTF ↔ text / Markdown / minimal RTF via WPF's own RTF reader |
| `Services/DragOut.cs` | Drag clips out (formats + temp file), staging cleanup |
| `Services/UiSettings.cs` | Windows-only preferences in `app-settings.json` (see "Settings files") |
| `UI/QuickPasteWindow.xaml(.cs)` | The popup |
| `UI/QuickPasteQuery.cs` | The store query behind the popup list (also used by the self-test) |
| `UI/ClipRow.cs` | List row view model (precomputed visibilities, lazy thumbnail / icon) |
| `UI/ClipActions.cs` | Commands shared by popup, tray, notes (delete with locked flow, lock toggle, edit, preview, properties, save as, groups) |
| `UI/ClipEditorWindow.cs`, `PreviewWindow.cs`, `PropertiesWindow.cs`, `StickyNotes.cs`, `HudWindow.cs`, `Dialogs.cs`, `HotkeyRecorder.cs` | Secondary windows and controls (built in code, themed) |
| `UI/SettingsWindow.cs` | Settings (General, Quick Paste, Hotkeys, Screenshots, Security, Sync, Appearance, Advanced, About) |
| `UI/TrayIcon.cs` | NotifyIcon + menu |
| `UI/ThemeManager.cs`, `Themes/*.xaml` | Light/Dark palettes, accent, font size, density; Windows 11 control templates; DWM dark title bar, rounded corners, Mica/Acrylic |
| `SelfTest/SelfTestRunner.cs` | `--self-test` |
| `Screenshot/**` | Screenshot capture, annotation, beautify, upload (`ScreenshotService`, `ScreenshotSettingsPage`; see SCREENSHOTS.md) |

## Startup order (`App.OnStartup`)

1. `Paths.EnsureDataDir()` (`%APPDATA%\ClipFox`, protected ACL: current user only), `AppSettings.Load(settings.json)`,
   `UiSettings.Load(app-settings.json)`, `new ClipStore(ClipFox.db)` (failure → message box, exit 1).
2. `ShowMessage` → HUD, `ShowSettings` → Settings window, `ThemeManager.Initialize()`, purge drag staging.
3. `MessageWindow` → `HotkeyService` → `PasteService` → `VaultService` → `ClipboardMonitor` (starts if connected) → `SyncService`.
4. `QuickPasteWindow` (hidden), `TrayIcon`.
5. `ScreenshotService.Initialize()`, `RegisterHotkeys()` (activate, textOnlyPaste, saveClipboard, newStickyNote, global
   clip hotkeys, then `ScreenshotService.RegisterHotkeys()`); a HUD warns about combinations another app owns.
   `RegisterHotkeys` runs again whenever hotkeys change in Settings.
6. Restore desktop notes, retention now + every 15 min, listen for second-instance activation, first run
   (Run key, welcome HUD), history-import offer (once, when another clipboard manager's database is found at its
   default location; see `LegacyNames`).

Command line: `--background` (start silently in the tray; used by the Run key), `--self-test [--report <file>]`.
A second launch sets `Local\ClipFox.Activate.<SID>` and exits; the running instance opens Quick Paste.

## Settings files

- `settings.json` — Core `AppSettings` (shared contract; screenshot fields live in Core's partial file).
- `app-settings.json` — `UiSettings`: things the contract doesn't carry and this assembly can't add to the sealed Core
  class: include-apps, capture debounce, popup position/behaviour, search scopes and history, density, backdrop, row
  options, vault method/auto-lock, sync folder/interval/device id/status, sticky-note colours/frames/open ids,
  first-run flags, copy/paste counters. Unknown keys are preserved.
- `vault.json` — `{method, dpapi}` (Windows account) or `{method, wrapped: VaultCrypto.WrappedKey}` (ClipFox password).
  Never contains a plaintext key.
- Secrets: Credential Manager generic credentials `ClipFox/sync` and `ClipFox/<name>` (`AppServices.Secrets`).

## Keyboard map (Quick Paste)

| Key | Action |
|---|---|
| Enter, double-click | Paste in the default format (group → open it). In search with an unapplied query: run the search |
| Shift+Enter | Paste as plain text |
| Alt+Shift+Enter | Paste as Markdown |
| Ctrl+1 … Ctrl+9, Ctrl+0 | Paste position 1–10 (Ctrl+Alt+digit = plain text) |
| Ctrl+C | Copy selection (in search with selected text: normal copy) |
| Delete | Delete (confirm; groups always confirm; locked notes → "Unlock and delete…") |
| Backspace (list, empty search, in a group) / Alt+Left / Alt+Up | Back to parent group |
| Home (list, in a group) / Ctrl+Home | History |
| Esc | Clear search, else close (focus returns to the previous app). Shift+Esc / Ctrl+W close |
| Ctrl+F | Focus search; typing in the list starts a search |
| Ctrl+Alt+F | Cycle search mode (wildcard → contains → regex) |
| Up/Down/PgUp/PgDn in search | Move the list selection (Shift extends) |
| Ctrl+G | Groups sidebar |
| Ctrl+N / Ctrl+E | New clip / edit clip |
| F3, Space (list) | Preview |
| Alt+Enter, Ctrl+I | Properties |
| F7, Ctrl+Shift+N | New group from selection |
| Ctrl+L | Lock selection; when all are locked: remove lock |
| Ctrl+Shift+L | Lock notes now |
| Ctrl+Alt+N | New sticky note |
| Ctrl+Space | Always on top (popup stays open when it loses focus) |
| Ctrl+Shift+S | Save as… |
| Ctrl+A | Select all (in search: select text) |
| F5, Ctrl+R | Refresh |
| Ctrl+, | Settings |
| Clip / group shortcut (non-global) | Paste that clip / open that group |

Global defaults: Ctrl+` Quick Paste (pressing it again closes the popup), PrintScreen / Ctrl+Shift+5 / Ctrl+Shift+3
screenshots, text-only paste / save clipboard / new sticky note unset.

## Interop notes

- **Clipboard capture**: `AddClipboardFormatListener` on the hidden window, backed up by a 500 ms
  `GetClipboardSequenceNumber` poll (a missed or undelivered WM_CLIPBOARDUPDATE never loses a copy). Changes are
  debounced (`CaptureDebounceMs`, default 120 ms, Normal-priority timer) and de-duplicated by the sequence number,
  which is only consumed once the capture gate is taken; an update that arrives while a capture runs is queued and
  handled as soon as it ends. Reads and image conversion run on a dedicated STA thread (`StaWorker`) that opens the
  clipboard with its own window. **Contention (another clipboard manager reading the same copy)**: the
  reader waits up to 3 s for the clipboard (10/20/40/80 ms, then 100 ms steps; the holder's process is noted); a read
  whose formats are listed but whose content comes back empty (delayed rendering not ready) is repeated up to 4 times
  (150/300/600/1200 ms) — if the sequence number changed meanwhile the newer content is read; if the clipboard stays
  busy, the capture is re-queued (sequence not consumed) up to 3 times. A delayed-rendered format that comes back null
  is also retried once after 100 ms inside a read. Writes run on the UI thread with the hidden window as owner
  (`EmptyClipboard` needs an owner). Only HGLOBAL formats are ever `GlobalLock`ed (GDI/metafile/private formats are
  skipped; registered formats such as "PNG" are HGLOBALs). Per-format cap 64 MiB (256 MiB for images), plus
  `MaxClipSizeBytes` (rich extras dropped first). Every outcome, with its retry and decoder notes, is recorded in
  `CaptureDiagnostics` (Settings › Diagnostics, tray › Clipboard diagnostics…, Copy report; never contents).
- **Ignore markers** (checked before any data is copied), as other clipboard managers do: `ClipFoxInternal` (our writes),
  `ExcludeClipboardContentFromMonitorProcessing` (KeePass, Bitwarden, 1Password…), `Clipboard Viewer Ignore`.
  `CanIncludeInClipboardHistory`=0 is recorded by default (Advanced › "Also skip copies marked 'don't show in clipboard
  history'" skips it; text-only paste of such content keeps it private); `CanUploadToCloudClipboard`=0 only opts out of
  cloud sync and is recorded. Pasting/copying a locked note adds the exclusion formats.
- **Formats**: CF_UNICODETEXT → `public.utf8-plain-text`; "Rich Text Format" → `public.rtf`; "HTML Format" →
  `public.html` (fragment via `CfHtml.ExtractFragment(byte[])`, byte offsets); CF_HDROP → `public.file-url`.
  **Images** (`ImageCapture`): candidates are read in order "PNG" / "image/png" (trimmed to IEND; via OLE
  `OleGetClipboard` + TYMED_ISTREAM if the Win32 read returns nothing), CF_DIBV5, CF_DIB, "JFIF" / "image/jpeg",
  CF_BITMAP (+ CF_PALETTE, `GetDIBits`, else GDI+ `Image.FromHbitmap`), stopping at the first that will certainly
  decode; then a complete PNG is stored as is, a DIB goes through `DibCodec` (managed: BITMAPINFOHEADER/V4/V5,
  BI_RGB 1/4/8/16/24/32 with palettes, BI_BITFIELDS/BI_ALPHABITFIELDS 16/32 with masks after a 40-byte header as Qt
  writes them or inside V4/V5 headers, repeated masks, top-down, biSizeImage 0, short last row, V5 profile before or
  after the bits, all-zero alpha ⇒ opaque, BI_PNG; header validated, ≤ 30 000 px a side, 120 MP), then GDI+
  (`System.Drawing` behind a BITMAPFILEHEADER), then WIC; JPEG through WIC then GDI+. If every decoder fails the raw
  CF_DIB is kept as `com.clipfox.dib` ("Image (W × H)" from the header; pasting writes CF_DIB back). RTF-only copies get
  plain text derived by WPF's RTF reader; HTML-only copies via `HtmlToMarkdown.PlainText`. Writes: CF_UNICODETEXT, RTF,
  HTML Format (`CfHtml.WrapBytes`), PNG + CF_DIBV5 (32-bpp, alpha) + CF_DIB (24-bpp on white), CF_HDROP (DROPFILES, wide).
- **Source app**: `GetClipboardOwner` → process (QueryFullProcessImageName), else the foreground window. Stored as the
  exe name (`chrome.exe`). Include/exclude lists are `;`-separated wildcards on the name, the bare name or the path.
- **Paste**: the popup records `GetForegroundWindow()` before showing (taskbar/desktop ignored). After writing the
  clipboard: `SetForegroundWindow`; if refused, `AttachThreadInput` to the foreground and target threads + an ALT
  key tap, `BringWindowToTop`, retry → wait 80 ms → key-up for any held Shift/Ctrl/Alt/Win → `SendInput` Ctrl+V
  (`Marshal.SizeOf<INPUT>()` = 40 on 64-bit). If SendInput is blocked (UIPI: elevated target) the HUD says "press Ctrl+V".
- **Hotkeys**: `RegisterHotKey(MOD_NOREPEAT)`; ids 1…0xBFFE; WM_HOTKEY handlers run via `BeginInvoke`. The shortcut
  recorder releases all global hotkeys while recording (otherwise the combination never reaches it).
- **Popup placement**: caret from `GetGUIThreadInfo` (`hwndCaret`/`rcCaret`, ClientToScreen), else cursor, else
  previous position. The window is first moved onto the target monitor (so it adopts that DPI), then sized with
  `GetDpiForWindow` and clamped to `rcWork` — all in physical pixels via `SetWindowPos`.
- **Window chrome**: `WindowChrome` (borderless, resizable), `DWMWA_WINDOW_CORNER_PREFERENCE`=round (Windows 11),
  `DWMWA_USE_IMMERSIVE_DARK_MODE` for title bars, optional `DWMWA_SYSTEMBACKDROP_TYPE` (Mica/Acrylic, build ≥ 22621,
  frame extended, WPF background transparent; otherwise solid).
- **HUD**: layered, `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT`, never steals focus.
- **Vault**: data key `ProtectedData.Protect(…, entropy "ClipFox vault v1", CurrentUser)`. Unlock gate:
  `UserConsentVerifierInterop.RequestVerificationForWindowAsync(hwnd)` (falls back to the non-interop call), else
  `CredUIPromptForWindowsCredentials(CREDUIWIN_ENUMERATE_CURRENT_USER)` → `CredUnPackAuthenticationBuffer
  (CRED_PACK_PROTECTED_CREDENTIALS)` → `LogonUser` (interactive, then network) and the token's SID must equal the
  current user's. Password method: `VaultCrypto.WrapWithPassword/UnwrapWithPassword` (PBKDF2-SHA256 600 000), back-off
  3 free tries then 1 s … 30 s. Auto-lock timer; `SystemEvents.SessionSwitch` (lock, disconnect, logoff) and
  `PowerModeChanged` (suspend) lock immediately. Locking with the Windows method needs no prompt (`Store.Lock(ids, key)`).
- **Credential Manager**: `CredWriteW` generic, `CRED_PERSIST_LOCAL_MACHINE`, UTF-8 blob ≤ 2560 bytes, blob buffers zeroed.
- **Startup**: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ClipFox = "<exe>" --background`, written at first
  run (if `StartWithWindows`) and when toggled; afterwards only refreshed if present (a removed entry is respected).
- **Single-file publish**: `IncludeNativeLibrariesForSelfExtract` (WPF + e_sqlite3 natives extracted on first run).

## Self-test (`ClipFox.exe --self-test [--report file]`)

Checks (PASS / FAIL / SKIP): temp store add/dedupe/group/search/delete; lock → placeholder → delete protection →
unlock → remove lock → deliberate delete, PBKDF2 wrap, DPAPI; CfHtml round trip; PNG → DIB/DIBV5 → PNG and malformed
DIB rejection; wildcard matcher; clip shortcut encoding; settings.json + app-settings.json round trip (temp files);
image decoder chain on the Qt BI_BITFIELDS layout, V5 + profile, 8-bit palette, 16-bit 565, RLE8 (GDI+/WIC), padded PNG
and the raw-keep fallback, with pixel colours checked; hidden message window; clipboard write of text + HTML + PNG with the marker, read back, exclusion formats, registered
formats treated as HGLOBALs; RegisterHotKey/UnregisterHotKey of Ctrl+Alt+Shift+F24 (F23/F22 fallback); monitor
enumeration + 1×1 BitBlt (SKIP when no display); Credential Manager write/read/delete of `ClipFox/selftest-<random>`
(SKIP on ERROR_NO_SUCH_LOGON_SESSION).

**End-to-end capture**: the monitor is created exactly as `App.OnStartup` does (new `MessageWindow`, new
`ClipboardMonitor`, `ApplySettings` with default settings, a temp store), a GC is forced, and a separate STA thread
writes the clipboard: (a) Unicode text, (a2) WinForms `Clipboard.SetText`, (b) text + `CanUploadToCloudClipboard`=0,
(c) PNG + CF_DIB like Snipping Tool, (d) CF_BITMAP only (plus the `GetDIBits` path directly), (e) an OLE data object
with delayed rendering, (f) `CanIncludeInClipboardHistory`=0 (stored, as other clipboard managers do) and (f2) the same with the strict
setting (skipped), (g) ClipFox's marker, (h) `ExcludeClipboardContentFromMonitorProcessing`, (h2) `Clipboard Viewer
Ignore`, and the Lightshot report: (i) a Qt-style `IDataObject` via `OleSetClipboard` (delayed rendering; CF_DIB
BI_BITFIELDS with masks after a 40-byte header, CF_DIBV5 with a profile, "PNG" as TYMED_ISTREAM), (ii) the same while a
second clipboard listener in the process (simulating another clipboard manager) opens the clipboard on the change, holds it 800 ms and then
reads CF_DIB, (iii) CF_BITMAP only while the clipboard is held for 1.5 s. The dispatcher is pumped up to 3 s per case
(8–12 s for the image/contention cases); stored cases must have the right text, or the right image size, description
and pixel colour; skipped cases the right reason; the store must hold exactly the stored clips and `QuickPasteQuery`
(the popup's query after Show) must return them newest first. The result line reports how each image was decoded,
whether contention was reproduced, and how many changes arrived through the listener and through polling. The user's
clipboard is backed up and restored.

Logging is disabled and nothing is written to %APPDATA%. Output: redirected stdout if present, else the parent console
(`AttachConsole` + `CONOUT$`); `--report <file>` also writes a tab-separated report (CI prints and uploads it). Exit 0/1.

## Not done / differences from the Mac app

- Hold-the-hotkey-to-cycle-and-release-to-paste: the hotkey toggles the popup.
- Copy buffers, Friends (LAN), QR code, compare window, web search/translate, custom themes/theme editor, search
  highlight in rows, "last ten" global position hotkeys, per-group/move-to-group global hotkeys (groups with a global
  hotkey open in Quick Paste), Delete Clip Data window, restore-from-backup UI (backup only), clip export/import
  files, play sound on copy, stitched multi-image paste.
- "Rich Text" paste of an HTML-only clip falls back to plain-text RTF (no HTML → RTF converter on Windows).
- Desktop notes edit plain text (as on the Mac); the editor window edits rich text.
- Mica/Acrylic applies when the popup window is first created (restart after changing it).

## Manual test checklist (Windows 10 and 11, 100 % / 150 % / mixed-DPI monitors)

1. First run: welcome HUD, tray icon (ClipFox.ico), Run key present; turning "Start with Windows" off removes it and a
   restart doesn't re-add it. `--background` start is silent. Second launch opens Quick Paste in the first instance.
2. Copy from Notepad, Word (RTF + HTML), Chrome/Edge (HTML + PNG image copy), Paint (DIB), Explorer (files), Snipping
   Tool / Win+Shift+S, Lightshot (Qt) Copy with another clipboard manager running at the same time, a CF_BITMAP-only producer;
   KeePass/Bitwarden/1Password copies must **not** appear. ClipFox's own
   pastes must not be re-captured. Settings › Diagnostics (tray › Clipboard diagnostics…) lists each decision; Copy report works.
3. Ctrl+` at a text caret (Notepad, Word, VS Code, browser address bar) and with no caret; popup on the right monitor,
   inside the work area, correct size on mixed DPI; closes on click elsewhere; Esc restores focus.
4. Paste into Notepad, Word, Chrome, Windows Terminal/cmd (plain-text apps), an elevated app (expect the HUD
   message), UWP apps (Mail/Sticky Notes). Shift+Enter, Alt+Shift+Enter, Ctrl+1…0, multi-select paste, Special Paste.
   Check the Shift/Ctrl you're still holding doesn't leak into the target.
5. Foreground restore when another window grabbed focus (the ALT-tap fallback must not open the target's menu bar).
6. Drag a text clip / image clip / file clip to Explorer, Word, Paint; temp files under `%LOCALAPPDATA%\ClipFox\drag` are
   removed on lock and exit.
7. Vault: set up with Windows account (Hello fingerprint/face/PIN; then on a PC without Hello → Windows password
   prompt; Microsoft account; PIN-only account → explanation), with ClipFox password (wrong password back-off). Lock on
   Win+L and sleep; auto-lock; locked rows show "Locked note"; delete protection; Reset vault (type DELETE).
8. Sync with a OneDrive/Google Drive folder and the Mac app; passphrase stored in Credential Manager (`ClipFox/sync`).
9. Hotkey conflicts (e.g. set Quick Paste to a combination another app owns → warning in Settings › Hotkeys); recorder.
10. Light/Dark/System switching live (change Windows app mode while running), accent colours, font size, density,
    Mica/Acrylic on Windows 11 22H2+, dark menus/combo boxes/scroll bars.
11. Sticky notes: colours, pin, autosave, locked view, position restore after unplugging a monitor.
12. Tray menu: recent clips (locked shown as "Locked note"), capture items, Sync Now, Exit.
13. `ClipFox.exe --self-test` from cmd, PowerShell and CI (exit code, summary visible).
