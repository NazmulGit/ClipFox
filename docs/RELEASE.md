# Release process

Mac and Windows builds are published together in one GitHub release. This page covers the macOS app; the Windows
build has its own pipeline under `windows/` (see [windows/README.md](../windows/README.md)) and `.github/`.

## Build a release locally (macOS)
```bash
scripts/release.sh 2.0.1 7
```
This runs the test suite (`scripts/test.sh`, swift-testing), builds a universal (arm64 + x86_64) release binary,
assembles and signs `dist/ClipFox.app` (`scripts/build_app.sh <version> <build>`), then creates
`dist/ClipFox-<version>-universal.dmg` (volume name "ClipFox <version>") plus a `.sha256` file (`scripts/make_dmg.sh`).
`scripts/make_icon.sh` regenerates `Resources/AppIcon.icns` and `docs/assets/icon*.png` from `scripts/make_icon.swift`.

Set `SIGN_IDENTITY="Developer ID Application: …"` to sign with a real certificate instead of ad-hoc.
Notarization (`xcrun notarytool`) requires Xcode and an Apple Developer account. It is not part of the current pipeline.

## Release artifacts
| Platform | Files |
|---|---|
| macOS | `ClipFox-<version>-universal.dmg`, `ClipFox-<version>-universal.dmg.sha256` |
| Windows | `ClipFox-<version>-win-x64-setup.exe`, `ClipFox-<version>-win-arm64-setup.exe`, `ClipFox-<version>-win-<arch>-portable.zip`, `SHA256SUMS-windows.txt` |

## Publish
```bash
git tag -a v2.0.1 -m "ClipFox 2.0.1"
git push origin main --tags
gh release create v2.0.1 dist/ClipFox-2.0.1-universal.dmg dist/ClipFox-2.0.1-universal.dmg.sha256 \
  --repo NazmulGit/ClipFox --title "ClipFox 2.0.1" --notes-file docs/release-notes/2.0.1.md
```
Then add the Windows artifacts (built by CI) to the same release.

## Checklist
- [ ] `scripts/test.sh` green (Mac) and `dotnet test windows/ClipFox.slnx` green (Windows)
- [ ] `lipo -archs` shows `x86_64 arm64`
- [ ] `codesign --verify --deep --strict` passes; `codesign -dv` shows `flags=…(runtime)`
- [ ] `hdiutil verify` passes; DMG mounts and contains the app and an Applications link
- [ ] App launches from the mounted DMG, menu-bar icon appears, a copy shows up in the popup
- [ ] Upgrade test 2.0.0 → 2.0.1 on a Mac with existing data:
  - [ ] the database in `~/Library/Application Support/ClipFox` is renamed to `ClipFox.db` (with `-wal`/`-shm`),
        history and groups are intact, and a second launch changes nothing
  - [ ] Keychain items are readable: sync passphrase, Friends passphrase and upload keys work without re-entering them;
        the items now exist under `io.github.clipfox` / `io.github.clipfox.vault`
  - [ ] locked notes unlock with the ClipFox password (and with Touch ID / Mac password for the system method)
  - [ ] the sync sub-folder in the cloud folder is renamed to `ClipFox Sync` and sync continues with the Windows app
  - [ ] Friends: two Macs on 2.0.1 share clips; a Mac on 2.0.0 is refused (all Macs need 2.0.1)
- [ ] Windows installer and portable zip start on x64 and ARM64; sync with the Mac app works both ways
- [ ] CHANGELOG and release notes updated

## Release log
| Version | Date | Notes |
|---|---|---|
| 2.0.0 | 2026-11-29 | First ClipFox release, Mac and Windows: clipboard history, screenshots, Beautify, free uploads, locked notes, cloud sync, Friends |
| 2.0.2 | 2026-11-29 | Windows: capture every copy (contention with other clipboard managers, all image formats) |
| 2.0.1 | 2026-11-29 | Brand cleanup: database renamed to `ClipFox.db`, Keychain items and vault labels upgraded, sync folder renamed, Friends protocol v3 |
