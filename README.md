<p align="center"><img src="docs/assets/icon.png" width="128" alt="ClipFox icon"></p>

<h1 align="center">ClipFox — Clipboard & Screenshot for Mac and Windows</h1>

<p align="center">
A fast, private, open-source clipboard manager and screenshot tool.<br>
Mac: universal app for Apple silicon (M1–M5) and Intel Macs · macOS 13 Ventura or later · Windows 10/11 (x64 and ARM64) · GPL-3.0
</p>

<p align="center">
  <a href="https://nazmulgit.github.io/ClipFox/"><b>Website</b></a> ·
  <a href="https://github.com/NazmulGit/ClipFox/releases/latest"><b>Download for Mac</b> (.dmg)</a> ·
  <a href="https://github.com/NazmulGit/ClipFox/releases/latest"><b>Download for Windows</b> (setup .exe)</a>
</p>

<p align="center">
  <a href="https://github.com/NazmulGit/ClipFox/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/NazmulGit/ClipFox?color=f07a1a&label=release"></a>
  <a href="https://github.com/NazmulGit/ClipFox/actions/workflows/windows.yml"><img alt="Build" src="https://img.shields.io/github/actions/workflow/status/NazmulGit/ClipFox/windows.yml?branch=main&label=build"></a>
  <img alt="Platforms" src="https://img.shields.io/badge/platform-macOS%20%7C%20Windows-1b1838">
  <a href="LICENSE"><img alt="License" src="https://img.shields.io/badge/license-GPL--3.0-2b2560"></a>
</p>

---

ClipFox keeps everything you copy in a local database. You can search it, organise it, transform it and paste it
back from a fast keyboard popup. It also captures, annotates, beautifies and shares screenshots. On the Mac it is a
native Swift/AppKit app; on Windows a native .NET/WPF app. No Wine and no Electron.

<p align="center"><img src="docs/assets/screenshot-quickpaste.png" width="380" alt="Quick Paste popup"></p>

## Why

Copying and pasting is something you do hundreds of times a day, so the tool behind it should be fast, keyboard
first and trustworthy. ClipFox is built around three ideas:

- **Fast.** One hotkey opens your history at the caret. Type to search, press Return to paste. Groups, sticky clips,
  paste formats, special paste and copy buffers are all one keystroke away.
- **Private.** Your history stays in a local database on your computer. No account, no telemetry, no server.
  Sharing and sync are off until you turn them on, and then they are end-to-end encrypted.
- **The same on Mac and PC.** The Mac and Windows editions share the database layout, the keyboard model and the
  encrypted sync format, so your history follows you between both.

It is free and open source.

## Install (Mac)

