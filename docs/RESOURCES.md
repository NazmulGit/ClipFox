# Resources

## Apple platform
- NSPasteboard: https://developer.apple.com/documentation/appkit/nspasteboard
- Transient/concealed pasteboard markers: http://nspasteboard.org
- Carbon hotkeys `RegisterEventHotKey` (HIToolbox `Events.h` / `CarbonEvents.h`)
- CGEvent keyboard events: https://developer.apple.com/documentation/coregraphics/cgevent
- Accessibility trust: `AXIsProcessTrustedWithOptions`
- SMAppService (launch at login): https://developer.apple.com/documentation/servicemanagement/smappservice
- Network.framework: https://developer.apple.com/documentation/network
- CryptoKit: https://developer.apple.com/documentation/cryptokit
- Keychain services: https://developer.apple.com/documentation/security/keychain_services
- LocalAuthentication: https://developer.apple.com/documentation/localauthentication
- ScreenCaptureKit / CoreGraphics capture: https://developer.apple.com/documentation/screencapturekit
- CoreImage QR: `CIQRCodeGenerator`
- Hardened runtime: https://developer.apple.com/documentation/security/hardened_runtime

## Windows / .NET (ClipFox for Windows)
- .NET SDK: https://dotnet.microsoft.com/download
- WPF: https://learn.microsoft.com/dotnet/desktop/wpf/
- Clipboard formats (`CF_UNICODETEXT`, `CF_TEXT`, HTML Format): https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats
- Inno Setup 6 (installers): https://jrsoftware.org/isinfo.php

## Tooling
- SwiftPM universal builds: `swift build -c release --arch arm64 --arch x86_64`
- swift-testing: https://github.com/swiftlang/swift-testing
- SQLite: https://www.sqlite.org/docs.html
- `hdiutil`, `iconutil`, `sips`, `codesign`, `lipo` (macOS built-ins)

## Knowledge base (this repo)
- `docs/ARCHITECTURE.md`: modules and API contract
- `docs/FEATURES.md`: feature reference
- `docs/PLAN.md`: decisions and roadmap
- `docs/RELEASE.md`: release process
- `docs/kb/data-model.md`, `docs/kb/macos-platform.md`, `docs/kb/themes.md`, `docs/kb/friends-protocol.md`,
  `docs/kb/vault.md`, `docs/kb/sync.md`, `docs/kb/security-review-2.0.md`, `docs/kb/security-review-v12.md`
- `windows/README.md`, `windows/docs/CORE_API.md`: ClipFox for Windows
