# Changelog

All notable changes to ClipFox are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/) and the project uses [Semantic Versioning](https://semver.org/).

## [Unreleased]
### Added/Fixed (Windows Ditto import)
- **Images** copied as `CF_DIB` / `CF_DIBV5` in a Ditto history are imported as PNG (before, such clips were
  skipped). JPEG, GIF and TIFF clips are kept when their data has the right signature. Oversized or malformed image
  headers are skipped before any decoding.
- **File lists** (`CF_HDROP`) are imported as file references. Only the list of paths is stored; the listed files
  are not opened or copied. Lists stored larger than 8 MiB are skipped.
- **Custom app formats** can be imported (option, off by default). They follow the "Keep all clipboard formats" rules
  and stay on this PC (never synced).
- **Safer open**: the history file is opened read-only and no file is created next to it (also for WAL-mode
  databases); locked, damaged or non-Ditto files are refused with a clear message; limits on rows, sizes and images;
  one bad row no longer stops the import; the import can be cancelled.
- **Summary**: imported, already present and skipped counts per reason, without clip content. Imported clips carry
  the source app `Ditto (imported)`, so an import can be undone by deleting those clips.
- Clips with images, file lists or custom formats are not imported twice, also inside groups. Text / RTF / HTML / PNG
  clips inside groups are still imported again on a second run, as before.
- Build warning CS8600 in `FileUrls.ToPath` fixed (no behaviour change).

### Added/Fixed (Windows Ditto import, follow-up CF-D02B)
- **Import dialog**: the import now asks, unchecked by default, whether to "Also keep custom clipboard formats (local
  only, never synced)". It no longer depends on the "Keep all clipboard formats" setting. The import uses the same
  "Never keep these formats" list as capture, can be cancelled from a progress window, and shows the summary's
  counts. Errors show a fixed message without the file path.
- **Read-only open**: databases without WAL are now also opened through a read-only `file:` URI (`mode=ro`), in
  addition to the read-only open flag. A database with an unfinished write (hot journal) is refused and left
  untouched.
- **Metafiles (F15)**: a copy that offers only an old-style metafile (`CF_METAFILEPICT`) is captured through the
  enhanced metafile Windows makes from it, as before. When none can be had, Clipboard diagnostics now give a specific
  reason instead of "no format ClipFox records". Metafile rows in an imported history are skipped and counted.
- Docs: `docs/kb/b7-provenance.md` (provenance statement, upstream-reference register, asset inventory). Two
  covering-test names in `docs/kb/legacy-compat.md` were corrected.
- Docs: `docs/kb/rich-formats.md` (Rollback) notes that after a rollback, 2.0.x folder sync pushes the
  `com.clipfox.win*` rows of this version's clips into the sync folder; other 2.0.x devices store them as inert rows.

### Fixed (Windows)
- **File copies**:
  - Copies whose paths use the extended-length form (`\\?\C:\...`, `\\?\UNC\...`) are recorded; before, the whole
    copy was dropped.
  - A file whose name looks percent-encoded (e.g. `%E6%97%A5.txt`) pastes back with its real name.
  - `file://localhost/` URLs paste as local paths.
  - ANSI file lists use the system code page.
  - File lists larger than 4 MiB (about 20 000 files) are recorded, and lists over 10 000 files are no longer cut
    short. A list over the maximum clip size is reported as too large.
- **HTML copies** from apps that write character offsets in the CF_HTML header keep their exact fragment.
- **GIF / TIFF images**: copies offered only as GIF or TIFF (`GIF`, `image/gif`, `CF_TIFF`, `TIFF`, `image/tiff`)
  are recorded as images.
- **Tests**: the clipboard read logic moved behind a testable interface. 62 new tests use an in-memory clipboard with
  synthetic data. No database, settings or sync change.

### Added (Windows clipboard parity)
- **RichEdit RTF** (`Rich Text Format Without Objects`, `RichEdit Text and Objects`) is recorded as RTF.
- **HTML source**: the `SourceURL` and the HTML around a copied fragment are kept and written back by Original paste.
- **Cut files** keep their cut flag (`Preferred DropEffect`); pasting them in Explorer moves them again. Copy stays
  the default.
- **Shell IDList Array** copies with file-system items are recorded as files; others get a clear diagnostic.
- **Metafile-only copies** (`CF_ENHMETAFILE`) are rendered to PNG; the raw EMF (up to 8 MiB) is written back by
  Original paste.
