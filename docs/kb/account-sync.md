# Account sync (preview: core, tests and demo only)

Status on branch `feat/dec07-p1-sync`: **opt-in, default OFF, not shippable.** This branch contains the Windows/.NET core
of an end-to-end encrypted account sync, a local in-memory test adapter, tests, an additive schema change and a demo
section in Settings. **There is no ClipFox sync server, no sign-in and no network code.** Since CF-I2 a real transport
exists between Windows devices: the folder relay (a folder the user picks; ciphertext files only), described in
"Account sync (folder relay): as built" below. Production needs the owner decisions B1–B13 below. The design is `CF-P1-1/SYNC_ARCHITECTURE.md` (with `PLATFORM_LIMITS.md` and `BLOCKER.md`);
this page describes what was actually built.

The existing folder sync (`docs/kb/sync.md`, `.dmsync` files in the "ClipFox Sync" folder) is unchanged and keeps
working next to it (test T-M3 and T-U1).

## Demo versus production

| Piece | In this branch | Production (not built) |
|---|---|---|
| Sign-in | `FakeIdentityProvider` — accepts only `*@clipfox.test`; `unverified@clipfox.test` is unverified | Real provider with verified email (B1) |
| Relay | `InMemoryRelay` — dictionary in the process; same rules as the design (sessions, quotas, TTL, dedupe, pending joins, device cap) | Hosted relay API + storage (B2) |
| Push | `InProcessPushChannel` — opaque "poke" with the account id | APNs / FCM / WNS or polling (B3) |
| Device keys | `InMemoryKeyStore` — keys live in memory and are lost on exit | Windows: CNG/TPM-backed or DPAPI store; macOS: Keychain / Secure Enclave (needs B5/B7 for a stable identity) |
| Clock | `FakeClock` in tests, `SystemSyncClock` otherwise | `SystemSyncClock` |
| Engine state | In memory (roster view, epochs, processed items, Trash) | Must be persisted (rollback protection of the roster head, cursor, Trash) |
| Settings | `AccountSyncSettings` (`account-sync-settings.json`, load/save tested); the demo keeps its copy in memory | Same file |
| Mobile | `MobileClipboardBridge` models the rules on fakes | Android and iOS apps do not exist (B6) |
| UI | Settings › Sync › "Account sync (preview)" behind `AccountSyncPreview` (default false), wired only to the in-memory hub | Real UI wired to the production transport |

Since CF-I2, on Windows, the folder relay provides a real relay (a user-picked folder), a persisted key store (DPAPI file),
persisted engine state and a folder mode in the same Settings section, all without a server or sign-in. See "Account
sync (folder relay): as built" below. The rows above still describe the in-memory demo carrier.

Test-only helpers (`windows/tests/ClipFox.Core.Tests/AccountSyncTestKit.cs`): `ChaosRelay` (drop, duplicate, reorder,
tamper, replay, stale cursor, withhold / fork / roll back the roster per device), `MaliciousDevice` (valid keys, hostile
payloads), `FakeMobileClipboard`, synthetic identities and payloads of design §14.1.

## Code

| Code (`windows/src/ClipFox.Core/AccountSync/`) | Role |
|---|---|
| `Crypto.cs` | P-256 helpers, HKDF labels (`SyncKdf2`), AES-256-GCM, clean-room HPKE (RFC 9180 mode_base, DHKEM(P-256, HKDF-SHA256), HKDF-SHA256, AES-256-GCM), `EpochKeys`, `RecoveryKey` |
| `ItemEnvelope.cs` | CFIT v1 envelope (seal, parse, verify, open), padding buckets, inflate cap |
| `Roster.cs` | Signed hash-chained roster, verifier, join requests, safety code, QR payload, signed SRK wraps, recovery record |
| `Settings.cs` | `AccountSyncSettings` (consent state machine, what-to-sync, sensitive options, retention), `AccountSyncLimits` |
| `SensitiveDetector.cs`, `OutboundFilter.cs` | Pattern detector and the outbound filter (hard exclusions first) |
| `Interfaces.cs` | `ISyncTransport`, `IIdentityProvider`, `IDeviceKeyStore`, `ISyncClock`, `IPushChannel`, message codes, the code-only log |
| `AccountSyncEngine.cs` | Consent, turn on, join / approve / deny, revoke + rotate, re-encrypt history, recovery, sync rounds, send, delete everywhere, Trash |
| `MobileClipboardBridge.cs` | Mobile Paste/Share-only rules (engine level) |
| `InMemory/*` | TEST / DEMO adapters and `LoopbackHub` (N simulated devices in one process) |

