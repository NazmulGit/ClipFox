using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.App.Screenshot;
using ClipFox.App.Services;
using ClipFox.App.UI;
using ClipFox.Core;

namespace ClipFox.App;

/// <summary>
/// Wires the services (see docs/APP.md): settings → store → theme → message window → hotkeys → paste → vault →
/// clipboard monitor → sync → Quick Paste → tray → hotkey registration → screenshots → sticky notes → first run.
/// </summary>
public partial class App : Application
{
    internal bool StartInBackground { get; init; }
    internal SingleInstance? Instance { get; init; }

    private MessageWindow? _window;
    private HotkeyService? _hotkeys;
    private ClipboardMonitor? _monitor;
    private TrayIcon? _tray;
    private QuickPasteWindow? _popup;
    private DispatcherTimer? _retentionTimer;
    private bool _exiting;

    public static new App? Current => Application.Current as App;

    internal QuickPasteWindow Popup => _popup ??= new QuickPasteWindow();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 1. settings + store
        try { Paths.EnsureDataDir(); }
        catch (Exception ex)
        {
            Log.Error("Data folder unavailable", ex);
            MessageBox.Show($"ClipFox can't create its data folder:\n{Paths.DataDir}\n\n{ex.Message}", "ClipFox", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        AppServices.Settings = AppSettings.Load(Paths.SettingsPath);
        AppServices.Ui = UiSettings.Load(Paths.UiSettingsPath);
        Log.SetFileLogging(AppServices.Ui.DiagnosticLogging); // G7 R6
        try
        {
            AppServices.Store = new ClipStore(Paths.DatabasePath);
        }
        catch (Exception ex)
        {
            Log.Error("Opening the database failed", ex);
            MessageBox.Show($"ClipFox can't open its database:\n{Paths.DatabasePath}\n\n{ex.Message}\n\nClose other copies of ClipFox, or move the file away to start fresh.",
                "ClipFox", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        AppServices.ShowMessage = msg => HudWindow.Toast(msg);
        AppServices.ShowSettings = tab => Dispatcher.BeginInvoke(() => SettingsWindow.ShowTab(tab));
        ThemeManager.Initialize();
        DragOut.PurgeAll();

        // 2. services on the hidden message window
        _window = new MessageWindow();
        _hotkeys = new HotkeyService(_window);
        AppServices.Hotkeys = _hotkeys;
        AppServices.Paste = new PasteService(_window.Handle);
        AppServices.Vault = new VaultService();
        _monitor = new ClipboardMonitor(_window);
        AppServices.Monitor = _monitor;
        _monitor.ApplySettings();
        AppServices.Sync = new SyncService();

        // 3. UI
        _popup = new QuickPasteWindow();
        _tray = new TrayIcon();
        AppServices.Store.Changed += (_, _) => Dispatcher.BeginInvoke(StickyNotes.OnStoreChanged, DispatcherPriority.Background);
        // Deleted clips release their cached virtual files: one bounded sweep 30 s after the last change.
        _vfSweep.Tick += (_, _) => { _vfSweep.Stop(); ClipboardMonitor.SweepVirtualFiles(); };
        AppServices.Store.Changed += (_, _) => Dispatcher.BeginInvoke(() => { _vfSweep.Stop(); _vfSweep.Start(); });
        AppServices.Vault.Changed += () => Dispatcher.BeginInvoke(StickyNotes.OnVaultChanged);
        AppServices.SettingsChanged += OnSettingsChanged;

        // 4. hotkeys + screenshots
        try { ScreenshotService.Initialize(); }
        catch (Exception ex) { Log.Error("Screenshot service failed to initialize", ex); }
        RegisterHotkeys(showWarnings: true);

        // 5. desktop notes, retention, first run
        StickyNotes.Restore();
        RunRetention();
        _retentionTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _retentionTimer.Tick += (_, _) => RunRetention();
        _retentionTimer.Start();

        Instance?.ListenForActivation(() => Dispatcher.BeginInvoke(() => ShowQuickPaste()));
        SessionEnding += (_, _) => Cleanup();

        FirstRun();
    }

    private void FirstRun()
    {
        var ui = AppServices.Ui;
        if (!ui.FirstRunDone)
        {
            if (AppServices.Settings.StartWithWindows) StartupRegistration.Set(true);
            ui.FirstRunDone = true;
            ui.Save();
            var hk = HotkeyService.Format(AppServices.Settings.GetHotkey("activate"));
            HudWindow.Toast($"ClipFox is running in the notification area. Copy anything, then press {hk} to paste it again.", "Welcome to ClipFox", 7);
        }
        else
        {
            StartupRegistration.RefreshPathIfPresent();
            if (!StartInBackground)
                HudWindow.Toast($"ClipFox is running. Press {HotkeyService.Format(AppServices.Settings.GetHotkey("activate"))} for Quick Paste.");
        }

        if (!ui.HistoryImportOffered && File.Exists(Paths.ImportDatabasePath))
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(StartInBackground ? 20 : 3) };
            timer.Tick += (_, _) => { timer.Stop(); OfferHistoryImport(); };
            timer.Start();
        }
    }

    internal async void OfferHistoryImport(bool manual = false)
    {
        var ui = AppServices.Ui;
        ui.HistoryImportOffered = true;
        AppServices.SaveUiSoon();
        string? path = Paths.ImportDatabasePath;
        if (manual)
        {
            // Settings button: default location, or pick another database file (e.g. a portable install).
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose the clipboard history database to import",
                Filter = "Clipboard history database (*.db)|*.db|All files (*.*)|*.*",
                InitialDirectory = Directory.Exists(Path.GetDirectoryName(path)) ? Path.GetDirectoryName(path) : null,
                FileName = File.Exists(path) ? Path.GetFileName(path) : "",
            };
            path = dlg.ShowDialog() == true ? dlg.FileName : null;
            if (path is null) return;
        }
        else if (!File.Exists(path)) return;

        // Explicit choice at import time (ImportPlan): the custom-format box starts unchecked and does not follow the
        // live "Keep all clipboard formats" setting.
        var keepCustom = new CheckBox
        {
            Content = new TextBlock { Text = ImportPlan.CustomFormatsOptInLabel, TextWrapping = TextWrapping.Wrap },
            IsChecked = ImportPlan.CustomFormatsOptInDefault,
            Margin = new Thickness(0, 4, 0, 4),
        };
        var optIn = new StackPanel();
        optIn.Children.Add(keepCustom);
        optIn.Children.Add(new TextBlock { Text = ImportPlan.CustomFormatsOptInHint, TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(22, 0, 0, 0) });
        if (!Dialogs.Custom(null, ImportPlan.ConfirmTitle, manual ? ImportPlan.ConfirmChosenMessage : ImportPlan.ConfirmFoundMessage,
                optIn, LegacyNames.ImportFromLabel.TrimEnd('…'), cancel: manual ? "Cancel" : "Not now")) return;
        bool keepCustomFormats = keepCustom.IsChecked == true;

        var store = AppServices.Store;
        var excluded = AppServices.Settings.ExcludedFormatList;
        using var cts = new CancellationTokenSource();
        var progress = Dialogs.Progress(ImportPlan.ProgressTitle, ImportPlan.ProgressMessage, ImportPlan.CancelLabel, () => cts.Cancel());
        try
        {
            var r = await Task.Run(() => ImportPlan.Run(path, store, new ImportChoice(keepCustomFormats), excluded, cts.Token));
            progress.Close();
            HudWindow.Toast(ImportPlan.ResultMessage(r), ImportPlan.ResultTitle, 8);
            Log.Info($"History import: {r.ClipsImported} imported, {r.GroupsCreated} groups, {r.Duplicates} duplicates, {r.Skipped} skipped, cancelled {r.Cancelled}, custom formats {keepCustomFormats}");
        }
        catch (Exception ex)
        {
            progress.Close();
            // Type name only: the exception text may contain the chosen path.
            Log.Warn($"History import failed: {ex.GetType().Name}");
            Dialogs.Info(null, ImportPlan.FailureTitle, ImportPlan.FailureMessage(ex));
        }
    }

