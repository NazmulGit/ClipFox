# Rich formats and paste formats

How ClipFox keeps a copy's full formatting (headings, styles, images) and converts clips into other formats.

## What is captured

`ClipboardMonitor` always reads the core set, filtered by Preferences › Types (`enabledTypes`):

| Stored type | Source |
|---|---|
| `public.utf8-plain-text` | `NSPasteboard.string(forType: .string)` |
| `public.rtf` | RTF |
| `public.html` | HTML fragment as written by the source app |
| `public.png` | PNG, or TIFF converted to PNG (the only re-encoding) |
| `public.file-url` | newline-joined file URLs |

When `Settings.keepFullFormatting` is on (the default), it also stores this set, whatever `enabledTypes` says:

| Stored type | Read from | Typical source |
|---|---|---|
| `com.apple.webarchive` | `com.apple.webarchive`, or legacy `Apple Web Archive pasteboard type` (normalised) | Safari: page HTML plus embedded images and styles |
| `com.apple.flat-rtfd` | same | Notes, TextEdit, Pages, Mail: rich text with inline images |
| `public.rtfd` | same | some apps write the package UTI with flat RTFD data |
| `public.jpeg`, `com.compuserve.gif`, `public.heic` | same | photos, animated GIFs, iPhone images |
| `com.adobe.pdf` | same | Preview selections, PDF apps |
| `public.url`, `public.url-name` | same | "Copy Link" in browsers |

Rules:
- The bytes are stored exactly as the source wrote them. Nothing is re-encoded, except TIFF→PNG in the core set.
- **Per-format cap 64 MiB** (`ClipboardMonitor.maxRichFormatBytes`): only that format is skipped and the others are
  kept.
- **Total cap**: `maxClipSizeBytes` (Preferences › Advanced) still applies. If the clip is over it, full-formatting
  extras are dropped largest first. If it is still over, the clip is rejected.
- A type that is also in `enabledTypes` is stored only once.
- Copy Rules: *replace text* drops every rich-text format (RTF, RTFD, HTML, web archive) because those no longer
  match the rewritten text. *Strip to plain text* keeps the plain text only.
- **Derived plain text**: when a clip has rich formats but no plain text, text is derived and stored as
  `public.utf8-plain-text`. Sources are RTFD-only copies and HTML-only web content. The text is used for the
  description and for full-text search. RTF/RTFD are parsed by AppKit. HTML and web archives go through ClipFoxCore's
  `HTMLToMarkdown.plainText`, in pure Swift. Inputs over 16 MiB are not parsed.
- Friends sharing sends only its allow-listed core types. Rich extras stay on this Mac.

## Paste formats (`ClipFoxCore.PasteFormat`)