App: `ClipFox.App/Services/AccountSyncDemo.cs`, `ClipFox.App/UI/SettingsWindow.AccountSync.cs`. Store:
`ClipStore.SetNoCloud / SyncMeta / SetSyncState / ClipIdForSyncItem / ClipIdsAfter / MaxClipId`. Capture:
`ClipboardSnapshotReader` (Core) sets `NoCloud` when the copy carries `CanUploadToCloudClipboard = 0`; `ClipboardMonitor`
stores it.

## Keys and crypto (as built)

* Per device: a signing key DIK (ECDSA P-256, IEEE P1363 signatures) and an encryption key DEK (ECDH P-256). Public keys
  are 65-byte uncompressed points.
* Per epoch: a 32-byte sync root key `SRK_e`. Derived with HKDF-SHA256 and the info `"ClipFox sync v1 " + purpose`:
  `item-wrap`, `dedupe`, `meta`. The dedupe tag is HMAC-SHA256(dedupe key, content hash), so the relay can drop exact
  duplicates without seeing content.
* `SRK_e` reaches a device only as a **signed** HPKE wrap (`KeyWrap`): HPKE to the device's DEK, info
  `"ClipFox sync v1 srk-wrap|<account>|<to device>|<epoch>"`, signed by a device that is active in the verified roster.
  Unsigned or wrongly signed wraps are dropped with a counter.
* Recovery key (RK): 256 random bits shown as 52 base32 characters in 13 groups of 4. The last 4 bits are a checksum,
  so most typos are caught. Turning on needs two typed groups. The recovery record has two parts:
  * an RK box (AES-GCM under HKDF(RK, `recovery-kek`)) holding a recovery signing key and a recovery encryption key;
  * HPKE wraps of every `SRK_e` to that recovery encryption key, added on each rotation without knowing RK.

  "New recovery key" replaces both keys (roster entry `recovery-rotate`), and the old RK stops working.
* HPKE is checked against the RFC 9180 A.3.1 vectors (same KEM and KDF, AES-128-GCM). AES-256-GCM is checked separately
  against the GCM spec vectors (T-C1). The RFC has no vector for this exact suite.

## CFIT v1 envelope

```
offset size  field
0      4     "CFIT"
4      1     version = 1
5      4     epoch (u32 BE)
9      16    item id (UUID, big-endian bytes)
25     16    sender device id
41     8     createdAt (u64 BE, Unix ms)
49     1     bucket index (0..7 → 1, 4, 16, 64, 256 KiB, 1, 4, 16 MiB)
50     12    wrap nonce
62     48    wrapped item key (AES-256-GCM under the epoch's item-wrap key, AAD = item id (16) || epoch (u32 BE))
110    12    content nonce
122    n     ciphertext of the padded plaintext (AAD = the 122-byte header)
       16    tag
       64    ECDSA P-256 signature (sender DIK) over everything before it
```

The plaintext is `u32 length || deflate(JSON body) || zero padding` up to the bucket size. Inflating stops at 24 MiB.
The receive path parses the header, verifies the signature against the roster, checks the sender and the epoch, opens
the envelope, checks the content hash, sanitises with the folder-sync `SyncValidator` and merges with the folder-sync
`SyncEngine.Merge` (content-hash dedupe, 90-day tombstones). Any failure drops the item quietly and adds 1 to a named
counter (`DropCounters`); no exception leaves `SyncAsync`.
Byte-exact .NET fixtures: `windows/tests/ClipFox.Core.Tests/Fixtures/account-sync/` (T-C3; the Swift side is not done).

## Roster, approval, revocation

* The roster is a hash chain of signed entries (`genesis`, `add`, `revoke`, `rotate`, `recovery-rotate`). Every client
  verifies the whole chain on every refresh and pins the genesis hash. The relay only checks the previous hash.
* Joining: the new device posts a signed join request. At most 3 requests can be pending, each for 15 minutes; denied
  devices stay on a deny list. A trusted device approves by comparing the 6×4-digit safety code, or by scanning the QR
  code (request hash + one-time secret, acknowledged in the wrap). It then appends `add`, and the `SRK` wraps follow.
  The device limit is 10 by default and 20 at most (enforced by client, verifier and relay).
