# Plan: decisions and roadmap

ClipFox is an independent, open-source (GPL-3.0) clipboard manager and screenshot tool for Mac and Windows. This
page records the architecture decisions behind it and what comes next.

## Architecture decisions
| Topic | Decision | Why |
|---|---|---|
| Approach | Native apps per platform: Swift (AppKit popup, SwiftUI preferences) on Mac, .NET/WPF on Windows | Fast start-up, small footprint, real system integration; no Electron or Wine |
| Name / ids | ClipFox; bundle id `io.github.clipfox.ClipFox`; SwiftPM `ClipFox` / `ClipFoxCore`; repo `NazmulGit/ClipFox` | One name that covers clipboard and screenshots on two platforms |
| License | GPL-3.0 | Free and open source; improvements stay open |
| Min macOS | 13 Ventura | SMAppService, modern SwiftUI; covers all Apple-silicon Macs |
| CPU | Universal (arm64 + x86_64); Windows x64 + ARM64 | Apple silicon M1–M5 native, Intel still works; native ARM64 on Windows |
| Storage | SQLite3 (system library), one schema shared by both platforms (`Main` / `Data` / `CopyBuffers`, docs/kb/data-model.md), file `ClipFox.db` | Simple, robust, inspectable; lets the Mac import a PC's history |
| Default hotkey | ⌃` (Control+backtick) on Mac, Ctrl+` on Windows | Reachable with one hand, rarely used by other apps |
| Signing | Ad-hoc + hardened runtime (Mac); unsigned (Windows) | No Developer ID / code-signing certificate yet; Gatekeeper and SmartScreen steps documented |
| Networking | LAN sharing ("Friends") is opt-in, authenticated and encrypted with forward secrecy (docs/kb/friends-protocol.md) | A clipboard manager must never expose history to the network by default |
| Automation | Declarative Copy Rules instead of scripts or plug-ins | No code-execution surface |
| Paste formats | Original, Plain Text, Rich Text, Markdown, HTML Source; pure-Swift HTML→Markdown, no WebKit for untrusted HTML | Full fidelity when wanted, safe conversions always |
| Screenshot upload | User-chosen provider; Catbox by default (free, no account), Litterbox, 0x0.st, Imgur with the user's own Client-ID, custom HTTPS endpoint, or Off; a notice naming the host before the first upload; returned links pinned to the provider's host | Uploading works out of the box without an account, with clear consent |
| prnt.sc | Not used | Lightshot's server has no public API and no terms for third-party clients; its links are sequential and widely scraped |
| Capture engine | Frozen full-screen snapshot per display, then ClipFox's own overlay (ScreenCaptureKit on macOS 14+, CoreGraphics on 13) | Selection, handles and tools behave the same everywhere |
| Lock | Per-clip lock: AES-256-GCM at rest with a random data key; unlock via Touch ID / Mac login password (macOS prompt) or a separate ClipFox password (PBKDF2-SHA256 600k); auto-lock; locked clips survive every delete path | "Can't be deleted by mistake" plus real confidentiality at rest |
| Sticky notes | A sticky note is a top-sticky clip that can be locked, with an optional floating desktop window | Reuses sticky + lock instead of a second data model |
| Cloud | Folder-based end-to-end encrypted sync/backup through whatever the cloud app syncs (Google Drive, iCloud Drive, Dropbox, OneDrive, Box…), `ClipFox Sync` sub-folder, `.dmsync` format shared with Windows | No OAuth app, no tokens; the provider never sees plaintext; works with every provider |
| Secrets | Keychain only (`io.github.clipfox`, `io.github.clipfox.vault`) through an injectable `KeychainBackend` | Testable without touching the real Keychain |
| Upgrades | Renamed identifiers are upgraded once and non-destructively (database file, Keychain items, vault labels, sync folder, theme files); all old names live in `Sources/ClipFoxCore/LegacyNames.swift` | Updates never lose data; the rest of the code base uses only current names |

## Status (2.0.1)
- [x] Clipboard history, Quick Paste, groups, stickies, paste formats, special paste, copy buffers, Copy Rules
- [x] Screenshots, annotation, Beautify, upload and share
- [x] Locked notes (vault), sticky and desktop notes
- [x] Cloud-folder sync and backup, compatible between Mac and Windows
- [x] Friends LAN sharing (protocol v3)
- [x] Appearance: themes, theme editor, row styles, menu-bar icons
- [x] ClipFox for Windows (x64 + ARM64)
- [x] Brand cleanup: database `ClipFox.db`, Keychain services and vault labels upgraded, Bonjour `_clipfox._tcp`

## Roadmap
| Item | Notes |
|---|---|
| Developer ID signing and notarization (Mac), code signing (Windows) | Removes the Gatekeeper / SmartScreen steps and keeps permissions across updates |
| Deletion sync | Today sync only adds clips; propagate deletions with tombstones shared between devices |
| PAKE for Friends | Remove offline passphrase guessing from captured Hello messages (CPace or SPAKE2+) |
| Friends on Windows | Same protocol v3 on the Windows edition |
| Rich formats over Friends | Send RTFD, web archives and images beyond the core set |
| Translations | Strings are centralised; add localisations |
| Custom mouse mapping, external editor, custom database location | Smaller preferences items |
| Copy file contents into a clip | Store file data, not only file references |
