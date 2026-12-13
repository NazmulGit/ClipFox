# ClipFox account sync protocol, version 1 (normative)

Status: normative description of the protocol **as implemented** by the Windows C# code on branch
`feat/dec07-x1-protocol` (base commit `7521f80`). Written for the Swift (macOS / iOS) and Kotlin (Android) ports and
for protocol QA. Card CF-X1.

- **The code is the source of truth.** Where this text, `docs/kb/account-sync.md` or `SYNC_ARCHITECTURE.md` disagree
  with the code, the code wins. Known disagreements are listed in §17.
- **Key words.** MUST, MUST NOT, SHOULD, SHOULD NOT and MAY are used as in RFC 2119 / RFC 8174.
- **Citations.** `file:line` citations are relative to `windows/src/ClipFox.Core/AccountSync/` unless a path is given.
  Every rule cites the code it was taken from.
- **Test vectors.** Byte-exact test vectors are in [`docs/sync-vectors/`](../sync-vectors/README.md). They were generated
  from the production classes by `windows/tests/ClipFox.Core.Tests/AccountSyncVectorTests.cs`. The generator is
  deterministic (test-only RFC 6979 signer; ephemeral keys, item keys and nonces derived from fixed, recorded labels), so
  regenerating on the same .NET runtime reproduces the committed files byte for byte. The committed files remain the
  contract (see §18).

## Contents

1. Overview and non-goals
2. Versions
3. Identities and key hierarchy
4. Encodings
5. Primitives
6. Item envelope (CFIT v1)
7. Roster (signed hash chain)
8. Join and approval
9. Key wraps, revocation, rotation
10. Recovery key and recovery record
11. Folder relay (on-disk transport)
12. Platform crypto mapping
13. Sensitive-content exclusion hooks
14. Limits, retention and tombstones
15. Error codes
16. Receiver processing order
17. Deviations from the design documents
18. Conformance

---

## 1. Overview and non-goals

Account sync moves individual clips between the devices of one user. It is end-to-end encrypted. The relay (today: a
folder the user already syncs, §11) stores only:

- ciphertext item envelopes (§6);
- signed roster entries (§7);
- signed join requests (§8);
- signed key wraps (§9);
- a recovery record (§10).

The relay can delete or withhold files. It cannot read clips, forge a device, or plant a key.

### 1.1 What the protocol does NOT provide

- **No server.** There is no ClipFox-operated service, database, push service or API endpoint. The only transport in
  this code base is the folder relay (`FolderRelay/FolderRelayTransport.cs:1-10`). The in-memory relay
  (`InMemory/InMemoryAdapters.cs`) exists for tests only.
- **No hosted sign-in.** The account is a random id written into the shared folder (`fr-` + 32 hex,
  `FolderRelay/FolderRelayTransport.cs:176-178`). There are no user names, passwords, e-mail verification or tokens.
  Whoever can write to the folder can see that an account exists, delete files, and fill the folder up to the caps
  (availability). They cannot read or forge anything (§7, §9).
- **No push and no background delivery.** Devices poll the folder when a sync round runs. Mobile apps (not in this
  repository yet) sync **only in the foreground**. There is no wake-up channel. A mobile device reads the clipboard only
  on a user gesture (`MobileClipboardBridge.cs:1-6`).
- **No revocation of copies already received.** Revocation stops future access through the roster and key rotation
  (§9.3). It cannot delete what a device already holds. "Re-encrypt history" (`AccountSyncEngine.cs:590-625`) only stops a
  revoked device from opening **old ciphertext still on the relay** with an old SRK.
- **No ordering across devices and no conflict resolution.** Each device's items are ordered by that device's sequence
  number (§11.6). Merging into local history reuses the existing folder-sync merge (`AccountSyncEngine.cs:864-890`).
- **No metadata hiding beyond what is stated.** The relay sees:
  - file sizes (bucketed, §6.3) and file times;
  - device ids and the per-device item count;
  - expiry times;
  - roster structure: which device added or revoked which, and when;
  - the join request's device **name** and platform, in clear text, until it is approved (§8.1, OPEN_ISSUES X1-12).

---

## 2. Versions

There is no version negotiation. Every structure carries a version, and a reader MUST reject any version it does not
implement:

| Structure | Version field | Accepted | Rejection | Source |
|-----------|---------------|----------|-----------|--------|
| Item envelope | byte 4 | `1` | `ENVELOPE_VERSION` | `ItemEnvelope.cs:50`, `:158` |
| Roster entry body | JSON `v` | `1` | `ENTRY_VERSION` | `Roster.cs:25`, `:131` |
| Join request body | JSON `v` | `1` | `JOIN_BAD` | `Roster.cs:246`, `:276` |
| Key wrap body | JSON `v` | `1` written | **not checked** (see below) | `Roster.cs:341` |
| Folder container | byte 4 | `1` | file treated as unreadable / not ready | `FolderRelay/FolderFiles.cs:74`, `:100` |
| Folder item cursor | prefix `f1;` | `f1;` | cursor reset to empty (re-read all) | `FolderRelay/FolderRelayTransport.cs:762` |
| HPKE | `"HPKE-v1"` label | RFC 9180 | n/a | `Crypto.cs:159` |
| Domain labels | `… v1` in every label (§4.5) | `v1` | signature / AEAD failure | §4.5 |

- A key wrap whose `v` is not `1` is accepted today (`Roster.cs:375-381` never reads `V`). New implementations MUST
  write `1`. They SHOULD reject other values (OPEN_ISSUES X1-03).
- A JSON version written as `"1"` or `1.0` is rejected (`JOIN_BAD`, `negative.json` `probe-number-as-string`,
  `probe-number-float`).
- A future version 2 of any structure is a new protocol. A v1 device MUST NOT try to interpret it.

---

## 3. Identities and key hierarchy

### 3.1 Identifiers

| Id | Form | Source |
|----|------|--------|
| Account id | `fr-` + 32 lowercase hex (16 random bytes); regex `^fr-[0-9a-f]{32}$` | `FolderRelay/FolderRelayTransport.cs:176`, `FolderRelay/FolderFiles.cs:44` |
| Device id | RFC 4122 GUID, **uppercase** "D" format, e.g. `00000000-0000-4000-8000-00000000000A` | `AccountSyncEngine.cs:32` |
| Item id | GUID. In envelopes: 16 bytes in RFC 4122 big-endian order (§4.2) | `ItemEnvelope.cs:73-74` |

- Device ids MUST be written in uppercase "D" format. The engine looks up senders as
  `Guid.ToString("D").ToUpperInvariant()` (`AccountSyncEngine.cs:810`). The folder relay accepts only uppercase device
  directories (`FolderRelay/FolderFiles.cs:37-38`).
- A device whose roster id is not uppercase can never have its items accepted (`SENDER_UNKNOWN`). The roster verifier and
  the join verifier currently accept lowercase ids (`negative.json` `roster-lowercase-device-id`,
  `probe-lowercase-device-id`; OPEN_ISSUES X1-02). Readers SHOULD reject them.

### 3.2 Keys

All asymmetric keys are NIST P-256 (secp256r1). All symmetric keys are 32 bytes.

| Key | Type | Holder | Purpose | Source |
|-----|------|--------|---------|--------|
| DIK (device identity key) | ECDSA P-256 | each device, never leaves it | signs roster entries, join requests, key wraps, envelopes | `FolderRelay/FileDeviceKeyStore.cs`, `Roster.cs:30-33` |
| DEK (device encryption key) | ECDH P-256 | each device, never leaves it | HPKE recipient key for SRK wraps | `Roster.cs:33`, `:363-366` |
| SRK_e (sync root key, epoch e) | 32 random bytes | every active device of epoch e | root of epoch e | `AccountSyncEngine.cs:212`, `:566` |
| itemWrapKey_e | HKDF(SRK_e, "item-wrap") | derived | AES-256-GCM key wrapping each item key | `Crypto.cs:282` |
| dedupeKey_e | HKDF(SRK_e, "dedupe") | derived | HMAC key for dedupe tags (relay-side duplicate drop) | `Crypto.cs:283`, `:288` |
| metaKey_e | HKDF(SRK_e, "meta") | derived | AES-256-GCM key for device / group names in roster entries | `Crypto.cs:284`, `:291-292` |
| IK (item key) | 32 random bytes per item | inside the envelope, wrapped | AES-256-GCM key of one item body | `ItemEnvelope.cs:129` |
| RK (recovery key) | 32 random bytes, shown to the user | user (written down) | derives the recovery KEK | `Crypto.cs:303-308` |
| KEK | HKDF(RK, "recovery-kek") | derived | AES-256-GCM key of the recovery box | `Crypto.cs:354` |
| rkSign / rkEnc | ECDSA / ECDH P-256 | inside the recovery box | co-sign recovery joins / receive SRK wraps for recovery | `Roster.cs:39-41`, `:388-393` |

Hierarchy:

```
RK ──HKDF "recovery-kek"──> KEK ──AES-GCM──> recovery box {rkSign priv, rkEnc priv}
SRK_e ──HKDF "item-wrap"──> itemWrapKey_e ──AES-GCM(AAD itemId||e)──> IK ──AES-GCM(AAD header)──> item body
      ──HKDF "dedupe"─────> dedupeKey_e  ──HMAC──> dedupe tag
      ──HKDF "meta"───────> metaKey_e    ──AES-GCM──> sealed device / group names
SRK_e is HPKE-wrapped to each active device's DEK, and to rkEnc (recovery). Every wrap is signed with the wrapping device's DIK.
```

- A device MUST generate DIK and DEK locally with a CSPRNG. It MUST NOT export the private keys.
- Implementations MAY keep the private keys in hardware (Secure Enclave, StrongBox) where the platform API allows it (§12).
- SRK_e MUST be 32 bytes from a CSPRNG. `EpochKeys` rejects other lengths with `BAD_SRK` (`Crypto.cs:280`).

---

## 4. Encodings

### 4.1 Integers and bytes

- Every multi-byte integer in a binary structure is **unsigned big-endian**: envelope epoch u32, createdAt u64, the
  padded-length u32, container part lengths u32, the head u64/i64, the HPKE length prefixes.
  Sources: `ItemEnvelope.cs:126`, `:134`, `:137`; `FolderRelay/FolderFiles.cs:88`; `FolderRelay/FolderRelayTransport.cs:628-632`;
  `Crypto.cs:184`, `:250`.
- Hex in JSON and in file names is **lowercase**: roster hashes, dedupe tags, file-name item ids and hashes
  (`Roster.cs:58`, `Crypto.cs:288`, `FolderRelay/FolderFiles.cs:39-42`).

### 4.2 GUIDs and timestamps

- **GUID bytes** (envelope itemId / sender, wrap AAD, roster `kept`) use RFC 4122 network order:
  `Guid.ToByteArray(bigEndian: true)` (`ItemEnvelope.cs:73-74`, `Roster.cs:189`). Hex string
  `00000000-0000-4000-8000-00000000000A` ↔ bytes `00 00 00 00 00 00 40 00 80 00 00 00 00 00 00 0a`. Implementations MUST
  NOT use the little-endian Microsoft layout.
- **GUID strings in JSON:**
  - device ids: uppercase "D" (§3.1);
  - `deletedItem` (tombstone): the "D" form as stored, which is lowercase (`AccountSyncEngine.cs:1056`);
  - `origin` / `target`: uppercase device ids (`AccountSyncEngine.cs:1012-1013`). Receivers compare `target`
    case-insensitively (`AccountSyncEngine.cs:830`).
- **GUID strings in file names:** item ids as 32 lowercase hex characters without dashes ("N" format); device ids uppercase
  "D" (`FolderRelay/FolderFiles.cs:37-51`).