- **Original multi-paste** of HTML / RTF clips writes one HTML fragment and one valid RTF document, with the
  separator and reverse-order settings.
- **Special Paste › Stitch Images** Side by Side / Top to Bottom (up to 16384 pixels per side).
- **Opt-in settings** (Settings › Advanced, all off by default):
  - "Keep all clipboard formats": registered app formats, byte for byte, written back under the same name.
  - "Copy virtual files": mail attachments and zip items, copied into a capped cache that is cleaned up with
    their clips.
  - "Copy file contents": a copied text file also becomes text; one image file also becomes an image.

  These formats stay on this PC and are never synced.
- **Clipboard contention**: the open / retry loop moved to Core with busy counters (tested with a virtual clock).

### Added (Windows, preview — not shippable; no server exists)
- Account sync core (`ClipFox.Core.AccountSync`, opt-in, default **off**): clean-room HPKE (RFC 9180, P-256 /
  HKDF-SHA256 / AES-256-GCM), CFIT v1 item envelope, signed hash-chained device roster with fork / rollback / withheld
  entry detection, device approval by safety code or QR, revocation with key rotation and optional "Re-encrypt
  history", recovery key, outbound filter with hard exclusions and a sensitive-content detector, retention limits.
  See `docs/kb/account-sync.md`.
- In-memory test / demo adapters (fake sign-in, in-process relay, fake clock); no network code.
- Settings › Sync › "Account sync (preview)" demo, hidden unless `"AccountSyncPreview": true` is set in
  `app-settings.json`; labelled "Demo mode: no server, nothing leaves this PC".
- Tests for design cases T-C1…T-C4, T-A1…T-A6, T-R1…T-R3, T-S1…T-S3, T-M1…T-M3, T-Q1, T-H1, T-L1, T-P1, T-U1.
- Account sync **folder relay** (Windows only): a real transport between Windows PCs through a folder the user
  picks (Google Drive, OneDrive, Dropbox, iCloud Drive, Box or a LAN/NAS share). Only ciphertext files go into
  `ClipFox Account Sync`, in per-device append-only directories with immutable roster files. Writes are atomic,
  reads are capped, and the engine stops at "possible tampering" on a forked roster. No server, no sign-in, no
  network code. Keys are DPAPI-protected and engine state lives in `%LOCALAPPDATA%\ClipFox\account-sync`, never in
  the shared folder. macOS is not implemented; phones are not built (Paste/Share only). See `docs/kb/account-sync.md`.