| Format | Pasteboard content |
|---|---|
| `original` — "Original (keep all formatting)" | every stored format, byte for byte (`PasteContent.pasteboardItems`); the target app picks the richest it understands |
| `plainText` | plain text only (same as the Plain Text transform / ⇧Return) |
| `richText` — "Rich Text (no images)" | `public.rtf` + plain text. Source: stored RTF, else RTFD with its attachments removed, else sanitised HTML (`SafeRichText.html`) |
| `markdown` | plain text holding Markdown. Source: HTML (`public.html`, else the web archive's main HTML) via `HTMLToMarkdown`; else RTF/RTFD via `RTFToMarkdown`; else the plain text |
| `htmlSource` | plain text holding HTML markup: stored HTML, else the web archive's main HTML, else HTML generated locally from RTF/RTFD (`NSAttributedString` `.html` export), else escaped text |

- **Default paste** means Return, double-click, ⌘1–⌘0, the global last-ten hotkeys, global clip hotkeys and in-popup
  clip shortcuts. It uses `Settings.defaultPasteFormat` (default `original`). If the paste target matches
  `Settings.plainTextApps` (`;`-separated wildcards on bundle id or app name, matched with `CopyRuleEngine.wildcardMatch`),
  it uses plain text instead. ⇧Return is always plain text and ⌥⇧Return is always Markdown.
- **Multi-clip paste**: `original` and `plainText` join the clips' text (or merge the files for file-only selections).
  `markdown` and `htmlSource` join each clip's converted text with the multi-paste separator, honouring reverse
  order. `richText` joins the attributed strings into one RTF. *Save multi-paste* stores what was written.
- Text transforms (Special Paste) work on the plain text.

## HTML → Markdown (`Sources/ClipFoxCore/HTMLToMarkdown.swift`)

- A forgiving tokenizer builds a tree. Implied end tags are handled for `p`, `li`, `dt`/`dd`, `tr`/`td`/`th`,
  headings and `a`. Depth is capped at 200 (deeper content is flattened) and the node count at 200 000. Input is
  truncated to 2 MiB.
- Dropped with their content: `head`, `script`, `style`, `title`, `noscript`, `template`, `iframe`, `svg`, `math`,
  form controls and media.
- Output is GitHub-flavoured Markdown:
  - `h1`–`h6` → `#`…`######`; `strong`/`b` → `**`; `em`/`i` → `*`; `del`/`s` → `~~`.
  - `code` → backticks; `pre` → a fenced block (language taken from `language-*`, and the fence is longer than any
    backtick run inside).
  - Lists nest, with `ol start` numbering; `blockquote` → `>`; `hr` → `---`; tables → pipe tables (the first row is
    the header, ragged rows are padded, `|` is escaped).
  - `br` → hard break.
- Whitespace collapses as in a browser. Entities are decoded: named (common set), decimal and hex, with the
  Windows-1252 C1 mapping; invalid code points become U+FFFD. Markdown punctuation in text is backslash-escaped, so
  `&lt;script&gt;` can't turn into live inline HTML.
- Links: `[text](url)` only when `LinkPolicy.isSafeToOpen` allows the URL (http/https with a host, or mailto).
  Otherwise only the text is kept. Images: `![alt](src)` only for http/https sources; otherwise the alt text.
- The renderer runs on a private thread with a 16 MiB stack, so nesting depth never depends on the caller's
  thread. Swift-testing coverage includes malformed input, deep nesting, oversize input and seeded fuzzing.

## RTF/RTFD → Markdown (`Sources/ClipFox/Services/RichFormats.swift`, AppKit)

- Body size is the most common font size, weighted by characters. A paragraph of 300 characters or fewer is a
  heading when its largest font is ≥ 1.6× the body size (`#`), ≥ 1.3× (`##`) or ≥ 1.15× (`###`).
- Inline styles come from font traits: bold → `**`, italic → `*`, monospace → code. Strikethrough → `~~`. `.link` is
  kept only if `LinkPolicy` allows it.
- Lists come from `NSParagraphStyle.textLists`: nesting level is the number of lists. Decimal, alpha and roman
  markers become numbered items; the "\t•\t" marker text is removed.
- Attachments (inline images) are omitted from Markdown.

## Save Clip As… (⌘⇧S)

| Choice | File |
|---|---|
| Rich Text Document | `.rtfd` package when the stored RTFD has attachments; else `.rtf` (stored RTF, or converted from RTFD/HTML/text) |
| Web Archive | the stored `com.apple.webarchive` bytes (only offered when present) |
| HTML | stored / web-archive HTML, or HTML generated from RTF/RTFD |
| Markdown, Plain Text | as the paste formats |
| Image (PNG) | stored PNG, or another stored image converted (only if `ImageProbe.isSafeToDecode`) |

With several clips selected, one file is written per clip into a chosen folder. Names come from
`ImportExport.textFileName`, and existing files are never overwritten (" (n)" is added).

## Security notes

- **No WebKit for web archives.** A web archive is never handed to `NSAttributedString(.webArchive)` or a web view.
  Its main HTML is extracted with `PropertyListSerialization` (`ClipFoxCore.WebArchive`, 64 MiB cap). From there it
  goes either to the allow-list `HTMLSanitizer` (previews, Rich Text) or to the pure-Swift converter (Markdown, plain
  text).
- **No remote fetching.** The sanitiser removes `img` and any markup that could load a resource before WebKit's HTML
  importer sees the input. The Markdown converter only emits remote image URLs as text and never loads them.
  Previews and conversions make no network requests.
- **Links**: only http(s) with a host, or mailto, survive in rendered text (`SafeRichText.removingUnsafeLinks`) and
  in Markdown.
- **RTFD previews** (`SafeRichText.rtfd`):
  - Only image attachments are kept.
  - An image whose header says it is too large to decode (`ImageProbe.maxDecodePixels`) is replaced by a
    downsampled thumbnail.
  - Any other attachment (files, bundles, scripts) is replaced by inert `[name]` text, so nothing in a preview can
    be opened.
- **Caps**:
  - 64 MiB per captured format; total clip cap honoured.
  - Parsing: 16 MiB RTF, 64 MiB RTFD, 2 MiB HTML (sanitiser and converter).
  - Text derivation for descriptions: 16 MiB.
- **Hostile input**: malformed HTML, unterminated tags, comments and entities, deep nesting and private-use
  sentinel characters are covered by tests (`HTMLToMarkdownTests`). Every tokenizer loop always advances.
- SQL is unchanged: formats are stored through `ClipStore` with bound parameters.

## Windows: clipboard formats (`windows/src/ClipFox.Core/Clipboard`, `ClipFox.App/Services/ClipboardIO.cs`)

What ClipFox for Windows reads from one copy is decided in Core by `ClipboardSnapshotReader.ReadOpen`, over the
`IClipboardSource` interface. The app implements it on the real Win32 clipboard (`ClipboardIO.Win32Source`). Tests
implement it in memory with synthetic data (`FakeClipboard`, `ClipboardFormatTests`), so no test reads the user's
clipboard.

| Clipboard format | Stored as | Pasted back as (Original) |
|---|---|---|
| `CF_UNICODETEXT` (Windows synthesizes it from `CF_TEXT` / `CF_OEMTEXT` + `CF_LOCALE`) | `public.utf8-plain-text`, cut at the first NUL | `CF_UNICODETEXT` (Windows derives `CF_TEXT`, `CF_OEMTEXT`, `CF_LOCALE`) |
| `Rich Text Format` | `public.rtf`, trailing NULs trimmed | `Rich Text Format` |
| `HTML Format` (CF_HTML) | `public.html`: the fragment only. Offsets are UTF-8 bytes. Some apps write character counts, which are wrong. Offsets are treated as wrong when they point before or into the first `<!--StartFragment-->`, past the last `<!--EndFragment-->`, inside a UTF-8 sequence, or leave non-whitespace before a marker; then the outer markers are used. Otherwise the offsets win, even when the fragment itself contains marker comments | `HTML Format`, re-wrapped with a correct header |
| `PNG` / `image/png` (also through an OLE stream) | `public.png` | `PNG` + `CF_DIBV5` + `CF_DIB` |
| `CF_DIBV5` / `CF_DIB` / `CF_BITMAP` (+ `CF_PALETTE`) | `public.png`; undecodable DIB → raw `com.clipfox.dib` | PNG set above; raw DIB → `CF_DIB` unchanged |
| `JFIF` / `image/jpeg` | `public.png` (raw `public.jpeg` if undecodable) | PNG set |
| `GIF` / `image/gif` / `CF_TIFF` / `TIFF` / `image/tiff` (new; only used when no PNG/DIB/JPEG decodes) | `public.png`, first frame (raw `com.compuserve.gif` / `public.tiff` if undecodable) | PNG set |
| `CF_HDROP` (wide or ANSI; files and folders, UNC, long and `\\?\` paths) | `public.file-url`: `\n`-joined `file://` URLs (RFC 8089) | `CF_HDROP` (wide) |
| `Rich Text Format Without Objects` / `RichEdit Text and Objects` (RichEdit names) | `public.rtf`, only when `Rich Text Format` is absent. Precedence: `Rich Text Format` > `Without Objects` > `Text and Objects`; a variant is used only when it starts with `{\rtf` | `Rich Text Format` |
| `HTML Format` header `SourceURL:` and the HTML around the fragment | `com.clipfox.winmeta.html-context` (JSON, version 1). Stored only when there is a SourceURL or a non-default wrapper; context over 256 KiB keeps the URL only | `HTML Format` with the same `SourceURL:` and surrounding HTML (Original paste of one clip) |
| `Preferred DropEffect` next to `CF_HDROP` | `com.clipfox.winmeta.drop-effect`, only for a cut (DROPEFFECT_MOVE without COPY). A copy stores nothing, so ordinary file clips keep the 2.0.2 bytes | `Preferred DropEffect` with the stored value; `1` (copy) when nothing was stored. A multi-paste is a cut only when every clip was cut |
| `Shell IDList Array` when no `CF_HDROP` is offered | `public.file-url` for the items that have a file-system path (`SHGetPathFromIDListEx`; at most 1000 items, 64 KiB per item list) | `CF_HDROP` |
| `CF_ENHMETAFILE` when nothing else is recorded (Office text copies stay text) | `public.png` rendered by GDI (white background; size from the EMF header; at most 8192 pixels per side and 16 megapixels) + raw `com.clipfox.winmeta.emf` when it is at most 8 MiB | PNG set; the raw EMF as `CF_ENHMETAFILE` (Original only) |
| `FileGroupDescriptorW` + `FileContents` (virtual files: mail attachments, items in a zip folder). **Opt-in**, off by default | Contents copied to `%LOCALAPPDATA%\ClipFox\VirtualFiles\<id>`; `public.file-url` of the copies + `com.clipfox.winmeta.vfcache.<id>` | `CF_HDROP` of the cached files |
| Registered app formats (a design tool's own object, …). **Opt-in** "Keep all clipboard formats", off by default | `com.clipfox.win.<name>`, byte for byte. Name encoding: `A-Z a-z 0-9 . -` kept, every other UTF-16 unit (including `_`) as `_XXXX` hex | The same registered name (Original only) |

Type names starting with `com.clipfox.win.` or `com.clipfox.winmeta.` are **local-only** (`ClipTypes.IsLocalOnly`):
sync never sends them and drops them when merging snapshots from other devices, and the maximum clip size drops them
first. ClipFox for Windows has no `.clipfox` export and no Friends sharing, so sync is the only place that has to
filter them; clips without these types produce exactly the sync data they produced in 2.0.2 (tested).

**Caps and defaults**
- Keep all clipboard formats (off): at most 32 formats, 16 MiB each, 32 MiB per clip, never more than the maximum
  clip size. Never kept: the formats ClipFox already reads, privacy markers (`ExcludeClipboardContentFromMonitorProcessing`,
  `Clipboard Viewer Ignore`, `CanIncludeInClipboardHistory`, `CanUploadToCloudClipboard`), `ClipFoxInternal`, names
  of other clipboard managers' private formats, drag-and-drop state (`Preferred DropEffect`, `Shell IDList Array`,
  `FileContents`, …), formats whose name suggests secrets (password, token, …), formats that are not memory (HGLOBAL)
  handles, and the names in "Never keep these formats" (`*` / `?` wildcards).
- Copy virtual files (off): at most 64 files, 64 MiB per file (or the maximum clip size), 256 MiB per clip and 1 GiB
  for the whole cache. All reads of one copy share a 20-second budget. Names from the source app are sanitised:
  no `..`, drive or UNC prefixes, characters Windows forbids, device names (`CON`, `NUL`, `COM1`, … get a `_`
  prefix); segments are cut to 120 characters (extension kept) and 8 levels; equal names become `name (2).ext`.
  Off by default because reading a stream from another app (a phone, a network share, a mail server) can block for a
  long time, and because this path was compiled and reviewed but not run against a real clipboard during development.
- Copy file contents (off, Settings › Advanced): copied local text files (UTF-8, or UTF-8/UTF-16 with a byte-order
  mark, no NUL) also become the clip's text; one copied image file also becomes its image. At most 16 files, 4 MiB of
  text, 32 MiB per image, 64 MiB in total and the maximum clip size. Only fixed and RAM drives are read; UNC, network,
  removable and relative paths never.

**Virtual-file cache.** The cache folder `%LOCALAPPDATA%\ClipFox\VirtualFiles` holds one folder per clip, named by a
random id that the clip carries in its `com.clipfox.winmeta.vfcache.<id>` type (type names stay plain text in locked
notes, so locked clips keep their files). A bounded sweep (at most 256 folders per run) deletes folders that no clip
references and that are older than 10 minutes: at startup, with every retention run, and 30 seconds after the history
changes (delete, expiry, clear). The maximum clip size never drops the cache marker.

**Paste formats on Windows.** Original multi-paste of clips with HTML or RTF writes one `HTML Format` (all fragments,
separator as `<br>` / `&#9;` / escaped text, correct offsets) and one RTF document (font and colour tables merged and
references renumbered, `\binN` data untouched, the first document's style sheet kept, other header groups dropped,
one trailing `\par` per part removed, separator as `\par` / `\tab`). Plain-text clips in the selection are converted;
an RTF part that is not a well-formed document is written from its plain text; above 64 MiB only plain text is
pasted. The separator and "reverse order" settings apply to all three. Special Paste › Stitch Images Side by Side /
Top to Bottom puts the selected images into one PNG in selection order (first image left / on top, aligned top / left,
transparent background), at most 16384 pixels per side and 64 megapixels; otherwise a message says how large the
result would be.

Image chain order: PNG → CF_DIBV5 → CF_DIB → JPEG → GIF/TIFF → CF_BITMAP. The first one that certainly decodes
stops the chain.

### Never recorded
These are checked before any content is read, so the data never enters ClipFox's memory:
- ClipFox's own writes (`ClipFoxInternal`). This prevents copy loops: a paste from ClipFox is not captured again.
- `ExcludeClipboardContentFromMonitorProcessing` (password managers).
- `Clipboard Viewer Ignore`.

`CanIncludeInClipboardHistory` = 0 ("don't show in clipboard history") is recorded by default, because many ordinary
apps set it on everyday copies. Windows clipboard history (Win+V) and some other clipboard managers skip these copies;
Settings › Advanced › "Skip copies that apps keep out of Windows clipboard history" does the same. `CanUploadToCloudClipboard`
= 0 only keeps the clip out of cloud sync. Locked notes are written with all three markers.

### File lists
- **Paths → URLs** (`FileUrls.FromPath`):
  - Every byte outside the RFC 3986 unreserved / sub-delims set (plus `:` `@` `/` `[` `]`) is UTF-8
    percent-encoded with upper-case hex. `%` is always encoded, so a file named `%E6%97%A5.txt` keeps its name.
  - Ordinary paths produce exactly the bytes 2.0.2 wrote with `System.Uri`. A test checks 2000 generated paths. So
    duplicate detection and sync see the same data after an upgrade.
  - `\\?\C:\…` and `\\?\UNC\server\…` are written without the prefix. A URL can't carry the prefix, and 2.0.2
    dropped these copies entirely.
  - Relative paths are left out, with a diagnostics note.
- **URLs → paths** (`FileUrls.ToPath`) accepts:
  - `file:///C:/…`, `file://localhost/C:/…`, `file:/C:/…`, `file:///C|/…`, `file://server/share/…` and `file:////server/share/…`;
  - Mac `file:///Users/…` URLs, which come back as POSIX paths.

  Query and fragment are ignored. Invalid UTF-8 escapes reject that line only.
- **ANSI lists** (`fWide` = 0) are decoded with the system ANSI code page (`GetACP`), with Windows-1252 as fallback.
- **Size**: same cap as text: 64 MiB, or the user's maximum clip size. A larger list is reported as "larger than
  the maximum clip size" and isn't stored. Every listed path is kept, up to 1 000 000 entries. There is no silent
  truncation, so a paste gives back exactly the files that were copied.

### Not captured on Windows
- `Shell IDList Array` items without a file-system path (Control Panel items, virtual folders). Diagnostics show
  "Shell IDList Array: none of the N items has a file-system path".
- Virtual files and registered app formats while their opt-in settings are off.
- `TYMED_ISTORAGE` virtual files (only HGLOBAL and IStream contents are read).
- Old-style metafiles (`CF_METAFILEPICT`) are never read as such (see F15 below), and handles that are not memory
  (bitmaps other than `CF_BITMAP`, palettes, GDI objects) are never kept as custom formats.

A copy made only of these is logged in Clipboard diagnostics as "no format ClipFox records".

### F15: `CF_METAFILEPICT` (decision: platform-limited, captured through the synthesized EMF)
What the code does (`ClipboardSnapshotReader`, `ClipboardIO.ReadEnhMetafile`, `MetafileCapture`):
- A metafile is used only when the copy carries nothing else ClipFox records. Office text copies also offer a
  metafile, and they stay text clips.
- When `CF_ENHMETAFILE` or `CF_METAFILEPICT` is listed, ClipFox asks only for `CF_ENHMETAFILE` and copies its bits with
  `GetEnhMetaFileBits`. The handle belongs to the clipboard and is never deleted or kept.
- For a copy that offers only `CF_METAFILEPICT`, Windows synthesizes `CF_ENHMETAFILE` from it ("Synthesized Clipboard
  Formats", https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats#synthesized-clipboard-formats). That
  copy is therefore stored like any EMF: a PNG rendering plus the raw EMF (up to 8 MiB). Paste with Original writes
  `CF_ENHMETAFILE` back, and Windows synthesizes `CF_METAFILEPICT` again for programs that ask for it.
- The `METAFILEPICT` structure (`mm`, `xExt`, `yExt`, `hMF`) is never read. Its `hMF` is a GDI handle owned by the
  clipboard, and reading it with `GetMetaFileBitsEx` would duplicate what the synthesized EMF already gives.
- When no usable EMF is returned, the copy is not recorded, and diagnostics show a fixed reason
  (`MetafileSkipReasons`) instead of the generic text:
  - Windows did not synthesize one for a `CF_METAFILEPICT`-only copy;
  - `CF_ENHMETAFILE` was listed without data;
  - the EMF is larger than the metafile limit;
  - the EMF has no valid header.

  The reason never contains sizes or handle values.

Why option (b) and not reading `CF_METAFILEPICT` directly: it adds no content, because a WMF converts to the same EMF
the system already provides. It would also add a code path that handles another program's GDI handle and its WMF size
fields, which can be wrong.

Tests: `ParityMetafilePictTests` (synthesized-EMF capture with the METAFILEPICT handle never read; each skip reason;
metafile next to text not read) and `ParityShellMetafileTests.F15_*` (rendering, paste-back). The GDI rendering and the
real synthesis are App / Win32 code, not executed on the build host.

### Test coverage of single rows (CF-D02B)
| Row | Named Core test (Core part only) | Not executed on the build host |
|---|---|---|
| F09 JPEG (`JFIF`, `image/jpeg`) | `ParityRowTests.F09_JpegOnlyCopy_IsCaptured_AndStoredAsJpeg`, `F09_PngNextToJpeg_WinsAndTheJpegIsNotRead`, `F09_JpegIsPreferredOverGifAndTiff_AndIsNotTakenFromAFakeSignature` | WIC / GDI+ decode to PNG (`ImageCapture`, App); the test uses the App's raw-JPEG fallback rule as a fake decoder |
| C04 `CanUploadToCloudClipboard = 0` | `ParityRowTests.C04_NoCloudCopy_IsStored_FlaggedNoCloud_AndAccountSyncNeverSendsIt`, `C04_CopyWithoutTheMarker_OrWithValueOne_IsNotFlagged` | the one-line `SetNoCloud` call in `ClipboardMonitor` (App); the test performs the same step |
| P02 plain-text paste, per-app list | `ParityRowTests.P02_*` | the global text-only hotkey and the target-window lookup (`PasteService`, App) |
| U04 formats list + delete format | `ParityRowTests.U04_*` (store part) | the Properties dialog list, its "at least one format" rule and confirmation (App UI) |
| C06 change detection | none: the listener, polling fallback, debounce and the "queued while capturing" rule live in `ClipboardMonitor` (App, Win32 + WPF dispatcher) | all of it; evidence needs a Windows CI self-test or a physical run |
| U09 drag clips out | none: `DragOut.Build` builds a WPF `DataObject` and stages files (App) | all of it; evidence needs an App UI test on a desktop session |

### Rollback
**Clipboard parity (this release, CF-I0).** No table, column or index is added and the database stays at
`PRAGMA user_version` 2, so ClipFox 2.0.0, 2.0.1 and 2.0.2 open a database written by this version (tested with
synthetic 2.0.x databases). The account-sync preview in the same release adds three additive `Main` columns, also at
`user_version` 2 (see `account-sync.md`, "Schema change and rollback"); the upgrade tests pin exactly that schema.
After a rollback:
- Rows of type `com.clipfox.win.*` and `com.clipfox.winmeta.*` are ignored by the old paste code and deleted with
  their clip. The other formats of those clips (text, RTF, HTML, PNG, file URLs) paste as before.
- If folder sync is on, 2.0.x syncs those rows too: it pushes the `com.clipfox.win*` / `com.clipfox.winmeta*` rows
  into the (encrypted) sync folder, and another device that still runs 2.0.x stores them as inert rows; this
  version drops them when it merges (checked with 2.0.0, 2.0.1 and 2.0.2 in CF-QA1c, finding S4).
- Files in `%LOCALAPPDATA%\ClipFox\VirtualFiles` stay on disk, because 2.0.x does not sweep them. They can be
  deleted by hand; the clips that point to them then paste file paths that no longer exist.
- The new settings (`KeepAllFormats`, `ExcludedFormats`, `CaptureVirtualFiles`, `CopyFileContents`) are unknown to
  2.0.x and ignored; a settings file without them loads with every option off.
- New clips with an HTML source page or a cut flag have a different CRC from the same copy made in 2.0.2, so one
  duplicate can appear right after an upgrade or rollback.
- To roll back the code, revert the CF-I0 commits (each topic is one commit; the read-loop commit is a pure move).

**File lists and image formats (CF-P0-2).** These changes add no table, column, setting or stored type. Rolling
back to 2.0.2 needs no data migration:
- Clips recorded from GIF/TIFF are ordinary `public.png`.
- File URLs are standard `file://` URLs that 2.0.2 reads too. After a rollback, 2.0.2 again drops new `\\?\` copies
  and again mis-stores newly copied names that look percent-encoded. Clips stored by this version stay readable, and
  2.0.2 decodes their `%25` escapes correctly.
- To roll back the code, revert the branch commits. The Core seam commit is a pure refactor, so the fix commit can
  be reverted on its own.

## Windows: importing another clipboard manager's history (D02, `windows/src/ClipFox.Core/Import`)

Settings › General › "Import from Ditto…" imports the SQLite history database of Ditto (GPL-3.0, like ClipFox). The
importer uses only facts about that file: table and column names (`Main`, `Data`, `lParentID`, `strClipBoardFormat`,
`ooData`, …), the clipboard format NAMES stored per row (`CF_*` for standard formats, otherwise the registered name)
and the fact that each blob holds the raw clipboard bytes of that format. Blob layouts come from Microsoft's
documentation (BITMAPINFOHEADER / BITMAPV5HEADER, DROPFILES) and are parsed by ClipFox's own code (`DibCodec`,
`DropFiles`, `FileUrls`). No Ditto code, SQL, strings or assets are used. The older Access file `DittoDB.mdb` can't
be imported and is refused with a message.

| Stored format name | Imported as | Notes |
|---|---|---|
| `CF_UNICODETEXT`, else `CF_TEXT` | `public.utf8-plain-text` | unchanged since 2.0 |
| `Rich Text Format` | `public.rtf` | unchanged |
| `HTML Format` | `public.html` (fragment) | unchanged |
| `PNG` | `public.png` as stored | unchanged; other images of the row are not used |
| `CF_DIBV5`, else `CF_DIB` | `public.png` (`DibCodec`) | new. Header size checked first: wider/taller than 30 000 px or more than 50 M pixels = `image-too-large`; malformed or truncated = `undecodable-image`; BI_PNG unwrapped (the embedded PNG's own IHDR size is checked too); BI_JPEG kept as `public.jpeg`. Raw DIB bytes are never stored |
| `image/png`; `JFIF` / `image/jpeg`; `GIF` / `image/gif`; `CF_TIFF` / `TIFF` / `image/tiff` | `public.png`; `public.jpeg`; `com.compuserve.gif`; `public.tiff` as stored | new; only with the right file signature (for `image/png` also an IHDR size within the same limits), and only when no image above was used (chain PNG → DIBV5 → DIB → JPEG → GIF → TIFF) |
| `CF_HDROP` | `public.file-url` (`\n`-joined `file://` URLs) | new. **Path list only**: the listed files are never opened, checked or copied. ANSI lists are read as Windows-1252 (the source PC's code page is unknown). Lists stored larger than 8 MiB are skipped unread (`blob-too-large`). Refused (`malformed-file-list`): bad DROPFILES offsets, empty lists, lists that reach 1 000 000 entries, paths longer than 32 767 characters or with control characters, lists without an absolute path. A clip without a description gets one from its first 512 file names |
| Registered app formats and `CF_SYLK`, `CF_DIF`, `CF_PENDATA`, `CF_RIFF`, `CF_WAVE` | `com.clipfox.win.<name>` byte for byte | new, **opt-in** (`ImportOptions.KeepCustomFormats`, default off: `custom-format-disabled`). Same rules as "Keep all clipboard formats": never other managers' internal formats (names starting with `Ditto`), privacy / password-manager markers, drag-and-drop state, formats ClipFox already reads, the user's excluded patterns (`excluded-format`); 16 MiB per format, 32 formats and 32 MiB per clip (`custom-cap`). **Local-only**: never synced or sent (same filter as capture) |
| `CF_ENHMETAFILE`, `CF_METAFILEPICT`, `CF_DSPENHMETAFILE`, `CF_DSPMETAFILEPICT` | not imported (`unsupported-format`), also with custom formats on | listed explicitly in `WindowsFormatMapping.Classify` (F15). What another manager stored for these handle-based formats is unverified, and rendering needs GDI (App side). Never kept as raw bytes. Tested by `HistoryImportMetafileTests` |
| `CF_BITMAP`, `CF_PALETTE`, `CF_OEMTEXT`, `CF_LOCALE`, other `CF_DSP*`, `CF_OWNERDISPLAY`, other `CF_*` | not imported (`unsupported-format`) | GDI handles or data with no documented stored layout; text comes from the Unicode/ANSI text |

**In the App (CF-D02B).** The welcome offer and the Settings button both open the same confirm dialog. Its check box
"Also keep custom clipboard formats (local only, never synced)" starts **unchecked**.

- **Decision:** the box does not follow the live "Keep all clipboard formats" setting. That setting decides what
  future copies keep, while an import brings in years of another app's private format data at once, so the user has
  to agree to it at import time.
- The import uses the same "Never keep these formats" list as live capture, taken when the import starts.
- A progress window with a Cancel button runs while the import works. Clips imported before a cancel are kept.
- The result notification is `ImportSummary.ToUserMessage()`.
- A failure shows a fixed text without the path: the rejection's own text, "not found", "not a supported clipboard
  history", or a general text.
- All of these decisions are in Core `ImportPlan` (`ImportPlanTests`, including an end-to-end import of a synthetic
  source). `App.xaml.cs` is a thin shell around it; `AppImportWiringSourcePinTests` pins it as a source-text check
  (not a UI test).
- The WPF dialogs are compiled, not executed, on the build host.

**Safety.** The chosen file is opened read-only and nothing is created or changed beside it: the header is read
first (SQLite only; `.mdb` refused); a WAL-mode database is opened with SQLite's `immutable` flag when it has no
`-wal` / `-shm` files and refused while it has them (a plain read-only open would create them); a database locked by
another program is refused after at most 2 seconds ("close the other clipboard manager and try again"). Only tables
`Main` and `Data` (rowid tables with the expected columns) are read, with fixed SELECTs. Damaged, empty, non-SQLite
and unrelated databases are refused with a fixed message that contains no clip content and no path. Each row is read
and converted on its own; a malformed row is counted and skipped. Defaults (`ImportOptions`): 100 000 clips, 10 000
groups, 64 MiB per format, 128 MiB per clip, 1 GiB per run, 32 format rows per clip, 50 M pixels per image. The
import can be cancelled between rows; clips already imported stay. Stored description, quick-paste and group-name
values larger than 1 MiB are not loaded (the description is then derived from the clip's formats, the quick-paste
text is empty, the group name is empty); format names are read only as short TEXT and blob sizes only for BLOBs, so
an oversized TEXT value is never read into memory. Extra format rows beyond the per-clip limit are only counted. A
WAL-mode file is opened through a `file:` URI built from the plain path (`\?\` prefixes removed; UNC paths as
`file:////server/share/...`); UNC paths were not tested against a real share.

Read-only is enforced by three independent layers, each pinned by its own test (`HistoryImportOpenModeTests`):
- the open flags (`SqliteOpenMode.ReadOnly`);
- the `file:` URI's `mode=ro` (since CF-D02B rollback-journal files use it too; WAL files keep `mode=ro&immutable=1`);
- `PRAGMA query_only`.

Writes on the importer's own connection fail with SQLITE_READONLY even after `PRAGMA query_only = OFF`. A source with a
hot rollback journal (an interrupted write) is refused (`NeedsRecovery`) and left untouched; a read-write open would
roll the journal back into the file.

**Summary.** `ImportSummary` counts imported clips, created groups, duplicates and skipped clips per reason
(`no-usable-format`, `locked-clip`, `undecodable-image`, `image-too-large`, `blob-too-large`, `malformed-file-list`,
`unsupported-format`, `custom-format-disabled`, `excluded-format`, `custom-cap`, `too-many-formats`, `redundant`,
`malformed`, `row-cap`, `byte-cap`, `cancelled`, `source-busy`), plus skipped formats per reason. `ToUserMessage()`
contains only counts and reason names (no clip text, paths, file names or format names). The importer writes no log.

**Provenance and duplicates.** Every imported clip has the source app `Ditto (imported)`
(`HistoryImport.ImportedSourceApp`); the original date, last-paste date, "never delete" flag and quick-paste text are
kept. At top level a clip that is already present is bumped, not added again (CRC, as for capture). Inside groups,
clips with the new formats (images from DIB/image types, file lists, custom formats) are matched by CRC too, so a
second import adds nothing. Limitation: legacy text / RTF / HTML / PNG clips inside groups are re-imported on a second
run, as before 2.1.0.

**Privacy.** Only the path the user picked is opened; there is no scan of other folders and no network access. The
history file's content never appears in logs, errors or the summary.

**Rollback.** The import only adds clips; no table, column, setting or stored type is added (custom formats use the
existing `com.clipfox.win.*` types). To undo an import, delete the clips whose source app is `Ditto (imported)`.
Older versions open the database unchanged.
