# Themes

ClipFox has **12 built-in themes**: System (follows light/dark and uses native colours) plus 11 colour themes,
embedded as Swift values in `Sources/ClipFoxCore/ThemeData.swift` (`ThemeData.all`). `UI/Theme.swift` turns them into
`NSColor`s; custom themes and the accent colour are layered on top (see [appearance.md](appearance.md)).

## Colour keys
Each theme maps up to 28 keys to `#RRGGBB`: CaptionLeft, CaptionRight, CaptionTextColor, CaptionLeftTopMost,
CaptionRightTopMost, CaptionLeftNotConnected, CaptionRightNotConnected, Border, BorderTopMost, BorderNotConnected,
ListBoxOddRowsBG, ListBoxEvenRowsBG, ListBoxOddRowsText, ListBoxEvenRowsText, ListBoxSelectedBG, ListBoxSelectedText,
ListBoxSelectedNoFocusBG, ListBoxSelectedNoFocusText, ClipPastedColor, MainWindowBG, SearchTextBoxFocusBG,
SearchTextBoxFocusText, SearchTextBoxFocusBorder, SearchTextHighlight, GroupTreeBG, GroupTreeText,
DescriptionWindowBG, DescriptionWindowText. The same key set is the allow-list for imported theme files.
A theme counts as dark when the luminance of `MainWindowBG` is below 0.5.

## Built-in themes
System has no colour table (empty `colors`): it uses native macOS colours and follows light/dark mode. The 11 colour
themes:

| Theme | MainBG | OddBG | EvenBG | Text | SelBG | SelText | Highlight |
|---|---|---|---|---|---|---|---|
| Classic | #F0F0F0 | #FFFFFF | #F0F0F0 | #000000 | #1E74D3 | #FFFFFF | #FF0000 |
| Darker | #000000 | #181818 | #000000 | #999999 | #404040 | #EEEEEE | #FF0000 |
| MonoDark | #444444 | #333333 | #2C2C2C | #EEEEEE | #3E4E66 | #EEEEEE | #84F099 |
| Monolight | #BBBBBB | #EEEEEE | #DDDDDD | #222222 | #B9C8DD | #222222 | #039218 |
| Nord | #313742 | #313742 | #313742 | #7CA7AA | #3B4251 | #D6DDE8 | #FF0000 |
| Selenized Black | #181818 | #181818 | #252525 | #B9B9B9 | #3B3B3B | #DEDEDE | #FF5E56 |
| Selenized Dark | #103C48 | #103C48 | #174956 | #ADBCBC | #325B66 | #CAD8D9 | #FF665C |
| Selenized Light | #FBF3DB | #FBF3DB | #E9E4D0 | #53676D | #CFCEBE | #3A4D53 | #CC1729 |
| Selenized Strong | #002838 | #002838 | #00374A | #BCC9CE | #264D5E | #E0EEF3 | #FF685E |
| Selenized White | #FFFFFF | #FFFFFF | #EBEBEB | #474747 | #CDCDCD | #282828 | #BF0000 |
| Terminal | #141414 | #000000 | #000000 | #0C9B0C | #000000 | #2CF129 | #FF0000 |

(The full matrix, including caption, border, search-box, groups-tree and description colours, lives in
`Sources/ClipFoxCore/ThemeData.swift`.)

**Darker** was given its current name in 2.0.1. A stored `themeName` that uses the name from earlier versions is
upgraded to `Darker` automatically, so the selection is kept.

## Theme files
Custom themes are JSON: `{"format":"clipfox-theme","version":1,"name":"…","colors":{...}}`. Only the
`clipfox-theme` format id is accepted on import. Saved custom themes in `~/Library/Application Support/ClipFox/Themes`
that were written by earlier versions are upgraded to this format at launch. Validation rules are in
[appearance.md](appearance.md#custom-themes).

# Languages
The UI is in English. Strings are centralised so translations can be added later (see the roadmap in `docs/PLAN.md`).