* Revoking: `revoke`, then a new `SRK_{e+1}` wrapped to the remaining devices only, then `rotate`. The relay drops the
  revoked device's session and mailbox (defence in depth). **As built:** the `revoke` entry lists the item ids of the
  revoked device that the revoker had already accepted (`kept`). Those stay valid history for devices added later; any
  other item signed by the revoked key is rejected.
* "Re-encrypt history" re-seals every retained item under `SRK_{e+1}`, keeping the item id and replacing the blob on the
  relay. A revoked device that kept `SRK_e` can no longer open what is stored. The design said "re-wrap the item keys";
  that is impossible here because the content AAD covers the wrap fields, so a full re-seal is used. The re-sealing
  device signs, and the original sender stays in the body.
* Tampering: if the relay withholds roster entries, forks the roster per device or rolls it back, the client sees a peer
  item that refers to a roster state it cannot verify, a hash mismatch, or a shorter chain. It then stops sending and
  receiving and shows "possible tampering" (T-R3).

## What leaves the device (outbound filter)

Order: hard exclusions → mode → what-to-sync (automatic only) → sensitive detector.

* **Hard exclusions** (no setting changes them): locked clips and locked groups, copy buffers, clips the source app
  marked `CanUploadToCloudClipboard = 0` (stored as `NoCloud`), clips received from another device, file references and
  ClipFox's internal marker. Windows-only local formats (`com.clipfox.win.*` custom formats and `com.clipfox.winmeta.*`
  capture metadata) are dropped from every clip, as in folder sync; a clip with nothing else is not sent.
* **Mode:** Off (nothing), Manual only ("Send to my devices" only), Automatic.
* **What to sync** (automatic): text, links, rich text, images, never/only-sync app lists, synced groups. A manual send is
  an explicit choice of one clip, so these toggles do not apply to it.
* **Detector:** payment cards (Luhn), IBAN (mod 97), PEM private keys, API tokens and JWTs, one-time codes (from
  authenticator apps on desktop; any 6–8 digit text on mobile), optional high entropy. Matches are never sent
  automatically; "Send to my devices" needs a confirmation and the item arrives flagged sensitive. Scanning is capped at
  100 000 characters and 250 ms. A timeout counts as a match (fail closed).
* `CanIncludeInClipboardHistory = 0` alone does **not** set `NoCloud` (only the upload flag does, as specified).

## Limits and retention

Retention 1, 7, 30 (default) or 90 days (hard maximum, also clamped by the relay). 2000 items by default, 5000 at
most; when full, the oldest are removed and the user sees `SYNC_STORAGE_FULL_OLDEST_REMOVED`. Item caps: text 1 MiB,
images 8 MiB, 16 MiB hard (`ITEM_TOO_LARGE`). Back-fill when turning on: none (default), 50, 200 or 1000. Trash: 7 days.
Tombstones: 90 days.

## Schema change and rollback

`Main` gets three columns on open, idempotently: `NoCloud INTEGER NOT NULL DEFAULT 0`, `SyncState INTEGER NOT NULL
DEFAULT 0`, `SyncItemId TEXT NULL`. `PRAGMA user_version` stays **2** (two existing tests assert it, and older builds
then open the file without complaint). Test T-U1 builds the 2.0.0, 2.0.1 and 2.0.2 schemas and checks that:

* the migration only appends columns;
* the old 20-column reader still works;
* an old-build INSERT still works;
* the folder-sync snapshot and `.dmsync` output are unchanged.

**Rollback** to 2.0.2: just install it. It reads and writes the database with explicit column lists and ignores the new
columns. New rows written by 2.0.2 get the column defaults (`NoCloud = 0`, `SyncState = Local`). It ignores
`account-sync-settings.json` and keeps the unknown `AccountSyncPreview` key in `app-settings.json` (extension data).
Nothing needs to be undone. The extra columns stay, unused.

## Logging rules

`AccountSyncLog` holds event codes and numbers only: no clip content, previews, hashes, keys, tokens, email or device
names. The relay log holds the operation, the status and the opaque account id. Test T-L1 runs a scenario through every
path with canary-tagged and sensitive clips, then searches the client logs, drop counters, message codes, the relay
log, everything the relay stores and the settings file. **The same scan runs at the end of every account-sync engine
test.**

## Mobile = Paste/Share only

From `CF-P1-1/PLATFORM_LIMITS.md` §3–§5: Android (A1) and iOS (I1, I2) do not let apps watch the clipboard. ClipFox on a
phone can only add a clip when the user acts:

