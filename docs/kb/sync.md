# Cloud sync and backup

Request: "able to add Google Drive and other to save data and sync". Decision (`docs/PLAN.md`): **folder-based, end-to-end encrypted,
no OAuth, no provider API, no tokens.** ClipFox writes encrypted files into a folder that the user's cloud app already syncs.

| Code | Role |
|---|---|
| `Sources/ClipFoxCore/SyncEngine.swift` | Pure logic: snapshot model, `.dmsync` codec, validation, hash index, tombstones, merge, folder runs, backups |
| `Sources/ClipFoxCore/Settings+Sync.swift` | `sync*` settings, `Settings.syncKeys` |
| `Sources/ClipFox/Services/Sync/CloudFolders.swift` | Detects Google Drive / iCloud Drive / Dropbox / OneDrive / Box / pCloud folders; "Choose folder…" panel |
| `Sources/ClipFox/Services/Sync/SyncService.swift` | `SyncServicing` implementation: Keychain passphrase, timers, status, background queue |
| `Sources/ClipFox/UI/PreferencesSync.swift` | Sync tab |
| `Tests/ClipFoxCoreTests/SyncTests.swift` | 22 tests |

## Providers
No provider is special. `CloudFolders.detect()` lists existing folders (nothing is created): `~/Library/CloudStorage/GoogleDrive-*/My Drive` (and the
account root), `Dropbox*`, `OneDrive*`, `Box*`, `pCloud*` (also iCloud/Proton/Nextcloud/Mega-style names), `~/Library/Mobile Documents/com~apple~CloudDocs`
(iCloud Drive), `~/Dropbox`, `~/Google Drive`, `~/OneDrive`, `~/Box`. "Choose folder…" accepts any folder. For Google Drive the user installs
"Google Drive for desktop" and picks "My Drive". Sub-folder rule (`SyncFolder.syncDirectory(inBase:)`, shared with the Windows app):
ClipFox syncs through `<folder>/ClipFox Sync`, creating it (0700) when needed. If only the sub-folder name used by earlier versions
exists in the chosen folder, it is renamed to `ClipFox Sync` once; if both exist, `ClipFox Sync` is used and the other is left alone.
Symlinks are never followed: a symlink planted as the sync folder is refused, and a symlinked old folder is not renamed. Picking the
`ClipFox Sync` folder itself also works. Files are 0600 locally.
The cloud app does the upload; ClipFox makes no network connection for sync.

## `.dmsync` format
ClipFox for macOS and ClipFox for Windows read and write the same files byte for byte (verified both ways by test fixtures). The
extension, the `DMSYNC1` magic, the KDF and the AEAD are stable; do not change them without a version bump.

```
"DMSYNC1" | version u8 (=1) | PBKDF2 iterations u32 BE | salt[16] | nonce[12] | AES-256-GCM ciphertext | tag[16]
```
* AAD = the 40-byte header. Plaintext = zlib (Apple Compression, raw deflate) of the JSON `SyncSnapshot`.
* Key = PBKDF2-HMAC-SHA256(NFC passphrase, salt, iterations); default **600 000** iterations. Derived keys are cached per (passphrase, salt, iterations).
  A device reuses one random salt for its pushes in a session (fresh random nonce per file).
* Read side accepts **100 000 – 2 000 000** iterations only and checks this **before** deriving a key. Ciphertext cap 256 MiB, decompressed cap 256 MiB (streaming, so a bomb stops at the cap).
* The sync passphrase (≥ 12 characters) lives in the Keychain (service `io.github.clipfox`, account `sync.passphrase`; an item stored by earlier versions is copied there on first read, see `vault.md`), never in UserDefaults, never logged, never in status or error text.
  The same passphrase must be used on every Mac and PC.

JSON: `deviceID`, `deviceName`, `createdAt`, `groups [{uid, name, parentUID}]`, `clips [{contentHash, date, lastPasteDate, description, quickPasteText,
neverAutoDelete, stickyTop, stickyLast, groupUID?, formats [{type, base64}]}]`.

`contentHash` = SHA-256 over the sorted per-format digests `SHA256(type | 0x00 | data)`, so it ignores format order and local ids. It is computed over
**all** stored formats even when some are left out of the snapshot (see "Imported clips keep their hash").

