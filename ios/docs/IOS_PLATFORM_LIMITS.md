## iOS (iPhone) - ClipFox for iPhone

Status: **builds and unit-tests on simulator in CI; unsigned archive; not tested on a physical iPhone; not signed;
not TestFlight/App Store.** No signing team or provisioning profile is configured; the CI device build is one
unsigned `xcodebuild archive` and cannot be exported or installed as is.
Account sync is an **opt-in preview, OFF by default** (CF-IOS2). Its test level is exactly:
**simulator + CI only, not tested on a physical iPhone.**

This fragment is the iOS lane's deliverable (CF-IOS1, account sync section CF-IOS2). It is merged verbatim into `docs/kb/platform-limits.md`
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
| Privacy manifest | Apps and SDKs declare tracking, collected data and use of [required-reason APIs](https://developer.apple.com/documentation/bundleresources/describing-use-of-required-reason-api) in a [privacy manifest](https://developer.apple.com/documentation/bundleresources/privacy-manifest-files). | App, Share extension and framework each ship `PrivacyInfo.xcprivacy`: no tracking, no tracking domains, no collected data types (nothing leaves the device). UserDefaults is declared with CA92.1 (own settings) and 1C8F.1 (app group shared with the Share extension). File timestamp / metadata APIs (`stat`, `fstat`, `attributesOfItem`) are declared with 3B52.1: account sync reads the size and file type of files only inside the folder the user picked with the document picker. History and share-inbox files are still size-checked by bounded reads. |
| Background refresh | iOS may run a [BGAppRefreshTask](https://developer.apple.com/documentation/backgroundtasks/bgapprefreshtask) only when the system decides; [`earliestBeginDate`](https://developer.apple.com/documentation/backgroundtasks/bgtaskrequest/earliestbegindate) is a lower bound, not a schedule, and the system may not run the task at all (see [Using background tasks to update your app](https://developer.apple.com/documentation/uikit/using-background-tasks-to-update-your-app)). | ClipFox registers **no** background task and no background refresh (no `BGTaskScheduler`, no `UIBackgroundModes`, no `BGTaskSchedulerPermittedIdentifiers`). Account sync runs only while the app is in the foreground. Background refresh is best-effort on iOS and MUST NOT be relied on for sync, so ClipFox does not use it at all. |
| Folders chosen by the user | An app reaches a folder outside its container only after the user picks it in the document picker ([UIDocumentPickerViewController](https://developer.apple.com/documentation/uikit/uidocumentpickerviewcontroller), [Providing access to directories](https://developer.apple.com/documentation/uikit/providing-access-to-directories)). The returned URL is security-scoped: access is granted between [`startAccessingSecurityScopedResource()`](https://developer.apple.com/documentation/foundation/nsurl/startaccessingsecurityscopedresource()) and `stopAccessingSecurityScopedResource()`, and it can be kept across launches as [bookmark data](https://developer.apple.com/documentation/foundation/nsurl/bookmarkdata(options:includingresourcevaluesforkeys:relativeto:)). | Account sync stores only a bookmark of the folder the user picked (key `accountSyncFolderBookmark.v1`, not a path), starts access for one sync operation and stops it right after. No entitlement, permission prompt or network access is involved: the user's file provider (for example iCloud Drive) moves the encrypted files. |
| Keyboards, private APIs, tricks | A custom keyboard is a separate extension type with its own rules ([Creating a custom keyboard](https://developer.apple.com/documentation/uikit/creating-a-custom-keyboard)); apps must use public APIs only ([App Review Guidelines 2.5.1](https://developer.apple.com/app-store/review/guidelines/#software-requirements)) and keyboards must not collect user activity ([4.4.1](https://developer.apple.com/app-store/review/guidelines/#keyboards)). | ClipFox has **no** keyboard extension, no private API, no accessibility or MDM workaround, no background audio/location/VoIP trick, no analytics and no network code. |

### Plain limits for users and release notes

- ClipFox for iPhone does **not** record what you copy automatically. Tap **Paste** in ClipFox, or use **Share > ClipFox** in another app.
- Shared items appear when you next open ClipFox.
- Account sync is **OFF by default** (see the next section). There is no ClipFox account or server and ClipFox
  uploads nothing itself.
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

### Account sync on iPhone (CF-IOS2) - exact limits

Test level: **simulator + CI only, not tested on a physical iPhone.** Every result comes from unit tests on an
iPhone simulator in GitHub Actions (two simulated devices sharing one temporary folder, keys in memory, synthetic
clips). The real Keychain path, a real iCloud Drive / file-provider folder, the document picker UI and two real
iPhones were **not** exercised.

- **Exact limitation: iOS provides no background clipboard capture.** ClipFox cannot see what you copy unless you
  tap Paste in ClipFox or share to ClipFox. Account sync therefore shares only clips that are already saved in
  ClipFox; it never reads the clipboard.
- **Foreground only.** A sync round runs only while ClipFox is open in the foreground: when the app becomes active
  and when you tap **Sync now**. When the app leaves the foreground the sync gate closes and no operation touches the
  folder. Nothing is sent or received while ClipFox is closed or in the background.
- **No background refresh.** iOS background refresh is best-effort (the system decides if and when it runs) and
  MUST NOT be relied on; ClipFox does not register any background task or background mode for sync.
- **Default OFF and consent.** Turning the switch on shows the consent screen (the shared, versioned consent text plus
  the iPhone limits above). Declining keeps sync off and records nothing. Until consent is given nothing is created:
  no device id, no key, no folder bookmark, no file.
- **Transport = a folder you pick.** Chosen with the system document picker; kept as a security-scoped bookmark. The
  encrypted files live in `ClipFox Account Sync` inside it, in the same on-disk format as Windows and macOS. There is
  no ClipFox server, no sign-in service and no network code in ClipFox. Whether and when the file provider uploads or
  downloads the files is up to the provider; a file it has not downloaded yet is simply not seen in that round.
- **Trust.** First device (recovery key shown once, two groups typed back), join from another device (approved on a
  trusted device by typing the safety code shown on the iPhone; a wrong code changes nothing), or join with the
  recovery key. Devices can be removed (revoke + key rotation), join requests denied, keys rotated, and **Leave**
  deletes this iPhone's keys and turns sync off.
- **What is shared.** Manual by default: open a clip and tap **Send to my devices**. Optional automatic mode offers,
  on each foreground round, only clips saved after automatic mode was turned on, filtered by the selective options
  (text / links / images). Files are not shared from iPhone. Clips received from your devices are never sent again.
  Clips that look like card numbers, IBANs, private keys, API tokens or one-time codes are never shared automatically
  and need a second confirmation when shared by hand.
- **What is received.** Links, plain text and images (PNG, TIFF, JPEG, GIF, HEIC) are saved into the history with
  source "Your other device". Clips that carry only other formats (for example rich text without plain text, PDF)
  are not stored on iPhone. A delete-everywhere tombstone only stops a later copy of the same content from coming in;
  it does not delete a clip already saved on the iPhone.
- **Limits.** Retention 1 / 7 / 30 / 90 days, at most 100 / 500 / 2000 / 5000 clips, text 64 KB-4 MB and image
  1-16 MB per clip, 2-20 devices (default 10); values are clamped to the shared hard limits (90 days, 5000 clips,
  16 MB, 20 devices) when saved.
- **Keys.** Device keys and epoch keys are Keychain generic passwords (service `app.clipfox.account-sync`,
  `AfterFirstUnlockThisDeviceOnly`, not synchronizable). This path needs a signed build on a device and was not
  tested; the simulator tests use an in-memory key store.
- **Shared code.** The engine is the repository's own `Sources/ClipFoxCore/AccountSync` (CF-SM1), compiled for iOS
  into the static library `ClipFoxSyncCore` that is linked into `ClipFoxMobileCore.framework` (no copy, no network
  code, no third-party code).
