using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.Screenshot;
using ClipFox.App.Services;
using ClipFox.Core;
using Microsoft.Win32;

namespace ClipFox.App.UI;

/// <summary>Settings (Windows 11 style: navigation list + cards). Every change applies and saves immediately.</summary>
internal sealed partial class SettingsWindow : Window
{
    private static SettingsWindow? _instance;
    private static readonly string[] Tabs = { "General", "Quick Paste", "Hotkeys", "Screenshots", "Security", "Sync", "Appearance", "Advanced", "Diagnostics", "About" };
    private static readonly string[] TabGlyphs = { "", "", "", "", "", "", "", "", "\uE9D9", "" };

    private readonly ListBox _nav;
    private readonly ScrollViewer _content;
    private readonly DispatcherTimer _saveTimer;
    private ScreenshotSettingsPage? _screenshotPage;
    private TextBlock? _syncStatus;

    private void OnSyncStatusChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (_syncStatus is not null && AppServices.Sync is { } s) _syncStatus.Text = s.StatusText;
    });

    public static void ShowTab(string? tab)
    {
        _instance ??= new SettingsWindow();
        _instance.Select(tab ?? "General");
        _instance.ShowAndActivate();
    }

    private SettingsWindow()
    {
        ThemeManager.Attach(this);
        Title = "ClipFox Settings";
        Width = 880; Height = 640; MinWidth = 640; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _nav = new ListBox { Width = 210, Margin = new Thickness(8, 12, 0, 12) };
        for (int i = 0; i < Tabs.Length; i++)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = TabGlyphs[i], Style = (Style)FindResource("Icon"), Margin = new Thickness(4, 0, 12, 0) });
            sp.Children.Add(new TextBlock { Text = Tabs[i], VerticalAlignment = VerticalAlignment.Center });
            _nav.Items.Add(new ListBoxItem { Content = sp, Tag = Tabs[i], Padding = new Thickness(8, 7, 8, 7) });
        }
        _nav.SelectionChanged += (_, _) => { if (_nav.SelectedItem is ListBoxItem li) Build((string)li.Tag); };
        _content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(24, 16, 24, 24) };
        var dock = new DockPanel();
        DockPanel.SetDock(_nav, Dock.Left);
        dock.Children.Add(_nav);
        dock.Children.Add(_content);
        Content = dock;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); AppServices.SaveSettings(); };
        Closed += (_, _) => { if (_saveTimer.IsEnabled) { _saveTimer.Stop(); AppServices.SaveSettings(); } _instance = null; };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && Keyboard.FocusedElement is not HotkeyRecorder { IsRecording: true }) Close(); };
        if (AppServices.HotkeyImpl is { } hk) hk.Changed += OnHotkeysChanged;
        if (AppServices.Sync is { } sy) { sy.StatusChanged += OnSyncStatusChanged; Closed += (_, _) => sy.StatusChanged -= OnSyncStatusChanged; }
        Closed += (_, _) => { if (AppServices.HotkeyImpl is { } h) h.Changed -= OnHotkeysChanged; };
        CaptureDiagnostics.Changed += OnDiagnosticsChanged;
        Closed += (_, _) => CaptureDiagnostics.Changed -= OnDiagnosticsChanged;
    }

    private void OnHotkeysChanged()
    {
        if ((_nav.SelectedItem as ListBoxItem)?.Tag as string == "Hotkeys") Dispatcher.BeginInvoke(() => Build("Hotkeys"));
    }

    private void Select(string tab)
    {
        var item = _nav.Items.OfType<ListBoxItem>().FirstOrDefault(i => string.Equals((string)i.Tag, tab, StringComparison.OrdinalIgnoreCase))
            ?? (ListBoxItem)_nav.Items[0];
        if (_nav.SelectedItem == item) Build((string)item.Tag); else _nav.SelectedItem = item;
    }

    private void Changed() { _saveTimer.Stop(); _saveTimer.Start(); }

    // ================================================================== builders

    private StackPanel Page(string title)
    {
        var p = new StackPanel { MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Stretch };
        p.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Heading") });
        _content.Content = p;
        _content.ScrollToTop();
        return p;
    }

    private void Section(Panel p, string header) =>
        p.Children.Add(new TextBlock { Text = header, Style = (Style)FindResource("SectionHeader") });

    private void Note(Panel p, string text) =>
        p.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Secondary"), Margin = new Thickness(2, 4, 0, 8) });

    /// <summary>Windows 11 settings card: title + description on the left, control on the right.</summary>
    private Border Row(Panel p, string title, string? description, UIElement control)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        text.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(description))
            text.Children.Add(new TextBlock { Text = description, Style = (Style)FindResource("Secondary"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0) });
        g.Children.Add(text);
        if (control is FrameworkElement fe) { fe.VerticalAlignment = VerticalAlignment.Center; }
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        var card = new Border { Style = (Style)FindResource("Card"), Child = g };
        p.Children.Add(card);
        return card;
    }

    private CheckBox Toggle(Panel p, string title, string? description, bool value, Action<bool> set)
    {
        var cb = new CheckBox { IsChecked = value, Margin = new Thickness(0) };
        cb.Click += (_, _) => { set(cb.IsChecked == true); Changed(); };
        Row(p, title, description, cb);
        return cb;
    }

    private ComboBox Choice<T>(Panel p, string title, string? description, IReadOnlyList<(string Label, T Value)> options, T current, Action<T> set)
    {
        var cb = new ComboBox { MinWidth = 180 };
        foreach (var o in options) cb.Items.Add(o.Label);
        int idx = options.ToList().FindIndex(o => EqualityComparer<T>.Default.Equals(o.Value, current));
        cb.SelectedIndex = Math.Max(0, idx);
        cb.SelectionChanged += (_, _) => { if (cb.SelectedIndex >= 0) { set(options[cb.SelectedIndex].Value); Changed(); } };
        Row(p, title, description, cb);
        return cb;
    }

    private TextBox Text(Panel p, string title, string? description, string value, Action<string> set, double width = 260)
    {
        var tb = new TextBox { Text = value, Width = width };
        tb.LostFocus += (_, _) => { set(tb.Text); Changed(); };
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { set(tb.Text); Changed(); } };
        Row(p, title, description, tb);
        return tb;
    }

    private TextBox Number(Panel p, string title, string? description, long value, long min, long max, Action<long> set)
    {
        var tb = new TextBox { Text = value.ToString(), Width = 100, HorizontalContentAlignment = HorizontalAlignment.Right };
        void Commit()
        {
            if (long.TryParse(tb.Text.Trim(), out var v)) { v = Math.Clamp(v, min, max); tb.Text = v.ToString(); set(v); Changed(); }
            else tb.Text = value.ToString();
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
        tb.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsDigit);
        Row(p, title, description, tb);
        return tb;
    }

    private Button ActionButton(Panel p, string title, string? description, string button, Action click, bool accent = false, bool danger = false)
    {
        var b = new Button { Content = button, MinWidth = 120 };
        if (accent) b.Style = (Style)FindResource("AccentButton");
        else if (danger) b.Style = (Style)FindResource("DangerButton");
        b.Click += (_, _) =>
        {
            try { click(); } catch (Exception ex) { Log.Error($"Settings action '{button}' failed", ex); Dialogs.Info(this, title, "That didn't work. See the log for details."); }
        };
        Row(p, title, description, b);
        return b;
    }

    private void Build(string tab)
    {
        try
        {
            switch (tab)
            {
                case "General": BuildGeneral(); break;
                case "Quick Paste": BuildQuickPaste(); break;
                case "Hotkeys": BuildHotkeys(); break;
                case "Screenshots": BuildScreenshots(); break;
                case "Security": BuildSecurity(); break;
                case "Sync": BuildSync(); break;
                case "Appearance": BuildAppearance(); break;
                case "Advanced": BuildAdvanced(); break;
                case "Diagnostics": BuildDiagnostics(); break;
                default: BuildAbout(); break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Settings page '{tab}' failed", ex);
            var p = Page(tab);
            Note(p, "This page couldn't be shown. See the log for details.");
        }
    }

    private static AppSettings S => AppServices.Settings;
    private static UiSettings U => AppServices.Ui;

    // ================================================================== pages

    private void BuildGeneral()
    {
        var p = Page("General");
        Toggle(p, "Start with Windows", "Starts ClipFox in the notification area when you sign in.", S.StartWithWindows && StartupRegistration.IsEnabled(), v =>
        {
            S.StartWithWindows = v;
            if (!StartupRegistration.Set(v)) AppServices.ShowMessage("Windows didn't accept the change");
        });
        Toggle(p, "Record the clipboard", "When off (disconnected), copies aren't added to the history.", S.ConnectedToClipboard, v => S.ConnectedToClipboard = v);
        Section(p, "Apps");
        Text(p, "Ignore copies from these apps", "Separate with ;  Wildcards * and ? work. Example: keepass*.exe; 1password.exe", S.ExcludeApps, v => S.ExcludeApps = v.Trim());
        Text(p, "Only record copies from these apps", "Leave empty to record every app.", U.IncludeApps, v => U.IncludeApps = v.Trim());
        Note(p, "ClipFox records every copy except those an app marks as private for clipboard managers " +
                "(ExcludeClipboardContentFromMonitorProcessing — set by password managers such as KeePass, Bitwarden and 1Password — " +
                "or Clipboard Viewer Ignore) and its own pastes. Copies marked only \"don't show in clipboard history\" " +
                "(CanIncludeInClipboardHistory = 0) or \"don't sync to the cloud\" are recorded by default; " +
                "Settings › Advanced › \"Skip copies that apps keep out of Windows clipboard history\" skips the former.");
        Section(p, "Import");
        ActionButton(p, "Import history from another clipboard manager", File.Exists(Paths.ImportDatabasePath)
                ? $"Found {Paths.ImportDatabasePath}. The other app's data isn't changed."
                : $"Choose its database file (default: {Paths.ImportDatabasePath}). The other app's data isn't changed.",
            LegacyNames.ImportFromLabel, () => App.Current?.OfferHistoryImport(manual: true));
        Section(p, "Statistics");
        try
        {
            var st = AppServices.Store.Stats();
            Note(p, $"{st.Clips:N0} clips · {st.Groups:N0} groups · {st.DatabaseBytes / 1048576.0:0.0} MB database · " +
                    $"{U.CopyCount:N0} copies and {U.PasteCount:N0} pastes since {U.StatsSince.LocalDateTime:d}");
        }
        catch { }
    }

    private void BuildQuickPaste()
    {
        var p = Page("Quick Paste");
        Choice(p, "Open at", "Where the popup appears.", new[] { ("Text caret", "Caret"), ("Mouse cursor", "Cursor"), ("Previous position", "Previous") },
            U.PopupPosition, v => U.PopupPosition = v);
        Choice(p, "Lines per clip", null, Enumerable.Range(1, 5).Select(i => (i.ToString(), i)).ToList(), Math.Clamp(S.LinesPerRow, 1, 5), v => S.LinesPerRow = v);
        Toggle(p, "Show image thumbnails", null, S.ShowThumbnails, v => { S.ShowThumbnails = v; ThumbnailCache.Clear(); });
        Toggle(p, "Paste after choosing a clip", "When off, the clip is only put on the clipboard.", U.SendPaste, v => U.SendPaste = v);
        Toggle(p, "Pressing the hotkey again closes the popup", null, U.HideOnHotkeyIfShown, v => U.HideOnHotkeyIfShown = v);
        Toggle(p, "Pasted clips move to the top", "Update order on paste.", S.UpdateOrderOnPaste, v => S.UpdateOrderOnPaste = v);
        Toggle(p, "Ask before deleting", null, U.PromptWhenDeleting, v => U.PromptWhenDeleting = v);
        Toggle(p, "Return to History when the popup closes", null, U.RevertToHistoryOnClose, v => U.RevertToHistoryOnClose = v);
        Toggle(p, "Show groups in the History list", null, U.ShowGroupsInMainList, v => U.ShowGroupsInMainList = v);
        Toggle(p, "History includes clips that are in groups", null, U.ShowAllClipsInMainList, v => U.ShowAllClipsInMainList = v);

        Section(p, "Paste format");
        Choice(p, "Default paste format", "Used by Enter, double-click and Ctrl+1…0. Shift+Enter is always plain text; Alt+Shift+Enter Markdown.",
            PasteFormats.All.Select(f => (PasteFormats.Title(f), f.ToString())).ToList(), S.DefaultPasteFormatValue.ToString(), v => S.DefaultPasteFormat = v);
        Text(p, "Always paste plain text into these apps", "Process names separated by ;  e.g. cmd.exe; WindowsTerminal.exe; *putty*", S.PlainTextApps, v => S.PlainTextApps = v.Trim());
        Section(p, "Pasting several clips");
        Text(p, "Separator", "[LF] new line · [CR] carriage return · [TAB] tab, or any text.", S.MultiPasteSeparator, v => S.MultiPasteSeparator = v, 140);
        Toggle(p, "Reverse order (oldest first)", null, S.MultiPasteReverse, v => S.MultiPasteReverse = v);
        Toggle(p, "Save the combined text as a new clip", null, U.SaveMultiPaste, v => U.SaveMultiPaste = v);

        Section(p, "Search");
        Toggle(p, "Find as you type", "Filters 250 ms after you stop typing. When off, press Enter to search.", S.FindAsYouType, v => S.FindAsYouType = v);
        Choice(p, "Search mode", "Wildcard supports * ? \"quotes\" and AND / OR / NOT.", new[] { ("Wildcard", "wildcard"), ("Contains", "contains"), ("Regular expression", "regex") },
            S.SearchMode.ToLowerInvariant(), v => S.SearchMode = v);
        Toggle(p, "Search the full text (not just the description)", null, U.SearchFullText, v => U.SearchFullText = v);
        Toggle(p, "Search quick-paste text", null, U.SearchQuickPasteText, v => U.SearchQuickPasteText = v);
    }

    private void BuildHotkeys()
    {
        var p = Page("Hotkeys");
        Note(p, "Click a shortcut, then press the new combination. Backspace clears it. Shortcuts work in every app.");
        var hk = AppServices.HotkeyImpl;
        void HotkeyRow(string name, string title, string? description)
        {
            var rec = new HotkeyRecorder { Value = S.GetHotkey(name) };
            var status = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
            if (hk is not null && hk.Failures.TryGetValue(name, out var f))
            {
                status.Text = $"⚠ {HotkeyService.Format(f.Key)} is used by another app (or reserved by Windows). Choose another.";
                status.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger");
            }
            else if (!S.GetHotkey(name).IsEmpty && hk?.IsRegistered(name) == true)
            {
                status.Text = "Active";
                status.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextTertiary");
            }
            rec.Changed += key =>
            {
                S.Hotkeys[name] = key;
                AppServices.SaveSettings();
                App.Current?.RegisterHotkeys();
                Build("Hotkeys");
            };
            var stack = new StackPanel();
            stack.Children.Add(rec);
            stack.Children.Add(status);
            Row(p, title, description, stack);
        }
        Section(p, "Clipboard");
        HotkeyRow("activate", "Open Quick Paste", "Default: Ctrl+`.");
        HotkeyRow("textOnlyPaste", "Paste the clipboard as plain text", null);
        HotkeyRow("saveClipboard", "Save the current clipboard", "Records it even while disconnected.");
        HotkeyRow("newStickyNote", "New sticky note", null);
        Section(p, "Screenshots");
        HotkeyRow("captureArea", "Capture area", "PrintScreen may be taken by the Snipping Tool: turn off \"Use the Print screen key to open screen capture\" in Windows Settings › Accessibility › Keyboard.");
        HotkeyRow("captureWindow", "Capture window", null);
        HotkeyRow("captureFullScreen", "Capture full screen", null);
        Section(p, "In Quick Paste");
        Note(p, "Enter paste · Shift+Enter plain text · Alt+Shift+Enter Markdown · Ctrl+1…0 paste position (Ctrl+Alt = plain) · Ctrl+C copy · " +
                "Delete delete · Esc clear search / close · Ctrl+F search · Ctrl+Alt+F search mode · Ctrl+G groups · Ctrl+N new clip · Ctrl+E edit · " +
                "F3/Space preview · Alt+Enter properties · F7 new group from selection · Ctrl+L lock/unlock · Ctrl+Shift+L lock notes now · " +
                "Ctrl+Alt+N new sticky note · Ctrl+Space always on top · Ctrl+Shift+S save as · Alt+Left back · Ctrl+Home history.");
    }

    private void BuildScreenshots()
    {
        var p = Page("Screenshots");
        try
        {
            _screenshotPage ??= new ScreenshotSettingsPage();
            if (_screenshotPage.Parent is Panel old) old.Children.Remove(_screenshotPage);
            p.Children.Add(_screenshotPage);
        }
        catch (Exception ex)
        {
            Log.Error("Screenshot settings page failed", ex);
            Note(p, "Screenshot settings couldn't be loaded.");
        }
    }

    private void BuildSecurity()
    {
        var p = Page("Security");
        var v = AppServices.Vault;
        Section(p, "Locked notes");
        Note(p, "Locked notes are encrypted on this PC (AES-256-GCM), hidden until you unlock them, never synced or exported, and " +
                "can't be removed by Delete, Delete all, retention limits or cleanup.");
        Row(p, "Status", $"{v.LockedCount} locked note{(v.LockedCount == 1 ? "" : "s")} · Unlock with: {v.MethodTitle}", new TextBlock { Text = v.StatusText, FontWeight = FontWeights.SemiBold });
        if (!v.IsSetUp)
        {
            ActionButton(p, "Set up locked notes", "Choose Windows Hello / your Windows password, or a separate ClipFox password.", "Set up…", async () =>
            {
                await v.SetupAsync(this); Build("Security");
            }, accent: true);
        }
        else
        {
            ActionButton(p, v.IsUnlocked ? "Lock notes now" : "Unlock notes", v.IsUnlocked ? "Ctrl+Shift+L in Quick Paste" : null,
                v.IsUnlocked ? "Lock now" : "Unlock…", async () =>
                {
                    if (v.IsUnlocked) v.LockNow(); else await v.RequestUnlockAsync("show your locked notes", this);
                    Build("Security");
                });
            ActionButton(p, "Unlock method", v.MethodTitle, "Change…", async () => { await v.ChangeMethodAsync(this); Build("Security"); });
        }
        Choice(p, "Lock automatically after", "Time without using a locked note.",
            new[] { ("1 minute", 1), ("5 minutes", 5), ("15 minutes", 15), ("30 minutes", 30), ("1 hour", 60), ("Only when ClipFox quits", 0) },
            U.VaultAutoLockMinutes, m => U.VaultAutoLockMinutes = m);
        Toggle(p, "Lock when Windows locks, sleeps or you switch user", null, U.VaultLockOnSessionLock, b => U.VaultLockOnSessionLock = b);

        Section(p, "What this protects — honestly");
        Note(p, "• Windows account method: the vault key is encrypted with Windows DPAPI for your account, so it only opens when you're signed in " +
                "as you on this PC. Windows Hello (fingerprint, face or PIN) or your Windows password is asked before ClipFox uses it; that prompt is " +
                "an app-level check. Malware or someone already signed in as you could read the key without the prompt.");
        Note(p, "• ClipFox password method: only a PBKDF2-SHA256 (600,000 rounds) wrapped key is stored. Without the password the notes can't be " +
                "decrypted, even with your Windows account. A forgotten password can't be recovered.");
        Note(p, "• While unlocked, the key and decrypted notes are in ClipFox's memory, and anything you paste is on the clipboard (marked as " +
                "private so Windows clipboard history and other managers skip it).");
        Note(p, "• Copies made before a clip was locked (older backups, synced files, the Windows clipboard history) are not removed. Dates, order, " +
                "group and source app stay visible.");

        Section(p, "Reset");
        ActionButton(p, "Reset vault", "Permanently deletes every locked note and the vault key. The only way back in after a forgotten password.",
            "Reset vault…", () => { v.Reset(this); Build("Security"); }, danger: true);
    }

    private void BuildSync()
    {
        var p = Page("Sync");
        var sync = AppServices.Sync;
        Note(p, "ClipFox saves an end-to-end encrypted copy of your clips in a folder your cloud app already syncs (OneDrive, Google Drive, " +
                "Dropbox, iCloud Drive, Box…), without signing in to anything inside ClipFox. It works with ClipFox for Mac: use the same folder " +
                "and passphrase on every computer.");
        var status = new TextBlock { Text = sync?.StatusText ?? "", TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
        _syncStatus = status;
        Toggle(p, "Sync clips", null, U.SyncEnabled, b => U.SyncEnabled = b);

        Section(p, "Folder");
        var folders = new List<(string Name, string Path)>();
        try { folders.AddRange(CloudFolders.Detect()); } catch (Exception ex) { Log.Warn($"Cloud folder detection failed: {ex.GetType().Name}"); }
        var folderText = new TextBlock { Text = string.IsNullOrEmpty(U.SyncFolder) ? "No folder chosen" : U.SyncFolder, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
        if (folders.Count > 0)
        {
            var combo = Choice(p, "Detected cloud folders", null, folders.Select(f => ($"{f.Name} — {f.Path}", f.Path)).Prepend(("Choose…", "")).ToList(),
                folders.Any(f => string.Equals(f.Path, U.SyncFolder, StringComparison.OrdinalIgnoreCase)) ? U.SyncFolder : "",
                path => { if (path.Length > 0) { U.SyncFolder = path; folderText.Text = path; } });
            combo.MaxWidth = 340;
        }
        else Note(p, "No cloud folders were found. Install OneDrive, Google Drive for desktop, Dropbox or similar, or pick any folder.");
        var browse = new Button { Content = "Browse…", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "Choose the sync folder" };
            if (dlg.ShowDialog(this) == true) { U.SyncFolder = dlg.FolderName; folderText.Text = dlg.FolderName; Changed(); }
        };
        var fp = new StackPanel { Orientation = Orientation.Horizontal };
        fp.Children.Add(folderText); fp.Children.Add(browse);
        Row(p, "Sync folder", $"ClipFox keeps its files in a \"{SyncFolder.DirectoryName}\" folder inside it.", fp);

        Section(p, "Passphrase");
        var pass = new PasswordBox { Width = 220 };
        var save = new Button { Content = "Save", Margin = new Thickness(8, 0, 0, 0) };
        var remove = new Button { Content = "Remove", Margin = new Thickness(8, 0, 0, 0) };
        save.Click += (_, _) =>
        {
            var err = SyncService.SetPassphrase(pass.Password);
            pass.Clear();
            if (err is not null) Dialogs.Info(this, "Passphrase", err);
            else { AppServices.ShowMessage("Passphrase saved in Windows Credential Manager"); Build("Sync"); }
        };
        remove.Click += (_, _) =>
        {
            if (!Dialogs.Confirm(this, "Remove the passphrase?", "Sync stops until you save a passphrase again. Files already in your cloud folder stay encrypted.", "Remove")) return;
            SyncService.ClearPassphrase(); Build("Sync");
        };
        var pp = new StackPanel { Orientation = Orientation.Horizontal };
        pp.Children.Add(pass); pp.Children.Add(save); pp.Children.Add(remove);
        Row(p, sync?.HasPassphrase == true ? "Passphrase (saved)" : "Passphrase",
            $"At least {SyncLimits.MinPassphraseLength} characters, the same on every computer. It's stored in Windows Credential Manager and can't be recovered.", pp);

        Section(p, "Options");
        Choice(p, "Sync every", null, new[] { ("5 minutes", 5), ("15 minutes", 15), ("30 minutes", 30), ("1 hour", 60), ("4 hours", 240) },
            U.SyncIntervalMinutes, m => U.SyncIntervalMinutes = m);
        Toggle(p, "Include images", null, U.SyncIncludeImages, b => U.SyncIncludeImages = b);
        Toggle(p, "Include rich formatting (RTF, HTML)", "Plain text is always included.", U.SyncIncludeRichFormats, b => U.SyncIncludeRichFormats = b);
        var now = new Button { Content = "Sync now", Style = (Style)FindResource("AccentButton"), MinWidth = 120 };
        now.Click += async (_, _) => { if (sync is not null) { Changed(); AppServices.SaveSettings(); await sync.SyncNowAsync(manual: true); } };
        Row(p, "Status", null, new StackPanel { Children = { status, now } });
        Note(p, "• Locked notes are never synced.\n• Syncing only adds clips; nothing is overwritten or removed on another computer.\n" +
                "• Hotkeys, sticky-note colours and window positions stay on each computer.\n" +
                "• Anyone with your passphrase and access to the folder can read the synced clips.");
        if (U.AccountSyncPreview) BuildAccountSyncPreview(p);
    }

    private void BuildAppearance()
    {
        var p = Page("Appearance");
        Choice(p, "Theme", "System follows Windows' app mode.", new[] { ("System", "System"), ("Light", "Light"), ("Dark", "Dark") },
            S.Theme is "Light" or "Dark" ? S.Theme : "System", v => { S.Theme = v; ThemeManager.Apply(); });

        var swatches = new WrapPanel { MaxWidth = 330 };
        void Swatch(string hex, string tip)
        {
            var c = hex.Length == 0 ? ThemeManager.SystemAccent() : ImageConvert.ParseHexColor(hex) ?? Colors.Gray;
            var b = new Button
            {
                Width = 26, Height = 26, Margin = new Thickness(0, 0, 6, 6), ToolTip = tip, Padding = new Thickness(0),
                Background = new SolidColorBrush(c), BorderThickness = new Thickness(S.Accent.Equals(hex, StringComparison.OrdinalIgnoreCase) ? 2 : 1),
                Content = hex.Length == 0 ? new TextBlock { Text = "A", Foreground = Brushes.White, FontSize = 11 } : null,
            };
            b.SetResourceReference(Button.BorderBrushProperty, "Brush.Text");
            b.Click += (_, _) => { S.Accent = hex; ThemeManager.Apply(); Changed(); Build("Appearance"); };
            swatches.Children.Add(b);
        }
        Swatch("", "Windows accent colour");
        foreach (var (hex, name) in new[] { ("#0078D4", "Blue"), ("#8764B8", "Purple"), ("#E3008C", "Pink"), ("#E81123", "Red"), ("#F7630C", "Orange"),
                     ("#FFB900", "Gold"), ("#10893E", "Green"), ("#00B7C3", "Teal"), ("#567C73", "Sage"), ("#69797E", "Slate") })
            Swatch(hex, name);
        Row(p, "Accent colour", "Selection and highlights.", swatches);
        Text(p, "Custom accent", "#RRGGBB", S.Accent, v =>
        {
            v = v.Trim();
            if (v.Length == 0 || ImageConvert.ParseHexColor(v) is not null) { S.Accent = v; ThemeManager.Apply(); }
        }, 120);
        Choice(p, "Text size", null, new[] { 11.0, 12, 13, 14, 15, 16, 18 }.Select(f => (f.ToString("0"), f)).ToList(),
            new[] { 11.0, 12, 13, 14, 15, 16, 18 }.OrderBy(f => Math.Abs(f - S.FontSize)).First(), f => { S.FontSize = f; ThemeManager.Apply(); });
        Choice(p, "Row density", null, new[] { ("Compact", "Compact"), ("Comfortable", "Comfortable"), ("Spacious", "Spacious") },
            U.Density, d => { U.Density = d; ThemeManager.Apply(); });
        Choice(p, "Popup material", "Mica / Acrylic need Windows 11 22H2 or later and apply the next time ClipFox starts; otherwise a solid background is used.",
            new[] { ("Solid", "None"), ("Mica", "Mica"), ("Acrylic", "Acrylic") }, U.Backdrop, b => U.Backdrop = b);
        Section(p, "Rows");
        Toggle(p, "Relative timestamps", null, U.ShowRelativeTimestamps, b => U.ShowRelativeTimestamps = b);
        Toggle(p, "Source app icons", null, U.ShowSourceAppIcon, b => U.ShowSourceAppIcon = b);
        Toggle(p, "Format badges (rich text, sticky, locked)", null, U.ShowFormatBadges, b => U.ShowFormatBadges = b);
        Section(p, "Sticky notes");
        Toggle(p, "Reopen desktop notes when ClipFox starts", null, U.RestoreDesktopNotes, b => U.RestoreDesktopNotes = b);
        ActionButton(p, "New sticky note", "Ctrl+Alt+N in Quick Paste.", "New note…", ClipActions.NewStickyNote);
    }

    private void BuildAdvanced()
    {
        var p = Page("Advanced");
        var store = AppServices.Store;
        Section(p, "History limits");
        Toggle(p, "Limit the number of clips", null, S.CheckForMaxEntries, b => S.CheckForMaxEntries = b);
        Number(p, "Maximum clips", "Sticky, locked and never-auto-delete clips are kept.", S.MaxEntries, 10, 1_000_000, v => S.MaxEntries = (int)v);
        Toggle(p, "Delete clips that weren't used recently", null, S.CheckForExpired, b => S.CheckForExpired = b);
        Number(p, "Days since last use", null, S.ExpireDays, 1, 3650, v => S.ExpireDays = (int)v);
        Section(p, "Capture");
        Toggle(p, "Allow duplicates", "When off, copying the same thing again moves the existing clip to the top.", S.AllowDuplicates, b => S.AllowDuplicates = b);
        Number(p, "Maximum clip size (MB)", "0 = no limit. Larger copies are skipped.", S.MaxClipSizeBytes / (1024 * 1024), 0, 1024, v => S.MaxClipSizeBytes = v * 1024 * 1024);
        Number(p, "Description length (characters)", null, S.DescTextSize, 20, 100_000, v => S.DescTextSize = (int)v);
        Toggle(p, "Keep rich formatting (RTF, HTML)", null, U.KeepRichFormats, b => U.KeepRichFormats = b);
        Number(p, "Wait after a copy (ms)", "Lets apps finish writing all formats before ClipFox reads them.", U.CaptureDebounceMs, 20, 2000, v => U.CaptureDebounceMs = (int)v);
        Toggle(p, "Skip copies that apps keep out of Windows clipboard history",
            "Some apps mark a copy \"don't show in clipboard history\" (CanIncludeInClipboardHistory = 0). Windows clipboard history " +
            "(Win+V) and some other clipboard managers skip these copies. ClipFox records them by default, because many ordinary " +
            "apps set this mark on everyday copies. Turn this on to skip them too. Copies that password managers mark as private " +
            "for clipboard managers (ExcludeClipboardContentFromMonitorProcessing) are never recorded, whatever this setting.",
            U.SkipNoHistoryCopies, b => U.SkipNoHistoryCopies = b);
        Toggle(p, "Keep all clipboard formats (app-specific data)",
            "Also stores the private formats apps put next to text and images (for example a design tool's own object format), " +
            "byte for byte, and puts them back when you paste with Original formatting. Up to 32 formats, 16 MB each, 32 MB per " +
            "clip. These formats stay on this PC: they are never synced. Privacy markers, password-manager formats and " +
            "drag-and-drop state are never kept. Off by default.",
            S.KeepAllFormats, b => S.KeepAllFormats = b);
        Text(p, "Never keep these formats", "Format names, separated with ;  Wildcards * and ? work. Used by \"Keep all clipboard formats\".",
            S.ExcludedFormats, v => S.ExcludedFormats = v.Trim());
        Toggle(p, "Copy virtual files (mail attachments, files inside zip folders)",
            "Some apps copy files that exist only inside the app (an attachment in a mail program, an item in a zip folder " +
            "opened in Explorer). With this on, ClipFox copies them into its own folder (%LOCALAPPDATA%\\ClipFox\\VirtualFiles) so " +
            "the clip can be pasted later as files. Up to 64 files, 64 MB each, 256 MB per clip and 1 GB in total; reading stops " +
            "after 20 seconds. The copies are deleted when their clip is deleted or expires, and are never synced. Off by default, " +
            "because reading from a slow source (a phone, a network share, a mail server) can delay capture.",
            S.CaptureVirtualFiles, b => S.CaptureVirtualFiles = b);
        Toggle(p, "Copy file contents",
            "When you copy files in Explorer, ClipFox also keeps the text of copied text files (UTF-8 or UTF-16), and the picture " +
            "of a single copied image file, so the clip can be pasted where files are not accepted. The file list is kept too. " +
            "Only files on this PC's own drives are read (no network or removable drives): up to 16 files, 4 MB of text, " +
            "32 MB per image and the maximum clip size. Off by default.",
            S.CopyFileContents, b => S.CopyFileContents = b);

        Section(p, "Data");
        ActionButton(p, "Data folder", Paths.DataDir, "Open", () => Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { Paths.DataDir }, UseShellExecute = false }));
        ActionButton(p, "Back up the database", $"Copies ClipFox.db to {Paths.BackupDir}. Locked notes stay encrypted in backups.", "Back up now", () =>
        {
            Directory.CreateDirectory(Paths.BackupDir);
            var dest = Path.Combine(Paths.BackupDir, $"ClipFox-{DateTime.Now:yyyyMMdd-HHmmss}.db");
            store.Backup(dest);
            AppServices.ShowMessage("Backup saved");
        });
        ActionButton(p, "Compact the database", null, "Compact", () => { store.Vacuum(); AppServices.ShowMessage("Database compacted"); });
        ActionButton(p, "Delete clips that were never pasted", "Keeps sticky, grouped, locked and never-auto-delete clips.", "Delete…", () =>
        {
            if (!Dialogs.Confirm(this, "Delete never-used clips?", "Clips that were never pasted are deleted. This can't be undone.", "Delete", danger: true)) return;
            int n = store.DeleteNonUsedClips();
            AppServices.ShowMessage($"Deleted {n} clips");
        }, danger: true);
        ActionButton(p, "Delete all clips", "Locked notes are kept.", "Delete all…", () =>
        {
            if (!Dialogs.Confirm(this, "Delete all clips?", "Every clip and group is deleted (locked notes are kept). This can't be undone.", "Delete all", danger: true)) return;
            int n = store.DeleteAll();
            ThumbnailCache.Clear();
            AppServices.ShowMessage($"Deleted {n} clips");
        }, danger: true);

        Section(p, "Troubleshooting");
        ActionButton(p, "Clipboard diagnostics", "What ClipFox did with each recent copy (formats, retries, decoder, outcome).", "Open…",
            () => Select("Diagnostics"));

        Section(p, "Reset");
        ActionButton(p, "Reset settings", "Restores default settings and hotkeys. Clips, locked notes and the sync passphrase are kept.", "Reset…", () =>
        {
            if (!Dialogs.Confirm(this, "Reset settings?", "All settings and hotkeys go back to their defaults.", "Reset", danger: true)) return;
            var fresh = AppSettings.Load(Path.Combine(Path.GetTempPath(), "clipfox-defaults-" + Guid.NewGuid().ToString("N") + ".json"));
            fresh.FilePath = S.FilePath;
            fresh.StartWithWindows = StartupRegistration.IsEnabled();
            AppServices.Settings = fresh;
            U.ResetPreferences();
            AppServices.SaveSettings();
            App.Current?.RegisterHotkeys();
            Build("Advanced");
        }, danger: true);
    }

    private TextBox? _diagBox;

    private void OnDiagnosticsChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (_diagBox is { IsLoaded: true } box) box.Text = DiagnosticsText();
    });

    private static string DiagnosticsText()
    {
        var recent = CaptureDiagnostics.Recent();
        return recent.Count == 0 ? "No clipboard changes seen since ClipFox started." : string.Join(Environment.NewLine, recent);
    }

    private static string DetectionText()
    {
        var mon = AppServices.Monitor;
        return mon is null ? "not running"
            : !mon.IsListening ? "off (recording is disconnected)"
            : mon.ListenerRegistered ? "clipboard listener + 0.5 s polling" : "polling only (the clipboard listener could not be registered)";
    }

    private void BuildDiagnostics()
    {
        var p = Page("Diagnostics");
        Section(p, "Clipboard diagnostics");
        Note(p, $"Change detection: {DetectionText()}. Changes seen: {System.Threading.Interlocked.Read(ref CaptureDiagnostics.ListenerEvents)} by the listener, " +
                $"{System.Threading.Interlocked.Read(ref CaptureDiagnostics.PollEvents)} by polling. Waited for another app holding the clipboard: " +
                $"{System.Threading.Interlocked.Read(ref CaptureDiagnostics.BusyWaits)}×; reads repeated for delayed rendering: " +
                $"{System.Threading.Interlocked.Read(ref CaptureDiagnostics.ContentRetries)}×. The last {CaptureDiagnostics.Capacity} capture decisions " +
                "are listed below with the formats offered, retries and the image decoder used (never contents); they are also written to the log.");
        var diag = new TextBox
        {
            Text = DiagnosticsText(), IsReadOnly = true, FontFamily = new FontFamily("Consolas, Courier New"), FontSize = 11,
            TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 160, MaxHeight = 360, Margin = new Thickness(0, 4, 0, 8),
        };
        p.Children.Add(diag);
        _diagBox = diag;
        ActionButton(p, "Copy report", "Copies a text report (version, settings that affect capture, formats seen, decisions, retries, decoders — " +
                                       "no clip contents) to paste into a bug report.", "Copy report", () =>
        {
            var report = CaptureDiagnostics.Report(DetectionText());
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            // Written with ClipFox's marker, so the report itself isn't recorded as a clip.
            if (ClipboardIO.Write(hwnd, new ClipboardPayload { Text = report })) AppServices.ShowMessage("Diagnostics report copied");
            else AppServices.ShowMessage("The clipboard is busy. Try again.");
        }, accent: true);
        ActionButton(p, "Refresh the list", "The list also updates by itself while this page is open.", "Refresh", () => diag.Text = DiagnosticsText());
        ActionButton(p, "Clear the list", null, "Clear", () => { CaptureDiagnostics.Clear(); diag.Text = DiagnosticsText(); });
        Toggle(p, "Write a diagnostic log file", "Off by default. When on, capture decisions, errors (type names only) and crash " +
               "reports are written to the log folder below, with paths, file and app names removed.",
               U.DiagnosticLogging, v => { U.DiagnosticLogging = v; Log.SetFileLogging(v); }); // G7 R6
        ActionButton(p, "Log folder", Paths.LogDir, "Open log folder", () =>
        {
            Directory.CreateDirectory(Paths.LogDir);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { Paths.LogDir }, UseShellExecute = false });
        });
    }

    private void BuildAbout()
    {
        var p = Page("About");
        var ver = typeof(SettingsWindow).Assembly.GetName().Version;
        p.Children.Add(new TextBlock { Text = "ClipFox for Windows", FontSize = 24, FontWeight = FontWeights.SemiBold });
        p.Children.Add(new TextBlock { Text = $"Version {ver?.ToString(3)}", Style = (Style)FindResource("Secondary"), Margin = new Thickness(0, 2, 0, 12) });
        Note(p, "Clipboard history, Quick Paste, locked notes, sticky notes, screenshots and encrypted sync. The Windows edition of ClipFox " +
                "for Mac: same data model and sync format, so both share history through a cloud folder.");
        Note(p, "ClipFox is free software under the GNU General Public License v3.0 (GPL-3.0); it comes with no warranty.");
        ActionButton(p, "Updates", "Opens the GitHub releases page. ClipFox never downloads anything by itself.", "Check for updates", () => TrayIcon.OpenUrl(TrayIcon.ReleasesUrl));
        ActionButton(p, "Source code and licence", null, "Open GitHub", () => TrayIcon.OpenUrl("https://github.com/NazmulGit/ClipFox"));
    }
}
