ClipFox for iPhone - NOTICE

License: GPL-3.0-or-later.
ClipFox is free software: you can redistribute it and/or modify it under the terms of the GNU General
Public License as published by the Free Software Foundation, either version 3 of the License, or (at
your option) any later version. ClipFox is distributed in the hope that it will be useful, but WITHOUT
ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
The full licence text is the file LICENSE: the repository-root LICENSE, copied unchanged into the app
(ClipFox.app/LICENSE and ClipFox.app/Frameworks/ClipFoxMobileCore.framework/LICENSE) and shown in
Settings > About > License.

Source code: https://github.com/NazmulGit/ClipFox (the iPhone app is in the ios/ folder).

Third-party components bundled: none.

Dependency graph, checked on 2026-12-08 against ios/project.yml and every Swift import under ios/:
- ClipFox (application) depends on ClipFoxMobileCore (framework, embedded in ClipFox.app/Frameworks)
  and ClipFoxShare (Share extension, embedded in ClipFox.app/PlugIns).
- ClipFoxShare depends on ClipFoxMobileCore (linked, not embedded a second time).
- ClipFoxMobileCore depends only on Apple system frameworks that are part of iOS and are not
  bundled: Foundation, Combine, CryptoKit, Security, UIKit, UniformTypeIdentifiers. The app also uses
  SwiftUI.
- ClipFoxMobileCoreTests (unit tests, not shipped) depends on ClipFoxMobileCore and XCTest.
- ios/project.yml declares no Swift packages, and there is no Package.swift, Package.resolved, Podfile,
  Cartfile, static library or binary framework under ios/. The repository-root Package.swift
  builds the macOS app only, is not part of the iPhone project, and declares no package dependencies.
- Build tools, not shipped in the app: Xcode and XcodeGen (MIT).
CI checks that ClipFox.app/Frameworks contains only ClipFoxMobileCore.framework.

Not assessed: App Store and TestFlight distribution, and whether the GPL-3.0 terms suit the store terms,
were NOT assessed. That is out of scope and is an owner decision.

Build status: builds and unit-tests on simulator in CI; unsigned archive; not tested on a physical
iPhone; not signed; not TestFlight/App Store.