- **Timestamps:**
  - envelope `createdAt`: u64 Unix **milliseconds** (`ItemEnvelope.cs:137`);
  - JSON `createdAt` (roster, join, wrap): Unix milliseconds as an integer (`Roster.cs:45`, `:254`, `:349`);
  - item file expiry: Unix **seconds**, 11 digits (`FolderRelay/FolderFiles.cs:47`);
  - clip `date` / `lastPasteDate`: Unix **seconds** as a JSON number that MAY have a fraction (`Sync/SyncModel.cs:107-109`).

### 4.3 Canonical JSON

Every signed object is carried as its exact UTF-8 JSON bytes (`Body`) plus signature(s). Verification never re-serialises
(`Roster.cs:4-5`). A **receiver** MUST verify the signature over the received bytes exactly as received. A **producer** MUST
emit the canonical form below. The vectors check this: roster, join and wrap `body` values are `regenerate-exact`.

Canonical form, as produced by `System.Text.Json` with `Protocol.Json` (`Roster.cs:432-438`) and `ItemEnvelope.Json`
(`ItemEnvelope.cs:60-66`):

- **Encoding:** UTF-8, no BOM.
- **Whitespace:** none (`WriteIndented = false`): no spaces after `:` or `,`, no newline.
- **Field order:** exactly the declaration order in the tables of §6.2, §7.1, §8.1, §9.1 and §10.2. JSON object order is
  significant for byte equality.
- **Nulls:** fields whose value is null are **omitted** (`WhenWritingNull`). Value-type fields (integers, booleans) are
  always written, including `0` / `false`.
- **Integers:** plain decimal, no sign for non-negative values, no leading zeros, no exponent, no fraction.
- **Doubles** (clip `date`, `lastPasteDate`): .NET shortest round-trip form. Examples: `1765108800`, `1765108800.25`.
  This is **not** byte-canonical across platforms (OPEN_ISSUES X1-06). It appears only inside encrypted item bodies, which
  are never re-serialised or compared byte for byte. Receivers MUST accept any JSON number.
- **byte[]:** standard base64 (RFC 4648 §4, alphabet `+/`) **with** `=` padding. base64url and unpadded base64 are rejected
  (`negative.json` `probe-base64url-unpadded`, `probe-base64-unpadded`).
- **Strings:** `UnsafeRelaxedJsonEscaping`:
  - non-ASCII characters are written raw as UTF-8;
  - `"` and `\` are escaped as `\"` and `\\`;
  - control characters use the short escapes (`\n`, `\t`, …) or `\u00XX` with **uppercase** hex;
  - `<`, `>`, `&`, `'` and `+` are NOT escaped.
  - Device ids, account ids and labels in signed objects are ASCII, so producers SHOULD avoid other escapes. Receivers
    accept any escape, because they never re-serialise (`negative.json` `probe-escaped-ascii`).
- **Property names:** case-sensitive. `"DeviceId"` instead of `"deviceId"` is rejected (`probe-field-name-case`).
- **Unknown fields:** ignored by the C# reader (`probe-unknown-field`). Producers MUST NOT add fields in v1.
- **Duplicate keys:** the C# reader accepts them and the last value wins (`probe-duplicate-key`). Producers MUST NOT emit
  duplicates. New readers SHOULD reject them (OPEN_ISSUES X1-01).
- **Depth limits:** 8 for roster / join / wrap / recovery-box JSON (`Roster.cs:436`); 16 for item bodies
  (`ItemEnvelope.cs:58`). Deeper input is rejected (`BODY_BAD`, `negative.json` `env-body-too-deep`).

### 4.4 Text normalisation

- Device names and platforms are cleaned with `Protocol.CleanLabel` (`Roster.cs:440`, `Sync/SyncModel.cs:142-159`):
  control characters U+0000–U+001F and U+007F are removed, and the text is truncated to N Unicode scalars.
  - Device name: N = 64 (`Sync/SyncModel.cs:27`, `AccountSyncEngine.cs:283`).
  - Platform: N = 32 (`Roster.cs:230`).
  - Group name: N = 256 (`Sync/SyncModel.cs:26`, `AccountSyncEngine.cs:874`).
- No Unicode normalisation (NFC / NFD) is applied anywhere. Producers SHOULD send NFC.

### 4.5 Domain-separation labels (byte-exact, ASCII)

| Use | Exact bytes (`\n` = 0x0A) | Source |
|-----|---------------------------|--------|
| HKDF info prefix | `ClipFox sync v1 ` + purpose (`item-wrap`, `dedupe`, `meta`, `recovery-kek`) | `Crypto.cs:108` |
| Metadata AEAD AAD | `ClipFox sync v1 meta ` + purpose (`device-name`, `group-name`) | `Crypto.cs:292` |
| Roster signature | `ClipFox roster v1\n` ‖ body | `Roster.cs:54`, `:60` |
| Roster recovery co-signature | `ClipFox roster recovery co-sign v1\n` ‖ body | `Roster.cs:55`, `:61` |
| Join request signature | `ClipFox join request v1\n` ‖ body | `Roster.cs:259`, `:265` |
| Key wrap signature | `ClipFox key wrap v1\n` ‖ body | `Roster.cs:357`, `:372` |
| HPKE info for SRK wraps | `ClipFox sync v1 srk-wrap\|<account>\|<to>\|<epoch decimal>` (UTF-8) | `Roster.cs:360-361` |
| Safety code hash prefix | `ClipFox join v1` (no newline) | `Roster.cs:291` |
| Device fingerprint prefix | `ClipFox device v1` (no newline) | `Roster.cs:312` |
| QR acknowledgement prefix | `ClipFox join ack v1` (no newline) | `Roster.cs:333` |
| Recovery box AAD | `ClipFox recovery box v1\|` + account | `Roster.cs:404` |

`group-name` is defined in the label scheme, but the engine currently sends group names inside the encrypted item body
instead (§6.2).

---

## 5. Primitives

### 5.1 P-256 public keys

- **Encoding:** the uncompressed SEC1 point `0x04 ‖ X(32) ‖ Y(32)`, exactly 65 bytes (`Crypto.cs:22`, `:30-37`).
  Coordinates are left-padded with zeros to 32 bytes (`Crypto.cs:42-48`).
- **Parsing:** a reader MUST reject any other length or prefix (compressed `0x02` / `0x03`, hybrid `0x06` / `0x07`, the
  infinity point) with `BAD_PUBLIC_KEY` (`Crypto.cs:50-58`).
- **Validation:** a reader MUST reject points that are not on the curve (`Crypto.cs:62-68`; `negative.json`
  `wrap-enc-not-on-curve`). In roster and join bodies a bad key is reported as `KEY_BAD` (`Roster.cs:235-239`, `:277-278`).

### 5.2 Signatures: ECDSA P-256 / SHA-256, IEEE P1363

- **Format:** `r ‖ s`, each a 32-byte big-endian integer left-padded with zeros, 64 bytes in total (`Crypto.cs:23`,
  `:82-83`). The message is hashed with SHA-256 by the signature operation. Signers do **not** pre-hash.
- **Verification:** MUST fail for any signature that is not exactly 64 bytes, and for any public key that is not 65 bytes
  (`Crypto.cs:70-80`). DER is never accepted on the wire.
- **Platforms that produce DER** (JCA) MUST convert:
  - strip the ASN.1 SEQUENCE / INTEGER headers and any leading `00` sign bytes;
  - left-pad r and s to 32 bytes.
  - `keys.json` `signatures[1]` has a 31-byte `r` (leading `00`), which exercises the padding; `signatures[0]` has an
    `r` with the top bit set, which needs the DER `00` sign byte.
- **Low-s:** NOT enforced. Both `s` and `n − s` verify (`negative.json` `malleability`). Signatures therefore are not unique
  identifiers. Do not use a signature or an entry hash as a deduplication key across devices (OPEN_ISSUES X1-04).
- **Nonces:** signers SHOULD use RFC 6979 deterministic nonces or a CSPRNG. Both interoperate. The production C# code uses
  the platform ECDSA (random k). The vector generator signs with a test-only RFC 6979 signer
  (`windows/tests/ClipFox.Core.Tests/Rfc6979.cs`, checked against RFC 6979 Appendix A.2.5), so every recorded signature
  is reproducible with an RFC 6979 signer. Verifiers MUST accept any valid signature, deterministic or not.

### 5.3 HKDF-SHA256 (RFC 5869)

`Derive(ikm, purpose, L=32) = HKDF-Expand(HKDF-Extract(salt = empty, ikm), info = "ClipFox sync v1 " ‖ purpose, L)`
(`Crypto.cs:106-108`).

- An empty salt means a zero-length salt. Per RFC 5869 §2.2 this is equivalent to 32 zero bytes.
- `keys.json` `hkdf[]` lists `ikm`, `info`, `prk` and `okm` for every purpose.

### 5.4 AES-GCM

- **Parameters:** AES-256-GCM with a 32-byte key, a 12-byte nonce and a 16-byte tag (`Crypto.cs:114`, `:116-122`).
  `Seal` returns `ct ‖ tag`.
- **SealWithNonce** = `nonce(12, random) ‖ ct ‖ tag` (`Crypto.cs:139-143`). Used for metadata (`Crypto.cs:291-292`) and
  the recovery box (`Roster.cs:406-410`).
- **Open:** fails with the caller's code (`AEAD_FAIL`, `UNWRAP_FAIL`, `OPEN_FAIL`, `HPKE_OPEN_FAIL`, `RECOVERY_KEY_WRONG`)
  when the input is shorter than the tag or does not authenticate (`Crypto.cs:125-136`, `:145-149`).
- **Nonces:** every nonce MUST come from a CSPRNG and MUST NOT repeat under one key. Each item key IK is single-use. Key
  wraps use HPKE sequence 0 under a fresh ephemeral key.

### 5.5 HPKE (RFC 9180)

**Suite:** mode_base (0x00), KEM `0x0010` DHKEM(P-256, HKDF-SHA256), KDF `0x0001` HKDF-SHA256, AEAD `0x0002` AES-256-GCM
(`Crypto.cs:152-167`). Single-shot, sequence number 0, AAD empty for SRK wraps (`Roster.cs:366`).

- **suite_id:** KEM `"KEM" ‖ 0x0010` and HPKE `"HPKE" ‖ 0x0010 ‖ 0x0001 ‖ 0x0002` (`Crypto.cs:174-175`).
- **Labelled Extract / Expand:** exactly as RFC 9180 §4, with the `"HPKE-v1"` prefix (`Crypto.cs:178-186`).
- **Encap / Decap:**
  - `dh` = the 32-byte X coordinate of the ECDH result (`Crypto.cs:85-86`);
  - `kem_context = enc ‖ pkR`, both 65-byte uncompressed points;
  - `shared_secret = LabeledExpand(LabeledExtract("", "eae_prk", dh), "shared_secret", kem_context, 32)` (`Crypto.cs:188-192`, `:224-244`).
- **Key schedule** per RFC 9180 §5.1, with empty psk and psk_id (`Crypto.cs:210-221`): `Nk = 32`, `Nn = 12`, `Nh = 32`.
- **Nonce:** `base_nonce XOR I2OSP(seq, 12)`, with seq = 0 here (`Crypto.cs:246-253`).
- **Decap checks:**
  - `enc` must be 65 bytes, otherwise `HPKE_BAD_ENC` (`Crypto.cs:236`);
  - `enc` must be a valid point, otherwise `BAD_PUBLIC_KEY` (`Crypto.cs:237`);
  - a DH failure gives `HPKE_DH_FAIL` (`Crypto.cs:240`);
  - an AEAD failure gives `HPKE_OPEN_FAIL` (`Crypto.cs:256`).
- **Vectors:** `wraps.json` `hpke[]` records `skE` (as a scalar), `enc`, `shared_secret`, `key`, `base_nonce`,
  `exporter_secret`, the sequence-0 nonce and `ct`. With `skE` they are fully `regenerate-exact`. The C# implementation is
  also checked against RFC 9180 Appendix A.3 (AES-128-GCM suite, `Crypto.cs:3-4`, `:152-154`).

