# Legacy and compatibility names (policy B7)

ClipFox was called **DittoMac** up to 1.2.0 (a native macOS app modelled on Ditto, the Windows clipboard manager,
GPL-3.0). It was renamed in **2.0.0** (commit `5a9e679`, "ClipFox 2.0.0: rebrand, Windows edition, free uploads") and
the remaining legacy names were removed from everything ClipFox *writes* in **2.0.1** (commit `b413254`; CHANGELOG
2.0.1: "Brand cleanup: all legacy names removed; database renamed to `ClipFox.db`; Keychain items and vault labels
upgraded automatically"). `git log -S'DittoMac'` lists the history of the old name from `5dc72b8` (DittoMac 1.0.0) to
`b413254`.

## Policy

- **Forbidden:** any Ditto source code, SQL text, UI strings, icons or assets copied into ClipFox.
- **Allowed and required** (nominative identifiers needed for compatibility):
  - **A** – ClipFox's own former name ("DittoMac" and the names it wrote), kept so data created before the 2.0.0
    rename upgrades in place. Read once, never written again (doc comments of `Sources/ClipFoxCore/LegacyNames.swift`
    and `windows/src/ClipFox.Core/Legacy/LegacyNames.cs`).
  - **B** – names of another product's public data and formats, needed to interoperate with it: import its history
    (file location, table / column names, clipboard format names), label that action, skip its internal clipboard
    formats, and mark imported clips.
  - **C** – anything else: removed.
- Every identifier containing "Ditto" (any case, including "dittomac") is listed below with its category, reason and
  covering test. QA checks B7 by grep + this list, not by "zero hits".

## Audit command

```
grep -rIni "ditto" windows/src windows/tests Sources Tests scripts docs --exclude-dir=bin --exclude-dir=obj
```

Result recorded in the CF-D02 evidence (`LEGACY_COMPAT_AUDIT.md`), including the hit count. Hits in this file and in
the D02 section of `rich-formats.md` are documentation of the identifiers below (category B, documentation). No hit
outside these folders except `CHANGELOG.md` (release notes of the import).

## Identifiers

### Category A — ClipFox's own former names (upgrade in place)

| Identifier | Where | Why required | Covering test | What breaks if removed |
|---|---|---|---|---|
| `LegacyNames.SyncFolderName = "DittoMac Sync"` | `windows/src/ClipFox.Core/Legacy/LegacyNames.cs:14`, used by `Sync/SyncFolder.cs:13` | Cloud-sync sub-folder created before 2.0.1 is renamed once to `ClipFox Sync` | `SyncTests.LegacyNamedFolderIsRenamedOnce`; `HistoryImportLegacyNamesTests.CategoryA_FormerAppNames_AreUnchanged` | Sync from an older install starts from an empty folder; old snapshots are orphaned |
| `LegacyNames.VaultWrapAad = "DittoMac vault wrap v1"` | `LegacyNames.cs:18`, used by `Vault/VaultCrypto.cs:45` | Vault keys wrapped before the rename still unlock, then are re-wrapped | `VaultTests.KeyWrappedBeforeTheRenameOpensAndIsUpgraded`; `HistoryImportLegacyNamesTests.CategoryA_FormerAppNames_AreUnchanged` | Locked notes created before 2.0.1 can't be unlocked |
| `LegacyNames.VaultVerifierLabel = "DittoMac vault verifier v1"` | `LegacyNames.cs:19`, used by `VaultCrypto.cs:46` | Same, password verifier | same as above | Same |
| `LegacyNames.NoteSourceApp = "io.github.dittomac.note"` | `LegacyNames.cs:23`, used by `Store/ClipStore.cs:156` | Sticky notes written before the rename get the current marker when the database opens | `ClipStoreTests.NoteMarkersFromBeforeTheRenameAreUpgradedOnOpen`; `AccountSyncUpgradeTests.T_U1_OldDatabaseMigratesAdditively_OldReaderStillWorks_FolderSyncUnchanged`; `HistoryImportLegacyNamesTests` | Old sticky notes stop being notes |
| `LegacyNames.ImportOfferedSettingKey = "DittoImportOffered"` | `LegacyNames.cs:26`, used by `ClipFox.App/Services/UiSettings.cs:138` | `app-settings.json` key of older Windows builds: read once, then dropped | `HistoryImportLegacyNamesTests.CategoryA_FormerAppNames_AreUnchanged` (constant; the App-side read has no Core test) | The "import your history?" offer appears again once for users who had dismissed it |
| `LegacyNames.preferencesDomain = "io.github.dittomac.DittoMac"` | `Sources/ClipFoxCore/LegacyNames.swift:11`, used by `Sources/ClipFox/App/LegacyMigrator.swift:43,79` | Former bundle id / preferences domain, read once to carry settings over | `PreferenceMigrationTests.copiesOnlyUnsetKeysAndSkipsIdentityKeys` (migration logic; the domain string itself is used only in the App target) — macOS CI | Settings of a DittoMac install are not carried over |
| `LegacyNames.supportFolderName = "DittoMac"` | `LegacyNames.swift:13` | Former Application Support folder, moved once | `SupportFolderMigrationTests.movesTheWholeFolderKeepingPermissions` (via `makeLegacyFolder`) — macOS CI | History and settings of a DittoMac install are not found |
| `LegacyNames.databaseFileName = "Ditto.db"` | `LegacyNames.swift:15` | ClipFox for Mac's own database file name up to 2.0.0 (renamed to `ClipFox.db` with its `-wal`/`-shm`) | `DatabaseFileUpgradeTests.renamesTheLegacyDatabaseWithItsSidecars`, `renamedDatabaseKeepsItsClips` — macOS CI | Upgraded Macs start with an empty history |
| `LegacyNames.keychainService = "io.github.dittomac"` | `LegacyNames.swift:17` | Keychain items (sync / Friends passphrases, upload secrets) copied once to the new service | `KeychainUpgradeTests.legacyItemIsCopiedVerifiedAndKept` — macOS CI | Passphrases and upload secrets are lost on upgrade |
| `LegacyNames.vaultKeychainService = "io.github.dittomac.vault"` | `LegacyNames.swift:19`, used by `Sources/ClipFox/Services/VaultService.swift:33` | Vault key Keychain item copied once | Same upgrade code path as `keychainService` (`KeychainUpgradeTests`) — macOS CI | Vault key not found; locked notes unreadable |
| `LegacyNames.syncFolderName = "DittoMac Sync"` | `LegacyNames.swift:21` | Same as the Windows constant | `SyncFolderUpgradeTests.legacySyncFolderIsRenamedOnce` and the four tests after it — macOS CI | Same as Windows |
| `LegacyNames.vaultWrapLabel` / `vaultVerifierLabel` | `LegacyNames.swift:23,25` | Same as the Windows constants | `VaultUpgradeTests.legacyWrappedKeyStillUnlocksAndIsUpgraded` — macOS CI | Same as Windows |
| `LegacyNames.stickyNoteSourceApp = "io.github.dittomac.note"` | `LegacyNames.swift:27` | Same as the Windows constant | `legacyNoteRowsGetTheCurrentMarkerOnOpen`, `fixUpCountsChangedRows` — macOS CI | Same as Windows |
| `LegacyNames.themeFormatID = "dittomac-theme"` | `LegacyNames.swift:29` | Theme files saved before the rename are rewritten | `themeFilesUseTheClipFoxFormatOnly`, `savedLegacyThemeFilesAreRewritten` — macOS CI | Custom themes disappear |
| `LegacyNames.darkerThemeName = "DarkerDitto"` | `LegacyNames.swift:31` | Stored selection of the built-in theme now called "Darker" | `storedThemeSelectionIsUpgraded` — macOS CI | The chosen dark theme resets |
| `LegacyNames.migrationFlagKey = "migratedFromDittoMac"` | `LegacyNames.swift:33` | 2.0.0 recorded the completed hand-over under this key | `handOverRecordedByAnEarlierVersionCountsAsDone`, `copiesOnlyUnsetKeysAndSkipsIdentityKeys` — macOS CI | The hand-over runs again after an upgrade from 2.0.0 |

Swift tests live in `Tests/ClipFoxCoreTests/LegacyUpgradeTests.swift` and run only on the macOS CI job (no Swift
toolchain on the Windows dev PC).

### Category B — another product's public data and format names (interoperability)

| Identifier | Where | Why required | Covering test | What breaks if removed |
|---|---|---|---|---|
| `LegacyNames.ImportFromLabel = "Import from Ditto…"` | `LegacyNames.cs:31`, used by `ClipFox.App/UI/SettingsWindow.cs:233`, `App.xaml.cs:158` | Names the product whose history is imported (nominative use) | `HistoryImportLegacyNamesTests.CategoryB_ImportNames_AreUnchanged` | Users can't tell which history the button imports |
| `LegacyNames.ImportDatabaseDefaultPath` = `%APPDATA%\Ditto\Ditto.db` | `LegacyNames.cs:34-35`, used by `ClipFox.App/Infrastructure/Paths.cs:27`, `HistoryImport.DefaultPath` | Default location of that product's history database (offered in the file dialog / welcome offer; computed, never scanned by the importer) | `HistoryImportTests.RejectsViewsAndMissingFiles`; `HistoryImportLegacyNamesTests.CategoryB_ImportNames_AreUnchanged` | The default import location is not offered |
| `WinFormats.Exclusion`: names starting with `"Ditto"` | `windows/src/ClipFox.Core/Clipboard/WinFormats.cs:85` | That product's internal clipboard formats are private state: never kept by "Keep all formats", never imported, never written back | `ParityCustomFormatTests.F16_HardExclusions_AreNeverKept("Ditto Something")`, `ParityCustomFormatTests.P01_ForgedStoredTypeForAMarker_IsNeverWritten`; `HistoryImportLegacyNamesTests.CategoryB_OtherManagersInternalFormats_AreExcluded`; `HistoryImportCustomFormatTests.ExcludedNames_AreNeverStored_EvenWhenOn` | Its private formats would be captured, imported and pasted back into other apps |
| `HistoryImport.ImportedSourceApp = "Ditto (imported)"` | `windows/src/ClipFox.Core/Import/HistoryImport.cs:19` | Provenance of imported clips; undo = delete clips with this source app | `HistoryImportHardeningTests.ImportedClips_CarryTheMarker_AndTheOriginalDates`; `HistoryImportLegacyNamesTests.CategoryB_ImportNames_AreUnchanged` | Imported clips can't be told apart or removed as a set |
| Table / column names `Main`, `Data`, `lID`, `lParentID`, `strClipBoardFormat`, `ooData`, `mText`, `bIsGroup`, … (contain no "Ditto") | `Import/HistoryImport.cs`, `Import/SourceDatabase.cs` | The importer's fixed SELECTs (ClipFox's own SQL wording) | `HistoryImportTests.*`, `HistoryImportHardeningTests.*` | Import impossible |
| Test data: forbidden-root guard (`%APPDATA%\Ditto`) and synthetic `Ditto…` format names | `windows/tests/ClipFox.Core.Tests/HistoryImportTestKit.cs`, `HistoryImportHardeningTests.cs`, `HistoryImportCustomFormatTests.cs`, `ParityCustomFormatTests.cs` | Prove that no test reaches the real data folder and that the exclusion works | the tests themselves | The privacy guard and the exclusion are no longer tested |

### Category C — removed

None found by the audit of 2026-12-08 (CF-D02).

## Not copied

ClipFox contains no Ditto source code: the importer is ClipFox's own code over the documented table / column / format
names; DIB and DROPFILES layouts come from Microsoft's documentation. Both projects are GPL-3.0. The CF-D02 evidence
records a grep of the repository for distinctive Ditto function names (used only as search terms) with no hits.
