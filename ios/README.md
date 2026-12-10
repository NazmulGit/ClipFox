# ClipFox for iPhone

Status: **builds and unit-tests on simulator in CI; unsigned archive; not tested on a physical iPhone; not signed;
not TestFlight/App Store.**
License: GPL-3.0-or-later (same as ClipFox); see [NOTICE.md](NOTICE.md). The app bundles the repository-root
LICENSE and shows it in Settings > About > License. Bundle identifier: `com.clipfox.ios`. Minimum iOS: 17.0.

## What it does

- **Paste in, on your tap only.** The toolbar Paste button is the system Paste control (SwiftUI `PasteButton`,
  `UIPasteControl` underneath). ClipFox never reads the clipboard at launch, on foreground or in the background.
- **Share in.** The ClipFox Share extension accepts text, a web link, images and files from any app's Share sheet.
  Items are sealed into the app group inbox and imported the next time you open ClipFox.
- **Copy out** with options: clear from the clipboard after 1 min / 5 min / 1 h / 1 day, and "This iPhone only"
  (keeps the copy off Universal Clipboard; on by default).
- **History**: search, pin, delete, delete all, "keep at most" 100/250/500/1000 clips (pinned clips are never
  evicted), 20 MB per clip, 250 MB total.
- **Encrypted on the device**: AES-256-GCM with a key held in the Keychain (this device only, unlocked only),
  files written with complete Data Protection.
- **Account sync (preview, OFF by default).** Settings > Account sync: consent screen first, then a folder you
  pick with the system document picker (kept as a security-scoped bookmark), first-device setup with a recovery
  key, join by safety-code approval or recovery key, approve / deny / remove devices (key rotation), manual
  "Send to my devices" (default) or automatic sharing of new clips, selective text / links / images, size,
  count and retention limits, sensitive-clip confirmation, Leave. End-to-end encrypted with the shared
  ClipFoxCore AccountSync engine (CF-SM1). **Foreground only**: a round runs when you open ClipFox or tap
  Sync now; nothing runs in the background, and iOS provides no background clipboard capture.
  Test level: **simulator + CI only, not tested on a physical iPhone.**
- No ClipFox account or server, no network code, no analytics, no background modes.

Platform limits and the official Apple references: [docs/IOS_PLATFORM_LIMITS.md](docs/IOS_PLATFORM_LIMITS.md).

## Layout

| Path | What |
|---|---|
| `project.yml` | XcodeGen spec (the `.xcodeproj` is generated, not committed) |
| `ClipFoxMobileCore/` | Framework with all logic: models, caps, encryption, history store, share parsing, inbox, copy options, view model, account sync controller (`MobileAccountSync`, `MobileSyncViewModel`) |
| `ClipFoxSyncCore` (target in `project.yml`) | Static library compiled from the repository's own `../Sources/ClipFoxCore/AccountSync` and the files it needs (referenced, not copied); linked only into `ClipFoxMobileCore` |
| `ClipFoxMobileCoreTests/` | Unit tests (synthetic data, fake pasteboard; no real clipboard) |
| `ClipFoxMobile/` | SwiftUI app (`ClipFox.app`), Info.plist, entitlements, privacy manifest |
| `ClipFoxShare/` | Share extension (`ClipFoxShare.appex`) |
| `ci/pick_simulator.py` | CI helper that picks an available iPhone simulator |
| `ci/package_manifest.py` | CI helper: artifact MANIFEST.txt (size + SHA-256 of every file and zip entry), checksum files, app-from-archive check |
| `NOTICE.md` | Licence notice and verified dependency graph (bundled in the app) |

## Build

Needs a Mac with Xcode 15 or later and [XcodeGen](https://github.com/yonaskolb/XcodeGen) (MIT).

```sh
cd ios
xcodegen generate
xcodebuild test -project ClipFoxMobile.xcodeproj -scheme ClipFox \
  -destination 'platform=iOS Simulator,name=iPhone 15' CODE_SIGNING_ALLOWED=NO
```

CI (`.github/workflows/ios.yml`) runs the unit tests on an available iPhone simulator, then makes ONE **unsigned**
`xcodebuild archive` (Release, `generic/platform=iOS`, `CODE_SIGNING_ALLOWED=NO`), checks the archive and bundle
(archive Info.plist, IDs, iOS 17 minimum, app + Share extension + framework present, no other framework, no
signature or provisioning profile, no background modes, privacy manifests, bundled LICENSE == root LICENSE) and
uploads the artifact `ClipFox-iOS-unsigned`: the archive zip, the app zip taken from the archive, LICENSE,
NOTICE.md, MANIFEST.txt, SHA-256 files and LABEL.txt (candidate head commit + CI merge commit). There is no
`-exportArchive`. An unsigned archive cannot be exported or installed on an iPhone; running on a device needs a
signing team and an App ID with the `group.com.clipfox.ios` app group, which are not configured.