### 5.6 Hashes and MACs

- **SHA-256:** roster entry hash (`Roster.cs:58`), join hash (`Roster.cs:283`), safety code (`Roster.cs:291`), fingerprint
  (`Roster.cs:312`), recovery checksum (`Crypto.cs:313`).
- **HMAC-SHA256:** dedupe tag (`Crypto.cs:288`), QR ack (`Roster.cs:333`).
- **Content hash** (`Sync/SyncModel.cs:177-198`):
  1. for each format, `d_i = hex(SHA-256(UTF8(type) ‖ 0x00 ‖ data))`;
  2. sort the hex strings ordinally;
  3. `contentHash = hex(SHA-256(concat(UTF8(d_i))))`.

  It is lowercase hex and independent of format order (`keys.json` `contentHash[]`).
- **Dedupe tag:** `hex(HMAC-SHA256(dedupeKey_e, UTF8(contentHash)))`, lowercase (`Crypto.cs:288`). It is passed to the
  relay. The folder relay keeps it in memory only and never writes it to disk (`FolderRelay/FolderRelayTransport.cs:7`).

### 5.7 Recovery key text

Recovery key text (`Crypto.cs:301-355`):

- **Format:** 32 random bytes followed by `SHA-256(key)[0] & 0xF0` give 260 bits. They are encoded as 52 RFC 4648 base32
  characters (`A–Z2–7`, MSB first), in 13 groups of 4 joined by `-`.
- **Parsing:**
  - case-insensitive;
  - ignores space, `-`, tab, CR and LF;
  - requires exactly 52 alphabet characters;
  - recomputes the 4-bit checksum. The last 4 bits of the 33rd byte are ignored.
  - Any failure returns "no key", reported as `RECOVERY_KEY_WRONG` by the engine (`AccountSyncEngine.cs:297`).
- **Vectors:** `keys.json` `recoveryKey` (6 parse cases).

---

## 6. Item envelope (CFIT v1)

### 6.1 Layout

Source: `ItemEnvelope.cs:3-12`, `:47-58`, `:118-151`.

| Offset | Size | Field |
|--------|------|-------|
| 0 | 4 | magic `"CFIT"` (`43 46 49 54`) |
| 4 | 1 | version = `1` |
| 5 | 4 | epoch, u32 BE |
| 9 | 16 | itemId, GUID bytes (§4.2) |
| 25 | 16 | senderDeviceId, GUID bytes |
| 41 | 8 | createdAt, u64 BE Unix ms (negative clamps to 0) |
| 49 | 1 | sizeBucket index 0–7 |
| 50 | 12 | wrapNonce |
| 62 | 48 | wrappedIK = AES-256-GCM(itemWrapKey_epoch, IK, nonce = wrapNonce, AAD = itemId(16) ‖ epoch u32 BE) = ct32 ‖ tag16 |
| 110 | 12 | nonce |
| 122 | B | ciphertext = AES-256-GCM(IK, padded, nonce, **AAD = bytes 0..121**) |
| 122+B | 16 | tag |
| 138+B | 64 | sig = ECDSA-P256-SHA256(DIK_sender, bytes 0..137+B), P1363 |

- **Header size:** 122 bytes (`ItemEnvelope.cs:51`).
- **Bucket sizes:** B = `Buckets[sizeBucket]` ∈ {1024, 4096, 16384, 65536, 262144, 1048576, 4194304, 16777216}
  (`ItemEnvelope.cs:54`).
- **Total length:** exactly `122 + B + 16 + 64` (`ItemEnvelope.cs:70`, `:163`). The maximum is 16 777 418 bytes
  (`ItemEnvelope.cs:55`).
- **wrapAAD:** see `keys.json` `wrapAad[]` (`ItemEnvelope.cs:76-82`).

### 6.2 Item body JSON (`ItemBody`, `ItemEnvelope.cs:22-45`)

Field order (canonical, §4.3):

| # | Key | Type | Notes |
|---|-----|------|-------|
| 1 | `kind` | string | `"clip"` or `"tombstone"`. Other values: dropped as `KIND_UNKNOWN` (`AccountSyncEngine.cs:845-847`) |
| 2 | `clip` | object? | `SyncClip` (below). Omitted for tombstones |
| 3 | `group` | string? | top-level group name. Omitted when none |
| 4 | `sensitive` | bool | sender flagged the clip as sensitive and sent it manually after a warning (§13) |
| 5 | `origin` | string? | device id of the first sender |
| 6 | `target` | string? | "send to this device" hint. Other devices mark the item processed and do not import it (`AccountSyncEngine.cs:830-836`) |
| 7 | `deletedItem` | string? | tombstone: item id of the deleted item |
| 8 | `deletedHash` | string? | tombstone: content hash of the deleted clip |
| 9 | `rosterSeq` | int64 | sender's roster head seq when sealing |
| 10 | `rosterHead` | string | sender's roster head hash (lowercase hex). Empty string allowed |
| 11 | `knownEpoch` | uint32 | newest epoch the sender knew |

`SyncClip` (`Sync/SyncModel.cs:104-117`). Every field is `JsonRequired` except `groupUID`. A missing required field fails
the body with `BODY_BAD` (`negative.json` `env-body-missing-required`).

| # | Key | Type |
|---|-----|------|
| 1 | `contentHash` | string (64 lowercase hex, §5.6) |
| 2 | `date` | number (Unix seconds, MAY have a fraction) |
| 3 | `lastPasteDate` | number |
| 4 | `description` | string |
| 5 | `quickPasteText` | string |
| 6 | `neverAutoDelete` | bool |
| 7 | `stickyTop` | bool |
| 8 | `stickyLast` | bool |
| 9 | `groupUID` | string? (omitted when null. Receivers overwrite it, `AccountSyncEngine.cs:875`) |
| 10 | `formats` | array of `{ "type": string, "base64": base64 bytes }` (`Sync/SyncModel.cs:84-92`) |

Format types are UTIs or Windows format names matching `[A-Za-z0-9.+_-]{1,128}` (`Sync/SyncModel.cs:165-175`). Receivers
re-validate them, drop excluded types (`AccountSyncEngine.cs:867-871`), and run the folder-sync sanitizer
(`AccountSyncEngine.cs:882`).

### 6.3 Sealing

Sealing (`ItemEnvelope.cs:118-151`):

1. `json` = canonical body JSON (§4.3).
2. `compressed` = raw DEFLATE (RFC 1951, no zlib / gzip header) of `json`. The C# producer uses `CompressionLevel.Optimal`
   (`ItemEnvelope.cs:91-96`). Any valid raw DEFLATE stream is acceptable.
3. `bucket` = the smallest index with `Buckets[i] ≥ 4 + len(compressed)` and `Buckets[i] ≤ cap`. If there is none, fail
   with `ITEM_TOO_LARGE` (`ItemEnvelope.cs:84-89`, `:123-124`).
   - Boundary vectors: `envelopes.json` `boundary-1020` (bucket 0, zero padding bytes) and `boundary-1021` (bucket 1).
   - The cap is 1 MiB for text and 8 MiB for images by default, 16 MiB hard (§14).
4. `padded` = `u32 BE len(compressed) ‖ compressed ‖ zero bytes` up to `Buckets[bucket]` (`ItemEnvelope.cs:125-127`).
5. `IK` = 32 random bytes. Random `wrapNonce` and `nonce`. Write the header, wrap IK, and encrypt `padded` with
   AAD = the 122-byte header (`ItemEnvelope.cs:129-146`). (The vector generator derives IK and both nonces from the
   recorded `derivation.labelText` instead, so the vector envelopes are reproducible; production stays random.)
6. Sign every byte before the signature with the sender's DIK (P1363) and append the signature (`ItemEnvelope.cs:147-149`).

The sender id in the header MUST be the sealing device's own id (`FolderRelay/FolderRelayTransport.cs:692`).

### 6.4 Opening

A receiver MUST perform these steps **in this order** (§16 gives the full engine order):

1. **ParseHeader** (`ItemEnvelope.cs:154-165`), checks in this order:
   1. length within `[122 + 1024 + 80, 16 777 418]`, else `ENVELOPE_SIZE`;
   2. magic, else `ENVELOPE_MAGIC`;
   3. version = 1, else `ENVELOPE_VERSION`;
   4. bucket ≤ 7, else `ENVELOPE_BUCKET`;
   5. exact total length, else `ENVELOPE_SIZE`.
2. **Verify the signature** with the DIK of the header's sender, looked up in the verified roster
   (`ItemEnvelope.cs:167-168`). **`Open` does not verify the signature itself.** Opening without step 2 accepts forged
   envelopes from anyone who holds the epoch key (`negative.json` `env-signature-bitflip`: Open = OK; OPEN_ISSUES X1-05).
3. Check the epoch (§16). `Open` with keys of another epoch fails with `EPOCH_MISMATCH` (`ItemEnvelope.cs:174`).
4. Unwrap IK with itemWrapKey_epoch and wrapAAD. Failure gives `UNWRAP_FAIL` (`ItemEnvelope.cs:175`).
5. Decrypt with AAD = header. Failure gives `OPEN_FAIL` (`ItemEnvelope.cs:181-183`).
6. `len = u32 BE padded[0..4]`. It MUST be ≤ B − 4, and every byte after `4 + len` MUST be zero. Otherwise `PADDING_BAD`
   (`ItemEnvelope.cs:185-187`).
7. Inflate raw DEFLATE with an output cap of 24 MiB. Over the cap gives `INFLATE_CAP`; an invalid stream gives
   `INFLATE_BAD` (`ItemEnvelope.cs:98-115`, `:57`).
8. Parse the JSON with max depth 16. Any parse or type error gives `BODY_BAD` (`ItemEnvelope.cs:189-191`).
   Extra bytes after the DEFLATE end-of-stream inside `len` are ignored by .NET. Implementations SHOULD ignore them too.

`envelopes.json` gives, for each envelope: the header fields, `aad`, `wrapAad`, the unwrapped `ik`, `ciphertext`, `tag`,
`signature`, the compressed bytes and the inflated body.

### 6.5 Tombstones

"Delete everywhere" (`AccountSyncEngine.cs:1044-1063`) sends `kind = "tombstone"` with `deletedItem` (the item id string)
and `deletedHash` (content hash). It expires after the hard retention of 90 days (`AccountSyncEngine.cs:1061`). The sender
also deletes its own original item file, or writes a delete request for another device's file (§11.5).

A receiver of a tombstone (`AccountSyncEngine.cs:899-911`):

- marks `deletedItem` as processed, so a replay of the original item is ignored;
- finds the local clip by item id, or else by `deletedHash` when that is a valid 64-hex hash;
- moves the clip to Trash for 7 days and records a 90-day content-hash tombstone in the folder-sync index
  (`AccountSyncEngine.cs:913-930`, `Sync/SyncModel.cs:31`). Locked clips are never deleted (`AccountSyncEngine.cs:916`).

---

## 7. Roster (signed hash chain)

### 7.1 Entry body (`RosterEntry`, `Roster.cs:23-48`)

Field order (canonical, §4.3). Null fields are omitted. `v`, `seq`, `epoch` and `createdAt` are always present.