    // ------------------------------------------------------------------ hotkeys

    internal void RegisterHotkeys(bool showWarnings = false)
    {
        if (_hotkeys is null || _hotkeysSuspended) return;
        var s = AppServices.Settings;
        RegisterOne("activate", s.GetHotkey("activate"), () => ShowQuickPaste());
        RegisterOne("textOnlyPaste", s.GetHotkey("textOnlyPaste"), () => { _ = AppServices.PasteImpl?.TextOnlyPasteAsync(); });
        RegisterOne("newStickyNote", s.GetHotkey("newStickyNote"), ClipActions.NewStickyNote);
        RegisterOne("saveClipboard", s.GetHotkey("saveClipboard"), () => { _ = _monitor?.SaveCurrentClipboardAsync(); AppServices.ShowMessage("Clipboard saved"); });
        RegisterClipHotkeys();
        try { ScreenshotService.RegisterHotkeys(); }
        catch (Exception ex) { Log.Error("Screenshot hotkeys failed", ex); }

        if (showWarnings && _hotkeys.Failures.Count > 0)
        {
            var names = string.Join(", ", _hotkeys.Failures.Select(f => HotkeyService.Format(f.Value.Key)));
            HudWindow.Toast($"{names} {(_hotkeys.Failures.Count == 1 ? "is" : "are")} already used by another app. Choose another shortcut in Settings › Hotkeys.",
                "Shortcut unavailable", 8);
        }
    }

