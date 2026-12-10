// ClipFox for iPhone - iOS stand-in for the one ContentSafety.swift symbol the account-sync sources use (CF-IOS2).
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sources/ClipFoxCore/ContentSafety.swift is not compiled for iOS: its HTML sanitizer uses XMLNode, which exists
// only on macOS. The account-sync closure needs just `ImageProbe.maxDecodePixels` (a default argument in
// PasteboardPolicy.swift). The value must stay equal to ContentSafety.swift; the iOS static check compares them.

public enum ImageProbe {
    /// Same value as `ImageProbe.maxDecodePixels` in Sources/ClipFoxCore/ContentSafety.swift.
    public static let maxDecodePixels = 100_000_000
}
