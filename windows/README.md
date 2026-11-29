# ClipFox for Windows

The Windows edition of **ClipFox**, the clipboard history and screenshot manager (the macOS app lives in the root of
this repository). It keeps everything you copy (text, rich text, HTML, images, files), lets you search and paste it
again from a Quick Paste popup, captures and annotates screenshots, protects sensitive notes in an encrypted vault,
and syncs history with the Mac app through any cloud folder.

## Requirements

- Windows 10 version 1809 (build 17763) or later, or Windows 11
- x64 or ARM64 PC (use the matching download; the x64 build also runs on ARM64 under emulation)
- No .NET installation needed: the app is self-contained

## Install

Download from the [Releases](https://github.com/NazmulGit/ClipFox/releases) page:

| File | What it is |
|---|---|
| `ClipFox-<version>-win-x64-setup.exe` | Installer for Intel/AMD PCs |
| `ClipFox-<version>-win-arm64-setup.exe` | Installer for ARM64 PCs (Snapdragon, etc.) |
| `ClipFox-<version>-win-<arch>-portable.zip` | Portable build: unzip anywhere and run `ClipFox.exe` |
| `SHA256SUMS-windows.txt` | SHA-256 checksums of the files above |

The installer is per-user: it needs no administrator rights and installs to `%LOCALAPPDATA%\Programs\ClipFox`. It
adds a Start-menu shortcut, optionally a desktop shortcut and the "Start ClipFox when Windows starts" option (a
`ClipFox` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, removed again on uninstall). Uninstall
from **Settings → Apps → Installed apps**. Your history and settings in `%APPDATA%\ClipFox` are kept.

### "Windows protected your PC" (SmartScreen)

The builds are not code-signed, so Microsoft Defender SmartScreen may warn the first time you run the installer or the
portable `ClipFox.exe`. Click **More info → Run anyway**. You can check the download against `SHA256SUMS-windows.txt`
first:

```powershell
Get-FileHash .\ClipFox-2.0.2-win-x64-setup.exe -Algorithm SHA256
```

## Using it

- **Ctrl+`** opens Quick Paste (change it in Settings → Hotkeys). Type to search; Enter pastes.
- Search syntax (same as the Mac app): words are ANDed, `OR` / `AND` / `NOT` (upper case) and `!word`,
  `"exact phrase"`, `*` wildcard; `/q text` searches quick-paste text only, `/f text` the full clip text. Contains and
  regular-expression modes are available in Settings.
- **PrintScreen** captures an area, **Ctrl+Shift+5** a window, **Ctrl+Shift+3** the full screen.
- Special paste: plain text, Markdown, HTML source and text transforms (UPPER CASE, Slugify, …).
- Lock sensitive notes in the vault (AES-256-GCM, password-protected); locked notes are never deleted by retention,
  never synced and hidden until you unlock.

## What gets recorded

Everything Windows clipboard history (Win+V) records: text from any app, rich text, HTML, files, and images in any of
the usual clipboard formats (PNG, CF_DIBV5, CF_DIB or a plain bitmap; screenshots from Snipping Tool and other tools
included). Copies that apps mark as private, as password managers do (`ExcludeClipboardContentFromMonitorProcessing`,
`CanIncludeInClipboardHistory = 0`, `Clipboard Viewer Ignore`), are skipped, and so are apps you list under
**Settings → General → Apps**.

If something you copied doesn't show up, open **Settings → Advanced → Clipboard diagnostics**: it lists the last 30
capture decisions (format names and the outcome, never the contents) and opens the log folder for a bug report.

## Import history from another clipboard manager

**Settings → General → Import…** reads another clipboard manager's history database (read-only; the other app's data
is not changed). When one is found in its default location ClipFox offers the import once at startup; you can also
choose a database file yourself. Text (Unicode and ANSI), rich text, HTML and PNG images are imported together with
groups, dates, "never auto delete" and quick-paste text; other formats are skipped.

## Sync with the Mac app

ClipFox for Windows and ClipFox for Mac share history through a folder that your cloud app already syncs — there is
no ClipFox server, account or OAuth:

1. On every computer, open **Settings → Sync** and choose the same cloud folder: Google Drive for desktop (`My Drive`,
   e.g. `G:\My Drive`), OneDrive, Dropbox, iCloud for Windows (`iCloudDrive`) or Box. Detected folders are listed;
   any other folder works too.
2. Enter the **same sync passphrase** (at least 12 characters) everywhere.

ClipFox creates a `ClipFox Sync` sub-folder and writes one end-to-end encrypted `device-<id>.dmsync` file per computer (AES-256-GCM, PBKDF2-SHA256 with 600 000 iterations,
compressed JSON). The format is byte-for-byte the same as the Mac app's; every device adds the clips it doesn't have
yet. Deletions are not propagated, locked notes and file references are never synced, and the cloud provider only
ever sees ciphertext. Optional daily backups (`backup-<date>-<device>.dmsync`) can be restored on either platform.

## Build from source

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/download). The core library and its tests build and run on
Windows, macOS and Linux; the app itself (WPF) builds anywhere (`EnableWindowsTargeting`) but runs only on Windows.

```sh
dotnet build windows/ClipFox.slnx          # everything
dotnet test  windows/ClipFox.slnx          # xUnit tests of ClipFox.Core
windows/scripts/publish.sh 2.0.2           # self-contained single-file ClipFox.exe for win-x64 and win-arm64,
                                           # plus portable zips, in windows/dist/
```

Installers are built by CI (`.github/workflows/windows.yml`) with [Inno Setup 6](https://jrsoftware.org/isinfo.php) from
`windows/installer/ClipFox.iss`. To build one locally on Windows after publishing:

```powershell
iscc /DArch=x64 /DAppVersion=2.0.2 /DSourceDir=..\dist\win-x64 windows\installer\ClipFox.iss
```

Layout:

| Path | Contents |
|---|---|
| `src/ClipFox.Core` | Cross-platform core: SQLite clip store (same schema v2 as macOS), search, transforms, HTML→Markdown, CF_HTML, settings, vault crypto, `.dmsync` sync engine, cloud-folder detection, DIB → PNG, history import |
| `src/ClipFox.App` | WPF tray app: clipboard listener, hotkeys, Quick Paste, settings, vault, sync UI, sticky notes, screenshots |
| `tests/ClipFox.Core.Tests` | xUnit tests, including the cross-platform sync fixtures in `Fixtures/` |
| `installer/ClipFox.iss` | Inno Setup script (per-user, x64 / arm64 via `/DArch=`) |
| `scripts/` | `publish.sh`, `verify-sync-compat.sh` (Swift reads the C# fixture), `make-ico.sh` |
| `docs/CORE_API.md` | Architecture and the Core API contract |
| `docs/APP.md` | The WPF app: services, windows, capture pipeline, self-test |
| `docs/SCREENSHOTS.md` | Screenshot capture, annotation, beautify and upload |

`windows/scripts/verify-sync-compat.sh` (macOS) compiles the Mac `SyncEngine` with a small harness and checks that it
decodes the C#-written `win-snapshot.dmsync`; the C# test `SyncCompatTests` decodes the Swift-written
`mac-snapshot.dmsync`. Regenerate the fixtures with `--regenerate` (Swift) and `CLIPFOX_WRITE_FIXTURES=1 dotnet test`
(C#).

## License

ClipFox is free software under the GNU General Public License v3.0 (GPL-3.0). See [LICENSE](../LICENSE).