### Never in a snapshot
Locked clips (`isLocked`, hard exclusion, re-checked atomically with `ClipStore.unlockedFormats` when the snapshot is built), group hot keys, clip shortcuts,
copy-buffer clips (`sourceApp == "copybuffer"`), file-reference formats (`public.file-url`, `NSFilenamesPboardType`, promised-file types; never imported either:
a path on one Mac means nothing on another), the Friends passphrase, the vault key or password. Friend-received clips are included.

### Options
`includeImages` (image types and PDF), `includeRichFormats` (RTF, RTFD, HTML, web archives), `maxTotalMB` (default 150, UI 10–150; newest first, clips that
don't fit are skipped), per-format cap 16 MiB, `maxClips` 5000.

## Sync semantics
* Each Mac writes **only** `device-<DEVICE-UUID>.dmsync` (temp file `0600` in the same folder, `fsync`, `rename`). Nobody ever writes another Mac's file, so cloud conflict copies cannot occur.
* It reads every other `device-*.dmsync` (file name must match the UUID pattern; symlinks and non-regular files are ignored) and **adds** clips whose content hash it does not have.
* **Index** (`sync-index.json`, in the app-support folder): `hash → local clip id` for local and imported clips; a content-hash cache keyed by (id, CRC, date)
  so unchanged clips are never re-hashed; for imported clips the hash declared by the sender and the CRC at import time; the digest of the last push.
* **Imported clips keep their hash.** If a snapshot was built without images, the receiver's stored clip has fewer formats than the sender's. The receiver records the
  *declared* hash for that local id and uses it when it pushes, so the sender doesn't see the clip as new content. Editing the clip (CRC changes) gives it a fresh hash.
* **Merge is additive and idempotent.** Merging the same snapshot twice imports nothing. Date, last-paste date, never-auto-delete, quick-paste text and sticky
  state are kept. Groups are matched by name under the same parent path and created only when an imported clip needs them. Imported clips are slotted into the
  list by date (midpoint ordering), not simply put on top.
* **Tombstones** (`sync-tombstones.json`): when an indexed clip has disappeared locally (the user deleted it, or retention did), its hash is recorded with the time and
  is not imported again. Tombstones expire after 90 days. If the user copies the same content again, the tombstone is dropped. "Restore / merge from file" ignores tombstones on purpose.
* **Deletions are not propagated**: a clip deleted on Mac A stays in Mac B's snapshot and on Mac B.
* `maxNewClips` = the history limit (`maxEntries`) caps how many clips one run imports, newest first, so retention does not delete what was just imported.
* **Cadence:** on launch and whenever sync settings change; 60 s after local clip changes (debounced `.clipsChanged`); every N minutes (default 5, 1–60);
  every 30 s a stat-only check of the other files, pulling when one changed; `syncNow()`. The push is skipped when a digest of the would-be snapshot equals the
  last pushed one and the file exists (less cloud churn). One run at a time; extra triggers are coalesced.
* All hashing, compression, PBKDF2, IO and import work runs on a private serial queue. `.clipsChanged` is posted on the main thread after an import.
* **Backups** (off by default): `backup-<yyyy-MM-dd>-<device name>.dmsync` in the same folder, at most one per day, the last N (default 7, 1–30) kept for this Mac. Same
  encryption and exclusions. **Restore / merge** takes any `.dmsync` file (backup or another Mac's), asks for a passphrase when the saved one fails (used once, not stored)
  and merges additively.

## Validation of hostile snapshots
`SyncValidator.sanitize` runs on every file and on every `merge`: device id must be a UUID; ≤ 20 000 clips, ≤ 5 000 groups (else rejected); ≤ 32 formats per clip; format type
`[A-Za-z0-9.+_-]` 1–128 chars; format data 1 byte – 16 MiB; hash = 64 lowercase hex and unique; text fields stripped of control characters and truncated (100 000 chars;
names 256; device name 64); group uids restricted and unique, parent cycles and over-deep chains broken, unknown group references dropped; dates clamped to 1990…now+2 days
(NaN/∞ and implausible values replaced). Invalid clips are dropped, not fatal. Nothing from a snapshot is used as a path, URL or SQL text (all values are bound by `ClipStore`).
A 1000-input fuzz test (random bytes, valid header + random body, truncations, bit flips) must reject everything without crashing.

## Threat model
| Threat | Handling |
|---|---|
| Cloud provider or anyone with access to the folder reads clips | AES-256-GCM with a PBKDF2 key; provider sees only ciphertext, file sizes and modification times |
| Passphrase guessing (offline) against a stolen file | PBKDF2 600k; ≥ 12 characters enforced; strength hint. A weak passphrase is still weak. |
| Tampered or replaced file | GCM authentication over header + ciphertext; failure = "wrong passphrase or damaged" and the file is skipped |
| Malicious file from someone holding the passphrase, or a damaged file | Validation above; size caps; no code, paths or URLs taken from it |
| Resource exhaustion (iteration count, decompression bomb, huge counts) | Iteration clamp before KDF; streaming decompression cap; count and size caps |
| Replay of an old snapshot | Can only *add* clips the user may have deleted (tombstones cover 90 days) |
| Other Mac with the passphrase | Trusted: it can add clips to your history (never delete). |

Honest limits: anyone who has the passphrase and the folder can read all synced clips; the passphrase can't be recovered; clipboard history may contain secrets, so choose what to sync
(`Images`, `Rich`) and lock sensitive notes (never synced). Modification times and sizes leak activity patterns. There is no forward secrecy and no per-file key rotation.

## Limitations
* No deletion sync; no edit sync (an edited clip is new content and arrives as a new clip on other Macs).
* The snapshot is whole-history (newest first within the cap), not incremental. Large histories mean large files; keep the max size modest on slow links.
* File-URL clips, shortcuts, hot keys, copy buffers and locked clips are not synced.
* iCloud Drive "Optimize Mac Storage" may evict `device-*.dmsync` to a placeholder; such files are skipped until downloaded. Google Drive "stream files" mode downloads on demand; a half-downloaded file fails authentication and is retried after 5 minutes or when it changes.
* The engine trusts the local clock for dates and tombstone expiry.
* Locking a note does **not** remove plaintext copies that were already synced or backed up (`device-*.dmsync`, `.dmsync` backups) before it was locked; they stay readable with the sync passphrase until deleted from the cloud folder. Lock sensitive notes *before* the first sync, or delete the old files.
* Deletions are not synced (a clip deleted here stays on other Macs and is not re-added here).
* Synced sticky notes arrive on other Macs as ordinary clips: note colour, desktop position / open state and floating state are per-Mac settings and are not synced.
* Passphrase change: set the new passphrase on every Mac; files written with the old one show as "can't decrypt" until that Mac rewrites its file.

## Integration notes
* `AppDelegate` already calls `state.sync?.applySettings()` on launch and on `.settingsChanged`; `applySettings` does nothing unless a sync setting actually changed.
  What a change means is decided by `SyncConfigSnapshot.change(from:)` (ClipFoxCore/SyncConfigChange.swift): enabling/disabling, folder, passphrase presence, image/rich/backup toggles restart sync (timers + forced full sync);
  the interval only recreates the push timer; the device name, size limit and backup count are read by the next scheduled run, so they never force a sync. The device-name field in the Sync tab commits on Return, after ~1 s of quiet, or when the tab closes (`CommitTextField`).
* `hasPassphrase` is a cached presence flag (`Keychain.has(account:)`, refreshed by `Keychain.set` / `delete`); SwiftUI renders never query the Keychain. "Sync Now" in the status menu is disabled (with the reason in its title) unless `SyncServicing.isReady`.
* `Settings.resetToDefaults()` does not know `Settings.syncKeys`; if "Reset settings" should reset sync, also remove those keys (but keep `syncDeviceID`).
* Concrete extras beyond `SyncServicing` (used by the tab): `SyncService.hasPassphrase`, `setPassphrase(_:)`, `removePassphrase()`, `devices`, `lastMessage`, `restore(from:passphrase:completion:)`,
  and `Notification.Name.syncStatusChanged`.

## Account sync on macOS/iOS

"Account sync" (spec: `docs/kb/account-sync-protocol.md`, vectors: `docs/sync-vectors/`) is a second, separate sync
feature. It does not change ClipFox Sync above: `SyncEngine.swift`, the `.dmsync` format and its folder are untouched,
and the two never share files, keys or settings. The Swift core lives in `Sources/ClipFoxCore/AccountSync/`
(CryptoKit + Foundation only, no AppKit/UIKit, no network code).

* **Default OFF, explicit consent.** `AccountSyncSettings` starts in mode `off` with no consent record. "Turn on" records
  the consent version and time, then a mode: `manualOnly` (only clips the user shares) or `automatic`. A consent record
  for an older consent text counts as no consent (sync stays OFF until the user accepts again). While OFF the engine
  creates no key, does not touch the relay folder, writes no file and scans no clip; every entry point checks this first.
  The settings live in their own key (`accountSyncSettings.v1`), apart from every existing setting.
* **Folder relay, no ClipFox server.** The relay is a folder the user picks: their own iCloud Drive / Google Drive /
  OneDrive / Dropbox folder or a LAN share. ClipFox writes only under `<chosen>/ClipFox Account Sync/` (never inside a
  `ClipFox Sync` folder). Every write is a temp file + fsync + create-exclusive link or rename; reads refuse links,
  non-regular and over-size files. File names never carry content, app names or device names.
* **Devices and approval.** The first device creates the account and a recovery key, which the user must save and type
  back in part before anything is written. A new device joins only when an already trusted device approves it after
  comparing the 24-digit safety code (or scanning the QR payload), or with the recovery key. Every change is an entry in a
  signed, hash-chained device roster; a forged, rolled-back or forked roster stops sync with "possible tampering".
* **Revocation and key rotation.** Removing a device writes a revoke entry and rotates the sync key: the new key is
  wrapped only to the remaining devices (and the recovery key). A removed device keeps what it already received but
  cannot read anything sent after its removal.
* **End-to-end encryption.** Clips are sealed on the device (P-256 ECDSA signatures, HPKE key wraps, HKDF-SHA256,
  AES-256-GCM, padded size buckets). The folder holds only ciphertext; the cloud provider sees file sizes and times.
  Replays, unknown or revoked senders, bad signatures and tampered bytes are dropped and counted, never imported.
* **Caps.** Per item 1 MiB text / 8 MiB images by default (hard cap 16 MiB); 2 000 items per account by default (hard
  cap 5 000, oldest trimmed); retention 1, 7, 30 (default) or 90 days; 10 devices by default (hard cap 20); at most 3
  pending join requests, each valid for 15 minutes.
* **Sensitive entries are never shared silently.** Before anything is sealed: concealed / transient / password-manager
  pasteboard markers (`PasteboardPolicy.skipMarkers`), locked clips and groups, copy buffers, "no cloud" clips, file
  references and received clips are always excluded; an on-device detector (payment cards with Luhn, IBANs, private keys,
  API tokens, JWTs, one-time codes; high-entropy strings opt-in) blocks automatic sharing and asks for confirmation on a
  manual share. A receiver also drops marker formats. `ContentSafety.swift` has no sensitive-entry detector, so this
  detector is new (`OutboundFilter.swift`); its result is a kind only, never logged with content.
* **Selective sharing.** Manual mode shares only the chosen clip ("Send to my devices", optionally to one device).
  Automatic mode also needs the clip type, source app and group to be selected (text and links on; rich text, images and
  groups off by default; terminals, password managers and banking apps excluded by default).
* **iOS: foreground only.** The same core is meant for iOS, but iOS sync runs only while the app is open in the
  foreground. No background sync and no background clipboard capture is promised. Note: the `ClipFoxCore` package target
  currently declares macOS only, and other files in it (for example `ContentSafety.swift`, which uses `XMLDocument`) are
  macOS-only, so an iOS build needs its own target that includes `AccountSync/`.
* **Not part of this release.** Hosted sign-in and a hosted relay are not part of this release. Nothing here was tested
  on a physical device. The CF-SM1 Swift code was written and desk-checked on a host without a Swift toolchain; the macOS
  CI job is the first place it compiles and its tests run. Cross-platform compatibility is claimed only as far as the
  shared vectors in `docs/sync-vectors/` go (Windows C# generator); no other interoperability is claimed.
* **Deliberately stricter than the C# reference** (allowed by the vectors README for probes): a join request with
  duplicate JSON keys or a lowercase device id is rejected; a key wrap or item body with an unknown version, a format
  without `type`/`base64`, or a null required clip string is rejected.

### Using account sync on the Mac (Settings > Account Sync, preview)

The macOS app has a separate **Account Sync** tab in Settings (`Sources/ClipFox/UI/PreferencesAccountSync.swift`; its
testable logic is `Sources/ClipFoxCore/AccountSync/AccountSyncPanel.swift`). The **Sync** tab (ClipFox Sync) is unchanged.

1. **Turn on.** The toggle is off by default. Switching it on opens the consent sheet (`AccountSyncConsentText`, version
   = `AccountSyncSettings.currentConsentVersion`). "Turn On" records the version and time; "Cancel" records nothing and
   sync stays off. Until the user has accepted AND chosen a folder, no engine, relay, key or file is created.
2. **Choose a folder.** "Choose folder..." opens a directories-only panel. Pick a folder that your own cloud app or NAS
   already syncs (iCloud Drive, OneDrive, Google Drive, Dropbox, a LAN share). There is no ClipFox server; ClipFox writes
   only encrypted files under `ClipFox Account Sync/` in that folder. A hosted sign-in or relay is not part of this
   release. The path is stored in its own UserDefaults key (`accountSyncFolderPath.v1`), like the Sync tab stores its
   folder path.
3. **Set up this Mac.** Either "Start account sync on this Mac (first device)": the recovery key is shown once and two of
   its groups must be typed back; or "Join from another device...": the Mac shows a safety code and waits; or "Join with
   recovery key". An email or cloud-account sign-in never grants access: only a trusted device (after comparing the
   safety code) or the recovery key can add a device.
4. **Approve or deny.** On a trusted device, "Devices" lists pending joins with the safety code computed there; type the
   code shown on the new device and press Approve (a wrong code changes nothing), or Deny.
5. **Share.** Manual sharing is the default: pick a recent clip and press "Share this clip now". "Share new clips
   automatically" is off by default; when on, new clips are offered on "Sync now" and each passes the selective filters
   (types, never/only apps, groups) and the sensitive detector. A clip that looks sensitive is never shared
   automatically and needs a second, explicit confirmation when shared by hand. Locked clips and clips in locked groups,
   copy buffers, file references, clips received from another device and capture markers are never shared.
6. **Sync now.** There is no timer: a round runs when the tab opens and on "Sync now". Received clips are merged into the
   local history. A received "delete everywhere" tombstone stops the same content from being imported again on this Mac;
   in this preview it does not delete a local clip.
7. **Remove a device / rotate keys / leave.** "Remove..." writes a signed revoke entry and rotates the sync key, so the
   removed device cannot read anything shared afterwards (it keeps what it already received). "Rotate keys" rotates
   without removing anyone. "Leave account sync on this Mac..." revokes this Mac (when other devices remain), deletes its
   account-sync keys from the Keychain and turns account sync off; the clip history is not changed.

The status line shows fixed wording plus stable codes only (for example `Active`, `POSSIBLE_TAMPERING`,
`SENSITIVE_NEEDS_CONFIRMATION`), never clip content, device names, paths or keys. Device keys live in the login Keychain
(service `app.clipfox.account-sync`, this device only, never synchronised); engine state is ids and hashes only
(`accountSyncState.v1`).

* **macOS 15.4+ pasteboard privacy.** Account sync shares clips that ClipFox already has in its history; it does not read
  the pasteboard itself and does not change or bypass the macOS pasteboard privacy prompt (see
  `docs/kb/platform-limits.md`).
* **iOS.** Foreground only: no background sync, no background clipboard capture; content enters ClipFox only through
  user-initiated Paste or Share. The iOS app does not build or use this code yet.
* **What is proven.** Unit tests (Swift Testing) in the macOS CI job; the shared CF-X1 vectors in `docs/sync-vectors/`
  (byte-exact where the README requires it); and a folder-relay tree written by the Windows test process
  (`Tests/Fixtures/csharp-folder-relay/`), which the Swift relay reads and verifies (account file, signed roster,
  recovery wrap, item header and signature; not decryption). The Settings view itself is only compile-checked.
  **Not tested on a physical Mac or iPhone.** No live two-platform run has happened.
