// ScreenshotService.cs — public entry points used by the App agent (tray menu, startup, settings) and the global
// capture hotkeys. Flow: hotkey → optional countdown → freeze every monitor (ScreenCapture) → overlays
// (CaptureSession) or, for the full-screen hotkey with a non-editor action, straight to the output.
// See windows/docs/SCREENSHOTS.md.
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipFox.App.Services;
using ClipFox.Core;
using ClipFox.Core.Upload;
using Microsoft.Win32;

namespace ClipFox.App.Screenshot;

public static class ScreenshotService
{
    public const string AreaHotkey = "captureArea", WindowHotkey = "captureWindow", FullScreenHotkey = "captureFullScreen";
    public static readonly IReadOnlyList<string> HotkeyNames = [AreaHotkey, WindowHotkey, FullScreenHotkey];

    /// <summary>Defaults: PrintScreen (Lightshot), Ctrl+Shift+5 window, Ctrl+Shift+3 full screen.</summary>
    public static readonly IReadOnlyDictionary<string, Hotkey> DefaultHotkeys = new Dictionary<string, Hotkey>
    {
        [AreaHotkey] = new(HotkeyModifiers.None, 0x2C),
        [WindowHotkey] = new(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, '5'),
        [FullScreenHotkey] = new(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, '3'),
    };

    /// <summary>Used when PrintScreen cannot be registered (Windows 11 gives it to the Snipping Tool by default).</summary>
    public static readonly Hotkey AreaFallback = new(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, '4');

    static bool _initialized;
    static CaptureSession? _session;
    static CaptureCountdown? _countdown;
    static bool _suspended;
    static bool _prtScnHintShown;
    static readonly Dictionary<string, string> _problems = [];
    static readonly Dictionary<string, Hotkey> _active = [];

