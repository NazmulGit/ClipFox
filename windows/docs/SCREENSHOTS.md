# Screenshots on Windows (Lightshot replacement)

ClipFox for Windows replaces Lightshot: a hotkey freezes every monitor, you drag a selection on the frozen image,
annotate it, then copy / save / upload / share / search / print / pin it. Every finished screenshot is also added to
the ClipFox history (setting, on by default), so it shows up in Quick Paste. Design mirrors the macOS app
(`../../docs/kb/screenshots.md`, `annotation.md`, `beautify.md`, `upload-share.md`).

## Files

| Path | Role |
|---|---|
| `src/ClipFox.App/Screenshot/ScreenshotService.cs` | Public API (`Initialize`, `CaptureArea/Window/FullScreen`, `RegisterHotkeys`), hotkeys + PrtScn fallback, countdown, direct full-screen output |
| `…/ScreenCapture.cs` | `MonitorSnapshot`, GDI capture per monitor (BitBlt + CAPTUREBLT, physical pixels), cursor, window list (EnumWindows z-order, DWM cloaked / extended frame bounds) |
| `…/ScreenshotNative.cs` | Win32 P/Invoke used only by screenshots |
| `…/CaptureSession.cs` | One capture: overlays, keyboard map, window mode, Beautify state, actions |
| `…/CaptureOverlayWindow.cs` | Per-monitor borderless topmost tool window + `OverlayChrome` (dim, border, handles, size badge, loupe, window highlight, hint) |
| `…/SelectionGeometry.cs` | Selection / handle / resize / nudge / panel placement maths |
| `…/Annotations.cs` | Annotation model, renderer (live + flatten), smoothing, arrow heads, hit tests, pixelate / blur on BGRA buffers |
| `…/AnnotationCanvas.cs` | Drawing surface over the selection: tools, undo/redo, inline text, eyedropper, flatten at physical resolution |
| `…/CaptureBars.cs` | Vertical annotation toolbar, horizontal action bar, colour and width popovers |
| `…/BeautifyRenderer.cs`, `…/BeautifyControls.cs` | WPF Beautify renderer (elements + `RenderTargetBitmap`) and the preset/slider/preview control |
| `…/SharePanel.cs` | Consent dialog, upload progress/cancel, link, networks, search similar |
| `…/PinnedScreenshotWindow.cs` | Pin to screen + delayed-capture countdown |
| `…/ScreenshotOutput.cs` | Encode PNG/JPG/BMP, copy, save (dialog / auto), print, history, settings/secrets glue, upload service singleton |
| `…/ScreenshotSettingsPage.cs` | Settings › Screenshots (+ `HotkeyRecorder`) |
| `src/ClipFox.Core/Upload/*` | Upload planning/validation (`Upload.cs`), HTTP engine (`UploadEngine.cs`), consent gate + history + service (`UploadService.cs`), file names (`ScreenshotFileName.cs`), settings (`AppSettings.Screenshots.cs`) |
| `src/ClipFox.Core/Share/ShareLinks.cs` | Web-intent URLs, Google Lens search |
| `src/ClipFox.Core/Beautify/Beautify.cs` | `BeautifyStyle`, 19 presets, `BeautifyLayout` maths, `HexColor` |
| `tests/ClipFox.Core.Tests/{Upload,UploadEngine,UploadIntegration,UploadService,ShareLinks,Beautify}Tests.cs` | xUnit (168 tests; the integration test uses an `HttpListener` on 127.0.0.1) |

## Flow

1. **Trigger**: global hotkey (`captureArea`, `captureWindow`, `captureFullScreen`, registered through
   `AppServices.Hotkeys.Register`) or the tray menu (waits 250 ms so the menu is not in the snapshot).
2. **Delay** (0 / 3 / 5 / 10 s): countdown window; Esc, its Cancel button or pressing a capture hotkey again cancels it. It
   is hidden 220 ms before the snapshot.
