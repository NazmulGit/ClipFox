# ClipFox account sync: cross-platform test vectors

**TEST ONLY - never real keys.** Every key, id, clip and secret in these files is synthetic and published on purpose.
Never copy a value from here into an app build, a keychain, or a user's account.
Every file in `docs/sync-vectors/` contains TEST-ONLY synthetic keys, generated from fixed public labels and published on
purpose. That is why the repository's secret scanner has a path allowlist for this folder (see `.gitleaks.toml`).

These files let the Swift (macOS / iOS, CryptoKit) and Kotlin (Android, JCA) implementations of account sync prove that they
are byte-compatible with the Windows (C#) implementation. The C# production classes in
`windows/src/ClipFox.Core/AccountSync/` generated them: the vectors are what the shipping code does, not what a design
document says. The normative protocol text is [`docs/kb/account-sync-protocol.md`](../kb/account-sync-protocol.md) (section
numbers below such as §4 refer to it).

| File | What it covers |
|------|----------------|
| `keys.json` | Fixture keys (DIK, DEK, recovery keys, SRK per epoch), HKDF (extract + expand, every label), epoch keys, dedupe tags, metadata sealing, recovery key text + parsing, device fingerprints, content hash, item-wrap AAD, one ECDSA signature in P1363 and DER |
| `wraps.json` | HPKE single-shot wraps with every intermediate (shared secret, key, base nonce, exporter secret), signed `KeyWrap` bodies, recovery box |
| `envelopes.json` | CFIT v1 item envelopes (clip, group + sensitive + target, tombstone, epoch 2, bucket boundary 1020 / 1021) with header fields, AAD, unwrapped item key, compressed and padded plaintext, inflated body JSON |
| `roster.json` | A six-entry signed roster chain (genesis, add, add via recovery key with co-signature, revoke with kept items, rotate, recovery-rotate) and the expected verified state after each entry |
| `join.json` | Signed join request, safety code (with accepted / rejected inputs), QR payload and acknowledgement, approval entry + key wrap |
| `rotation.json` | Revocation + key rotation end to end, including what the revoked device can and cannot open, and two runs of a real `AccountSyncEngine` |
| `relay-layout.json` | Folder relay on-disk layout, file names, container encoding, name validation, root resolution |
| `negative.json` | Inputs that MUST be rejected, each with the exact reason code, plus parser probes and engine drop/tamper outcomes |

## Encoding

Every file has the same top-level fields:

- `label`: always `"TEST ONLY - never real keys"`.
- `file`, `source`, `spec`, `description`: what the file is and where it came from.
- `encoding`: how to read the values (repeated in every file).
- `fixtures`: account id, timestamps, the synthetic devices (`A`, `B`, `C`, `D`) with `deviceId`, `platform`, `dik` and `dek`
  (each `{ikmText, scalar, publicKey}`), and the SRK per epoch.

Value rules:

- **Binary values are lowercase hex** with no separators (`"0478…"`). A field whose name ends in `Text` (`bodyText`,
  `infoText`, `aadText`, …) shows the same bytes as a UTF-8 string, for reading only. **The hex field is authoritative.**
- **Integers** are JSON numbers. All of them fit in 53 bits.
- **Ids** (device ids, item ids, account ids) are strings exactly as they appear on the wire. Device ids are uppercase
  RFC 4122 "D" format, for example `00000000-0000-4000-8000-00000000000A`.
- **Public keys** are 65-byte uncompressed SEC1 points (`04 || X || Y`). **Private keys** are 32-byte big-endian scalars.
- **Signatures** are IEEE P1363 `r || s`, 64 bytes. DER appears only where a field name says so (`signatureDer`).
- **JSON bodies** (`bodyText` / `body`) are the exact signed bytes. Never re-serialise them before verifying (§4.3).
- The files themselves are UTF-8 without BOM, LF line endings, 2-space indented, with keys in a fixed order. The C# test
  re-serialises each file and fails if one byte differs (CRLF from a Windows checkout is tolerated).

### Fixture keys

`scalar` is the private key and `publicKey` its point. They were chosen as RFC 9180 `DeriveKeyPair` of `ikmText`, which
only makes them reproducible. **Consumers import the scalar directly:**

- Swift: `P256.Signing.PrivateKey(rawRepresentation: scalar)` / `P256.KeyAgreement.PrivateKey(rawRepresentation: scalar)`.
- Kotlin: `ECPrivateKeySpec(BigInteger(1, scalar), p256Params)` with `KeyFactory.getInstance("EC")`. Get `p256Params` from
  `AlgorithmParameters.getInstance("EC").apply { init(ECGenParameterSpec("secp256r1")) }.getParameterSpec(ECParameterSpec::class.java)`.

Check `publicKey` after the import. That proves the curve and point encoding before any other test runs.

## Modes: regenerate-exact vs verify-only

Each case (or each file) has a `mode`:

- **`regenerate-exact`**: the output is deterministic. Compute it from the recorded inputs and compare **byte for byte**.
  Examples: HKDF, epoch keys, dedupe tags, recovery key text, KEK, fingerprints, safety code, QR ack, HPKE with the
  recorded ephemeral scalar `skE`, AES-GCM with a recorded nonce, roster and join **bodies** (canonical JSON, §4.3),
  container encodings, file names.
- **`verify-only`**: production code draws these values at random (ECDSA nonces, HPKE ephemeral keys, AES-GCM nonces,
  item keys), so your own implementation will produce different bytes, and that is correct. The generator itself is
  deterministic (see "Regenerating"): it signs with a test-only RFC 6979 signer and derives every ephemeral key, item key
  and nonce from a fixed label that the file records (`skE`, `derivation.labelText`, `nonceLabelText`). So:
  1. verify the signature with the recorded public key. Any valid signature MUST be accepted. If your test signer is
     RFC 6979 (deterministic k, SHA-256), it reproduces the recorded signature byte for byte;
  2. open or decrypt with the recorded keys;
  3. compare every derived intermediate the case lists (`ik`, `compressed`, `body`, `hash`, …); with the recorded
     derivation labels, `ik`, `wrapNonce`, `nonce`, the key-wrap `enc` / `ct` and the recovery-box nonce are
     regenerate-exact too;
  4. when your implementation produces its own output (a new signature, a new envelope), check that the **C# test** can
     verify and open it. Cross-check in both directions.

For envelopes, `compressed` is the raw DEFLATE stream that .NET wrote. A Swift or Kotlin sealer MAY produce different
compressed bytes. Its envelopes are still valid if a receiver inflates them to an `ItemBody` with the same meaning (§6.4).
Given the recorded `compressed` bytes, the padded plaintext, ciphertext and tag are regenerate-exact. The recovery-box
plaintext holds .NET's PKCS#8 encoding of the recovery keys: import them and compare the public keys rather than
re-encoding.

## Pass criteria

An implementation passes when:

1. Every `regenerate-exact` value matches byte for byte.
2. Every `verify-only` signature verifies, every recorded ciphertext opens to the recorded plaintext, and every recorded
   intermediate matches.
3. Every case in `negative.json` is rejected with the **same reason**. `reasonFormat` in the file explains the strings:
   - `"AccountSyncCryptoException:CODE"` / `"RosterException:CODE"`: the operation fails with `CODE` (§15). Your error type
     can differ; the code cannot.
   - `"OK"`: the operation succeeds. These are positive controls, or probes that document today's C# behaviour (see
     "Probes" below).
   - Engine cases give `drops` (a map of drop code to count), `tamper` (list of `ROSTER_TAMPER_<code>` events), `status`,
     `received` and `keysReceived`. Your engine must reach the same outcome from the same inputs.