    /// <summary>Hotkey name → problem text (shown in Settings › Screenshots).</summary>
    public static IReadOnlyDictionary<string, string> HotkeyProblems => _problems;
    /// <summary>Hotkey name → the key actually registered (may be the PrtScn fallback).</summary>
    public static IReadOnlyDictionary<string, Hotkey> ActiveHotkeys => _active;
    public static event Action? HotkeysChanged;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        ScreenshotNative.EnsurePerMonitorV2();
        RegisterHotkeys();
    }

    public static void CaptureArea() => Start(CaptureMode.Area, fromHotkey: false);
    public static void CaptureWindow() => Start(CaptureMode.Window, fromHotkey: false);
    public static void CaptureFullScreen() => Start(CaptureMode.FullScreen, fromHotkey: false);

    // ───────────── hotkeys ─────────────

    public static Hotkey ConfiguredHotkey(string name)
    {
        var s = AppServices.Settings;
        if (s.Hotkeys is { } map && map.TryGetValue(name, out var h)) return h; // empty = turned off by the user
        return DefaultHotkeys.TryGetValue(name, out var d) ? d : default;
    }

    public static void SetHotkey(string name, Hotkey key)
    {
        var s = AppServices.Settings;
        s.Hotkeys ??= [];
        s.Hotkeys[name] = key;
        ScreenshotOutput.SaveSettings();
        RegisterHotkeys();
    }

    public static void RestoreDefaultHotkeys()
    {
        var s = AppServices.Settings;
        s.Hotkeys ??= [];
        foreach (var (k, v) in DefaultHotkeys) s.Hotkeys[k] = v;
        ScreenshotOutput.SaveSettings();
        RegisterHotkeys();
    }

    public static void RegisterHotkeys()
    {
        var svc = AppServices.Hotkeys;
        _problems.Clear();
        _active.Clear();
        if (svc is null)
        {
            foreach (var n in HotkeyNames) _problems[n] = "Global shortcuts are not available.";
            HotkeysChanged?.Invoke();
            return;
        }
        foreach (var name in HotkeyNames)
        {
            try { svc.Unregister(name); } catch (Exception e) when (e is InvalidOperationException or ArgumentException) { }
        }
        if (_suspended) { HotkeysChanged?.Invoke(); return; }

        foreach (var name in HotkeyNames)
        {
            var key = ConfiguredHotkey(name);
            if (key.VirtualKey == 0) continue; // turned off
            var mode = name switch { WindowHotkey => CaptureMode.Window, FullScreenHotkey => CaptureMode.FullScreen, _ => CaptureMode.Area };
            Action handler = () => OnHotkey(mode);
            bool ok;
            try { ok = svc.Register(name, key, handler); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { ok = false; }
            if (ok)
            {
                _active[name] = key;
                if (name == AreaHotkey && IsPrintScreen(key) && SnippingToolOwnsPrintScreen()) ShowPrintScreenHint(registered: true);
                continue;
            }
            if (name == AreaHotkey && IsPrintScreen(key))
            {
                var fallbackOk = false;
                try { fallbackOk = svc.Register(name, AreaFallback, handler); }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException) { }
                if (fallbackOk)
                {
                    _active[name] = AreaFallback;
                    _problems[name] = $"PrintScreen is taken by Windows, so {AreaFallback} is used instead. " + PrintScreenAdvice;
                    ShowPrintScreenHint(registered: false);
                    continue;
                }
            }
            _problems[name] = $"{key} is already used by Windows or another app. Choose another shortcut.";
        }
        HotkeysChanged?.Invoke();
    }

    public const string PrintScreenAdvice =
        "To use PrintScreen for ClipFox, open Windows Settings › Accessibility › Keyboard and turn off “Use the Print screen key to open screen capture”, then restart ClipFox.";

    static bool IsPrintScreen(Hotkey k) => k.VirtualKey == 0x2C && k.Modifiers == HotkeyModifiers.None;

    /// <summary>HKCU\Control Panel\Keyboard\PrintScreenKeyForSnippingEnabled = 1 means Windows opens the Snipping Tool on PrtScn
    /// (the Windows 11 default since 2023), which can win over RegisterHotKey.</summary>
    public static bool SnippingToolOwnsPrintScreen()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
            return k?.GetValue("PrintScreenKeyForSnippingEnabled") is int v && v == 1;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { return false; }
    }

    static void ShowPrintScreenHint(bool registered)
    {
        if (_prtScnHintShown) return;
        _prtScnHintShown = true;
        var msg = registered
            ? "If PrintScreen opens the Snipping Tool instead of ClipFox: " + PrintScreenAdvice
            : $"PrintScreen is used by Windows, so ClipFox uses {AreaFallback}. " + PrintScreenAdvice;
        Dispatch(() => ScreenshotOutput.Hud(msg));
    }

    /// <summary>Temporarily releases the capture hotkeys (while a shortcut recorder listens).</summary>
    internal static void SuspendHotkeys() { _suspended = true; RegisterHotkeys(); }
    internal static void ResumeHotkeys() { _suspended = false; RegisterHotkeys(); }

    static void OnHotkey(CaptureMode mode) => Dispatch(() => Start(mode, fromHotkey: true));

    static void Dispatch(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) a(); else d.BeginInvoke(a);
    }

    // ───────────── capture flow ─────────────

    static void Start(CaptureMode mode, bool fromHotkey)
    {
        var d = Application.Current?.Dispatcher;
        if (d is not null && !d.CheckAccess()) { d.BeginInvoke(() => Start(mode, fromHotkey)); return; }
        if (_countdown is not null) { _countdown.Cancel(); return; } // pressing a capture key again cancels the countdown
        if (_session is not null) return;                            // already capturing
        Initialize();

        var delay = ScreenshotFormats.SanitizeDelay(AppServices.Settings.ScreenshotDelaySeconds);
        if (delay > 0)
        {
            _countdown = new CaptureCountdown(delay, () => { _countdown = null; CaptureNow(mode); }, () => _countdown = null);
            _countdown.Show();
            _countdown.Activate();
            return;
        }
        if (fromHotkey) CaptureNow(mode);
        else
        {
            // From a menu: let the menu fade out so it is not in the snapshot.
            var t = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(250) };
            t.Tick += (_, _) => { t.Stop(); CaptureNow(mode); };
            t.Start();
        }
    }

    static void CaptureNow(CaptureMode mode)
    {
        if (_session is not null) return;
        List<MonitorSnapshot> snaps;
        try { snaps = ScreenCapture.CaptureAll(AppServices.Settings.ScreenshotIncludeCursor); }
        catch (Exception e) when (e is OutOfMemoryException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            ScreenshotOutput.Hud("The screen could not be captured: " + e.Message);
            return;
        }
        if (snaps.Count == 0)
        {
            ScreenshotOutput.Hud("The screen could not be captured (is a secure desktop or a protected window active?).");
            return;
        }

        if (mode == CaptureMode.FullScreen)
        {
            var action = ScreenshotActions.Sanitize(AppServices.Settings.ScreenshotFullScreenAction, ScreenshotActions.Copy);
            if (action != ScreenshotActions.Editor)
            {
                DirectFullScreen(ScreenCapture.UnderCursor(snaps)!, action);
                return;
            }
        }

        IReadOnlyList<WindowInfo> windows = [];
        if (mode == CaptureMode.Window)
        {
            try { windows = ScreenCapture.Windows(); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
        var session = new CaptureSession(snaps, windows, mode);
        _session = session;
        session.Ended += () => { if (ReferenceEquals(_session, session)) _session = null; };
        try { session.Start(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _session = null;
            ScreenshotOutput.Hud("The capture overlay could not be shown: " + e.Message);
        }
    }

    /// <summary>Full-screen hotkey with copy / save / upload: no overlay, the whole monitor under the mouse.</summary>
    static void DirectFullScreen(MonitorSnapshot snap, string action)
    {
        BitmapSource image = snap.Bitmap;
        var s = AppServices.Settings;
        if (s.BeautifyAutoApply) image = BeautifyRenderer.Render(image, snap.Scale, s.GetBeautifyDefaultStyle() with { Enabled = true });
        byte[] png;
        try { png = ScreenshotOutput.EncodePng(image); }
        catch (Exception e) when (e is InvalidOperationException or OutOfMemoryException)
        {
            ScreenshotOutput.Hud("The screenshot could not be encoded: " + e.Message);
            return;
        }
        switch (action)
        {
            case ScreenshotActions.Save:
                try
                {
                    var path = s.ScreenshotAskWhereToSave ? ScreenshotOutput.SaveWithDialog(image, png) : ScreenshotOutput.AutoSave(image, png);
                    if (path is null) return;
                    ScreenshotOutput.AddToHistory(png, image.PixelWidth, image.PixelHeight);
                    ScreenshotOutput.Hud("Saved to " + System.IO.Path.GetFileName(path));
                }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    ScreenshotOutput.Hud("Could not save the screenshot: " + e.Message);
                }
                break;
            case ScreenshotActions.Upload:
                ScreenshotOutput.AddToHistory(png, image.PixelWidth, image.PixelHeight);
                SharePanel.Open(image, png, ShareIntent.Upload, snap.WorkArea);
                break;
            default:
                ScreenshotOutput.Copy(png, image);
                ScreenshotOutput.AddToHistory(png, image.PixelWidth, image.PixelHeight);
                ScreenshotOutput.Hud("Full-screen screenshot copied");
                break;
        }
    }
}