- Settings › Sync › "Account sync (preview)": a carrier selector ("Demo (in-memory, nothing leaves this PC)" or "My
  own folder … – ciphertext only"), folder picker with detected cloud folders, consent naming the folder, "Sync is
  OFF" banner, device approval by typed safety code, Deny / Revoke, caps, retention and sensitive exclusions. It is
  still behind the preview flag, and the folder mode uses a separate preview clip store.
- Tests: 28 in-process folder-relay tests, 14 two-process tests (each device step is a separate process of the
  test-only `ClipFox.SyncPeer`) and 11 settings-logic tests; leak / layout scan of the folder after each test.

### Changed (Windows)
- Settings › Advanced: the option that skips copies marked "don't show in clipboard history" has a clearer label and
  help text. The default (recorded) is unchanged.
- The history database gets three additive columns (`NoCloud`, `SyncState`, `SyncItemId`); `user_version` stays 2,
  so 2.0.x builds keep opening it. Copies marked "don't upload to cloud clipboard" (`CanUploadToCloudClipboard = 0`)
  are still recorded and are now marked `NoCloud`, which account sync never sends. Folder sync (`.dmsync`) is unchanged.

### Mobile = Paste/Share only
- Phones do not let apps watch the clipboard. A future ClipFox for iPhone / Android adds clips with Paste or Share
  and copies a synced clip only when it is tapped (remote / sensitive flags, local-only with expiry). No mobile app
  exists yet.

## [2.0.2] - 2026-11-29
### Fixed (Windows)
- Copies are never dropped when another clipboard manager is reading at the same time (wait up to 3 s, retry
  late-rendered images, re-queue instead of marking the copy handled) — screenshots copied from Lightshot and similar
  tools are saved again.
- Image decoder chain for PNG, DIB/DIBV5 (Qt bit-field layout, colour profiles, palettes, 16-bit, RLE), JPEG and
  bitmaps; raw images are kept if conversion fails.
- Skip rules match other clipboard managers (stricter mode optional); diagnostics in the tray menu.

## [2.0.1] - 2026-11-29
### Fixed (Windows)
- Every normal copy is recorded again (text, images, other screenshot tools), matching Win+V; copies marked
  "don't upload to cloud clipboard" are no longer skipped; real hidden listener window + change-counter fallback;
  PNG/DIB/DIBV5/bitmap decoding; Clipboard diagnostics page; end-to-end capture test on Windows CI.
- History database file is fully closed on shutdown (SQLite commands are disposed with their readers).

Brand cleanup: all legacy names removed; database renamed to `ClipFox.db`; Keychain items and vault labels upgraded
automatically; Friends protocol v3 (update all Macs).

### Changed
- **Database file** is now `~/Library/Application Support/ClipFox/ClipFox.db`. At startup the database file used by
  earlier versions is renamed to `ClipFox.db` together with its `-wal`/`-shm` files (never overwrites an existing file;
  on failure the old file keeps being used and the problem is logged). Sticky notes get the source app
  `io.github.clipfox.note`.
- **Keychain** services are now `io.github.clipfox` (sync passphrase, Friends passphrase, upload secrets) and
  `io.github.clipfox.vault` (vault keys). Items stored by earlier versions are copied to the new services on first
  use, verified, and left in place.
- **Vault** key wrapping uses the labels `ClipFox vault wrap v1` / `ClipFox vault verifier v1`. Keys wrapped by earlier
  versions still unlock and are re-wrapped with the new labels on the first successful unlock.
- **Friends protocol v3** (new KDF salt and handshake labels) and Bonjour type `_clipfox._tcp`. Version 2 and older
  peers are refused, so **update every Mac that shares clips to 2.0.1**.
- **Cloud sync** uses the `ClipFox Sync` folder. A sync folder created by an earlier version is renamed to
  `ClipFox Sync` once (when both exist, `ClipFox Sync` is used). The `.dmsync` format is unchanged and stays
  compatible with ClipFox for Windows.
- **Themes:** the dark built-in theme is now called **Darker** (a saved selection is upgraded automatically). Theme
  files use the format id `clipfox-theme` only; custom themes saved by earlier versions are upgraded at launch.
- **Import:** clip files are `.clipfox` only. *Import Windows History…* imports a `ClipFox.db` copied from ClipFox for
  Windows.
- `org.clipfox.internal` is the only pasteboard marker recognised as ClipFox's own write; internal constants and
  notification names (`io.github.clipfox.*`) carry the ClipFox name throughout.

### Upgrade notes
- Install over 2.0.0. History, settings, locked notes, themes and sync carry over automatically.
- If macOS asks whether ClipFox may use an existing Keychain item, choose **Always Allow**.
- Friends sharing works only between Macs that all run 2.0.1.

## [2.0.0] - 2026-11-29
First release of **ClipFox — Clipboard & Screenshot**, for Mac and Windows.

### ClipFox for Mac
- **Native universal app** (Apple silicon M1–M5 and Intel), macOS 13 Ventura or later; menu-bar icon, optional Dock
  icon, starts at login by default.
- **Clipboard history** for text, RTF, HTML, images and file references in a local SQLite database (folder `0700`,
  file `0600`), with per-type control, include/exclude apps, size limits and duplicate handling. Password-manager clips
  are never stored.
- **Full formatting:** web archives, RTFD, JPEG/GIF/HEIC, PDF and links are kept byte for byte (64 MiB per format), so
  a copy from Safari, Notes or Pages pastes back with its headings, styles and pictures. Rich-only clips get derived
  plain text for search.
- **Quick Paste popup** (⌃`, plus two alternates): search (wildcard, contains, regex; description, full-text and
  quick-paste scopes), nested groups with a sidebar, sticky clips, paste positions ⌘1–⌘0, hold-modifier cycling,
  always-on-top, thumbnails, colour swatches, previews, built-in editor, properties, compare, local QR codes, web search
  and translate.
- **Paste formats:** Original, Plain Text, Rich Text (no images), Markdown (⌥⇧Return) and HTML Source; Paste As /
  Copy As submenus; default paste format; always paste plain text into chosen apps; **Save Clip As…** (⌘⇧S).
- **Special paste:** UPPER, lower, Capitalize, Sentence case, Invert, Trim, CamelCase, ASCII-only, remove line feeds,
  +line feed(s), +current time, Typoglycemia, Slugify; multi-paste with separator and reverse order; stitched images.
- **Copy buffers** (5) and global hotkeys (activate ×3, text-only paste, save clipboard, last-ten positions, per-clip,
  per-group).
- **Copy Rules:** ignore, rewrite (regex), strip to plain text, make sticky, never auto-delete or file into a group,
  matched by app or text. No scripts are run.
- **Retention:** max entries, expiry, delete unused clips, delete clip data, compact, backup and restore.
- **Import/export:** `.clipfox` export/import, import of ClipFox for Windows history, export to text or image files,
  Share menu, multi-clip drag and drop as real files.
- **Friends:** end-to-end encrypted LAN clip sharing (X25519 + PSK, ChaCha20-Poly1305, forward secrecy). Off by default.
- **Screenshots (Lightshot replacement):** area (⌃⇧4), window (⌃⇧5) and full-screen (⌃⇧3) capture with a frozen-screen
  overlay, selection move/resize, magnifier with colour code, ⌘A whole screen and hold-⌘ instant copy; pen, line,
  arrow, rectangle, ellipse, marker, text, numbered steps, pixelate, blur, eyedropper, undo/redo; copy, save
  (PNG/JPG/BMP), print, pin to screen. Every screenshot is added to the clipboard history.
- **Beautify:** 18 presets, gradient/solid/transparent backgrounds, padding, rounded corners, shadow, outline,
  macOS-window and browser frames, aspect ratios; per capture or automatic.
- **Upload and share:** free uploads without an account through Catbox (default, permanent) or Litterbox (1–72 h), plus
  0x0.st, Imgur with your own Client-ID or a custom HTTPS endpoint; a notice naming the host appears before uploading;
  returned links are checked against the provider's host; share links for X, Facebook, Pinterest, VK, Reddit, LinkedIn,
  WhatsApp, Telegram and email; search similar images.
- **Locked sticky notes (vault):** AES-256-GCM at rest; unlock with Touch ID / Mac login password or a ClipFox
  password; protected from every delete path; auto-lock, lock on sleep/screen lock; New Sticky Note (⌥⌘N) and floating
  desktop notes.
- **Cloud sync and backup** through any folder your cloud app syncs (Google Drive, iCloud Drive, Dropbox, OneDrive,
  Box): end-to-end encrypted snapshots, additive merge across Macs and PCs, rolling backups, restore.
- **Appearance:** light/dark/system, accent colour, 12 built-in themes, theme editor with import/export, row density,
  timestamps, source-app icons, format badges, translucent popup, menu-bar icon styles.

### ClipFox for Windows
- **Native Windows 10 (1809+) / 11 app for x64 and ARM64**, installer (per-user, no admin) or portable zip.
- **Clipboard history:** tray icon, Quick Paste popup on **Ctrl+`**, search (wildcard / contains / regex), groups,
  sticky clips, paste positions Ctrl+1…0, Paste As (original, plain text, rich text, Markdown, HTML source), all
  special-paste transforms, multi-paste, drag-out, previews, editor, properties.
- **Screenshots (Lightshot replacement):** **PrintScreen** area capture (falls back to Ctrl+Shift+4 if Windows'
  Snipping Tool owns the key), Ctrl+Shift+5 window, Ctrl+Shift+3 full screen; every Lightshot tool plus blur,
  pixelate, steps; copy, save, print, pin, **free upload (Catbox)** and share links, search similar; Beautify with 19
  presets including a Windows 11 frame.
- **Locked sticky notes:** unlock with Windows Hello / your Windows account or a ClipFox password; desktop notes.
- **Cloud sync with the Mac app:** pick your Google Drive, OneDrive, Dropbox or iCloud Drive folder; the encrypted
  `.dmsync` format is byte-compatible with ClipFox for Mac (verified both ways in tests), so Mac and PC share history.
- Start with Windows, light/dark theme, hotkey recorder, retention, backup.
- Unsigned build: Windows SmartScreen shows a warning on first run (**More info → Run anyway**).

### Security
- Bound SQL everywhere, no plug-in or script execution, allow-list HTML sanitiser, link scheme policy, image size
  probing, hardened import of untrusted databases, bounded Friends inbox. See `docs/kb/security-review-2.0.md` and
  `docs/kb/security-review-v12.md`.