4. Implementations MUST reject at least everything the C# code rejects. Do not accept more.

### Probes (documented C# behaviour that is not a requirement)

Some cases record what the C# reader does with unusual input. Their `description` starts with `PROBE` or they sit in
`parserProbes`. Examples: duplicate JSON keys (C# accepts, last value wins), a lowercase device id in a join request
(C# accepts), and the ECDSA `s → n − s` malleability case. These are recorded so a stricter reader knows where C# is
lenient. They are listed in the X1 open issues with a proposed fix. A Swift or Kotlin reader:

- SHOULD be **stricter** where §4.3 says "MUST NOT be produced": reject duplicate keys and non-canonical ids.
- MUST NOT be more lenient.

When the C# side is tightened, these vectors will be regenerated and the outcome changes from `OK` to a reason code.

## Suggested test layout

**Swift (XCTest + CryptoKit).** Load each file with `JSONSerialization` from the test bundle (add `docs/sync-vectors` as a
resource or read it relative to `#filePath`). Use one `XCTestCase` per file. Primitives:

- `P256.Signing.ECDSASignature(rawRepresentation:)` for P1363 signatures.
- `HKDF<SHA256>` (macOS 11 / iOS 14).
- `AES.GCM.SealedBox(nonce:ciphertext:tag:)`.
- `P256.KeyAgreement.PrivateKey.sharedSecretFromKeyAgreement(with:)` for the raw ECDH X coordinate.

The HPKE vectors work with the CryptoKit `HPKE` API (macOS 14 / iOS 17) **and** with a clean-room RFC 9180 implementation
built from the primitives above. Run both on macOS 14+ so the clean-room path is proven before it runs on macOS 13.

**Kotlin (JUnit 4/5 + JCA, no Tink, no Bouncy Castle needed).** Load the files from `src/test/resources` (copied by the
Gradle build, or read from the repository path). Use `org.json` or kotlinx.serialization in tests only. Primitives:

- `Signature.getInstance("SHA256withECDSA")` (DER: convert P1363 ↔ DER, see `keys.json` `signatures[1]`, whose `r` has a
  leading zero byte, and `signatures[0]`, whose `r` needs the DER `00` sign byte).
- `Cipher.getInstance("AES/GCM/NoPadding")` with `GCMParameterSpec(128, nonce)`.
- `KeyAgreement.getInstance("ECDH")`.
- `Mac.getInstance("HmacSHA256")`.
- HKDF and HPKE written from RFC 5869 / RFC 9180 (§12).

`java.util.zip.Inflater(true)` (raw DEFLATE) inflates the `compressed` field.

In both cases, assert every field the case lists, not just the final output. When a test fails, the first mismatching
intermediate shows the cause.

## Regenerating

The C# test `windows/tests/ClipFox.Core.Tests/AccountSyncVectorTests.cs` owns these files.

```sh
# verify only (default; never writes into the repository)
dotnet test windows/tests/ClipFox.Core.Tests/ClipFox.Core.Tests.csproj -c Release --filter "FullyQualifiedName~AccountSyncVectorTests"

# regenerate (only when the protocol or the C# implementation changes on purpose)
CLIPFOX_WRITE_VECTORS=1 dotnet test windows/tests/ClipFox.Core.Tests/ClipFox.Core.Tests.csproj -c Release --filter "FullyQualifiedName~AccountSyncVectorTests"
```

In write mode the test generates each file, re-parses it, verifies it with the production classes, and only then writes it.

**The generator is deterministic.** Signatures use a test-only RFC 6979 signer
(`windows/tests/ClipFox.Core.Tests/Rfc6979.cs`, checked against RFC 6979 Appendix A.2.5, and every signature is verified
with the platform `ECDsa.VerifyData` before it is written). HPKE ephemeral keys, item keys and AES-GCM nonces are derived
from fixed labels and recorded (`skE`, `derivation`, `nonceLabelText`). Regenerating on the same .NET runtime reproduces
the committed files byte for byte (checked twice from clean checkouts, CF-X1b). DEFLATE bytes come from .NET's
`DeflateStream` (`CompressionLevel.Optimal`): another .NET version could in principle compress differently, and other
compressors MAY produce different bytes. Engine cases record only outcomes (status, counters, events), never the engine's
own random keys. A regeneration therefore shows a diff only when the protocol, the C# code or the generator changes:
commit it only together with that change, and update the spec at the same time.

The committed files remain the contract: Swift and Kotlin implementations read them and do not regenerate them.
Production code still uses random keys and nonces and the platform ECDSA, and verifiers MUST accept any valid signature.
The test finds the repository root by walking up from the test binary to the folder that contains `docs/kb` and
`windows/src`. Its temp directories are created under `D:/tmp/clipfox-x1-tests/<guid>` (override with
`CLIPFOX_X1_TEST_TMP`) and removed afterwards.
