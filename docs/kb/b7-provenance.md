# B7 provenance statement (clean-room record)

Written by card CF-D02B on 2026-12-09 from the repository's own history and files. It records what was used, what was
not, how that is evidenced, and what this record can and cannot prove. It is **not** an independent proof. An
independent comparison is still the QA lane's job (see "Limits" below).

## Policy

The policy is in `docs/kb/legacy-compat.md`. ClipFox may contain *nominative compatibility identifiers* only:

- **A**: ClipFox's own former name ("DittoMac") and the names it wrote, kept so pre-2.0.0 data upgrades in place.
- **B**: names of the other clipboard manager's (Ditto, GPL-3.0) public data and formats, needed to import its history
  or to skip its internal clipboard formats.

Anything else that spells the other product's name is removed. Copying its source code, SQL text, UI strings, icons or
other assets is forbidden.

## What was NOT copied (Windows history importer, D02 / D02B)

- No source code, comments or identifiers of the other product.
- No SQL text: every query in `windows/src/ClipFox.Core/Import/HistoryImport.cs` and `Import/SourceDatabase.cs` is a
  fixed SELECT (or PRAGMA) in ClipFox's own wording. It uses only the whitelisted table and column names listed below.
- No UI strings. The import texts are ClipFox's own (`Import/ImportPlan.cs`, `ImportOptions.cs`, `ImportSummary.cs`).
  The only label that names the other product is `LegacyNames.ImportFromLabel` (category B, nominative).
- No icons, images or other assets.

## What WAS used

1. **Public on-disk names** of the other product's history database:
   - file `Ditto.db` under `%APPDATA%\Ditto`, offered as a default only;
   - tables `Main` and `Data`;
   - columns `lID`, `lDate`, `mText`, `lShortCut`, `lDontAutoDelete`, `CRC`, `bIsGroup`, `lParentID`,
     `QuickPasteText`, `clipOrder`, `clipGroupOrder`, `globalShortCut`, `lastPasteDate`, `stickyClipOrder`,
     `stickyClipGroupOrder`, `MoveToGroupShortCut`, `GlobalMoveToGroupShortCut`, `strClipBoardFormat` and `ooData`;
   - the fact that `ooData` holds the raw bytes of the clipboard format named in `strClipBoardFormat`;
   - the older `DittoDB.mdb` Access file, which is detected only to show a refusal message.
2. **Windows clipboard format names and blob layouts as Microsoft documents them**: standard formats (`CF_*`),
   BITMAPINFOHEADER / BITMAPV5HEADER, DROPFILES, and Synthesized Clipboard Formats. They are parsed by ClipFox's own
   `DibCodec`, `DropFiles` and `FileUrls`.
3. **SQLite documentation**: the file header, WAL read-only behaviour, and the `mode=ro` / `immutable` URI parameters.

The sources and the licence check are listed in the CF-D02 evidence (`CF-D02/D02_SPEC.md`, section (a)).

## Clean-room trail of the importer

| Commit | Date | Author | Subject |
|---|---|---|---|
| `20372da` | 2026-12-08 | Nazmul Hasan | Fix CS8600 in FileUrls.ToPath: nullable unescaped host, behaviour unchanged |
| `c79dead` | 2026-12-08 | Nazmul Hasan | History import: read-only open without side files, schema checks, caps, summary, cancel |
| `5a4db04` | 2026-12-08 | Nazmul Hasan | History import: images stored as CF_DIB / CF_DIBV5 become PNG |
| `9dd55e8` | 2026-12-08 | Nazmul Hasan | History import: CF_HDROP file lists become file URLs (path list only) |
| `c0707e5` | 2026-12-08 | Nazmul Hasan | History import: opt-in custom formats, local-only, with the capture caps |
| `a0b38c2` | 2026-12-08 | Nazmul Hasan | History import: review fixes (bounded file lists, PNG size, huge TEXT, UNC URIs) |
| `6d66746` | 2026-12-08 | Nazmul Hasan | Docs: Ditto import mapping and safety (rich-formats D02), legacy-name policy B7, changelog |