1. Download `ClipFox-<version>-universal.dmg` from [Releases](https://github.com/NazmulGit/ClipFox/releases).
2. Open the DMG and drag **ClipFox** onto **Applications**.
3. First launch: the app is open-source and ad-hoc signed, not notarized by Apple. **Right-click → Open**, or go to
   *System Settings → Privacy & Security → Open Anyway*. As an alternative:
   ```bash
   xattr -dr com.apple.quarantine /Applications/ClipFox.app
   ```
4. Grant **Accessibility** when asked (*System Settings → Privacy & Security → Accessibility*). ClipFox needs it to
   type ⌘V into the app you were using. Without it, clips are still placed on the clipboard for you to paste.
5. For screenshots, grant **Screen Recording** the first time you capture (*System Settings → Privacy & Security →
   Screen & System Audio Recording*). ClipFox is ad-hoc signed, so macOS asks again after each update.

Verify the download (optional):
```bash
shasum -a 256 -c ClipFox-2.0.1-universal.dmg.sha256
```

Updating from 2.0.0 is automatic: install the new version over the old one. Your history, settings, locked notes
and sync setup carry over. If you use **Friends** (LAN sharing), update every Mac to 2.0.1, because 2.0.1 uses a new
protocol version.

## Windows

ClipFox for Windows ships in the same release. Download the installer that matches your PC:

| File | For |
|---|---|
| `ClipFox-<version>-win-x64-setup.exe` | Intel/AMD PCs (Windows 10 1809 or later, Windows 11) |
| `ClipFox-<version>-win-arm64-setup.exe` | ARM64 PCs (Snapdragon and others) |
| `ClipFox-<version>-win-<arch>-portable.zip` | Portable build, no installation |

The installer is per-user and needs no administrator rights. The builds are not code-signed, so SmartScreen may warn
on first run: click **More info → Run anyway**. Requirements, features, sync with the Mac and building from source are
described in [windows/README.md](windows/README.md).

## Use

| Action | Keys |
|---|---|
| Open Quick Paste | **⌃`** (Control + backtick). Configurable, plus two alternates |
| Paste selected (default format) / plain text | Return / ⇧Return (or double-click) |
| Paste as Markdown | ⌥⇧Return |
| Save clip as RTF/RTFD, web archive, HTML, Markdown, text or PNG | ⌘⇧S |
| Paste position 1–10 | ⌘1 … ⌘0 (⌥⌘ for plain text) |
| Search | just type (wildcard `*`, `OR`, `NOT`, `"phrases"`; `/f` full text, `/q` quick-paste text) |
| Preview / Edit / Properties | Space or F3 / ⌘E / ⌘I |
| New clip / new group / groups sidebar | ⌘N / ⌃⌘N / ⌘G |
| Group from selection | F7 or ⌘⇧N |
| Always on top | ⌃Space |
| Copy without pasting | ⌘C |
| Delete | ⌘⌫ or ⌦ |
| Lock / unlock selected notes · lock vault now | ⌘L · ⇧⌘L |
| New sticky note | ⌥⌘N |
| **Screenshot:** area · window · full screen | **⌃⇧4** · **⌃⇧5** · **⌃⇧3** (configurable) |
| Back to parent group / History | ⌘↑ / Home |
| Hold ⌃ and press ` repeatedly | moves down the list; releasing ⌃ pastes the selected clip |

On Windows the same actions use Ctrl in place of ⌘ (Quick Paste on **Ctrl+`**, area screenshot on **PrintScreen**).

Right-click a clip for **Paste As** / **Copy As** (Original, Plain Text, Rich Text without images, Markdown,
HTML Source), **Save Clip As…**, **Special Paste** (UPPER, lower, Capitalize, Sentence case, Invert, Trim, CamelCase,
ASCII-only, remove line feeds, +line feed(s), +current time, Typoglycemia, Slugify, stitched images), stickies,
ordering, groups, QR code, compare, web search, translate, share, export and *Send To* friends.

## Features

- **Capture:** text, rich text, HTML, images and file references, with per-type control, include/exclude apps,
  size limits and duplicate handling. Password-manager clips are never stored.
- **Full formatting:** copies from Safari, Notes, Pages or Mail keep their headings, styles and pictures (web
  archives, RTFD, JPEG/GIF/HEIC, PDF, links), so pasting into Notes brings the whole layout back. Choose a default
  paste format, always paste plain text into chosen apps, or paste/copy/save any clip as plain text, rich text,
  Markdown or HTML. Previews never load anything from the web.
- **Quick Paste popup:** caret, cursor or last position; 1–5 lines per row; thumbnails; colour-code swatches;
  first-ten numbers; pasted indicator; transparency; 12 built-in themes.
- **Groups:** nested groups with a sidebar, move/copy to group, group hotkeys (double-press to file the next copy),
  and open-to-group-by-app.
- **Sticky clips, never-auto-delete, per-clip global hotkeys, quick-paste text**
- **Copy buffers:** 5 extra clipboards with their own copy/cut/paste hotkeys.
- **Copy Rules:** ignore, rewrite (regex), strip to plain text, make sticky or file into a group, matched by app or
  text. Declarative and safe: no scripts are ever run.
- **Retention:** max entries, expiry by last use, delete unused, delete clip data by filter, compact, backup/restore.
- **Import and export:** export/import `.clipfox` files, import the history of ClipFox for Windows
  (*Import Windows History…*), export to text or image files.
- **Friends:** share clips between your Macs on the local network, end-to-end encrypted. Off by default.
- **Screenshots (a Lightshot replacement):** press **⌃⇧4**, drag to select, move and resize the selection, then
  annotate with pen, line, arrow, rectangle, ellipse, marker, text, numbered steps, pixelate, blur and a colour
  picker (undo/redo included). Copy, save (PNG/JPG/BMP), print, pin to screen, **upload and share by link** (free, no
  account needed), share to X, Facebook, Pinterest, VK, Reddit, LinkedIn, WhatsApp, Telegram or email, or search for
  similar images. Window and full-screen capture, capture delay, and every screenshot lands in your clipboard history.
- **Beautify:** wrap a screenshot in a professional frame: 18 presets, gradient or solid backgrounds, padding,
  rounded corners, shadow, outline, a macOS window or browser frame, and 16:9/4:3/1:1 canvases. Apply it per capture
  or to every screenshot.
- **Locked sticky notes:** lock any clip or note so it can't be deleted by mistake and is encrypted at rest. Unlock
  with **Touch ID / your Mac login password** or a **separate ClipFox password**. Auto-locks on a timer, on sleep and
  on screen lock. New Sticky Note (⌥⌘N) and optional floating desktop notes.
- **Cloud sync and backup:** pick your Google Drive, iCloud Drive, Dropbox or OneDrive folder and ClipFox keeps an
  end-to-end encrypted copy of your history there, merging it across your Macs and PCs. No account or token is needed.
- **Appearance:** light/dark/system, accent colour, custom themes (import/export/editor), row density, timestamps,
  source-app icons, translucent popup, menu-bar icon choices and more.
- **Launch at login, menu-bar icon, optional Dock icon**

<p align="center"><img src="docs/assets/beautify-presets.png" width="640" alt="Beautify presets"></p>

The complete feature reference is in [docs/FEATURES.md](docs/FEATURES.md).

## Privacy

- Your clipboard history is stored only in a local database on your computer (permissions `0600` on the Mac).
- No telemetry, no tracking and no account.
- Clips copied from password managers are skipped and never stored.
- LAN sharing (*Friends*) and cloud sync are off by default. When you turn them on they are authenticated and
  encrypted; locked notes are never shared or synced.
- **Uploads happen only when you ask.** Nothing is uploaded until you press Upload on a screenshot and accept a notice
  that names the host. Out of the box ClipFox uses Catbox (catbox.moe), a free host that needs no account; you can
  switch to Litterbox (temporary links), 0x0.st, Imgur with your own Client-ID or your own HTTPS endpoint, or turn
  uploading off. Uploaded screenshots are public to anyone with the link. ClipFox is not affiliated with any of these
  services and does not use Lightshot's prnt.sc service, which has no public API.
- Screenshots need the macOS Screen Recording permission and are only taken when you press a capture hotkey.

## Security

Read [SECURITY.md](SECURITY.md). In short: bound SQL everywhere, no plug-in or script execution, password-manager
clips skipped, a `0600` database, a hardened runtime, locked notes encrypted with AES-256-GCM, and an authenticated,
encrypted LAN protocol with forward secrecy that is off by default. Review notes are in
[docs/kb/security-review-2.0.md](docs/kb/security-review-2.0.md) and
[docs/kb/security-review-v12.md](docs/kb/security-review-v12.md).

## Build from source

macOS app: you only need the Xcode **Command Line Tools** (`xcode-select --install`). The full Xcode app is not required.
```bash
git clone https://github.com/NazmulGit/ClipFox.git && cd ClipFox
scripts/test.sh                   # unit tests (swift-testing)
scripts/build_app.sh 2.0.1 7      # universal, signed dist/ClipFox.app (version, build number)
scripts/make_dmg.sh 2.0.1         # dist/ClipFox-2.0.1-universal.dmg
```

Windows app: see [windows/README.md](windows/README.md) (.NET 10 SDK).

## Documentation

| Doc | What |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Modules, API contract, keyboard map |
| [docs/FEATURES.md](docs/FEATURES.md) | Feature reference |
| [docs/PLAN.md](docs/PLAN.md) | Decisions and roadmap |
| [docs/RELEASE.md](docs/RELEASE.md) | How releases are built and published |
| [docs/RESOURCES.md](docs/RESOURCES.md) | Apple, .NET and tooling references |
| [docs/kb/](docs/kb) | Knowledge base: data model, platform notes, themes, protocol, rich formats, security reviews |
| [windows/README.md](windows/README.md) | ClipFox for Windows |
| [CHANGELOG.md](CHANGELOG.md) | Release history |

## Feedback and support

If ClipFox is useful to you, a GitHub star helps other people find it. Bug reports, feature requests and questions
are welcome in [Issues](https://github.com/NazmulGit/ClipFox/issues) and
[Discussions](https://github.com/NazmulGit/ClipFox/discussions).

## License

GPL-3.0. See [LICENSE](LICENSE).