* Android: "Add from clipboard" in the foreground, or Share to ClipFox.
* iOS: `UIPasteControl`, or the Share extension.

A synced clip goes to the system clipboard only when the user taps it in the foreground:

* Android: `EXTRA_IS_REMOTE_DEVICE`, plus `EXTRA_IS_SENSITIVE` for sensitive items.
* iOS: `localOnly` and an expiry for sensitive items.

Approved wording: "On Windows and Mac, ClipFox can save what you copy automatically. On iPhone and Android, add clips
with Paste or Share, and tap a clip to copy it. Phones do not let apps watch the clipboard in the background."

`MobileClipboardBridge` encodes these rules, and T-P1 asserts them on fakes:

* the clipboard is read only with a paste-button gesture;
* Share never reads it;
* a write needs a tap;
* each write carries the right flags (sensitive items: 2-minute expiry).

There is **no mobile app** in the repo (B6).

## Demo section in Settings

Set `"AccountSyncPreview": true` in `%APPDATA%\ClipFox\app-settings.json` and reopen Settings › Sync. The section is
labelled **"Demo mode: no server, nothing leaves this PC"**. It runs only on the in-memory hub, with simulated devices
("Demo phone", "Demo Mac", "Demo iPhone") and synthetic clips. It never uses the real history or the clipboard and is
reset when ClipFox exits. It shows:

* the consent text (design §4.2) and the mode selector;
* the one-time recovery key, confirmed by typing two groups;
* status codes and the device fingerprint;
* devices with Remove (and "Re-encrypt history"), and pending joins showing both safety codes with Approve / Deny;
* what-to-sync toggles and the sensitive toggles, with the hard exclusions read-only;
* retention, back-fill, rotate keys and a new recovery key;
* "Leave sync" and "Reset the demo".

## Tests (design §14.2; 24 case ids)

Run: `dotnet test windows/tests/ClipFox.Core.Tests -c Release` (filter `FullyQualifiedName~AccountSync` for these only).

| Case | Test (method name starts with the id) | File |
|---|---|---|
| T-C1 | RFC 9180 A.3.1, RFC 5869, GCM vectors, suite self-consistency | `AccountSyncCryptoTests.cs` |
| T-C2 | every 1-bit flip; end to end through a tampering relay | `AccountSyncDataPathTests.cs` |
| T-C3 | .NET byte-exact fixtures (Swift half **not done**) | `AccountSyncDataPathTests.cs` |
| T-C4 | 1000 fuzzed envelopes, 500 mutated roster chains, decompression bomb | `AccountSyncDataPathTests.cs` |
| T-A1…T-A6 | default off; unverified refused; takeover join; safety code; QR swap; recovery after all devices are lost | `AccountSyncTrustTests.cs` |
| T-R1…T-R3 | revoke; re-encrypt history; withheld / forked / rolled-back roster | `AccountSyncTrustTests.cs` |
| T-S1…T-S3 | hard exclusions; detector positives and near misses; selective-sync matrix | `AccountSyncDataPathTests.cs` |
| T-M1…T-M3 | 3-device dedupe with duplicate / reorder / replay; tombstone + Trash; coexistence with folder sync | `AccountSyncDataPathTests.cs` |
| T-Q1 | size cap, quota, 11th / 21st device, back-fill 1000, TTL | `AccountSyncDataPathTests.cs` |
| T-H1 | malicious device payloads compared with `SyncValidator.Sanitize` | `AccountSyncDataPathTests.cs` |
| T-L1 | canary / sensitive-sample leak scan (plus after every engine test) | `AccountSyncDataPathTests.cs`, `AccountSyncTestKit.cs` |
| T-P1 | mobile clipboard rules at engine level | `AccountSyncDataPathTests.cs` |
| T-U1 | 2.0.0 / 2.0.1 / 2.0.2 databases migrate additively; folder sync unchanged | `AccountSyncUpgradeTests.cs` |

Extra unit tests: roster verifier (`AccountSyncRosterTests.cs`) and detector / settings (`AccountSyncFilterTests.cs`).
All payloads are the synthetic values of design §14.1 (`*@clipfox.test`, `CF-SYNTH-*`, `CF-CANARY-*`, published test
card / IBAN / AWS documentation key, made-up token shapes).

## Account sync (folder relay): as built (CF-I2)

