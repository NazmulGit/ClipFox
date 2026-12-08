## iOS (iPhone) - ClipFox for iPhone

Status: **builds and unit-tests on simulator in CI; unsigned archive; not tested on a physical iPhone; not signed;
not TestFlight/App Store.** No signing team or provisioning profile is configured; the CI device build is one
unsigned `xcodebuild archive` and cannot be exported or installed as is.
Account sync is **OFF** and not part of this version.

This fragment is the iOS lane's deliverable (CF-IOS1). It is merged verbatim into `docs/kb/platform-limits.md`
by release integration.

### What iOS allows, and what ClipFox does

| Topic | What iOS does | What ClipFox does |
|---|---|---|
| Reading the clipboard | Since iOS 16, when an app reads pasteboard content that another app wrote, the system asks the user for permission, unless the read comes from a user tap on the system Paste control ([UIPasteControl](https://developer.apple.com/documentation/uikit/uipastecontrol), SwiftUI [PasteButton](https://developer.apple.com/documentation/swiftui/pastebutton)) or a standard paste action. See [UIPasteboard](https://developer.apple.com/documentation/uikit/uipasteboard) and Apple's WWDC22 session [What's new in UIKit](https://developer.apple.com/videos/play/wwdc2022/10068/). | ClipFox reads clipboard content **only** through the system Paste control: the user taps Paste and iOS hands ClipFox the item providers. There is no read at launch, no read when the app comes to the foreground, no polling and no timer. The app's pasteboard dependency is write-only (`PasteboardWriting`). |
| Background clipboard capture | iOS gives apps no way to observe or read the clipboard in the background. Background execution is limited to the modes declared in [UIBackgroundModes](https://developer.apple.com/documentation/bundleresources/information-property-list/uibackgroundmodes) and to short tasks ([Extending your app's background execution time](https://developer.apple.com/documentation/uikit/extending-your-app-s-background-execution-time)); none of them is for clipboard monitoring. | ClipFox declares **no** background modes (CI fails the build if `UIBackgroundModes` appears). It cannot build a history of everything you copy, the way the Windows and macOS apps do. Clips enter only when you tap Paste or share to ClipFox. |
| Share sheet | A Share extension runs only when the user picks it in the Share sheet; it receives the shared items as `NSItemProvider` attachments ([App Extension Programming Guide: Share](https://developer.apple.com/library/archive/documentation/General/Conceptual/ExtensibilityPG/Share.html)). | The ClipFox Share extension accepts text, one web URL, up to 10 images and up to 10 files, caps each item at 20 MB, seals each one, and drops it into an inbox inside the app group container. The app imports the inbox the next time it is opened. |
| Sharing data between app and extension | An app and its extensions share files only through an [App Group](https://developer.apple.com/documentation/bundleresources/entitlements/com.apple.security.application-groups) container ([Sharing data with your containing app](https://developer.apple.com/library/archive/documentation/General/Conceptual/ExtensibilityPG/ExtensionScenarios.html)) and keychain items through a shared access group ([Sharing access to keychain items among a collection of apps](https://developer.apple.com/documentation/security/sharing-access-to-keychain-items-among-a-collection-of-apps)). | App group `group.com.clipfox.ios` holds the history and the share inbox; the same identifier is the keychain access group for the encryption key. Without a signed build these entitlements do not exist: the app then stores history in its own container and the Share extension reports that shared storage is unavailable. |
| Copying out | Apps may write to the pasteboard at any time. [`setItems(_:options:)`](https://developer.apple.com/documentation/uikit/uipasteboard/setitems(_:options:)) accepts [`expirationDate`](https://developer.apple.com/documentation/uikit/uipasteboard/optionskey/expirationdate) (the system removes the item after that time) and [`localOnly`](https://developer.apple.com/documentation/uikit/uipasteboard/optionskey/localonly) (the item is not offered to other devices through Universal Clipboard / [Handoff](https://support.apple.com/en-us/102430)). | Copy writes the clip with the user's options: clear after Never / 1 min / 5 min / 1 h / 1 day, and "This iPhone only" (default ON). Each Copy can also override them. |
| Storage at rest | [Data Protection](https://developer.apple.com/documentation/uikit/encrypting-your-app-s-files) encrypts files with a key tied to the passcode; [`com.apple.developer.default-data-protection`](https://developer.apple.com/documentation/bundleresources/entitlements/com.apple.developer.default-data-protection) sets the default class. Keychain items marked [`kSecAttrAccessibleWhenUnlockedThisDeviceOnly`](https://developer.apple.com/documentation/security/ksecattraccessiblewhenunlockedthisdeviceonly) are readable only while the device is unlocked and never leave the device. | History index, image/file blobs and share envelopes are sealed with AES-256-GCM ([CryptoKit AES.GCM](https://developer.apple.com/documentation/cryptokit/aes/gcm)) and written with `.completeFileProtection`. The 256-bit key is created on first use and kept in the Keychain as WhenUnlockedThisDeviceOnly, not synchronizable. Both entitlements and the Keychain behaviour need a signed build on a real device to take effect; the simulator does not enforce Data Protection. |
| Privacy manifest | Apps and SDKs declare tracking, collected data and use of [required-reason APIs](https://developer.apple.com/documentation/bundleresources/describing-use-of-required-reason-api) in a [privacy manifest](https://developer.apple.com/documentation/bundleresources/privacy-manifest-files). | App, Share extension and framework each ship `PrivacyInfo.xcprivacy`: no tracking, no tracking domains, no collected data types (nothing leaves the device). UserDefaults is declared with CA92.1 (own settings) and 1C8F.1 (app group shared with the Share extension). No other required-reason API is used (file sizes are checked by bounded reads, not by file metadata). |
| Keyboards, private APIs, tricks | A custom keyboard is a separate extension type with its own rules ([Creating a custom keyboard](https://developer.apple.com/documentation/uikit/creating-a-custom-keyboard)); apps must use public APIs only ([App Review Guidelines 2.5.1](https://developer.apple.com/app-store/review/guidelines/#software-requirements)) and keyboards must not collect user activity ([4.4.1](https://developer.apple.com/app-store/review/guidelines/#keyboards)). | ClipFox has **no** keyboard extension, no private API, no accessibility or MDM workaround, no background audio/location/VoIP trick, no analytics and no network code. |

### Plain limits for users and release notes

- ClipFox for iPhone does **not** record what you copy automatically. Tap **Paste** in ClipFox, or use **Share > ClipFox** in another app.
- Shared items appear when you next open ClipFox.
- Sync is **OFF**. There is no account and nothing is uploaded. iPhone sync is not available in this version.
- Test level: unit tests on an iPhone simulator in GitHub Actions. **Not tested on a physical iPhone.** The Keychain
  round-trip test is skipped when the unsigned test bundle has no Keychain access (it was skipped in CI), so the
  real Keychain path is not tested.
- Device build: CI makes ONE unsigned `xcodebuild archive` (Release, `generic/platform=iOS`,
  `CODE_SIGNING_ALLOWED=NO`). CI checks the archive's `Info.plist` (`ApplicationProperties.ApplicationPath`,
  `CFBundleIdentifier` `com.clipfox.ios`, `ArchiveVersion`), that it holds `ClipFox.app` with
  `PlugIns/ClipFoxShare.appex` and `Frameworks/ClipFoxMobileCore.framework` (and no other framework), and that
  there is no `_CodeSignature`, no provisioning profile and no `UIBackgroundModes`. The artifact
  `ClipFox-iOS-unsigned` holds the archive zip, the app zip taken from that archive, LICENSE, NOTICE.md, a
  manifest with size and SHA-256 of every file and zip entry, checksum files, and `LABEL.txt` with the
  candidate PR head commit and the CI merge commit.
- An unsigned archive **cannot be exported** to an `.ipa` (no `-exportArchive` is run) and **cannot be installed**
  on an iPhone. Signing, provisioning, entitlements (app group, Keychain sharing, Data Protection class) and
  device behaviour are therefore not verified.
- Licence: GPL-3.0-or-later. The repository-root LICENSE is bundled unchanged in the app (CI compares its SHA-256
  with the root file) and shown in Settings > About > License, together with `ios/NOTICE.md`. Third-party
  components bundled: none.
- Not provided by this lane: App Store / TestFlight distribution, signing, notarisation of any kind (needs an Apple
  Developer account, which is an owner decision and spend). Whether the GPL-3.0 terms suit App Store / TestFlight
  terms was **not assessed** (out of scope, owner decision).