| # | Key | Type | Meaning |
|---|-----|------|---------|
| 1 | `v` | int | `1` |
| 2 | `account` | string | account id |
| 3 | `seq` | int64 | 1-based position |
| 4 | `prevHash` | string | hash of entry seq−1. For seq 1: 64 × `"0"` (`Roster.cs:56`) |
| 5 | `type` | string | `genesis` \| `add` \| `revoke` \| `rotate` \| `recovery-rotate` (`Roster.cs:18-21`) |
| 6 | `signer` | string | device id of the signer |
| 7 | `deviceId` | string? | subject device (genesis, add, revoke) |
| 8 | `dik` | base64? | subject DIK, 65 bytes (genesis, add) |
| 9 | `dek` | base64? | subject DEK, 65 bytes (genesis, add) |
| 10 | `name` | base64? | device name sealed with metaKey of `epoch`: `SealWithNonce`, AAD `ClipFox sync v1 meta device-name` (§4.5) |
| 11 | `platform` | string? | free label, e.g. `windows`, cleaned to 32 characters on read |
| 12 | `epoch` | uint32 | genesis: 1; add / revoke / recovery-rotate: the current epoch; rotate: the new epoch |
| 13 | `reason` | string? | revoke: `removed` or `left` (`AccountSyncEngine.cs:547`, `:656`) |
| 14 | `rkSign` | base64? | recovery signing public key (genesis, recovery-rotate) |
| 15 | `rkEnc` | base64? | recovery encryption public key (genesis, recovery-rotate) |
| 16 | `kept` | base64? | revoke: sorted, concatenated 16-byte GUIDs of the revoked device's accepted items, at most 5000 (`Roster.cs:42-47`, `AccountSyncEngine.cs:743-752`) |
| 17 | `createdAt` | int64 | Unix ms. Informational only, never compared to a clock |

- **Sort order of `kept`:** the C# producer sorts by the uppercase hex of the big-endian bytes, which is the same as
  bytewise order, and keeps the newest 5000 (`AccountSyncEngine.cs:748-749`).
- **Body limit:** at most 128 KiB (`Roster.cs:53`).

### 7.2 Signed entry and hash

- `sig = Sign(signer DIK, "ClipFox roster v1\n" ‖ body)`.
- `coSig = Sign(rkSign, "ClipFox roster recovery co-sign v1\n" ‖ body)`, present only for recovery joins
  (`Roster.cs:71-75`).
- `hash = lowercase hex SHA-256(body ‖ sig ‖ (coSig or empty))` (`Roster.cs:58`). The hash covers the signature bytes, so
  a re-encoded signature (`s → n − s`) gives a different hash (§5.2, `negative.json` `malleability`).

### 7.3 Verification

A chain is verified from genesis. A verifier MUST check every rule below, in this order, for each entry
(`Roster.cs:119-212`), and fail on the first violation:

1. The body is 1..131072 bytes and `sig` is present, else `ENTRY_SIZE`. The JSON parses at depth ≤ 8, else `ENTRY_BAD`
   (`Roster.cs:63-69`).
2. `v == 1`, else `ENTRY_VERSION`. `account` equals the expected account, else `ENTRY_ACCOUNT`.
3. `seq == head.seq + 1`, else `ENTRY_SEQ`. `prevHash == head.hash`, else `ENTRY_PREV_HASH` (`Roster.cs:131-134`).
4. **seq 1** MUST be `genesis`, else `GENESIS_MISSING`. It needs `deviceId == signer`, `dik`, `dek`, `epoch == 1`,
   `rkSign` and `rkEnc`, else `GENESIS_BAD`. All four keys must be valid points, else `KEY_BAD`. The signature must verify
   with the entry's own `dik`, else `SIGNATURE_BAD`. If a genesis hash is pinned, it must match, else
   `GENESIS_PIN_MISMATCH` (`Roster.cs:137-153`).
5. **add**:
   - `deviceId`, `dik` and `dek` are present, else `ADD_BAD`; the keys are valid, else `KEY_BAD`;
   - the device is not already in the roster, including revoked devices (no re-adding), else `ADD_DUPLICATE`;
   - `epoch ==` current epoch, else `ADD_EPOCH`;
   - fewer than min(maxDevices, 20) active devices, else `DEVICE_LIMIT`;
   - signer:
     - `signer == deviceId` (recovery path): the signature verifies with the entry's own `dik` (`SIGNATURE_BAD`) **and**
       `coSig` verifies with the current `rkSign` (`COSIGNATURE_BAD`);
     - otherwise the signer MUST be an active device (`SIGNER_NOT_TRUSTED`) and its DIK must verify the signature
       (`SIGNATURE_BAD`) (`Roster.cs:158-180`).
6. **revoke**: the signer is active and the signature verifies. `deviceId` is an active device, else `REVOKE_UNKNOWN`.
   `kept` length is a multiple of 16 and ≤ 5000 ids, else `REVOKE_KEPT_BAD` (`Roster.cs:181-191`).
7. **rotate**: the signer is active and the signature verifies. `epoch == current + 1`, else `ROTATE_EPOCH`
   (`Roster.cs:192-198`).
8. **recovery-rotate**: the signer is active and the signature verifies. `rkSign` and `rkEnc` are present, else
   `RECOVERY_ROTATE_BAD`, and valid, else `KEY_BAD` (`Roster.cs:199-207`).
9. A second `genesis` gives `GENESIS_REPEATED`. An unknown type gives `ENTRY_TYPE`. An empty chain gives `ROSTER_EMPTY`.

**State after an entry:**

- **Devices:** id, keys, sealed name and its epoch, platform, the seq it was added at, who added it, `viaRecoveryKey`,
  `revokedSeq`, kept items.
- **Account:** current epoch, current `rkSign` / `rkEnc`, head seq and hash, genesis hash, and the hash of every seq
  (`Roster.cs:78-112`).

`roster.json` `expectedStateAfterEach[]` gives this state for each entry.

**What the verifier does not check:**

- the device id format (OPEN_ISSUES X1-02);
- that the signer of a revoke is not the revoked device itself. Self-revoke is allowed: "leave", `AccountSyncEngine.cs:656`.

**Pinning and rollback** (engine side, `AccountSyncEngine.cs:401-427`):

- A device MUST pin the genesis hash on first sight. It MUST treat each of the following as tampering: a shorter chain
  than seen before (`ROSTER_ROLLBACK`), a different hash at a seq already seen (`ROSTER_FORK`), and any verification
  failure (`ROSTER_INVALID_<code>`).
- On tampering the device stops syncing and reports "possible tampering" (`AccountSyncEngine.cs:131-137`).

---

## 8. Join and approval

### 8.1 Join request (`JoinRequest`, `Roster.cs:244-284`)

Field order: `v`, `account`, `deviceId`, `platform`, `name`, `dik`, `dek`, `nonce` (32 random bytes, base64), `createdAt`.

- `name` is the **clear-text** device name (cleaned to 64 characters, `AccountSyncEngine.cs:283`).
- `sig = Sign(new device's DIK, "ClipFox join request v1\n" ‖ body)`.
- The body is at most 8 KiB.

**Verification** (`Roster.cs:269-281`):

1. size 1..8192 and `sig` present, else `JOIN_SIZE`;
2. JSON parses at depth ≤ 8, else `JOIN_BAD`;
3. `v == 1`, `nonce` is 32 bytes, and `deviceId` parses as a "D"-format GUID, else `JOIN_BAD`;
4. `dik` / `dek` are valid points, else `KEY_BAD`;
5. self-signature verifies, else `JOIN_SIGNATURE_BAD`.

The approver also checks `account` (`JOIN_WRONG_ACCOUNT`, `AccountSyncEngine.cs:504`). The folder relay additionally
requires `deviceId` == the directory name and `account` == the folder account
(`FolderRelay/FolderRelayTransport.cs:458`).

### 8.2 Safety code and fingerprint

- **Safety code** = 6 groups of 4 decimal digits, separated by single spaces (`Roster.cs:289-299`):
  - `h = SHA-256("ClipFox join v1" ‖ body ‖ sig ‖ ASCII(approverRosterHeadHash))`;
  - group i = `(u32 BE h[4i..4i+4]) mod 10000`, zero-padded to 4 digits.
- **Matching** keeps only digits from both strings. Both must have exactly 24 digits, compared in constant time
  (`Roster.cs:301-307`). `join.json` `safetyCode.matches[]` lists accepted and rejected inputs.
- The joining device computes the code with the roster head it sees. The approver computes it with its own head. A relay
  that shows the two devices different rosters therefore produces different codes.
- **Fingerprint** ("This device") = the same digit scheme over `SHA-256("ClipFox device v1" ‖ dik ‖ dek)`
  (`Roster.cs:310-315`).

### 8.3 QR payload

- **QR payload** = `SHA-256(body) ‖ secret(32 random)`, 64 bytes (`Roster.cs:318-327`). It matches when the first 32
  bytes equal SHA-256 of the request body, compared in constant time (`Roster.cs:329-330`). The QR image carries it as
  base64url (`Roster.cs:318`). The exact QR rendering is outside this protocol.
- **Ack** = `HMAC-SHA256(key = secret, "ClipFox join ack v1" ‖ SHA-256(body))` (`Roster.cs:333`). The approver puts the
  ack into the wrap's `qrAck` (`AccountSyncEngine.cs:521-524`). The C# receiver does not check it today (OPEN_ISSUES X1-11).

### 8.4 Approval

The approver (`AccountSyncEngine.cs:493-528`):

1. Verify the request and the account. Check the TTL:
   - the folder relay measures 15 minutes from when **this** device first saw the request
     (`FolderRelay/FolderRelayTransport.cs:460-461`);
   - other transports use the request's `createdAt` (`AccountSyncEngine.cs:507-508`).
2. Check the safety code or the QR payload. Check the device limit.
3. Append `add` with `signer` = approver, `deviceId`, `dik` and `dek` from the request, `name` sealed with the current
   metaKey, `platform`, and `epoch` = current.
4. For every epoch the approver holds, write a key wrap of SRK_e to the new device's DEK (§9), with `qrAck` when approval
   was by QR.

`join.json` holds the full exchange.

---

## 9. Key wraps, revocation, rotation

### 9.1 Key wrap (`KeyWrapBody`, `Roster.cs:338-384`)

Field order: `v`, `account`, `to`, `from`, `epoch`, `enc` (base64, 65 bytes), `ct` (base64, 48 bytes = SRK 32 + tag 16),
`qrAck` (optional base64, 32 bytes), `createdAt`.

- `to` is a device id, or the literal `recovery` for wraps to rkEnc (`Roster.cs:340`).
- `(enc, ct) = HPKE.Seal(pkR = to.DEK or rkEnc, info = "ClipFox sync v1 srk-wrap|<account>|<to>|<epoch>", aad = empty, pt = SRK_e)`.
- `sig = Sign(from DIK, "ClipFox key wrap v1\n" ‖ body)`. The body is at most 4 KiB (`WRAP_SIZE`); a parse failure gives
  `WRAP_BAD`.

**The signature is mandatory.** Anyone can HPKE-encrypt to a public key, so an unsigned wrap could plant a relay-chosen
SRK (`Roster.cs:352-354`).

### 9.2 Receiving a wrap

Check in this order (`AccountSyncEngine.cs:706-726`):

1. `account` and `to` must equal this account and device, else drop `WRAP_MISROUTED`.
2. If the device already holds SRK_epoch, ignore the wrap.
3. `from` MUST be an **active** roster device, else `WRAP_SIGNER_NOT_TRUSTED`.
4. The signature must verify with `from`'s DIK, else `WRAP_SIGNATURE_BAD`.
5. `1 ≤ epoch ≤` roster epoch, else `WRAP_EPOCH_UNKNOWN`.
6. HPKE-open with own DEK and the info string for **own** id and the wrap's epoch. The plaintext must be 32 bytes. Any
   failure gives `WRAP_BAD`.

The info string binds the account, recipient and epoch, so a wrap replayed to another device or epoch fails to open
(`negative.json` `wrap-wrong-info-*`).

### 9.3 Revocation and rotation

- **Revoke** (`AccountSyncEngine.cs:540-552`), in this order:
  1. append `revoke` with `deviceId`, `reason`, `epoch` = current, and `kept` = the ids of the revoked device's items
     this device had accepted;
  2. **rotate**: draw a new random SRK, append `rotate` with `epoch + 1`, wrap it to every other active device, and add a
     recovery wrap (`AccountSyncEngine.cs:562-580`);
  3. delete own wraps addressed to the revoked device.
