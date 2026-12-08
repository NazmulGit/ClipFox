# ClipFox for iPhone

Status: **builds and unit-tests on simulator in CI; not tested on a physical iPhone.**
License: GPL-3.0 (same as ClipFox). Bundle identifier: `com.clipfox.ios`. Minimum iOS: 17.0.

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
- **Sync is OFF.** No account, no network code, no analytics, no background modes.

Platform limits and the official Apple references: [docs/IOS_PLATFORM_LIMITS.md](docs/IOS_PLATFORM_LIMITS.md).

## Layout

| Path | What |
|---|---|
| `project.yml` | XcodeGen spec (the `.xcodeproj` is generated, not committed) |
| `ClipFoxMobileCore/` | Framework with all logic: models, caps, encryption, history store, share parsing, inbox, copy options, view model |
| `ClipFoxMobileCoreTests/` | Unit tests (synthetic data, fake pasteboard; no real clipboard) |
| `ClipFoxMobile/` | SwiftUI app (`ClipFox.app`), Info.plist, entitlements, privacy manifest |
| `ClipFoxShare/` | Share extension (`ClipFoxShare.appex`) |
| `ci/pick_simulator.py` | CI helper that picks an available iPhone simulator |

## Build

Needs a Mac with Xcode 15 or later and [XcodeGen](https://github.com/yonaskolb/XcodeGen) (MIT).

```sh
cd ios
xcodegen generate
xcodebuild test -project ClipFoxMobile.xcodeproj -scheme ClipFox \
  -destination 'platform=iOS Simulator,name=iPhone 15' CODE_SIGNING_ALLOWED=NO
```

CI (`.github/workflows/ios.yml`) runs the unit tests on an available iPhone simulator, builds an **unsigned**
Release app for `generic/platform=iOS`, checks the bundle (IDs, iOS 17 minimum, no background modes, privacy
manifests), zips it with a SHA-256 and uploads it as an artifact. An unsigned app cannot be installed on an
iPhone; running on a device needs a signing team and an App ID with the `group.com.clipfox.ios` app group,
which are not configured.
