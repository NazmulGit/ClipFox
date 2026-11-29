using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>Global hotkeys. Names are free-form ("captureArea", "activate", …); registering a name again replaces it.</summary>
public interface IHotkeyService
{
    /// <summary>Registers <paramref name="key"/> globally; false when another app owns the combination (a warning is shown in Settings).</summary>
    bool Register(string name, Hotkey key, Action handler);
    void Unregister(string name);
}

/// <summary>Clipboard image helpers for the Screenshot agent. Both tag the write as ClipFox's own (not re-captured).</summary>
public interface IPasteService
{
    /// <summary>Puts PNG + CF_DIB/CF_DIBV5 on the clipboard.</summary>
    void CopyImage(byte[] png);
    /// <summary>CopyImage, then Ctrl+V into the foreground window.</summary>
    void PasteImage(byte[] png);
}

/// <summary>
/// Service locator shared by the app and the Screenshot agent. Set up by <c>App.OnStartup</c>; safe defaults exist
/// before that (in-memory store, default settings) so headless code paths never see nulls.
/// </summary>
public static class AppServices
{
    public static ClipStore Store { get; set; } = ClipStore.InMemory();
    public static AppSettings Settings { get; set; } = new();
    public static IHotkeyService? Hotkeys { get; set; }
    public static IPasteService? Paste { get; set; }
    /// <summary>Windows Credential Manager backed secrets: <c>Secrets.Get/Set/Delete(name)</c> (target "ClipFox/&lt;name&gt;").</summary>
    public static ISecretStore Secrets { get; set; } = new CredentialManagerSecretStore();
    /// <summary>Shows a short HUD toast (any thread).</summary>
    public static Action<string> ShowMessage { get; set; } = _ => { };
    /// <summary>Opens Settings at a tab ("General", "Quick Paste", "Hotkeys", "Screenshots", "Security", "Sync", "Appearance", "Advanced", "About").</summary>
    public static Action<string?> ShowSettings { get; set; } = _ => { };

    /// <summary>Windows-only UI preferences (app-settings.json).</summary>
    public static UiSettings Ui { get; set; } = new();

    /// <summary>Raised on the UI thread after settings change (theme, popup, hotkeys…).</summary>
    public static event Action? SettingsChanged;

    internal static VaultService Vault { get; set; } = null!;
    internal static PasteService? PasteImpl => Paste as PasteService;
    internal static ClipboardMonitor? Monitor { get; set; }
    internal static SyncService? Sync { get; set; }
    internal static HotkeyService? HotkeyImpl => Hotkeys as HotkeyService;

    /// <summary>Adds a screenshot to the clip history (as the Mac app: description "Screenshot W×H", source "screenshot").</summary>
    public static void AddScreenshotToHistory(byte[] png, int width, int height)
    {
        if (png is not { Length: > 0 }) return;
        var store = Store;
        var desc = $"Screenshot {width}×{height}";
        Task.Run(() =>
        {
            try
            {
                store.AddClip(new[] { new ClipFormat(ClipTypes.Png, png) }, desc, "screenshot", ClipConstants.TopLevelParent,
                    new AddOptions { AllowDuplicates = true });
            }
            catch (Exception ex) { Log.Error("Adding screenshot to history failed", ex); }
        });
    }

    // ------------------------------------------------------------------ settings persistence

    private static DispatcherTimer? _uiSaveTimer;

    /// <summary>Saves app-settings.json shortly (coalesces bursts of counter updates).</summary>
    public static void SaveUiSoon()
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null) { Ui.Save(); return; }
        if (!d.CheckAccess()) { d.BeginInvoke(SaveUiSoon); return; }
        _uiSaveTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) =>
        {
            _uiSaveTimer!.Stop();
            Ui.Save();
        }, d);
        _uiSaveTimer.Stop();
        _uiSaveTimer.Start();
    }

    public static void FlushUi()
    {
        _uiSaveTimer?.Stop();
        Ui.Save();
    }

    /// <summary>Saves both settings files and tells every window to re-apply.</summary>
    public static void SaveSettings()
    {
        try { Settings.Save(); } catch (Exception ex) { Log.Error("Saving settings.json failed", ex); }
        Ui.Save();
        SettingsChanged?.Invoke();
    }

    // ------------------------------------------------------------------ popup auto-hide suppression

    private static int _suppressAutoHide;

    /// <summary>True while a modal dialog/prompt opened from Quick Paste is up (the popup must not hide on deactivate).</summary>
    public static bool IsPopupAutoHideSuppressed => _suppressAutoHide > 0;

    public static IDisposable SuppressPopupAutoHide()
    {
        _suppressAutoHide++;
        return new Releaser();
    }

    private sealed class Releaser : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            _suppressAutoHide = Math.Max(0, _suppressAutoHide - 1);
        }
    }
}