- **After revocation**, items signed by the revoked device are rejected (`SENDER_REVOKED`) unless their id is in `kept`
  (`AccountSyncEngine.cs:814-815`). The folder relay applies the same rule when listing
  (`FolderRelay/FolderRelayTransport.cs:804`).
- **The revoked device** still holds the old SRKs. It cannot open items of the new epoch or the wraps to other devices
  (`rotation.json` `oldDeviceChecks`).
- **Re-encrypt history** (optional) re-seals every item of an older epoch under the current epoch. The item id stays the
  same; this device becomes the sender and the original sender is kept in `origin` (`AccountSyncEngine.cs:590-625`).

---

## 10. Recovery key and recovery record

### 10.1 Setup

Setup (`AccountSyncEngine.cs:205-245`):

1. The first device creates RK, rkSign, rkEnc and SRK_1.
2. It shows RK as text (§5.7). The user must type two random groups back.
3. Only then does it append genesis (with `rkSign` / `rkEnc`) and store the recovery record.

### 10.2 Recovery box and record

- **Recovery box:** `SealWithNonce(KEK = HKDF(RK, "recovery-kek"), JSON{ "sign": base64 PKCS#8(rkSign), "enc": base64 PKCS#8(rkEnc) }, AAD = "ClipFox recovery box v1|" ‖ account)`
  (`Roster.cs:388-410`).
  - The private keys are PKCS#8 DER as exported by .NET: an EC private key with the named curve. The importer MUST
    accept standard RFC 5915 inside PKCS#8 (RFC 5208).
  - The box is at most 16 KiB on the folder relay.
- **Recovery record:** the box plus key wraps with `to = "recovery"` for every epoch (`Roster.cs:395-402`). Rotation adds a
  wrap of the new SRK to rkEnc without needing RK and keeps the newest 64 wraps (`AccountSyncEngine.cs:572-578`).

### 10.3 Joining with the recovery key

Joining with the recovery key (`AccountSyncEngine.cs:296-340`):

1. Parse RK. Open the box; any failure gives `RECOVERY_KEY_WRONG`. **A wrong account also gives `RECOVERY_KEY_WRONG`**,
   because the account is only in the AAD (`Roster.cs:414`, `negative.json` `recovery-wrong-account`; OPEN_ISSUES X1-08).
2. Require `P256.PublicKey(rkSign)` == the roster's current `rkSign`, else `RECOVERY_KEY_ROTATED`.
3. Open each recovery wrap whose `from` is active and whose signature verifies.
4. Require the SRK of the current epoch, else `RECOVERY_MISSING_CURRENT_EPOCH`.
5. Append a **self-signed** `add`: `signer == deviceId`, co-signed with rkSign (§7.3 step 5).

### 10.4 Rotating the recovery key

Rotating the recovery key (`AccountSyncEngine.cs:629-649`) creates a new RK and new rkSign / rkEnc. It appends
`recovery-rotate` and replaces the record. The old RK stops working.

---

## 11. Folder relay (on-disk transport)

### 11.1 Root and layout

- **Root:** the root is `<chosen>/ClipFox Account Sync` (`FolderRelay/FolderRelayTransport.cs:134-143`), with two
  exceptions:
  - if the chosen folder is itself named `ClipFox Account Sync`, it is the root;
  - if it is named `ClipFox Sync` or `DittoMac Sync` (the .dmsync folder-sync directories), the root is
    `<parent>/ClipFox Account Sync`. The root never nests inside the folder-sync directory.

  `relay-layout.json` `resolveRoot[]`.
- **Layout** (`FolderRelay/FolderFiles.cs:4-19`, `:26-67`):

```
ClipFox Account Sync/
  account.cfa                                        CFAC [ASCII account id]                     create-exclusive, first device wins
  roster/<seq:D10>-<hash:64 lowercase hex>.cfre      CFRE [body, sig, coSig or empty]            create-exclusive, immutable
  devices/<DEVICE-ID uppercase D>/                   written ONLY by that device
    items/<seq:D10>-<itemId:N lowercase>-<expiresUnixSeconds:D11>.cfit   raw CFIT envelope (no container)
    wraps/<TO-DEVICE-ID>-<epoch:D10>-<random 32 lowercase hex>.cfkw      CFKW [body, sig]
    deletes/<itemId:N>.cfdl                          CFDL [] (no parts)
    denies/<DEVICE-ID>.cfdn                          CFDN []
    join.cfjr                                        CFJR [body, sig]
    recovery.cfrr                                    CFRR [i64 BE roster seq, box, (wrapBody, wrapSig)*]
    head.cfhd                                        CFHD [i64 BE own last item seq]
  (any dir)/.tmp-<DEVICE-ID>-<guid N>                in-flight temp file
```

- **File names:** names MUST match these patterns exactly (regexes at `FolderRelay/FolderFiles.cs:37-44`). Readers skip
  and count any other name (`NAME_REJECTED`), every name starting with `.`, links and non-files
  (`FolderRelay/FolderRelayTransport.cs:271-285`).
- **No content in names:** no device name, app name, clip text or content hash may appear in a file name
  (`FolderRelay/FolderFiles.cs:19-20`).
- **Vectors:** `relay-layout.json` lists the expected files for a fixed run, with sizes and SHA-256. Wrap names are shown
  with `{rand32}`.

### 11.2 Container

The container encoding (`FolderRelay/FolderFiles.cs:69-115`) is `magic(4 ASCII) ‖ version(1) = 1 ‖ count(1) ‖ (u32 BE length ‖ bytes)*`.

- **count:** the number of parts, saturating at 255. When it is < 255 it MUST equal the number of parts.
- **Decoding:** a decoder MUST reject:
  - a wrong magic or version;
  - a truncated length or part;
  - a part longer than the caller's cap;
  - more than 1026 parts;
  - a count mismatch;
  - input shorter than 6 bytes.

  Rejected bytes are "not a complete container", which means not ready or corrupt.
- **Vectors:** `relay-layout.json` `containers[]` and `containerDecodeNegatives[]`.

### 11.3 Writing: temp file and atomic rename

Every write MUST use `FolderIo.AtomicWrite` (`FolderRelay/FolderFiles.cs:195-221`):

1. Create `.tmp-<OWN-DEVICE-ID>-<random guid N>` in the **same directory** with create-new. Write the data and flush it
   to disk.
2. Restrict the file to the user. Rename it to the final name.
   - **Create-exclusive** (`overwrite = false`): `account.cfa`, roster files, item files and wrap files. If the
     destination exists, delete the temp file and report "not written". Roster file names contain the entry hash, so an
     existing name is the same entry and the write is idempotent (`FolderRelay/FolderRelayTransport.cs:409-411`).
   - **Overwrite**: `join.cfjr`, `head.cfhd`, `recovery.cfrr`, deletes and denies.
3. On failure, delete the temp file and fail with `FOLDER_WRITE_FAILED`.

**Cleanup:**

- On registration and on every prune, a device deletes **its own** `.tmp-<OWN-ID>-*` files in the root, `roster/` and its
  own directories (`FolderRelay/FolderRelayTransport.cs:291-302`).
- It MUST NOT delete other devices' temp files.
- Readers ignore every name that starts with `.`.

### 11.4 Reading

- **Links:** never follow links or reparse points. Never read outside the root (`FolderRelay/FolderFiles.cs:117-179`,
  `:236-241`).
- **Reading files:** read at most a cap. A file that grows during the read is treated as not ready.
- **Item files** (`FolderRelay/FolderRelayTransport.cs:747-757`):
  - shorter than the header says: **not ready**, retried for 3 rounds, then counted as `ITEM_CORRUPT`;
  - longer than the header says, or itemId / sender not matching the file name and directory: **corrupt**.
- **Roster** (`FolderRelay/FolderRelayTransport.cs:316-385`):
  1. Read every `roster/*.cfre`, at most 4096 files.
  2. Drop and count files that are unreadable, whose content hash ≠ the name hash, whose body does not parse, or whose
     seq / account do not match.
  3. Group the rest by seq and walk from seq 1 along `prevHash`.
     - If exactly **one** linked candidate verifies, extend the chain.
     - If **two or more** verify at one seq, throw `ROSTER_FORK`. The relay never picks a branch.
     - If none verifies, the chain ends at seq − 1.
  4. The engine treats `ROSTER_FORK` as tampering (`AccountSyncEngine.cs:405-407`).
- **Wraps:** read only `devices/<active device>/wraps/<OWN-ID>-*.cfkw`, at most 1024 (`FolderRelay/FolderRelayTransport.cs:551-573`).
- **Join requests:** read `devices/<id>/join.cfjr` only for ids not in the roster and not denied by any device. Expire
  them 15 minutes after first sight. List at most 3, oldest first (`FolderRelay/FolderRelayTransport.cs:442-470`).
- **Recovery:** take the box from the copy with the highest roster seq (ties broken by the larger device id, ordinal).
  Wraps are the union of all copies, deduplicated by SHA-256 of the body, at most 512 (`FolderRelay/FolderRelayTransport.cs:869-900`).

### 11.5 Ownership, deletes and pruning

- **Write ownership:** a device writes only under `devices/<own id>/`, plus new roster files and the account file.
- **Delete ownership:** a device deletes only files it wrote (`FolderRelay/FolderRelayTransport.cs:16-17`).
- **Deleting another device's item:** write `deletes/<itemId>.cfdl` in **your own** directory. The owner honours requests
  from active devices on its next prune (`FolderRelay/FolderRelayTransport.cs:646-657`).
- **Prune** (`FolderRelay/FolderRelayTransport.cs:637-678`), on every put and pull:
  - own stale temp files;
  - own expired items (by own clock);
  - honoured delete requests;
  - own wraps to revoked devices;
  - own delete requests whose item is gone;
  - then this device's own oldest items while the account is over max items (default 2000, hard 5000), max bytes
    (250 MiB), or 6000 files per device.
- **Folder full:** if the account is still over the limit with only other devices' files left, the put fails with
  `FOLDER_FULL` (`FolderRelay/FolderRelayTransport.cs:716-721`).

### 11.6 Items, sequence numbers and the cursor

- **Sequence numbers** (`FolderRelay/FolderRelayTransport.cs:616-635`): each device numbers its own items
  `max(head.cfhd, private head, highest own file, in-memory) + 1`. The maximum is 9 999 999 999 (`SEQ_EXHAUSTED`).
  `head.cfhd` is rewritten after every put.
- **Expiry in the name** = min(requested, now + 90 days) in Unix seconds. An expiry in the past is refused with
  `EXPIRES_IN_PAST` (`FolderRelay/FolderRelayTransport.cs:687-688`).
- **Readers:**
  - skip other devices' items older than expiry + 24 h grace;
  - list items per device in seq order, at most 500 items or 64 MiB per page;
  - cap each device directory at the newest 6000 files (`FolderRelay/FolderRelayTransport.cs:776-828`).
- **Cursor:** local only, never written to the folder: `f1;` + `ID=seq` pairs joined by `;`, sorted by device id
  (`FolderRelay/FolderRelayTransport.cs:759-774`). If a device's highest seq is below the cursor, reading restarts from 0
  (`DEVICE_SEQ_RESET`). The engine deduplicates by item id.
- **Clocks:** ordering never depends on other devices' clocks.

### 11.7 Caps (enforced on write, prune and read)

| Cap | Value | Source |
|-----|-------|--------|
| Files per device directory | 6000 | `FolderRelay/FolderRelayTransport.cs:31` |
| Device directories | 64 | `:32` |
| Roster files | 4096 | `:33` |
| Page | 500 items / 64 MiB | `:34-35` |
| Wraps written per device / read per reader | 512 / 1024 | `:36`, `:565` |
| Recovery wraps / box | 512 / 16 KiB | `:37-38` |
| Delete requests per device | 1000 | `:39` |
| File size caps | body cap + container overhead (1024) | `:40-41`, `:80-84` |
| Not-ready retries | 3 rounds | `:56` |
| Expiry grace | 24 h (clamped to 0–7 days) | `:54`, `:71` |
| Pending joins / TTL | 3 / 15 min from first sight | `Settings.cs:23-24` |

