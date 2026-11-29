# Release process (macOS)

The Windows build has its own pipeline under `windows/` and `.github/`; this page covers the macOS app.

## Build a release locally
```bash
scripts/release.sh 2.0.0 6
```
This runs the test suite, builds a universal (arm64 + x86_64) release binary, assembles and signs `dist/ClipFox.app`,
then creates `dist/ClipFox-<version>-universal.dmg` (volume name "ClipFox <version>") plus a `.sha256` file.
`scripts/make_icon.sh` regenerates `Resources/AppIcon.icns` and `docs/assets/icon*.png` from `scripts/make_icon.swift`.

Set `SIGN_IDENTITY="Developer ID Application: …"` to sign with a real certificate instead of ad-hoc.
Notarization (`xcrun notarytool`) requires Xcode and an Apple Developer account. It is not part of the current pipeline.

## Publish
```bash
git tag -a v2.0.0 -m "ClipFox 2.0.0"
git push origin main --tags
gh release create v2.0.0 dist/ClipFox-2.0.0-universal.dmg dist/ClipFox-2.0.0-universal.dmg.sha256 \
  --repo NazmulGit/ClipFox --title "ClipFox 2.0.0" --notes-file docs/release-notes/2.0.0.md
```
(Add the Windows artifacts to the same release.) Releases up to 1.2.0 were published as DittoMac.

## Checklist
- [ ] `swift test` green
- [ ] `lipo -archs` shows `x86_64 arm64`
- [ ] `codesign --verify --deep --strict` passes; `codesign -dv` shows `flags=…(runtime)`
- [ ] `hdiutil verify` passes; DMG mounts and contains the app and an Applications link
- [ ] App launches from the mounted DMG, menu-bar icon appears, a copy shows up in the popup
- [ ] Upgrade test on a Mac with DittoMac 1.x data: history, settings, locked notes and themes appear in ClipFox;
      `~/Library/Application Support/DittoMac` is gone and `…/ClipFox` exists; a second launch changes nothing
- [ ] CHANGELOG and release notes updated

## Release log
| Version | Date | Notes |
|---|---|---|
| 1.0.0 | 2026-11-23 | First release, port of Ditto 3.25.113.0 |
| 1.0.1 | 2026-11-23 | Start with Mac by default |
| 1.2.0 | 2026-11-25 | Screenshots + Beautify + upload/share, locked sticky notes (vault), cloud-folder sync/backup, appearance |
| 1.1.1 | 2026-11-25 | Multi-clip drag-out as files + formats; login item self-heals |
| 1.1.0 | 2026-11-23 | Full-format capture (web archive, RTFD, images), Paste/Copy As, Save Clip As, default paste format |
| 2.0.0 | 2026-11-29 | Renamed ClipFox; DittoMac migration; free Catbox/Litterbox uploads; new icon; Windows version |