3. **Snapshot**: the process is Per-Monitor-V2 aware (manifest). `EnumDisplayMonitors` + `GetMonitorInfo` +
   `GetDpiForMonitor` give each monitor's physical rectangle and DPI; each monitor is copied from the screen DC with
   `BitBlt(SRCCOPY | CAPTUREBLT)` into a top-down 32-bit DIB section (alpha forced to 255). With "Include the mouse pointer"
   the cursor is drawn with `GetCursorInfo` + `DrawIconEx` at its hotspot. Window mode also records the top-level windows
   (visible, not minimised, not cloaked, not click-through, other processes) front to back with their
   `DWMWA_EXTENDED_FRAME_BOUNDS`.
4. **Full screen** with a non-editor action → straight to the output (whole monitor under the mouse). Otherwise:
5. **Overlays**: one borderless topmost `WS_EX_TOOLWINDOW` window per monitor, positioned with `SetWindowPos` in physical
   pixels and pinned there through `WM_WINDOWPOSCHANGING` (WPF's DPI-change handling cannot move or resize it). DWM
   transitions are disabled so it appears instantly. It shows the frozen image (1 image pixel = 1 screen pixel) dimmed
   outside the selection. Selections are stored in monitor pixels; WPF layout is in DIPs (`px / PxPerDip`, measured from the
   actual layout).
6. **Editing**: after selecting, the annotation canvas is laid over the selection, the toolbar sits to its right (else left,
   else inside) and the action bar below (else above, else inside). Once something is drawn the selection is frozen.
7. **Output**: `AnnotationCanvas.Flatten()` (physical-pixel resolution) → optional Beautify → action. Overlays are hidden
   (not closed) while the Save or Print dialog is open; cancelling returns to the editor.

## Keyboard map (overlay)

| Key / gesture | Action |
|---|---|
| drag | select an area (on the monitor where the drag starts; starting on another monitor clears the old selection) |
| drag a handle / Shift+drag a handle | resize / resize keeping the aspect ratio |
| drag the border, or inside with the Select tool before annotating | move the selection |
| click (window mode) | select the highlighted window (or the whole monitor over the desktop) |
| hold Ctrl while releasing the drag | copy instantly and close |
| Ctrl+A | whole monitor under the mouse |
| ← → ↑ ↓ / Shift + arrows | nudge the selection 1 px / 10 px (moves the selected annotation instead when one is selected) |
| Enter | default action (Settings: copy / save / upload / nothing) |
| Ctrl+C | copy (`AppServices.Paste.CopyImage(png)`) |
| Ctrl+S | save (dialog or auto-save folder) |
| Ctrl+D | upload → link copied + HUD + share panel |
| Ctrl+G | search similar images (uploads, then opens Google Lens) |
| Ctrl+P | print |
| Ctrl+B | Beautify popover (per-capture toggle, presets, sliders, live preview) |
| Ctrl+T | pin to screen |
| Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z | undo / redo / redo |
| Delete / Backspace | delete the selected annotation |
| V P L A R O M T N X B I | Select, Pen, Line, Arrow, Rectangle, Ellipse, Marker, Text, Step, Pixelate, Blur, Eyedropper |
| Esc, Ctrl+W, right-click | close the open popover, else cancel the capture |

Annotation gestures: Line/Arrow Shift = 45° steps; Rectangle/Ellipse Shift = square/circle, Alt = filled; Marker Shift =
horizontal; Text click to place (Enter commits, Shift+Enter new line, Esc cancels, double-click a text with Select to edit);
Step click drops the next number (numbers follow z-order, deleting renumbers); Pixelate/Blur drag a region (strength =
clamp(3 × line width, 4…36) DIPs, applied to the frozen pixels); Eyedropper click picks the colour and copies `#RRGGBB`.
Palette: 12 colours + custom hex. Widths 1/2/3/5/8/12 px, text sizes 12–48. Changing colour/width/size restyles the selected
annotation. The last tool/colour/width/size are remembered (setting).

Action bar (left → right): Upload, Share, Search similar, Print │ Beautify, Pin │ Copy, Save │ Close — each with a tooltip
naming its shortcut.

Pinned screenshots: drag to move, mouse wheel to zoom (10 %–800 %), Ctrl+0 actual size, double-click or Esc closes,
right-click for Copy / Save / Actual size / Close.

## Hotkeys and the Windows Print Screen key

Defaults: **PrintScreen** = capture area (Lightshot's default), **Ctrl+Shift+5** = window, **Ctrl+Shift+3** = full screen.
They are stored in `AppSettings.Hotkeys` and can be changed with the recorders in Settings › Screenshots (Backspace turns a
shortcut off; recording temporarily releases the capture hotkeys so PrintScreen can be recorded on key-up).

Windows 11 (and Windows 10 with the accessibility option on) gives the Print Screen key to the Snipping Tool
("Use the Print screen key to open screen capture", registry `HKCU\Control Panel\Keyboard\PrintScreenKeyForSnippingEnabled = 1`).
ClipFox therefore:
- falls back to **Ctrl+Shift+4** when `RegisterHotKey(PrintScreen)` fails, shows a HUD and a note in Settings;
- also shows the hint once per launch when registration succeeded but the Snipping Tool setting is on (the system hook can still win);
- offers "Open Windows keyboard settings" (`ms-settings:easeofaccess-keyboard`). Turn the option **Off** and restart ClipFox.

## Saving

PNG / JPG (quality 60–100 %, default 90 %) / BMP; JPG and BMP are composited onto white. Auto-save folder default
`%USERPROFILE%\Pictures\ClipFox Screenshots` (created on demand). File-name template default
`Screenshot yyyy-MM-dd 'at' HH.mm.ss` with the Mac tokens (`yyyy yy MMMM MMM MM dd EEEE EEE HH hh mm ss SSS a`, `'literal'`).
Names are sanitised for Windows (no `\ / : * ? " < > |`, control/format characters, leading dots/tilde, trailing dots/spaces,
reserved device names such as `CON`, ≤ 180 characters). Auto-save never overwrites (`Name 2.png`, `Name 3.png`, … and
`FileMode.CreateNew` against races). In the Save dialog an existing file is replaced only after Windows' own overwrite prompt.

## Beautify

`BeautifyStyle` has the macOS fields (background kind + gradient start/end/angle or solid colour, padding, corner radius,
shadow radius/opacity/offset, outline width/colour, window frame, aspect, name, enabled). 19 presets: Aurora, Sunset, Ocean,
Midnight, Peach, Mint, Candy, Slate, Neon, Forest, Lavender, Paper, Mono, Clean White shadow, Transparent shadow,
macOS window — Sunset, **Window frame — Dark** (the Mac's "macOS window — Dark"), **Windows 11 window — Bloom** (new Windows 11
title bar with caption buttons) and Browser — Ocean. `BeautifyLayout.Compute` (Core, unit-tested): sizes in DIPs, output =
canvas × pixel scale, capped at 16,384 px per side and 128 MP. The WPF renderer builds a small element tree (gradient /
solid / transparent background, two `DropShadowEffect` passes, rounded clip, frame drawing, outline) and renders it with
`RenderTargetBitmap` at 96 DPI; any failure returns the input image. "Apply Beautify to every screenshot" (default off) and the
default style live in `AppSettings.BeautifyAutoApply` / `BeautifyDefaultStyleJson`.

## Upload and share by link

| Provider | Request | Link host |
|---|---|---|
| **Catbox — Free, no account (default)** | `POST https://catbox.moe/user/api.php`, multipart `reqtype=fileupload`, `fileToUpload` | `files.catbox.moe` (plain text) |
| Litterbox — free, temporary | `POST https://litterbox.catbox.moe/resources/internals/api.php`, `reqtype=fileupload`, `time=1h/12h/24h/72h`, `fileToUpload` | `litter.catbox.moe` |
| 0x0.st | `POST https://0x0.st`, `file`, optional `expires` (hours) and `secret` | `0x0.st` |
| Imgur | `POST https://api.imgur.com/3/image`, `Authorization: Client-ID <your own>`, `image`; JSON `data.link`, `data.deletehash` kept for remote delete | `i.imgur.com`, `imgur.com` |
| Custom | your https endpoint, configurable file field, JSON key path or plain text, optional extra header (value in Credential Manager) | any https host |

Engine (`UploadEngine`, Core): a fresh `SocketsHttpHandler` per request with `AllowAutoRedirect = false`, no cookies, no
decompression, 30 s connect and idle timeout (180 s total), request ≤ 25 MB (nothing is sent beyond), response ≤ 64 KB
(by `Content-Length` and while streaming), https only (plain http only for loopback, for tests), header names/values and
form fields validated against CR/LF/control characters, filenames sanitised (`[A-Za-z0-9._-]`, extension forced to the MIME
type). Redirects are followed manually (max 5): https only, no userinfo; same origin keeps headers; another host only
without the Authorization/custom header and only when the body is not re-sent (a 307/308 to another host is refused).
Returned links must be https, without userinfo, ≤ 2048 characters and on the provider's host. User-Agent `ClipFox/<version>`.

Consent: before the first upload to a host a dialog says *"Uploading sends this image to &lt;host&gt;. Anyone with the link can
view it. ClipFox is not affiliated with &lt;host operator&gt;."* with **Don't ask again for this host**. The check is enforced
inside `ImageUploadService.UploadAsync`: it refuses to send unless the host is remembered or the caller passes the fresh
one-shot `ConsentToken` from `Confirm()` for that same host (a newer confirmation or a provider change voids it). "Reset
upload notices" forgets remembered hosts.

History: last 200 uploads (url, provider, date, Imgur delete hash) in `%APPDATA%\ClipFox\uploads.json`, written atomically,
created with an ACL that grants only the current user (inheritance off). Remote delete exists for Imgur only; other entries can
be forgotten locally.

Share panel: link copied automatically, Copy link / Open, X, Facebook, Pinterest, VK, Reddit, LinkedIn, WhatsApp, Telegram,
Email (mailto, opened only on click) and Search similar (`https://lens.google.com/uploadbyurl?url=…`). All values are
percent-encoded with the RFC 3986 unreserved set.

### Why there is no prnt.sc / Lightshot upload

Lightshot's upload server (prntscr.com / prnt.sc) has no public API and no terms that allow third-party clients. Uploading
there would mean impersonating the Lightshot app and sending users' images to a service that never agreed to receive them.
ClipFox does not contact prnt.sc, prntscr.com or any Lightshot server; a unit test asserts no provider host contains them.
Uploading goes only to the provider the user chooses (Catbox by default, with the consent notice first).

## Privacy

- Nothing leaves the PC unless the user presses Upload, Share or Search similar (or the full-screen hotkey/Enter is set to
  "Upload"), and the per-host notice is shown first unless the user ticked "Don't ask again".
- Secrets (Imgur Client-ID, custom header value) are stored through `AppServices.Secrets` (Windows Credential Manager), never
  in `settings.json`. Settings shows only whether one is stored.
- Screenshots added to the history follow the history's own retention rules.
- Tests never touch the network: fake `HttpMessageHandler`s and an `HttpListener` on 127.0.0.1.

## Settings (`AppSettings.Screenshots.cs`)

`ScreenshotDefaultAction` (copy) · `ScreenshotFullScreenAction` (copy) · `ScreenshotWindowAction` (editor) ·
`ScreenshotFormat` (png) · `ScreenshotJpegQuality` (0.9) · `ScreenshotSaveFolder` ("" = Pictures\ClipFox Screenshots) ·
`ScreenshotNameTemplate` · `ScreenshotAskWhereToSave` (true) · `ScreenshotAddToHistory` (true) · `ScreenshotIncludeCursor`
(false) · `ScreenshotDelaySeconds` (0) · `ScreenshotDimOpacity` (0.45, 0…0.85) · `ScreenshotShowMagnifier` (true) ·
`ScreenshotRememberTool` (true) · `ScreenshotLastTool/Color/LineWidth/FontSize` · `BeautifyAutoApply` (false) ·
`BeautifyDefaultStyleJson` · `UploadProvider` (catbox; "off" disables) · `UploadEndpoint` · `UploadFieldName` (file) ·
`UploadResponseKey` · `UploadHeaderName` (Authorization) · `UploadZeroExpiresHours` (0) · `UploadZeroSecret` (true) ·
`UploadLitterboxTime` (24h) · `UploadConsentHosts`. Credential Manager names: `upload.imgurClientID`, `upload.customHeader`.

## Manual test list (Windows)

Run on Windows 10 and 11, ideally with two monitors at different scale factors (e.g. 100 % and 150 %).

1. PrtScn: overlays cover every monitor exactly (no gap, no offset, taskbar covered); the frozen image is sharp (no blur at 150 %).
2. Windows 11 with the Snipping Tool option on: HUD explains the setting; Ctrl+Shift+4 works; after turning it off and restarting, PrtScn works.
3. Drag on monitor 2 (150 %): badge shows physical pixels; loupe colour matches; crop is pixel exact (compare with a known pattern).
4. Handles resize, Shift keeps ratio, border/inside drag moves, arrows / Shift+arrows nudge 1 / 10 px, Ctrl+A selects the monitor.
5. Ctrl held on mouse-up copies instantly; Esc and right-click cancel; Enter runs the default action.
6. Every tool: pen smoothness, line/arrow 45°, ellipse Alt filled + Shift circle, marker, text (Enter/Shift+Enter/Esc, edit by double-click),
   steps renumber after delete, pixelate/blur cover the right pixels in the saved file, eyedropper copies hex; undo/redo; colour hex; widths.
7. Flattened output at 150 % has annotations exactly where drawn (compare saved PNG with the overlay).
8. Action bar flips above/inside near the screen bottom; toolbar flips left near the right edge; tooltips appear above the overlay.
9. Save: dialog cancel returns to the editor; auto-save names `Screenshot … 2.png` when the file exists; JPG quality; BMP.
10. Print dialog cancel returns to the editor; printing fits the page.
11. Upload (Catbox default): consent dialog names catbox.moe; "Don't ask again" persists; link copied; HUD; share buttons open the right pages;
    Search similar opens Google Lens; Litterbox durations; 0x0.st; Imgur with your Client-ID + delete; custom endpoint with header.
12. Beautify popover: presets, sliders, live preview; output has rounded corners, shadow, frames (light/dark/Windows 11/browser); transparent preset keeps alpha in PNG.
13. Pin: appears at the same place/size, drag, wheel zoom, double-click/Esc close, context menu.
14. Window mode (Ctrl+Shift+5): highlight follows the window under the mouse (no invisible borders, cloaked UWP windows ignored); click selects.
15. Full-screen mode (Ctrl+Shift+3) with copy/save/upload/editor actions.
16. Delay 3/5/10 s countdown; Esc and re-pressing the hotkey cancel.
17. Include cursor on/off; dim opacity; magnifier off; add-to-history off.
18. Alt+Tab or Win+D during a capture cancels it (no stale topmost overlay).
19. Settings: hotkey recorders (incl. PrintScreen on key-up, Backspace = off, Restore defaults), folder browse/open, template preview,
    upload provider fields, secrets Save/Remove, Test upload, history Copy/Open/Delete/Forget/Clear.
20. `%APPDATA%\ClipFox\uploads.json` ACL: only the current user (`icacls`).