---

## 12. Platform crypto mapping

Every primitive is available natively on all three platforms, except HKDF and HPKE on Android and HPKE on macOS 13. Those
are small and fully specified by RFCs, so **clean-room implementations are the recommended route.** No third-party
dependency is required.

Minimum versions marked † are from platform documentation and have not been tested in this repository. **Verify them in
CF-SM1 (Swift) and CF-SA1 (Android).**

On 2026-12-08 these Android figures were checked against the reference pages on developer.android.com (the
"Supported API Levels" tables, or the page's `data-version-added` attribute) and carry no †: `KeyPairGenerator` EC 11+,
`KeyFactory` EC 11+, `Signature` SHA256withECDSA 11+, `KeyAgreement` ECDH 11+, `MessageDigest` SHA-256 1+, `Mac`
HmacSHA256 1+, `Cipher` AES / GCM / NoPadding 10+, `GCMParameterSpec` API 19, and in §13 `ClipDescription`
`EXTRA_IS_SENSITIVE` API 33 and `EXTRA_IS_REMOTE_DEVICE` API 34. Any value still marked † remains unverified.

| Primitive | .NET (Windows, today) | Apple CryptoKit (min OS) | Android JCA (min API, no Tink) | Native everywhere? |
|-----------|-----------------------|--------------------------|--------------------------------|--------------------|
| P-256 keygen | `ECDsa.Create(nistP256)`, `ECDiffieHellman.Create(nistP256)` | `P256.Signing.PrivateKey()`, `P256.KeyAgreement.PrivateKey()` (macOS 10.15 / iOS 13); Secure Enclave variants (same) | `KeyPairGenerator("EC")` + `ECGenParameterSpec("secp256r1")` (API 11+, `KeyPairGenerator` reference table: EC 11+); AndroidKeyStore EC signing (API 23) | yes |
| Uncompressed point 65 B | `ExportParameters` + `P256.Export` (`Crypto.cs:30-37`) | `publicKey.x963Representation` / `init(x963Representation:)` (10.15 / 13) | `ECPublicKey.getW()` with X/Y padded to 32 B; import via `KeyFactory("EC")` with `ECPublicKeySpec` or SPKI prefix `3059301306072a8648ce3d020106082a8648ce3d030107034200` + point (import API 11+, `KeyFactory` reference table: EC 11+) | yes |
| On-curve check | CNG import (`Crypto.cs:60-68`) | `init(x963Representation:)` throws for invalid points (10.15 / 13)† | **MUST check explicitly** (y² = x³ − 3x + b mod p, and 0 < x, y < p): providers differ on whether `KeyFactory` validates† | partly |
| ECDSA P-256/SHA-256 P1363 | `SignData(..., IeeeP1363FixedFieldConcatenation)` | `signature(for:)` + `.rawRepresentation` = r‖s 64 B (10.15 / 13) | `Signature("SHA256withECDSA")` gives **DER**: convert DER ↔ P1363 (API 11+, `Signature` reference table: SHA256withECDSA 11+). `SHA256withECDSAinP1363Format` is not guaranteed on Android† | yes (with conversion) |
| ECDH raw X coordinate | `DeriveRawSecretAgreement` (.NET 8) | `sharedSecretFromKeyAgreement(with:)` then `withUnsafeBytes` = 32-byte X (10.15 / 13) | `KeyAgreement("ECDH")` `generateSecret()` = 32-byte X (API 11+, `KeyAgreement` reference table: ECDH 11+); AndroidKeyStore ECDH needs API 31† | yes |
| SHA-256 / HMAC-SHA256 | `SHA256.HashData`, `HMACSHA256.HashData` | `SHA256`, `HMAC<SHA256>` (10.15 / 13) | `MessageDigest("SHA-256")`, `Mac("HmacSHA256")` (API 1) | yes |
| HKDF-SHA256 | `HKDF.Extract/Expand` (.NET 5) | `HKDF<SHA256>.extract/expand` (macOS 11 / iOS 14) | **none in JCA**: clean-room RFC 5869 on `Mac("HmacSHA256")` (~30 lines) | **no (Android)** |
| AES-256-GCM, 12 B nonce, 16 B tag | `AesGcm(key, 16)` (.NET 8 ctor) | `AES.GCM.seal/open`, `SealedBox(nonce:ciphertext:tag:)` (10.15 / 13) | `Cipher("AES/GCM/NoPadding")` + `GCMParameterSpec(128, iv)` (`Cipher` reference table: AES / GCM / NoPadding 10+; `GCMParameterSpec` reference page: added in API 19, so API 19+ for this usage; the tag is appended to the ciphertext) | yes |
| HPKE RFC 9180 (0x0010/0x0001/0x0002) | clean-room `Hpke` (`Crypto.cs:155-268`) | `HPKE.Sender/Recipient` with `.P256_SHA256_AES_GCM_256` (**macOS 14 / iOS 17**). `Package.swift:6` targets **macOS 13**, so a clean-room path is needed there | **none public**: clean-room from RFC 9180 on the primitives above | **no (macOS 13, Android)** |
| PKCS#8 EC private key (recovery box) | `ExportPkcs8PrivateKey` / `ImportPkcs8PrivateKey` | `P256.Signing.PrivateKey(derRepresentation:)` (macOS 11 / iOS 14)† | `KeyFactory("EC").generatePrivate(PKCS8EncodedKeySpec)` (API 11+, `KeyFactory` reference table: EC 11+) | yes |
| Raw DEFLATE | `DeflateStream` | `Compression` framework `COMPRESSION_ZLIB` = raw RFC 1951 (macOS 10.11 / iOS 9) | `Inflater(nowrap = true)` / `Deflater(level, true)` (API 1) | yes |
| CSPRNG | `RandomNumberGenerator` | `SystemRandomNumberGenerator` / `SecRandomCopyBytes` | `SecureRandom()` (default; do not seed) | yes |

### 12.1 Clean-room implementations and their reference vectors

- **HKDF (Android):** implement RFC 5869 §2.2–2.3 on HMAC-SHA256.
  - Test 1: RFC 5869 Appendix A test cases 1–3 (SHA-256).
  - Test 2: `keys.json` `hkdf[]`.
- **HPKE (Android, macOS 13):** implement RFC 9180 §4 (labelled KDF), §4.1 DHKEM, §5.1 key schedule (mode_base only),
  §5.2 single-shot seal / open with seq 0. Mirror `Crypto.cs:155-268`.
  - Test 1: RFC 9180 Appendix A.3 (DHKEM(P-256), HKDF-SHA256, **AES-128-GCM**). It exercises the KEM and key schedule.
    Make the AEAD id and key length parameters so the same code runs both suites, as the C# code does
    (`Crypto.cs:169-176`).
  - Test 2: `wraps.json` `hpke[]` for the ClipFox **AES-256-GCM** suite, with the recorded `skE`.
  - On macOS 14+ / iOS 17+, also cross-check the clean-room output against CryptoKit `HPKE` in tests.
- **DER ↔ P1363 (Android):** about 40 lines. Test it with `keys.json` `signatures[1]` (31-byte r), `signatures[0]`
  (r needs the `00` sign byte) and with randomised
  round trips.
- **ECDSA verification (optional):** RFC 6979 Appendix A.2.5 (P-256, SHA-256, message "sample" / "test") gives fixed
  signatures that check verification paths independently of ClipFox.

### 12.2 Third-party options (not required)

None is required. If one is ever considered:

| Library | Licence | Compatible with this repository's GPL-3.0 | Notes |
|---------|---------|-------------------------------------------|-------|
| Bouncy Castle (bcprov) | Bouncy Castle Licence (MIT-style) | yes | Has HKDF and P1363 helpers. Large; not needed |
| Google Tink | Apache-2.0 | yes (Apache-2.0 is GPL-3.0 compatible) | **Excluded by the card** (no Tink) |
| apple/swift-crypto | Apache-2.0 | yes | On Apple platforms it re-exports CryptoKit, so it does **not** back-port HPKE to macOS 13 |

Any dependency added later needs its own licence review in the PR that adds it.

---

## 13. Sensitive-content exclusion hooks

The device decides what leaves it; the relay cannot (`OutboundFilter.cs:1-7`). These are local rules, not wire format,
but every port MUST implement them.

### 13.1 Outbound filter stages, in order (`OutboundFilter.cs:1-6`, `:46-101`)

1. **Hard exclusions.** No setting can turn these off:
   - locked clips and groups (`HARD_LOCKED`);
   - copy buffers (`HARD_COPY_BUFFER`);
   - `NoCloud` clips (`HARD_NO_CLOUD`);
   - clips received from another device, which are never re-sent (`HARD_RECEIVED`);
   - file references and internal markers (`HARD_FILE_REFERENCE`) (`OutboundFilter.cs:12-21`, `:61-62`).
2. **Mode:** Off sends nothing. Manual-only sends only on "Send to my devices".
3. **Selective sync** (automatic only): type switches, never-sync / only-sync source apps, synced groups.
4. **SensitiveDetector** (`SensitiveDetector.cs:1-65`). On the first 100 000 characters of text:
   - PEM private keys;
   - API tokens (AWS, GitHub, Slack, OpenAI-style, Google) and JWTs;
   - payment cards (Luhn);
   - IBANs (ISO 13616 mod-97);
   - one-time codes: 4–8 digits after an authenticator / messaging source app on desktop, or any 6–8-digit clip on
     mobile;
   - optionally high-entropy single tokens.

   Each pattern has a 250 ms timeout, and a timeout counts as a match (fail closed). Automatic sync skips any match
   (`SENSITIVE`). A manual send needs the user's confirmation (`SENSITIVE_NEEDS_CONFIRMATION`). The item is then sent with
   `"sensitive": true` (§6.2).

### 13.2 Platform capture markers

These mark content as "do not record / do not upload". They are applied at capture time:

| Platform | Marker | Effect | Source |
|----------|--------|--------|--------|
| Windows | `ExcludeClipboardContentFromMonitorProcessing`, `Clipboard Viewer Ignore` | not recorded | `windows/src/ClipFox.App/Services/ClipboardIO.cs:23-24` |
| Windows | `CanIncludeInClipboardHistory` = 0 | recorded; optional skip | `ClipboardIO.cs:25`, `:103-104`, `:141-142` |
| Windows | `CanUploadToCloudClipboard` = 0 | recorded with `NoCloud = 1`; **never account-synced** (hard exclusion) | `ClipboardIO.cs:26`, `:105-107` |
| macOS | `org.nspasteboard.ConcealedType`, `org.nspasteboard.TransientType`, `org.nspasteboard.AutoGeneratedType` (+ 1Password / TransientPasteboardType) | not recorded | `Sources/ClipFox/Services/ClipboardMonitor.swift:11-16`, `:138` |
| macOS | ClipFox writes `org.nspasteboard.ConcealedType` when pasting locked notes | other managers skip it | `Sources/ClipFox/Services/PasteService.swift:87-88` |
| iOS (future) | `UIPasteboard` `localOnly` + `expirationDate` | a received sensitive / NoCloud item is not handed off and expires after 2 min | `MobileClipboardBridge.cs:17-20`, `:42`, `:71-75` |
| Android (future) | `ClipDescription.EXTRA_IS_SENSITIVE` (API 33), `EXTRA_IS_REMOTE_DEVICE` (API 34); both from the `ClipDescription` reference page, `data-version-added` of each constant | sensitive received items are hidden from the clipboard preview; received items are marked remote | `MobileClipboardBridge.cs:1-16`, `:68-75` |

- Mobile apps MUST read the clipboard only on a user gesture (Paste button, "Add from clipboard"). Sync code MUST NOT be
  able to create a gesture (`MobileClipboardBridge.cs:30-38`).
- A received item is written to the clipboard only on a tap (`MobileClipboardBridge.cs:62-78`).
- On capture, Android ports SHOULD treat an incoming clip whose `ClipDescription.extras` has `EXTRA_IS_SENSITIVE = true`,
  and Apple ports one carrying `ConcealedType` / `TransientType`, as hard-excluded (the equivalent of `NoCloud`). This is
  the rule the Windows `CanUploadToCloudClipboard` hook implements.

---

## 14. Limits, retention and tombstones

| Limit | Default | Hard | Source |
|-------|---------|------|--------|
| Retention (relay expiry) | 30 days; choices 1/7/30/90 | 90 days | `Settings.cs:14-15`, `:26-29`; `FolderRelay/FolderRelayTransport.cs:687` |
| Items per account | 2000 | 5000 | `Settings.cs:16` |
| Text item | 1 MiB | 16 MiB | `Settings.cs:17` |
| Image item | 8 MiB | 16 MiB | `Settings.cs:17` |
| Account bytes (folder) | 250 MiB | 250 MiB | `Settings.cs:18`, `FolderRelay/FolderRelayTransport.cs:66` |
| Devices | 10 | 20 | `Settings.cs:19`, `Roster.cs:116` |
| Trash | 7 days | – | `Settings.cs:21` |
| Tombstones (content hash) | 90 days | – | `Settings.cs:22`, `Sync/SyncModel.cs:31` |
| Pending joins / TTL | 3 / 15 min | – | `Settings.cs:23-24` |
| Envelope | 16 777 418 B | – | `ItemEnvelope.cs:55` |
| Inflated body | 24 MiB | – | `ItemEnvelope.cs:57` |
| Roster body / join body / wrap body | 128 KiB / 8 KiB / 4 KiB | – | `Roster.cs:53`, `:260`, `:358` |
| Kept items per revoke | 5000 | – | `Roster.cs:47` |
| JSON depth | 8 (protocol), 16 (item body) | – | `Roster.cs:436`, `ItemEnvelope.cs:58` |

The bucket cap is `min(text or image cap, 16 MiB)`; an item that does not fit is excluded locally with `ITEM_TOO_LARGE`
(`AccountSyncEngine.cs:1016-1025`). Receivers MUST NOT trust the sender's caps. They enforce the read-side caps above.

---

## 15. Error codes

Codes are stable ASCII identifiers. They are logged and counted, never shown with content. Implementations MUST use the
same code for the same condition. Exception types are platform-specific. "Layer" says where the code is raised. "Vector"
names a case in `docs/sync-vectors/negative.json` unless another file is given.

### 15.1 Primitive and envelope layer (`AccountSyncCryptoException`)

| # | Condition | Code | Source | Vector |
|---|-----------|------|--------|--------|
| E01 | Public key not 65 bytes / not `0x04` / not on curve | `BAD_PUBLIC_KEY` | `Crypto.cs:52`, `:67` | `wrap-enc-not-on-curve` |
| E02 | AEAD input too short or tag mismatch (generic) | `AEAD_FAIL` | `Crypto.cs:125-136` | – |
| E03 | HPKE `enc` not 65 bytes | `HPKE_BAD_ENC` | `Crypto.cs:236` | `wrap-enc-short` |
| E04 | HPKE DH failure | `HPKE_DH_FAIL` | `Crypto.cs:240` | – |
| E05 | HPKE AEAD open failure (wrong recipient / info / ct) | `HPKE_OPEN_FAIL` | `Crypto.cs:256` | `wrap-ct-bitflip`, `wrap-wrong-recipient`, `wrap-wrong-info-epoch`, `wrap-wrong-info-to` |
| E06 | SRK not 32 bytes | `BAD_SRK` | `Crypto.cs:280` | – |
| E07 | DeriveKeyPair found no valid scalar | `DERIVE_KEY_PAIR_ERROR` | `Crypto.cs:205` | – |
| E08 | Envelope length outside range or ≠ header length | `ENVELOPE_SIZE` | `ItemEnvelope.cs:156`, `:163` | `env-truncated`, `env-extended`, `env-too-short`, `env-oversize`, `env-bucket-length-mismatch` |
| E09 | Magic ≠ `CFIT` | `ENVELOPE_MAGIC` | `ItemEnvelope.cs:157` | `env-magic` |
| E10 | Version ≠ 1 | `ENVELOPE_VERSION` | `ItemEnvelope.cs:158` | `env-unknown-version`, `env-version-zero` |
| E11 | Bucket index > 7 | `ENVELOPE_BUCKET` | `ItemEnvelope.cs:160` | `env-bucket-out-of-range` |
| E12 | Keys of another epoch passed to Open | `EPOCH_MISMATCH` | `ItemEnvelope.cs:174` | `env-wrong-epoch-keys` |
| E13 | Item key unwrap fails | `UNWRAP_FAIL` | `ItemEnvelope.cs:175` | `env-wrappedik-bitflip`, `env-wrapnonce-bitflip` |
| E14 | Body decrypt fails | `OPEN_FAIL` | `ItemEnvelope.cs:183` | `env-ciphertext-bitflip` (Open only) |
| E15 | Length prefix too big or non-zero padding | `PADDING_BAD` | `ItemEnvelope.cs:186-187` | `env-padding-length-too-big`, `env-padding-nonzero` |
| E16 | Invalid raw DEFLATE | `INFLATE_BAD` | `ItemEnvelope.cs:114` | `env-inflate-bad` |
| E17 | Inflated body > 24 MiB | `INFLATE_CAP` | `ItemEnvelope.cs:109` | `env-inflate-cap` |
| E18 | Body JSON invalid / missing required / too deep | `BODY_BAD` | `ItemEnvelope.cs:189-191` | `env-body-not-json`, `env-body-missing-required`, `env-body-too-deep` |
| E19 | Item does not fit the size cap (sender) | `ITEM_TOO_LARGE` | `ItemEnvelope.cs:124` | `seal-item-too-large` |
| E20 | Signer returned a signature ≠ 64 bytes (sender) | `BAD_SIGNATURE_LENGTH` | `ItemEnvelope.cs:148` | – |
| E21 | Recovery box does not open (wrong RK **or wrong account**) | `RECOVERY_KEY_WRONG` | `Roster.cs:414` | `recovery-wrong-key`, `recovery-wrong-account` |
| E22 | Recovery box content not valid JSON / PKCS#8 | `RECOVERY_BAD` | `Roster.cs:416-426` | – |

### 15.2 Roster, join and wrap layer (`RosterException`)

| # | Condition | Code | Source | Vector |
|---|-----------|------|--------|--------|
| E30 | Empty chain | `ROSTER_EMPTY` | `Roster.cs:121` | `roster-empty` |
| E31 | Body empty / > 128 KiB / no signature | `ENTRY_SIZE` | `Roster.cs:65` | `roster-body-too-large` |
| E32 | Body not parseable | `ENTRY_BAD` | `Roster.cs:66-68` | `roster-body-not-json` |
| E33 | `v` ≠ 1 | `ENTRY_VERSION` | `Roster.cs:131` | `roster-unknown-version` |
| E34 | Account mismatch | `ENTRY_ACCOUNT` | `Roster.cs:132` | `roster-wrong-account` |
| E35 | seq ≠ head + 1 (replay, gap, old) | `ENTRY_SEQ` | `Roster.cs:133` | `roster-replayed-entry`, `roster-old-sequence` |
| E36 | prevHash ≠ head hash | `ENTRY_PREV_HASH` | `Roster.cs:134` | `roster-wrong-prevhash` |
| E37 | seq 1 is not genesis | `GENESIS_MISSING` | `Roster.cs:139` | `roster-genesis-missing` |
| E38 | Genesis fields missing / signer ≠ deviceId / epoch ≠ 1 | `GENESIS_BAD` | `Roster.cs:140-141` | `roster-genesis-epoch`, `roster-genesis-self-mismatch` |
| E39 | Genesis hash ≠ pinned | `GENESIS_PIN_MISMATCH` | `Roster.cs:146` | `roster-genesis-pin-mismatch` |
| E40 | Second genesis | `GENESIS_REPEATED` | `Roster.cs:208` | `roster-genesis-repeated` |
| E41 | Unknown type | `ENTRY_TYPE` | `Roster.cs:209` | `roster-unknown-type` |
| E42 | Signature does not verify | `SIGNATURE_BAD` | `Roster.cs:144`, `:169`, `:224` | `roster-forged-signature`, `roster-wrong-signer-key` |
| E43 | Signer not an active device | `SIGNER_NOT_TRUSTED` | `Roster.cs:223` | `roster-signer-not-in-roster`, `roster-revoked-signer` |
| E44 | Self-signed add without / with a bad recovery co-signature | `COSIGNATURE_BAD` | `Roster.cs:170` | `roster-self-signed-add-at-seq3`, `roster-recovery-add-no-cosig`, `roster-recovery-add-bad-cosig` |
| E45 | Add without deviceId / dik / dek | `ADD_BAD` | `Roster.cs:160` | – |
| E46 | Add of a device already in the roster (incl. revoked) | `ADD_DUPLICATE` | `Roster.cs:162` | `roster-add-duplicate`, `roster-add-readd-revoked` |
| E47 | Add with epoch ≠ current | `ADD_EPOCH` | `Roster.cs:163` | `roster-add-wrong-epoch` |
| E48 | Active devices would exceed the limit | `DEVICE_LIMIT` | `Roster.cs:164` | `roster-device-limit` |
| E49 | Key not a valid P-256 point (roster) | `KEY_BAD` | `Roster.cs:238` | `roster-bad-key`, `roster-compressed-key` |
| E50 | Revoke of an unknown / already revoked device | `REVOKE_UNKNOWN` | `Roster.cs:184` | `roster-revoke-unknown` |
| E51 | `kept` not a multiple of 16 or > 5000 ids | `REVOKE_KEPT_BAD` | `Roster.cs:186` | `roster-revoke-kept-bad` |
| E52 | Rotate epoch ≠ current + 1 | `ROTATE_EPOCH` | `Roster.cs:195` | `roster-rotate-skip-epoch` |
| E53 | Recovery-rotate without keys | `RECOVERY_ROTATE_BAD` | `Roster.cs:202` | – |
| E54 | Join body empty / > 8 KiB / no signature | `JOIN_SIZE` | `Roster.cs:271` | `join-too-large` |
| E55 | Join body unparseable, `v` ≠ 1, nonce ≠ 32 B, deviceId not a GUID | `JOIN_BAD` | `Roster.cs:273-276` | `join-version-2`, `join-short-nonce`, `join-device-id-not-guid`, `join-not-json`, probes |
| E56 | Join key not a valid point | `KEY_BAD` | `Roster.cs:278` | `join-bad-key` |
| E57 | Join self-signature does not verify | `JOIN_SIGNATURE_BAD` | `Roster.cs:279` | `join-bad-signature`, `join-signed-by-other` |
| E58 | Wrap body empty / > 4 KiB / no signature | `WRAP_SIZE` | `Roster.cs:377` | `wrap-too-large` |
| E59 | Wrap body unparseable | `WRAP_BAD` | `Roster.cs:378-380` | `wrap-not-json` |

### 15.3 Engine drop counters and tamper events (receiver)

Drops count one item or wrap and continue. Tamper events stop sync (`PossibleTampering`) and are logged once as
`ROSTER_TAMPER_<code>` (`AccountSyncEngine.cs:125-137`).

| # | Condition | Code | Kind | Source | Vector (`engineCases`) |
|---|-----------|------|------|--------|------------------------|
| E70 | Header itemId ≠ relay record id | `ITEM_ID_MISMATCH` | drop | `AccountSyncEngine.cs:809` | `engine-item-id-mismatch` |
| E71 | Sender not in roster (retried once after a roster refresh) | `SENDER_UNKNOWN`, then `RETRY_FAILED` | drop | `:812`, `:795` | `engine-sender-unknown` |
| E72 | Envelope signature invalid | `SIGNATURE_BAD` | drop | `:813` | `engine-signature-bad` |
| E73 | Sender revoked and item not in `kept` | `SENDER_REVOKED` | drop | `:815` | `engine-sender-revoked` (positive: `engine-kept-item-of-revoked`) |
| E74 | Envelope epoch > roster epoch | `EPOCH_AHEAD` (retry), then tamper `ROSTER_WITHHELD` if the sender is trusted and the signature valid | drop + tamper | `:817`, `:780-788` | `engine-epoch-ahead-withheld` |
| E75 | No SRK for the envelope epoch (retried after wraps) | `EPOCH_UNKNOWN`, then `RETRY_FAILED` | drop | `:818`, `:795` | `engine-epoch-unknown` |
| E76 | Body `knownEpoch` > envelope epoch | `EPOCH_DOWNGRADE` | drop | `:820` | `engine-epoch-downgrade` |
| E77 | Body roster view disagrees with ours at that seq | `ROSTER_FORK` | tamper | `:825` | `engine-roster-fork-by-item` |
| E78 | A peer saw a roster seq we cannot get after refresh | `ROSTER_WITHHELD` | tamper | `:777` | – |
| E79 | Unknown body `kind` | `KIND_UNKNOWN` | drop | `:846` | `engine-kind-unknown` |
| E80 | Clip missing in a clip body | `BODY_NO_CLIP` | drop | `:866` | – |
| E81 | No syncable format left after filtering | `NO_SYNCABLE_FORMAT` | drop | `:870` | – |
| E82 | `contentHash` ≠ computed hash of the formats | `HASH_MISMATCH` | drop | `:873` | `engine-content-hash-mismatch` |
| E83 | Any E01–E22 during processing | the code itself (e.g. `OPEN_FAIL`) | drop | `:856` | – |
| E84 | Sanitizer rejected the clip | `SANITIZE_<reason>` | drop | `:857` | – |
| E85 | Other parse error | `INVALID_<ExceptionType>` | drop | `:858-860` | – |
| E86 | Relay reports two valid entries at one seq (folder) | `ROSTER_FORK` | tamper | `:405-407` | `negative.json` `malleability.expect.folderRelayRead` |
| E87 | Roster fails verification | `ROSTER_INVALID_<E30–E53 code>` | tamper | `:409-410` | `engine-roster-invalid`, `engine-genesis-pin` |
| E88 | Roster shorter than seen before | `ROSTER_ROLLBACK` | tamper | `:411` | `engine-roster-rollback` |
| E89 | Hash at a seen seq changed | `ROSTER_FORK` | tamper | `:412` | `engine-roster-fork-by-head` |
| E90 | Wrap for another account / device | `WRAP_MISROUTED` | drop | `:714` | `engine-wrap-misrouted` |
| E91 | Wrap `from` not an active device | `WRAP_SIGNER_NOT_TRUSTED` | drop | `:716` | `engine-wrap-signer-revoked` |
| E92 | Wrap signature invalid | `WRAP_SIGNATURE_BAD` | drop | `:717` | `engine-wrap-signature-bad` |
| E93 | Wrap epoch 0 or > roster epoch | `WRAP_EPOCH_UNKNOWN` | drop | `:718` | `engine-wrap-epoch-unknown` |
| E94 | Wrap opens to ≠ 32 bytes, or any parse / HPKE error | `WRAP_BAD` | drop | `:720`, `:724` | `engine-wrap-wrong-dek` |

**Not errors:**

- an item targeted at another device: marked processed, logged as `ITEM_FOR_OTHER_DEVICE` (`:834`,
  `engine-item-for-other-device`);
- a replayed / already processed item: silently skipped (`:807`, `engine-replayed-item`).

### 15.4 Folder relay (`RelayException` and counters)

| # | Condition | Code | Source |
|---|-----------|------|--------|
| E100 | Chosen folder missing | `FOLDER_MISSING` | `FolderRelay/FolderRelayTransport.cs:171` |
| E101 | `account.cfa` exists but is not readable yet | `ACCOUNT_FILE_NOT_READY` | `:174` |
| E102 | No account and not allowed to create one | `NO_ACCOUNT_IN_FOLDER` | `:175` |
| E103 | Session account ≠ folder account | `SESSION_INVALID` | `:201` |
| E104 | Operation needs a registered device | `SESSION_UNBOUND` | `:203` |
| E105 | Device id not uppercase "D" GUID | `DEVICE_ID_BAD` | `:211`, `:506` |
| E106 | Transport bound to another device | `SESSION_BOUND_TO_OTHER_DEVICE` | `:212` |
| E107 | Two valid roster entries at one seq | `ROSTER_FORK` | `:371` |
| E108 | Appended entry does not extend the current head | `ROSTER_CONFLICT` | `:405` |
| E109 | Appended entry too large / does not verify | `ENTRY_TOO_LARGE` / `ENTRY_BAD` | `:399`, `:401`, `:407` |
| E110 | Join request invalid / wrong account or device | `JOIN_BAD` | `:479-480` |
| E111 | Device already in roster / denied / too many pending | `ALREADY_IN_ROSTER` / `JOIN_DENIED` / `PENDING_LIMIT` | `:482-484` |
| E112 | Wrap too large / invalid / to a revoked device | `WRAP_TOO_LARGE` / `WRAP_BAD` / `DEVICE_REVOKED` | `:529-535` |
| E113 | Envelope invalid, or id / sender ≠ arguments | `ITEM_BAD` | `:691-692` |
| E114 | Expiry in the past | `EXPIRES_IN_PAST` | `:688` |
| E115 | Account over limits with only other devices' files left | `FOLDER_FULL` | `:720` |
| E116 | Own sequence numbers exhausted | `SEQ_EXHAUSTED` | `:624` |
| E117 | Recovery record over caps | `RECOVERY_TOO_LARGE` | `:856` |
| E118 | Root or sub-folder is a link / blocked by a file / write failed | `FOLDER_IS_LINK` / `FOLDER_BLOCKED_BY_FILE` / `FOLDER_WRITE_FAILED` | `FolderRelay/FolderFiles.cs:187-192`, `:219` |

Read-side counters are informational and never thrown: `NAME_REJECTED`, `LINK_IGNORED`, `NOT_A_FILE`, `OUTSIDE_ROOT`,
`FILE_TOO_LARGE`, `ROSTER_FILE_UNREADABLE`, `ROSTER_NAME_HASH_MISMATCH`, `ROSTER_ENTRY_INVALID`, `ROSTER_ENTRY_ORPHAN`,
`SCAN_CAP_*`, `ITEM_NOT_READY`, `ITEM_CORRUPT`, `ITEM_EXPIRED_SKIPPED`, `REVOKED_DEVICE_FILE_IGNORED`,
`UNKNOWN_DEVICE_DIR`, `DEVICE_SEQ_RESET`, `JOIN_FILE_UNREADABLE`, `JOIN_FILE_INVALID`, `JOIN_EXPIRED`,
`PENDING_OVER_CAP`, `WRAP_FILE_UNREADABLE`, `RECOVERY_FILE_UNREADABLE`, `OWN_TEMP_CLEANED`, `PRUNED_EXPIRED`,
`DELETE_REQUEST_HONOURED`, `TRIMMED_OLDEST` (`FolderRelay/FolderRelayTransport.cs`, `Count(...)` / `Bump(...)` calls).

---

## 16. Receiver processing order (one sync round)

Normative order (`AccountSyncEngine.cs:754-862`, `:401-427`, `:706-726`):

1. **Refresh the roster:** fetch and verify the full chain. Apply pin / rollback / fork checks (§7.3). On tampering,
   stop.
2. **Apply wraps** (§9.2).
3. **Page through items.** For each item:
   1. skip it if already processed;
   2. ParseHeader;
   3. check the header itemId against the relay record id;
   4. look up the sender (uppercase id) in the roster;
   5. **verify the envelope signature**;
   6. check revoked / kept;
   7. own items: mark processed;
   8. check the epoch: ahead → retry; unknown → retry;
   9. Open;
   10. check `knownEpoch` ≤ envelope epoch;
   11. if `rosterSeq` > 0: compare with our hash at that seq. A mismatch is a fork. Remember views we do not have yet;
   12. if `target` is another device, mark processed and stop here;
   13. apply the clip or tombstone. The content hash is checked before any merge.
4. If any peer view is ahead, or any item needs a retry:
   1. refresh the roster once;
   2. a peer view still missing → `ROSTER_WITHHELD`; a different hash → `ROSTER_FORK`;
   3. a trusted, validly signed item with an epoch still ahead → `ROSTER_WITHHELD`;
   4. otherwise apply wraps again and retry each item once (`RETRY_FAILED` on failure).

`rotation.json` `engine[]` and `negative.json` `engineCases[]` run this order against a real engine and record the
outcome.

---

## 17. Deviations from the design documents (code wins)

| Topic | Design text | Code (normative) |
|-------|-------------|------------------|
| Item plaintext | `SYNC_ARCHITECTURE.md` §5.4: the envelope carries a `SyncClip` | an `ItemBody` wrapper (§6.2) carrying the clip plus routing / roster-view fields (`ItemEnvelope.cs:22-45`) |
| Padding | raw DEFLATE + zero padding | a **u32 BE length prefix** precedes the DEFLATE stream (`ItemEnvelope.cs:8`, `:11-12`) |
| Recovery record | a single AES-GCM envelope (§5.2) | box + separate HPKE wraps to rkEnc, so rotation works without RK (`Roster.cs:395-397`) |
| Revocation | "relay drops the revoked device's session" | not possible on the folder relay: revocation rests on the roster + rotation only (`FolderRelay/FolderRelayTransport.cs:11-12`) |
| Join TTL | from `createdAt` | the folder relay measures from first sight, so clocks may be skewed (`AccountSyncEngine.cs:505-508`) |
| Dedupe tags | stored by the relay | the folder relay keeps them in memory only (`FolderRelay/FolderRelayTransport.cs:7`) |
| Group names | sealed with metaKey (`group-name`) | sent inside the encrypted item body (`"group"`, §6.2). The `group-name` label is unused |

---

## 18. Conformance

An implementation conforms to protocol v1 when:

1. it produces byte-identical results for every `regenerate-exact` vector and verifies / opens every `verify-only`
   vector in `docs/sync-vectors/` (pass criteria in the README there);
2. it rejects every negative vector with the recorded code, and is never more lenient than C#;
3. objects it produces are accepted by the C# implementation. Check this in both directions with a cross-platform test:
   generate in Swift / Kotlin, then verify with `AccountSyncVectorTests` or a small C# harness;
4. it follows the MUST rules of §§2–16, including the processing order in §16 and the hooks in §13.

The vector generator is deterministic. Signatures use a test-only RFC 6979 signer, and HPKE ephemeral keys (`skE`),
item keys and AES-GCM nonces are derived from fixed labels and recorded in the files. Regenerating on the same .NET
runtime reproduces the committed files byte for byte (checked twice from clean checkouts, CF-X1b). The committed files
in `docs/sync-vectors/` remain the contract: Swift and Kotlin implementations read them and do not regenerate them.
Production code still uses random keys and nonces and the platform ECDSA, so an independent implementation is
verify-only for (a) signatures made by its own signer (any valid signature MUST be accepted; an RFC 6979 signer
reproduces the recorded ones), (b) DEFLATE bytes made by its own compressor, and (c) the .NET PKCS#8 encoding inside the
recovery box plaintext. Everything else in the files is `regenerate-exact` from the recorded inputs.

Open defects and ambiguities found while writing this spec are tracked outside the repository in the CF-X1 evidence
folder (`OPEN_ISSUES.md`, X1-01 … X1-NN). Each has a file:line reference and a proposed fix for a later card.