Status: **preview, opt-in, default OFF, Windows only.** The folder relay is a real transport between devices, and it
needs no ClipFox server. The carrier is a folder the user picks (Google Drive, OneDrive, Dropbox, iCloud Drive, Box or a
LAN/NAS share). The cloud app or the share copies the files. ClipFox only reads and writes plain files in that folder:
it has no network code, no sign-in and no push. The engine, crypto, roster, outbound filter and limits are the same as
above. Only the transport, the key store and the state store are new.

### Platforms (honest status)

| Platform | Folder relay | Evidence |
|---|---|---|
| Windows (.NET 10) | **Implemented and tested.** Preview UI behind `AccountSyncPreview`; compiled, not launched in tests | 28 in-process tests (`FolderRelayTests.cs`), 14 two-process tests with separate OS processes (`FolderRelayProcessTests.cs`, peer `windows/tests/ClipFox.SyncPeer`), 11 settings-logic tests (`FolderSyncSetupTests.cs`); whole Core suite 480 tests |
| macOS | **Not implemented.** The Swift app has only the `.dmsync` folder sync. No account-sync code, no claim | — |
| Android / Samsung | **Not built.** No app in the repo. Planned as Paste/Share only (`CF-P1-1/PLATFORM_LIMITS.md` §3–§4) | — |
| iPhone | **Not built.** No app in the repo. Planned as Paste/Share only (`CF-P1-1/PLATFORM_LIMITS.md` §5) | — |

So today two or more **Windows** PCs can sync through a shared folder. A Mac or a phone cannot join.

### Code

| Code (`windows/src/ClipFox.Core/AccountSync/`) | Role |
|---|---|
| `FolderRelay/FolderRelayTransport.cs` | `ISyncTransport` + `ITransportInfo` over the folder; `FolderRelayOptions` (caps) |
| `FolderRelay/FolderFiles.cs` | File names and regexes (`FolderNames`), the container format (`FolderContainer`), safe file I/O (`FolderIo`: capped listing and reads, link refusal, atomic write) |
| `FolderRelay/FolderIdentityProvider.cs` | "Sign-in" = open the account file in the folder (no email, no provider) |
| `FolderRelay/FileDeviceKeyStore.cs` | Keys in one file in a private local directory, through an `ISecretProtector`. Refuses a path inside the shared folder |
| `FolderRelay/FolderSyncSetup.cs` | Non-visual logic of the Settings page (texts, choices, folder validation, caps, device / pending rows, device id file) |
| `AccountSyncState.cs` | `FileAccountSyncStateStore`: roster head, pinned genesis, cursor, processed ids (no keys, no content) |
| Engine additions | Optional state store and `ResumeAsync`; `ROSTER_FORK` leads to `PossibleTampering`; transport-side join expiry; items addressed to another device are skipped; an imported `.dmsync` clip that also arrives by account sync is marked Received (no echo) |

App: `ClipFox.App/Services/AccountSyncFolderMode.cs` (DPAPI protector, private directory, preview clip store) and
`ClipFox.App/UI/SettingsWindow.AccountSync.cs`.

### On-disk layout

Everything lives in `ClipFox Account Sync` inside the chosen folder. If the user picks the `ClipFox Sync` folder itself,
the parent is used, so the two folders sit side by side. Names hold only random ids, sequence numbers and times.

```
ClipFox Account Sync/
  account.cfa                                     CFAC: random account id "fr-<32 hex>"
  roster/<seq:D10>-<sha256 hex>.cfre              signed roster entry; created exclusively, never changed
  devices/<DEVICE-ID>/                            one directory per device; only that device writes or deletes in it
    items/<seq:D10>-<itemid>-<expiry unix s:D11>.cfit   raw CFIT v1 envelope (signed, encrypted, padded)
    wraps/<TO-DEVICE-ID>-<epoch:D10>-<rand>.cfkw  signed SRK wrap for one device
    deletes/<itemid>.cfdl                         "delete everywhere" request (the owner device deletes its file)
    denies/<DEVICE-ID>.cfdn                       signed deny of a join request
    join.cfjr                                     signed join request (deleted once the device is in the roster)
    recovery.cfrr                                 recovery-key box (written by an approved device)
    head.cfhd                                     this device's highest item seq
```

Every file except `.cfit` uses the container `magic[4] | version 1 | part count | (u32 BE length | bytes)*`.

Rules:

- **Writes are atomic.** The device writes `.tmp-<DEVICE-ID>-<guid>`, flushes it, then renames it. Readers ignore
  temp names. On its next run a device deletes only its **own** stale temp files.
- **The roster is append-only.** A device re-reads the roster, checks `prev`, verifies the new entry, and creates
  `<seq>-<hash>.cfre` exclusively. A name whose hash does not match its content is ignored and counted. Two valid
  entries at one seq are a fork: `ROSTER_FORK`, and the engine goes to `PossibleTampering`.
- **Reads are capped.** Listings and file sizes are capped and links are ignored. Unknown names, unknown device
  directories and files of revoked devices are ignored and counted. A file that does not parse is "not ready"
  (half-synced) for 3 rounds, then counted as corrupt and skipped.
- **Each device enforces caps on its own files** at write and prune time; readers enforce the same caps:
  - item cap 2000 (500–5000);
  - account size cap 250 MB (25–250 MB);
  - 6000 files per device directory;
  - 64 device directories;
  - 4096 roster files.

  When a cap is reached, the device trims its own oldest items first (`SYNC_STORAGE_FULL_OLDEST_REMOVED`). If other
  devices' files fill the folder, it refuses to write (`FOLDER_FULL`).
- **Retention and clock skew.** Retention is a time in the item name. The owner prunes its own items; readers skip
  items more than 24 h past expiry. The pending-join TTL (15 min) counts from when **this** device first saw the
  request, so skewed clocks (tested at ±3 days) neither expire requests early nor keep them alive.
- **Private state stays local.** The relay state (`folder-relay-state.json`), keys, engine state, settings and device
  id are kept in `%LOCALAPPDATA%\ClipFox\account-sync` (user-only ACL; keys DPAPI-protected) and never in the folder.

### Threat model (exact limits)

What the folder owner or provider (or anyone who can read the folder) sees:

- the number of devices, the number of items per device, file sizes (padded to buckets), times, sequence numbers and
  expiry times;
- random ids and public keys;
- **the joining device's name and platform, in `join.cfjr`, until it is approved.** This is the CF-I1 open issue,
  unchanged here.

They do **not** see clip content, app names, other device names, keys, email or content hashes: dedupe tags are not
written to the folder. Test FR-12 (and the scan after every folder test) checks this with canaries and sensitive
samples.

What a folder writer, or a malicious approved device, **can** do:

- **Delete, truncate or replace files.** Sync then misses items, or stops at `PossibleTampering`; it does not crash.
  No forgery: items, wraps and roster entries are signed.
- **Fill the folder.** Readers are capped, and other devices refuse to write (`FOLDER_FULL`). This is a denial of
  service, not a disclosure.
- **Replay an old roster.** It is rejected against the stored head (`ROSTER_ROLLBACK`).
- **Cause a fork.** If two devices legitimately append at the same moment, or a revoked device writes a validly signed
  entry at a contested seq, sync stops at `PossibleTampering` until the owner resets it. This loses availability, not
  confidentiality.
- **Win the creation race.** The first device to write `account.cfa` and the genesis entry wins. A later second
  "first device" is refused (`ROSTER_CONFLICT`; the UI offers only "Ask to join" once an account exists). Two devices
  creating at the same moment can fork, which ends in `PossibleTampering`.

Other limits:

- A revoked device keeps what it already downloaded. Re-encrypt history re-encrypts only this device's own items. Old
  blobs written by other devices stay readable with old epoch keys until they expire or their owners re-encrypt them.
- Items from a device whose clock is behind by more than retention + 24 h are skipped as expired.
- The not-ready counter for half-synced files is kept in memory. A process that runs fewer than 3 rounds before exiting
  never passes a permanently broken file (the `--sync 4` case in FR-7). The app process is long-lived, so this does
  not affect it.
- The FR-7 scan-cap result depends on the file system listing order (NTFS: alphabetical).
- The key file is DPAPI-protected, not hardware-backed (no TPM / CNG isolation).
- The Trash is not persisted across restarts.

### Settings › Sync › "Account sync (preview)": folder mode

The section is behind `"AccountSyncPreview": true`. The carrier selector offers "Demo (in-memory, nothing leaves this
PC)" (the default) and "My own folder (Google Drive, OneDrive, Dropbox, iCloud Drive or a LAN/NAS share) – ciphertext
only". The folder mode has:

- a "Sync is OFF" banner, folder suggestions from `CloudFolders`, Browse or a typed path (UNC works), and validation
  codes (`FOLDER_*`);