The CF-D02B commits on top of `6d66746` are listed in the CF-D02B evidence (`t_2c137bcb/SUMMARY.md`).

- **Spec before code**: `CF-D02/D02_SPEC.md` in the evidence folder lists every fact used and marks every fact that
  could not be verified ("unverified -> skipped").
- **Tests in ClipFox's own wording**: all import tests use synthetic SQLite fixtures that ClipFox's own test kit builds
  (`windows/tests/ClipFox.Core.Tests/HistoryImportTestKit.cs`). No real database of the other product was opened.
- **SQL**: the statements are in `HistoryImport.cs` (phase 1 metadata SELECTs, phase 2 per-row SELECTs) and in
  `SourceDatabase.cs` (`sqlite_master` lookup, `PRAGMA table_info`, rowid probes). They are not quoted here: the files
  are the record.

## The macOS code base: origin and upstream references

The first commit of this repository is `5dc72b8` (2026-11-23, NazmulGit). Its message is "DittoMac 1.0.0: native
macOS port of Ditto 3.25.113.0". The macOS app was therefore built as a port that follows the other product's
behaviour. Several Swift comments from that commit still describe a rule as "upstream" behaviour. One of them names an
upstream function and source file. Both projects are GPL-3.0.

**Not established by this card:** whether any upstream source text was translated into Swift in that port. This card
did not compare the Swift code with the upstream code. The Windows edition (2.0.0, `5a9e679`) and its importer contain
no such references (checked by the test below).

Register of every upstream reference in tracked sources. `LegacyNamesAuditTests.UpstreamReferences_InSources_AreRegisteredInTheProvenanceStatement`
fails when a new one appears that is not listed here.

| Location | Introduced in | What it says |
|---|---|---|
| `Sources/ClipFox/Services/ClipboardMonitor.swift:125` | `5dc72b8` | short wait after a copy, as upstream |
| `Sources/ClipFox/Services/ClipboardMonitor.swift:320` | `5dc72b8` | description rule, as upstream |
| `Sources/ClipFox/Services/ClipboardMonitor.swift:322` | `5dc72b8` | files win over text, as upstream CF_HDROP |
| `Sources/ClipFox/Services/PasteService.swift:293` | `5dc72b8` | text-only paste restore delay, as upstream |
| `Sources/ClipFox/UI/PreferencesData.swift:130` | `5dc72b8` | UI text: copy rules replace the upstream regex filters |
| `Sources/ClipFox/UI/QuickPasteKeyboard.swift:81` | `5dc72b8` | Backspace goes back to the parent group, as upstream |
| `Sources/ClipFox/UI/Theme.swift:47` | `5dc72b8` | theme keys of the upstream format |
| `Sources/ClipFox/UI/Theme.swift:65` | `5dc72b8` | row parity, upstream 1-based |
| `Sources/ClipFoxCore/CRC32.swift:23` | `5dc72b8` | CRC stored signed, like upstream |
| `Sources/ClipFoxCore/ClipStore.swift:190` | `5dc72b8` | auto-delete protection binds, as upstream |
| `Sources/ClipFoxCore/ClipStore.swift:887` | `5dc72b8` | "replace top sticky" semantics, as upstream |
| `Sources/ClipFoxCore/ClipStore.swift:944` | `5dc72b8` | names an upstream function and source file / line (cleanup of unused clips) |
| `Sources/ClipFoxCore/Models.swift:178` | `5dc72b8` | "pasted at least once" rule, as upstream |
| `Sources/ClipFoxCore/SearchQuery.swift:5` | `5dc72b8` | wildcard search semantics, as upstream |
| `Sources/ClipFoxCore/SearchQuery.swift:14` | `5dc72b8` | case-insensitive LIKE, as upstream |
| `Tests/ClipFoxCoreTests/ClipStoreTests.swift:339` | `5dc72b8` | test comment: like the upstream cleanup |