    private void RegisterOne(string name, Hotkey key, Action handler)
    {
        if (_hotkeys is null) return;
        if (key.IsEmpty) { _hotkeys.Unregister(name); return; }
        _hotkeys.Register(name, key, handler);
    }

    /// <summary>Global per-clip / per-group hotkeys ("clip.&lt;id&gt;").</summary>
    internal void RegisterClipHotkeys()
    {
        if (_hotkeys is null) return;
        _hotkeys.UnregisterWhere(n => n.StartsWith("clip.", StringComparison.Ordinal));
        try
        {
            foreach (var c in AppServices.Store.ClipsWithShortcuts().Where(c => c.GlobalShortcut).Take(200))
            {
                if (HotkeyService.DecodeClipShortcut(c.Shortcut) is not { } hk) continue;
                long id = c.Id;
                bool group = c.IsGroup;
                _hotkeys.Register($"clip.{id}", hk, () =>
                {
                    if (group) ShowQuickPaste(id);
                    else _ = ClipActions.Paste(new[] { id }, null, null, Native.GetForegroundWindow());
                });
            }
        }
        catch (Exception ex) { Log.Error("Registering clip hotkeys failed", ex); }
    }

    private bool _hotkeysSuspended;

    /// <summary>Releases every global hotkey (while a shortcut recorder is listening).</summary>
    internal void SuspendHotkeys()
    {
        if (_hotkeys is null || _hotkeysSuspended) return;
        _hotkeysSuspended = true;
        _hotkeys.UnregisterWhere(_ => true);
    }

    internal void ResumeHotkeys()
    {
        if (!_hotkeysSuspended) return;
        _hotkeysSuspended = false;
        RegisterHotkeys();
    }

    internal void ShowQuickPaste(long? group = null)
    {
        if (group is null) Popup.Toggle();
        else Popup.ShowPopup(group);
    }

    private void OnSettingsChanged()
    {
        _monitor?.ApplySettings();
        AppServices.Sync?.ApplySettings();
        ThemeManager.Apply();
    }

    private readonly DispatcherTimer _vfSweep = new() { Interval = TimeSpan.FromSeconds(30) };

    private static void RunRetention()
    {
        ClipboardMonitor.SweepVirtualFiles();
        var (max, days) = AppServices.Settings.Retention;
        if (max is null && days is null) return;
        Task.Run(() =>
        {
            try { AppServices.Store.ApplyRetention(max, days); }
            catch (Exception ex) { Log.Error("Retention failed", ex); }
        });
    }

    // ------------------------------------------------------------------ errors / exit

    private int _uiErrors;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.WriteCrash("UI thread", e.Exception);
        _uiErrors++;
        if (_uiErrors <= 20)
        {
            e.Handled = true; // keep the clipboard history running
            try { HudWindow.Toast("Something went wrong. Details were written to the log."); } catch { }
        }
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        Cleanup();
        Shutdown(0);
    }

    private bool _cleaned;

    private void Cleanup()
    {
        if (_cleaned) return;
        _cleaned = true;
        try { StickyNotes.SaveAllForExit(); } catch { }
        try { AppServices.FlushUi(); } catch { }
        try { AppServices.Settings.Save(); } catch { }
        try { AppServices.Vault?.Dispose(); } catch { }
        try { _monitor?.Dispose(); } catch { }
        try { _hotkeys?.Dispose(); } catch { }
        try { AppServices.Sync?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _window?.Dispose(); } catch { }
        try { ThemeManager.Shutdown(); } catch { }
        try { AppServices.Store.Dispose(); } catch { }
        DragOut.PurgeAll();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        base.OnExit(e);
    }
}
