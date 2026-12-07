# Account sync (preview: core, tests and demo only)

Status on branch `feat/dec07-p1-sync`: **opt-in, default OFF, not shippable.** This branch contains the Windows/.NET core
of an end-to-end encrypted account sync, a local in-memory test adapter, tests, an additive schema change and a demo
section in Settings. **There is no ClipFox sync server, no sign-in, no relay and no network code.** Production needs the
owner decisions B1–B13 below. The design is `CF-P1-1/SYNC_ARCHITECTURE.md` (with `PLATFORM_LIMITS.md` and `BLOCKER.md`);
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
`ClipboardIO` sets `NoCloud` when the copy carries `CanUploadToCloudClipboard = 0`; `ClipboardMonitor` stores it.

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
  ClipFox's internal marker.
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
