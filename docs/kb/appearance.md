# Appearance and customization

Preferences › Appearance (`UI/PreferencesAppearance.swift`). Every change posts `.settingsChanged`; the popup
(`QuickPasteController.applySettings` + reload), the status item and `AppDelegate` (`AppearanceManager.apply`)
apply it immediately — no restart.

## Files
| File | Role |
|---|---|
| `Sources/ClipFoxCore/Appearance.swift` | Pure logic: `HexColor` helpers, `AppearanceMode`, `AccentPalette`, `RowDensity` metrics, `FirstTenStyle`, `PopupMaterial`, `RelativeTime`, `NoteColor`, `MenuBarIcon`, `ThemeFile`, `LockPlan` |
| `Sources/ClipFoxCore/Settings+Appearance.swift` | Keys (`Settings.appearanceKeys`), note state, `resetAppearance()` |
| `Sources/ClipFox/UI/AppearanceManager.swift` | `NSApp.appearance`, `ClipRowStyle`, `CustomThemes`, `AppIconCache` |
| `Sources/ClipFox/UI/Theme.swift` | `AppTheme.current`: built-in → custom → System; accent overrides the selection colour |
| `Sources/ClipFox/UI/ClipTableView.swift` | Row drawing (density, rounded inset selection, dividers, badges, timestamps, icons, lock / note states) |
| `Tests/ClipFoxCoreTests/AppearanceTests.swift` | 13 tests |

## Settings (UserDefaults keys)
`appearanceMode` (system/light/dark) · `accentColorHex` ("" = theme) · `rowDensity` (compact/comfortable/spacious,
default comfortable) · `rowCornerRadius` (0–14, default 7; 0 = classic edge-to-edge selection) ·
`showRelativeTimestamps` (on) · `showSourceAppIcon` (off) · `showFormatBadges` (on) · `showRowDividers` (on; with the
System theme rows then use one flat colour instead of alternating) · `popupMaterial` (opaque/translucent) ·
`firstTenStyle` (plain/badge/keycap, default badge) · `menuBarIconSymbol` (validated against `MenuBarIcon.symbols`) ·
`menuBarDimWhenDisconnected` (on) · `menuBarShowRecentCount` (off; badge = `copyCountTotal − menuBarCountBaseline`,
baseline reset when Quick Paste opens) · `restoreDesktopNotes` (on). Theme, font and popup size use the keys
`themeName`, `fontName`, `fontSize`, `popupWidth` and `popupHeight`; their controls are on the Appearance tab.

## Row metrics
`RowDensity.metrics`: vertical padding 2/5/9, horizontal padding 6/9/11, selection inset 3×1 / 5×1.5 / 6×2, accessory
gap 5/7/9, minimum height 20/26/34 pt. Row height = `lineHeight × lines + 2 × (vPad + insetY)`, rounded up.

## Custom themes
- JSON: `{"format":"clipfox-theme","version":1,"name":"…","colors":{"MainWindowBG":"#RRGGBB",…}}`. Only the
  `clipfox-theme` format id is accepted. Saved custom themes written by earlier versions are rewritten in this format at
  launch, and a stored selection of the dark built-in theme's previous name is upgraded to **Darker**.
- `ThemeFile.parse`: ≤ 64 KB, must be a JSON object with `colors`; unknown `format` or newer `version` rejected; only the
  28 theme colour keys ([themes.md](themes.md)) accepted; values must be `#RGB/#RRGGBB/#RRGGBBAA` (normalised to `#RRGGBB`, alpha dropped);
  ≤ 128 entries; at least one valid colour. Names: control characters, path separators and leading dots removed,
  whitespace collapsed, ≤ 40 characters, never empty. File names: ASCII slug + `.json`. A name equal to a built-in
  gets " (Custom)".
- Missing keys are completed from the 12 editor colours (`ThemeFile.completed`), so partial themes still render.
- Stored in `~/Library/Application Support/ClipFox/Themes` (dir 0700, files 0600); every load re-validates; at most
  200 files read. Theme JSON is data only — nothing is executed or fetched.
- Theme editor colours: window, row, alternate row, row text, alternate text, selection, selected text, search
  highlight, pasted dot, status text, groups sidebar, groups text.

## Popup polish
Rounded inset selection (radius setting), hairline dividers, first-ten badges/keycaps, right-aligned relative time,
rounded thumbnails, subtle format symbols, bottom bar with separator, lock button, gear and More. Translucent material
puts an `NSVisualEffectView` (`.popover`, behind-window) under the content and stops drawing row backgrounds.
The async split position never un-hides a groups sidebar the user turned off.

## Offscreen proofs
`ClipFox --render-ui-proofs <dir>` (`UI/UIProofRenderer.swift`) renders the popup (light, dark, unlocked, Nord),
desktop notes and the Appearance tab with synthetic data in an in-memory store and a temporary defaults suite, using
`cacheDisplay` on views that are never ordered front. `docs/assets/ui-overview.png` is its composite.