`Sources/**` and `Tests/**` belong to the macOS lane, so this card does not edit them. Whether to reword these comments
is that lane's decision.

## Asset inventory

Every tracked image, icon and binary file (`git ls-files`, filtered by extension). The origin column says only what git
history shows.

| File | Added in (commit, date, author) | Origin statement |
|---|---|---|
| `Resources/AppIcon.icns` | `5dc72b8` 2026-11-23 NazmulGit (port commit); changed in `5a9e679` (2.0.0 rebrand) | Committed by the repository owner. The origin of the artwork is **not established by this card**. A visual comparison with the other product's icon is open for QA |
| `docs/assets/icon.png` | `5dc72b8` 2026-11-23; changed in `5a9e679` | Same as above: origin not established by this card |
| `docs/assets/icon-1024.png`, `docs/assets/icon-256.png` | `5a9e679` 2026-11-29 NazmulGit (2.0.0 rebrand) | Added with the ClipFox rebrand. Artwork origin not established by this card |
| `windows/assets/ClipFox.ico` | `5a9e679` 2026-11-29 NazmulGit | Same as above |
| `docs/assets/screenshot-quickpaste.png` | `5dc72b8` 2026-11-23; changed in `859a74e` | Screenshot of ClipFox's own UI (its name says so). Origin not otherwise established by this card |
| `docs/assets/annotation-tools.png`, `docs/assets/beautify-presets.png` | `f315b96` 2026-11-25 NazmulGit (DittoMac 1.2.0) | Screenshots of ClipFox features. Origin not otherwise established by this card |
| `docs/assets/prefs-appearance.png`, `screenshot-quickpaste-dark.png`, `sticky-note.png`, `sticky-note-locked.png`, `ui-overview.png` | `859a74e` 2026-11-29 NazmulGit ("fresh screenshots") | Screenshots of ClipFox's UI. Origin not otherwise established by this card |
| `windows/tests/ClipFox.Core.Tests/Fixtures/mac-snapshot.dmsync`, `win-snapshot.dmsync` | `5a9e679` 2026-11-29 | ClipFox's own sync-format test fixtures |
| `windows/tests/ClipFox.Core.Tests/Fixtures/account-sync/cfit-v1-item.bin` | `591533e` 2026-12-07 Nazmul Hasan | ClipFox's own account-sync test vector |

## Automated checks you can rerun

All of these are in `windows/tests/ClipFox.Core.Tests/LegacyNamesAuditTests.cs`, part of the Core suite:

- `DittoLiterals_InProductSources_AreAllListedInLegacyCompat`: every string literal containing "ditto" in
  `windows/src` and `Sources` is listed in `legacy-compat.md`, and "ditto" appears outside literals only in comments.
- `DistinctiveUpstreamCodeNames_OccurNowhere`: a fixed list of the other code base's class / function names (search
  terms only; the list is in the test) occurs in no tracked text file.
- `UpstreamReferences_InSources_AreRegisteredInTheProvenanceStatement`: the register above is complete.
- `SwiftLegacyName_IsPresentExactly_TextPinNotAMacOsRun`: the 12 Swift literals. This is a text pin. The Swift tests
  themselves run only on the macOS CI job.
- `CoveringTests_NamedInLegacyCompat_Exist`: every covering test named in `legacy-compat.md` exists.

## Limits (what this record cannot prove)

- A grep or name search finds only the names it looks for. It cannot detect code that was renamed, restructured or
  translated into another language, reworded SQL, paraphrased UI text, or copied images.
- Git history shows who committed a file and when. It does not show where the content came from before it was
  committed.
- No version-pinned snapshot of the other product's source was compared with this tree by this card. Such an
  independent comparison is the QA lane's call. It should cover source, SQL, UI strings and assets, and also the macOS
  port noted above. This card does **not** claim independent proof.