- size and item caps;
- consent text naming the folder;
- Turn on (first device), Ask to join (shows the safety code) and join with the recovery key;
- the one-time recovery key;
- status with codes and counters;
- devices with Revoke (+ Re-encrypt history), and pending joins with Approve (only after a typed 24-digit safety code)
  and Deny;
- what to sync, never / only apps, sensitive toggles with the hard exclusions, retention, rotate keys, a new recovery
  key and Leave.

**Preview limits:**

- The engine uses a separate preview clip store (`account-sync\preview-clips.db`), **not** the real clip history.
- It syncs only on "Sync now"; there is no background timer.
- The page was compiled but not launched in this work. Only its logic (`FolderSyncSetup`) is unit-tested.

### Migration and rollback

Migration: nothing to migrate.

- The folder relay adds new files only: the `ClipFox Account Sync` folder, plus the local `account-sync` directory and
  four new keys in `app-settings.json`.
- The `.dmsync` format, the `ClipFox Sync` folder, `SyncValidator`, `SyncEngine.Merge` and `.clipfox` files are
  unchanged. The existing Sync / SyncCompat tests are untouched and green.
- No database schema change beyond CF-I1's additive columns.

Rollback to 2.0.x: install it.

- 2.0.x ignores `ClipFox Account Sync/`, the local `account-sync` directory and the new `app-settings.json` keys
  (extension data is kept).
- Optional clean-up: on each device, delete `%LOCALAPPDATA%\ClipFox\account-sync`, then delete the
  `ClipFox Account Sync` folder from the shared folder. Deleting only the shared folder while devices are still on
  makes them stop at `PossibleTampering` or start empty.

### Tests (folder relay)

`FolderRelayTests.cs` (in-process; every device has its own SQLite store, key store, transport and clock, and they share
only the folder):

- FR-1 create / join / approve; wrong code; deny; pending TTL and the cap of 3.
- FR-2 revoke + rotate.
- FR-3 forged entries; valid fork leads to tamper.
- FR-4 replayed roster.
- FR-5 tampered / truncated / wrong-key items, wraps and roster; future epoch.
- FR-6 offline device during rotation.
- FR-7 hostile files and names, containers.
- FR-8 item cap, TTL with grace, byte quota, per-device file cap and delete requests.
- FR-9 ±3 days of clock skew.
- FR-10 crash between temp and rename.
- FR-11 restart and rollback.
- FR-12 no plaintext and only allowed file kinds.
- FR-13 sensitive / no-cloud clips never written, plus a no-network source grep over Core AccountSync, App
  AccountSync*, the Settings page and the peer.
- FR-14 coexistence with `.dmsync` in the same parent.
- Selective sync, manual share, Off with zero writes, and the key store refusing the shared folder.

`FolderRelayProcessTests.cs` runs FR-1…FR-11, FR-13 and FR-14 (FR-9 twice). Every device step is a **separate OS
process** of `ClipFox.SyncPeer`, with timeouts and asserted stdout JSON / exit codes. FR-10 kills a writer between temp
and rename. FR-12 is the leak / layout scan at the end of every process test. The tests check that each step ran in
its own process (pid + start time).

Test folders are created only under `D:\tmp\clipfox-i2-tests\<guid>` (or `CLIPFOX_I2_TEST_ROOT`), never under
`Path.GetTempPath()`, and are deleted afterwards.

## Production blockers (owner decisions; documented, not worked around)

| # | Blocker |
|---|---|
| B1 | Sign-in provider for verified email |
| B2 | Relay hosting, domain, TLS, retention and log contract |
| B3 | Push (APNs / FCM / WNS) or polling only |
| B4 | Privacy policy, terms, data deletion, store privacy labels |
| B5 | Apple Developer Program (iOS, TestFlight, APNs, Developer ID) |
| B6 | Android and iOS apps (none in the repo) |
| B7 | macOS notarization (stable signing identity for Keychain keys) |
| B8 | Windows code signing and/or Microsoft Store (WNS identity) |
| B9 | Google Play developer account |
| B10 | Recovery policy (this design: no escrow; losing RK and all devices loses the synced data) |
| B11 | Samsung Galaxy Store (optional) |
| B12 | Export-compliance answers for encryption |
| B13 | **External security review** of the crypto, envelope and roster before any launch |

Costs, sources and notes: `CF-P1-1/SYNC_ARCHITECTURE.md` §12.
