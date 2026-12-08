using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.UI;

/// <summary>
/// The Quick Paste popup (ClipFox's main window): search, virtualized clip list, groups sidebar, status bar.
/// Opened by the "activate" hotkey at the caret/cursor; pastes into the window that was in front before it opened.
/// </summary>
public partial class QuickPasteWindow : Window
{
    private const int PageSize = QuickPasteQuery.PageSize;
    private bool _staleWhileHidden;

    private readonly ObservableCollection<ClipRow> _rows = new();
    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _sizeSaveTimer;
    private IntPtr _target;
    private string _targetName = "";
    private long? _group;                  // null = History
    private bool _hasMore;
    private bool _loading;
    private int _loadGeneration;
    private int _total;
    private Point? _dragStart;
    private bool _positioning;
    private bool _backdrop;
    private string _lastQuery = "";

    private static ClipStore Store => AppServices.Store;

    public QuickPasteWindow()
    {
        InitializeComponent();
        ThemeManager.Attach(this);
        List.ItemsSource = _rows;

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); Reload(keepSelection: false); };
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); if (IsVisible) Reload(keepSelection: true); };
        _sizeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _sizeSaveTimer.Tick += (_, _) => { _sizeSaveTimer.Stop(); SaveGeometry(); };

        SearchBox.TextChanged += (_, _) =>
        {
            SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (AppServices.Settings.FindAsYouType) { _searchTimer.Stop(); _searchTimer.Start(); }
        };
        SearchBox.PreviewKeyDown += SearchBox_PreviewKeyDown;
        List.PreviewKeyDown += List_PreviewKeyDown;
        List.PreviewTextInput += List_PreviewTextInput;
        List.MouseDoubleClick += List_MouseDoubleClick;
        List.SelectionChanged += (_, _) => UpdateStatus();
        List.PreviewMouseLeftButtonDown += (_, e) => _dragStart = e.GetPosition(List);
        List.PreviewMouseMove += List_PreviewMouseMove;
        List.ContextMenuOpening += List_ContextMenuOpening;
        List.ContextMenu = new ContextMenu();
        List.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(List_ScrollChanged));

        BackButton.Click += (_, _) => GoBack();
        HomeButton.Click += (_, _) => Navigate(null);
        ModeButton.Click += (_, _) => CycleSearchMode();
        GroupsToggle.Click += (_, _) => SetSidebar(GroupsToggle.IsChecked == true);
        TopToggle.Click += (_, _) => SetAlwaysOnTop(TopToggle.IsChecked == true);
        MenuButton.Click += (_, _) => ShowMoreMenu();
        SettingsButton.Click += (_, _) => { HidePopup(restoreFocus: false); AppServices.ShowSettings(null); };
        LockButton.Click += async (_, _) => await ToggleVaultFromButton();
        GroupTree.SelectedItemChanged += GroupTree_SelectedItemChanged;
        Header.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource == Header) TryDragMove(); };
        StatusBar.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is TextBlock or Grid) TryDragMove(); };

        Deactivated += (_, _) =>
        {
            if (!IsVisible || AppServices.Ui.AlwaysOnTop || AppServices.IsPopupAutoHideSuppressed) return;
            if (OwnedWindows.Count > 0) return;
            HidePopup(restoreFocus: false);
        };
        SizeChanged += (_, _) => { if (IsVisible && !_positioning) { _sizeSaveTimer.Stop(); _sizeSaveTimer.Start(); } };
        LocationChanged += (_, _) => { if (IsVisible && !_positioning) { _sizeSaveTimer.Stop(); _sizeSaveTimer.Start(); } };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            ThemeManager.RoundCorners(hwnd);
            _backdrop = ThemeManager.TryBackdrop(this, AppServices.Ui.Backdrop);
            if (_backdrop) { Background = Brushes.Transparent; RootBorder.Background = Brushes.Transparent; }
        };

        // Visible: refresh shortly. Hidden: remember, and reload as soon as the popup is shown again.
        Store.Changed += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible) { _refreshTimer.Stop(); _refreshTimer.Start(); }
            else _staleWhileHidden = true;
        });
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _staleWhileHidden) { _staleWhileHidden = false; Reload(keepSelection: false); }
        };
        AppServices.Vault.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            ThumbnailCache.Clear();
            if (IsVisible) Reload(keepSelection: true);
        });
        AppServices.SettingsChanged += () => { ApplySettings(); if (IsVisible) Reload(keepSelection: true); };
        ThemeManager.ThemeChanged += () => { if (IsVisible) Reload(keepSelection: true); };
        ApplySettings();
    }

    private void ApplySettings()
    {
        var ui = AppServices.Ui;
        ModeButton.Content = ModeTitle(AppServices.Settings.SearchQueryMode);
        TopToggle.IsChecked = ui.AlwaysOnTop;
        GroupsToggle.IsChecked = ui.ShowGroupsSidebar;
        SetSidebar(ui.ShowGroupsSidebar, save: false);
    }

    // ================================================================== show / hide

    /// <summary>Hotkey / tray / second launch entry point.</summary>
    public void Toggle()
    {
        if (IsVisible && IsActive && AppServices.Ui.HideOnHotkeyIfShown) { HidePopup(restoreFocus: true); return; }
        ShowPopup();
    }

    public void ShowPopup(long? group = null)
    {
        var fg = Native.GetForegroundWindow();
        var own = new WindowInteropHelper(this).Handle;
        if (fg != IntPtr.Zero && fg != own && !IsOwnWindow(fg) && !Native.IsShellWindow(fg))
        {
            _target = fg;
            _targetName = SourceApps.DisplayName(SourceApps.FromWindow(fg));
        }
        _staleWhileHidden = false;   // this method reloads below on every show
        if (!IsVisible)
        {
            if (AppServices.Ui.RevertToHistoryOnClose) _group = null;
            if (group is not null) _group = group;
            SearchBox.Text = "";
            Width = Math.Max(MinWidth, AppServices.Settings.PopupWidth);
            Height = Math.Max(MinHeight, AppServices.Settings.PopupHeight);
            PositionWindow();
            Show();
        }
        else if (group is not null) _group = group;
        Topmost = true;
        Activate();
        WinFocus.ForceForeground(new WindowInteropHelper(this).Handle);
        Reload(keepSelection: false);
        if (AppServices.Ui.ShowGroupsSidebar) LoadGroups();
        List.Focus();
    }

    public void HidePopup(bool restoreFocus)
    {
        if (!IsVisible) return;
        SaveGeometry();
        Hide();
        if (restoreFocus && _target != IntPtr.Zero) WinFocus.ForceForeground(_target);
    }

    private static bool IsOwnWindow(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private void TryDragMove()
    {
        try { if (Mouse.LeftButton == MouseButtonState.Pressed) DragMove(); } catch (InvalidOperationException) { }
    }

    /// <summary>Caret (GetGUIThreadInfo) → cursor → previous position; clamped to the monitor work area (physical pixels).</summary>
    private void PositionWindow()
    {
        _positioning = true;
        try
        {
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            var ui = AppServices.Ui;
            Native.POINT anchor;
            bool fromCaret = false;
            if (ui.PopupPosition == "Previous" && ui.PopupX is int px && ui.PopupY is int py) anchor = new Native.POINT(px, py);
            else if (ui.PopupPosition == "Caret" && WinFocus.CaretPosition(_target) is { } caret) { anchor = caret; fromCaret = true; }
            else anchor = WinFocus.CursorPosition();

            // Move first so the window adopts the target monitor's DPI, then size it for that DPI.
            Native.SetWindowPos(hwnd, IntPtr.Zero, anchor.X, anchor.Y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            uint dpi = 96;
            try { dpi = Native.GetDpiForWindow(hwnd); } catch (EntryPointNotFoundException) { }
            if (dpi == 0) dpi = WinFocus.DpiAt(anchor);
            double scale = dpi / 96.0;
            var work = WinFocus.WorkAreaAt(anchor);
            int w = Math.Min((int)(Width * scale), work.Width);
            int h = Math.Min((int)(Height * scale), work.Height);
            int x = anchor.X, y = anchor.Y + (fromCaret ? (int)(4 * scale) : 0);
            if (ui.PopupPosition != "Previous")
            {
                if (x + w > work.Right) x = work.Right - w;
                if (y + h > work.Bottom)
                {
                    int above = anchor.Y - h - (fromCaret ? (int)(24 * scale) : 0);
                    y = above >= work.Top ? above : work.Bottom - h;
                }
            }
            x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - w));
            y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - h));
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, w, h, Native.SWP_NOACTIVATE);
        }
        catch (Exception ex) { Log.Warn($"Popup positioning failed: {ex.GetType().Name}"); }
        finally { _positioning = false; }
    }

    private void SaveGeometry()
    {
        var s = AppServices.Settings;
        if (ActualWidth > 100 && ActualHeight > 100 && (Math.Abs(s.PopupWidth - ActualWidth) > 1 || Math.Abs(s.PopupHeight - ActualHeight) > 1))
        {
            s.PopupWidth = Math.Round(ActualWidth);
            s.PopupHeight = Math.Round(ActualHeight);
            try { s.Save(); } catch (Exception ex) { Log.Error("Saving popup size failed", ex); }
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && Native.GetWindowRect(hwnd, out var r))
        {
            AppServices.Ui.PopupX = r.Left;
            AppServices.Ui.PopupY = r.Top;
            AppServices.SaveUiSoon();
        }
    }

    // ================================================================== loading

    private ClipFilter BuildFilter(int offset) =>
        QuickPasteQuery.Build(_group, SearchBox.Text, AppServices.Ui, AppServices.Settings, offset);

    private static ClipRowInfo Info(Clip c)
    {
        if (c.IsGroup) return new ClipRowInfo(c, false, false, false);
        bool img = false, rich = false, files = false;
        try
        {
            foreach (var (type, _) in Store.FormatTypes(c.Id))
            {
                if (ClipTypes.ImageTypes.Contains(type)) img = true;
                else if (ClipTypes.RichTextTypes.Contains(type)) rich = true;
                else if (type == ClipTypes.FileUrl) files = true;
            }
        }
        catch { }
        return new ClipRowInfo(c, img, rich, files);
    }

    public async void Reload(bool keepSelection)
    {
        int gen = ++_loadGeneration;
        var keep = keepSelection ? SelectedIds().ToHashSet() : new HashSet<long>();
        long? keepFirst = keepSelection ? (List.SelectedItem as ClipRow)?.Id : null;
        _lastQuery = SearchBox.Text;
        var filter = BuildFilter(0);
        var countFilter = BuildFilter(0);
        countFilter.Limit = 0;
        List<ClipRowInfo> infos;
        int total;
        try
        {
            (infos, total) = await Task.Run(() =>
            {
                var clips = Store.Clips(filter);
                return (clips.Select(Info).ToList(), Store.Count(countFilter));
            });
        }
        catch (Exception ex)
        {
            Log.Error("Loading clips failed", ex);
            EmptyText.Text = ex is ArgumentException or FormatException ? "Invalid search pattern" : "Couldn't load clips";
            EmptyText.Visibility = Visibility.Visible;
            _rows.Clear();
            return;
        }
        if (gen != _loadGeneration) return;
        _total = total;
        _hasMore = infos.Count >= PageSize;
        bool unlocked = Store.VaultKey is not null;
        _rows.Clear();
        int i = 0;
        foreach (var info in infos) _rows.Add(new ClipRow(info, i++, unlocked, NoteBrush(info.Clip)));

        if (_rows.Count > 0)
        {
            var toSelect = _rows.Where(r => keep.Contains(r.Id)).ToList();
            if (toSelect.Count == 0) List.SelectedIndex = 0;
            else
            {
                List.SelectedItems.Clear();
                foreach (var r in toSelect) List.SelectedItems.Add(r);
                var first = toSelect.FirstOrDefault(r => r.Id == keepFirst) ?? toSelect[0];
                List.ScrollIntoView(first);
            }
            if (!keepSelection) List.ScrollIntoView(_rows[0]);
        }
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = string.IsNullOrWhiteSpace(SearchBox.Text)
            ? (_group is null ? "No clips yet.\nCopy something and it appears here." : "This group is empty.")
            : "No clips match your search.";
        BackButton.IsEnabled = _group is not null;
        HomeButton.IsEnabled = _group is not null;
        UpdateStatus();
    }

    private async void LoadMore()
    {
        if (!_hasMore || _loading) return;
        _loading = true;
        int gen = _loadGeneration;
        var filter = BuildFilter(_rows.Count);
        try
        {
            var infos = await Task.Run(() => Store.Clips(filter).Select(Info).ToList());
            if (gen != _loadGeneration) return;
            bool unlocked = Store.VaultKey is not null;
            int i = _rows.Count;
            foreach (var info in infos) _rows.Add(new ClipRow(info, i++, unlocked, NoteBrush(info.Clip)));
            _hasMore = infos.Count >= PageSize;
        }
        catch (Exception ex) { Log.Error("Loading more clips failed", ex); }
        finally { _loading = false; }
    }

    private static Brush? NoteBrush(Clip c) =>
        c.SourceApp == ClipRow.NoteSourceApp ? StickyNotes.BarBrush(c.Id) : null;

    private void List_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange > 0 && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 20) LoadMore();
    }

    private void UpdateStatus()
    {
        var parts = new List<string>();
        int pos = List.SelectedIndex;
        parts.Add(_rows.Count == 0 ? "0" : $"{(pos < 0 ? 0 : pos + 1)} / {_total}");
        if (List.SelectedItems.Count > 1) parts.Add($"{List.SelectedItems.Count} selected");
        if (_targetName.Length > 0) parts.Add("→ " + _targetName);
        if (_group is long g && Store.Clip(g) is { } grp) parts.Add("Group: " + grp.Text);
        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) parts.Add("Filtered");
        if (!AppServices.Settings.ConnectedToClipboard) parts.Add("[Disconnected]");
        if (AppServices.Ui.AlwaysOnTop) parts.Add("[Always on top]");
        var v = AppServices.Vault;
        if (v.IsSetUp) parts.Add(v.IsUnlocked ? "Unlocked" : "Locked");
        StatusText.Text = string.Join("  ·  ", parts);
        LockButton.Content = v.IsUnlocked ? "\uE785" : "\uE72E";
        LockButton.ToolTip = !v.IsSetUp ? "Locked notes (Ctrl+L locks the selection)" : v.IsUnlocked ? "Lock notes now (Ctrl+Shift+L)" : "Unlock notes";
    }

    // ================================================================== groups

    private void SetSidebar(bool show, bool save = true)
    {
        Sidebar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = show ? new GridLength(170) : new GridLength(0);
        GroupsToggle.IsChecked = show;
        if (save) { AppServices.Ui.ShowGroupsSidebar = show; AppServices.SaveUiSoon(); }
        if (show && IsVisible) LoadGroups();
    }

    private bool _treeUpdating;

    private void LoadGroups()
    {
        _treeUpdating = true;
        try
        {
            var groups = Store.Groups();
            var nodes = groups.ToDictionary(g => g.Id, g => new GroupNode { Id = g.Id, Name = g.Text });
            var root = new GroupNode { Id = -1, Name = "History", Glyph = ClipRow.Glyph_History };
            foreach (var g in groups.OrderBy(g => g.Text, StringComparer.CurrentCultureIgnoreCase))
            {
                var parent = g.ParentId != ClipConstants.TopLevelParent && nodes.TryGetValue(g.ParentId, out var p) && g.ParentId != g.Id ? p : null;
                (parent?.Children ?? root.Children).Add(nodes[g.Id]);
            }
            GroupTree.ItemsSource = new[] { root };
        }
        catch (Exception ex) { Log.Error("Loading groups failed", ex); }
        finally { _treeUpdating = false; }
    }

    private void GroupTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_treeUpdating || e.NewValue is not GroupNode n) return;
        Navigate(n.Id < 0 ? null : n.Id);
    }

    private void Navigate(long? group)
    {
        _group = group;
        SearchBox.Text = "";
        Reload(keepSelection: false);
        List.Focus();
    }

    private void GoBack()
    {
        if (_group is not long g) return;
        var parent = Store.Clip(g)?.ParentId ?? ClipConstants.TopLevelParent;
        Navigate(parent == ClipConstants.TopLevelParent ? null : parent);
    }

    // ================================================================== search

    private void CycleSearchMode()
    {
        var s = AppServices.Settings;
        s.SearchMode = s.SearchQueryMode switch
        {
            SearchQuery.Mode.Wildcard => "contains",
            SearchQuery.Mode.Contains => "regex",
            _ => "wildcard",
        };
        ModeButton.Content = ModeTitle(s.SearchQueryMode);
        try { s.Save(); } catch { }
        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) Reload(keepSelection: false);
        AppServices.ShowMessage("Search mode: " + ModeTitle(s.SearchQueryMode));
    }

    private static string ModeTitle(SearchQuery.Mode m) => m switch
    {
        SearchQuery.Mode.Contains => "Contains",
        SearchQuery.Mode.Regex => "Regex",
        _ => "Wildcard",
    };

    private void RememberSearch()
    {
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        var h = AppServices.Ui.SearchHistory;
        h.RemoveAll(x => x == q);
        h.Insert(0, q);
        if (h.Count > 10) h.RemoveRange(10, h.Count - 10);
        AppServices.SaveUiSoon();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        switch (e.Key)
        {
            case Key.Down or Key.Up or Key.PageDown or Key.PageUp:
                MoveSelection(e.Key, extend: mods.HasFlag(ModifierKeys.Shift));
                e.Handled = true;
                break;
            case Key.Enter when mods == ModifierKeys.None && (_searchTimer.IsEnabled || SearchBox.Text != _lastQuery):
                _searchTimer.Stop();
                RememberSearch();
                Reload(keepSelection: false);
                e.Handled = true;
                break;
            case Key.C when mods == ModifierKeys.Control && SearchBox.SelectionLength > 0:
                return; // normal text copy
            case Key.A when mods == ModifierKeys.Control:
                return; // select search text
        }
    }

    private void MoveSelection(Key key, bool extend)
    {
        if (_rows.Count == 0) return;
        int idx = Math.Max(0, List.SelectedIndex);
        int page = Math.Max(1, (int)(List.ActualHeight / 30));
        int next = key switch
        {
            Key.Down => idx + 1,
            Key.Up => idx - 1,
            Key.PageDown => idx + page,
            Key.PageUp => idx - page,
            _ => idx,
        };
        next = Math.Clamp(next, 0, _rows.Count - 1);
        if (extend) { if (!List.SelectedItems.Contains(_rows[next])) List.SelectedItems.Add(_rows[next]); }
        else List.SelectedIndex = next;
        List.ScrollIntoView(_rows[next]);
    }

    // ================================================================== keyboard

    private void List_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        // Typing a printable character in the list jumps to search, seeded with it.
        if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0]) || e.Text == " ") return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;
        SearchBox.Focus();
        SearchBox.Text += e.Text;
        SearchBox.CaretIndex = SearchBox.Text.Length;
        e.Handled = true;
    }

    private void List_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.Space && mods == ModifierKeys.None) { _ = PreviewSelected(); e.Handled = true; }
        else if (e.Key == Key.Back && mods == ModifierKeys.None && string.IsNullOrEmpty(SearchBox.Text) && _group is not null) { GoBack(); e.Handled = true; }
        else if (e.Key == Key.Home && mods == ModifierKeys.None && _group is not null) { Navigate(null); e.Handled = true; }
    }

    protected override async void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control), shift = mods.HasFlag(ModifierKeys.Shift), alt = mods.HasFlag(ModifierKeys.Alt);
        bool inSearch = SearchBox.IsKeyboardFocusWithin;

        // Ctrl+1…Ctrl+0 (Ctrl+Alt = plain text): paste first-ten position.
        if (ctrl && !shift && key is >= Key.D0 and <= Key.D9)
        {
            int n = key == Key.D0 ? 9 : key - Key.D1;
            e.Handled = true;
            if (n < _rows.Count) await PasteRows(new[] { _rows[n] }, alt ? PasteFormat.PlainText : null);
            return;
        }

        switch (key)
        {
            case Key.Enter when !ctrl && !(inSearch && (_searchTimer.IsEnabled || SearchBox.Text != _lastQuery)):
            {
                e.Handled = true;
                if (alt && shift) { await PasteSelected(PasteFormat.Markdown); break; }
                if (alt) { if (SelectedRow() is { } r) { HideForDialog(); await ClipActions.Properties(r.Id, null); } break; }
                if (shift) { await PasteSelected(PasteFormat.PlainText); break; }
                if (SelectedRow() is { IsGroup: true } g) { Navigate(g.Id); break; }
                await PasteSelected(null);
                break;
            }
            case Key.Escape:
                e.Handled = true;
                if (shift) { HidePopup(restoreFocus: true); break; }
                if (SearchBox.Text.Length > 0) { SearchBox.Text = ""; Reload(keepSelection: false); List.Focus(); }
                else HidePopup(restoreFocus: true);
                break;
            case Key.F when ctrl && alt:
                e.Handled = true; CycleSearchMode(); break;
            case Key.F when ctrl:
                e.Handled = true; SearchBox.Focus(); SearchBox.SelectAll(); break;
            case Key.G when ctrl:
                e.Handled = true; SetSidebar(Sidebar.Visibility != Visibility.Visible); break;
            case Key.C when ctrl && !inSearch:
                e.Handled = true; await CopySelected(PasteFormat.Original); break;
            case Key.Delete when !inSearch:
                e.Handled = true; await DeleteSelected(); break;
            case Key.N when ctrl && alt:
                e.Handled = true; HideForDialog(); ClipActions.NewStickyNote(); break;
            case Key.N when ctrl && shift:
                e.Handled = true; NewGroupFromSelection(); break;
            case Key.N when ctrl:
                e.Handled = true; HideForDialog(); ClipActions.NewClip(); break;
            case Key.E when ctrl:
                e.Handled = true; if (SelectedRow() is { } er) { HideForDialog(); await ClipActions.Edit(er.Id, null); } break;
            case Key.I when ctrl:
                e.Handled = true; if (SelectedRow() is { } ir) { HideForDialog(); await ClipActions.Properties(ir.Id, null); } break;
            case Key.S when ctrl && shift:
                e.Handled = true; await ClipActions.SaveAs(SelectedIds(), this); break;
            case Key.F3:
                e.Handled = true; await PreviewSelected(); break;
            case Key.F5:
            case Key.R when ctrl:
                e.Handled = true; Reload(keepSelection: true); break;
            case Key.F7:
                e.Handled = true; NewGroupFromSelection(); break;
            case Key.L when ctrl && shift:
                e.Handled = true; AppServices.Vault.LockNow(); break;
            case Key.L when ctrl:
                e.Handled = true; await ClipActions.ToggleLock(SelectedIds(), this); break;
            case Key.Space when ctrl:
                e.Handled = true; SetAlwaysOnTop(!AppServices.Ui.AlwaysOnTop); break;
            case Key.Left when alt:
            case Key.Up when alt:
                e.Handled = true; GoBack(); break;
            case Key.Home when ctrl:
                e.Handled = true; Navigate(null); break;
            case Key.A when ctrl && !inSearch:
                e.Handled = true; List.SelectAll(); break;
            case Key.OemComma when ctrl:
                e.Handled = true; HidePopup(restoreFocus: false); AppServices.ShowSettings(null); break;
            case Key.W when ctrl:
                e.Handled = true; HidePopup(restoreFocus: true); break;
            default:
                if (!inSearch && TryClipShortcut(key, mods)) e.Handled = true;
                break;
        }
    }

    /// <summary>In-popup (non-global) clip shortcuts: paste the clip / open the group.</summary>
    private bool TryClipShortcut(Key key, ModifierKeys mods)
    {
        if (mods == ModifierKeys.None || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt) return false;
        var hk = HotkeyRecorder.FromKey(key, mods);
        if (hk is null) return false;
        int code = HotkeyService.EncodeClipShortcut(hk);
        try
        {
            var hit = Store.ClipsWithShortcuts().FirstOrDefault(c => c.Shortcut == code && !c.GlobalShortcut);
            if (hit is null) return false;
            if (hit.IsGroup) Navigate(hit.Id);
            else _ = PasteIds(new[] { hit.Id }, null);
            return true;
        }
        catch { return false; }
    }

    // ================================================================== actions

    private ClipRow? SelectedRow() => List.SelectedItem as ClipRow;

    /// <summary>Selected ids in visual order.</summary>
    private List<long> SelectedIds() =>
        List.SelectedItems.OfType<ClipRow>().OrderBy(r => _rows.IndexOf(r)).Select(r => r.Id).ToList();

    private void HideForDialog() => HidePopup(restoreFocus: false);

    private async Task PasteSelected(PasteFormat? format, TextTransform? transform = null)
    {
        var rows = List.SelectedItems.OfType<ClipRow>().Where(r => !r.IsGroup).OrderBy(r => _rows.IndexOf(r)).ToList();
        if (rows.Count == 0) return;
        await PasteRows(rows, format, transform);
    }

    private Task PasteRows(IReadOnlyList<ClipRow> rows, PasteFormat? format, TextTransform? transform = null) =>
        PasteIds(rows.Where(r => !r.IsGroup).Select(r => r.Id).ToList(), format, transform);

    private async Task PasteIds(IReadOnlyList<long> ids, PasteFormat? format, TextTransform? transform = null)
    {
        if (ids.Count == 0) return;
        // Unlock before hiding so the prompt has an owner and the popup comes back if the user cancels.
        if (ids.Any(id => Store.Clip(id)?.IsLocked == true) && Store.VaultKey is null)
        {
            using var _ = AppServices.SuppressPopupAutoHide();
            if (!await AppServices.Vault.RequestUnlockAsync("paste a locked note", this)) return;
        }
        RememberSearch();
        var target = _target;
        HidePopup(restoreFocus: false);
        await ClipActions.Paste(ids, format, transform, target);
    }

    /// <summary>Special Paste ▸ Stitch Images: the selected clips (selection order) as one image.</summary>
    private async Task PasteStitchedSelected(StitchDirection dir)
    {
        var ids = List.SelectedItems.OfType<ClipRow>().Where(r => !r.IsGroup).OrderBy(r => _rows.IndexOf(r)).Select(r => r.Id).ToList();
        if (ids.Count == 0) return;
        if (ids.Any(id => Store.Clip(id)?.IsLocked == true) && Store.VaultKey is null)
        {
            using var _ = AppServices.SuppressPopupAutoHide();
            if (!await AppServices.Vault.RequestUnlockAsync("paste a locked note", this)) return;
        }
        var target = _target;
        HidePopup(restoreFocus: false);
        await ClipActions.PasteStitched(ids, dir, target);
    }

    private async Task CopySelected(PasteFormat format, TextTransform? transform = null)
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        using var _ = AppServices.SuppressPopupAutoHide();
        await ClipActions.Copy(ids, format, transform);
    }

    private async Task DeleteSelected()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        int idx = List.SelectedIndex;
        using (AppServices.SuppressPopupAutoHide())
            await ClipActions.Delete(ids, this);
        Activate();
        Reload(keepSelection: false);
        await Dispatcher.InvokeAsync(() =>
        {
            if (_rows.Count > 0) List.SelectedIndex = Math.Clamp(idx, 0, _rows.Count - 1);
        }, DispatcherPriority.Background);
    }

    private async Task PreviewSelected()
    {
        if (SelectedRow() is not { IsGroup: false } r) return;
        using var _ = AppServices.SuppressPopupAutoHide();
        await ClipActions.Preview(r.Id, this);
    }

    private void NewGroupFromSelection()
    {
        var ids = SelectedIds();
        using var _ = AppServices.SuppressPopupAutoHide();
        var id = ClipActions.NewGroup(_group ?? ClipConstants.TopLevelParent, this, ids);
        if (id is not null) { LoadGroups(); Reload(keepSelection: false); }
        Activate();
    }

    private void SetAlwaysOnTop(bool on)
    {
        AppServices.Ui.AlwaysOnTop = on;
        TopToggle.IsChecked = on;
        AppServices.SaveUiSoon();
        UpdateStatus();
    }

    private async Task ToggleVaultFromButton()
    {
        var v = AppServices.Vault;
        using var _ = AppServices.SuppressPopupAutoHide();
        if (v.IsUnlocked) v.LockNow();
        else if (v.IsSetUp) await v.RequestUnlockAsync("show your locked notes", this);
        else Dialogs.Info(this, "Locked notes", "Select clips and press Ctrl+L to lock them. The first time, ClipFox asks how you want to unlock them (Windows Hello / Windows password, or a ClipFox password).");
        Activate();
    }

    private async void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if ((e.OriginalSource as DependencyObject)?.FindAncestor<ListBoxItem>() is null) return;
        if (SelectedRow() is { IsGroup: true } g) { Navigate(g.Id); return; }
        await PasteSelected(null);
    }

    // ================================================================== drag out

    private void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStart is not Point start) return;
        var pos = e.GetPosition(List);
        if (Math.Abs(pos.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if ((e.OriginalSource as DependencyObject)?.FindAncestor<ListBoxItem>() is null) return;
        if ((e.OriginalSource as DependencyObject)?.FindAncestor<ScrollBar>() is not null) return;
        _dragStart = null;
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        DataObject? data;
        try { data = DragOut.Build(ids); }
        catch (Exception ex) { Log.Error("Drag build failed", ex); return; }
        if (data is null)
        {
            if (ids.Any(id => Store.Clip(id)?.IsLocked == true)) AppServices.ShowMessage("Unlock locked notes to drag them");
            return;
        }
        using var _ = AppServices.SuppressPopupAutoHide();
        try { DragDrop.DoDragDrop(List, data, DragDropEffects.Copy); }
        catch (Exception ex) { Log.Warn($"Drag failed: {ex.GetType().Name}"); }
    }

    // ================================================================== menus

    private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Count == 0) { e.Handled = true; return; }
        List.ContextMenu = BuildContextMenu(ids);
    }

    private static MenuItem Item(string header, Func<Task>? action, string? gesture = null, bool enabled = true)
    {
        var m = new MenuItem { Header = header, InputGestureText = gesture ?? "", IsEnabled = enabled };
        if (action is not null) m.Click += async (_, _) =>
        {
            try { await action(); } catch (Exception ex) { Log.Error($"Menu action '{header}' failed", ex); }
        };
        return m;
    }

    private static MenuItem Item(string header, Action action, string? gesture = null, bool enabled = true) =>
        Item(header, () => { action(); return Task.CompletedTask; }, gesture, enabled);

    private ContextMenu BuildContextMenu(List<long> ids)
    {
        var menu = new ContextMenu();
        var first = Store.Clip(ids[0]);
        bool single = ids.Count == 1;
        bool group = single && first?.IsGroup == true;
        bool allLocked = ids.All(id => Store.Clip(id)?.IsLocked == true);
        bool inGroup = _group is not null;

        if (group)
        {
            menu.Items.Add(Item("Open group", () => Navigate(ids[0]), "Enter"));
            menu.Items.Add(Item("Rename group…", () => { using var _ = AppServices.SuppressPopupAutoHide(); ClipActions.RenameGroup(ids[0], this); LoadGroups(); Reload(true); }));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Delete group", DeleteSelected, "Del"));
            return menu;
        }

        menu.Items.Add(Item("Paste", () => PasteSelected(null), "Enter"));
        var pasteAs = new MenuItem { Header = "Paste As" };
        var copyAs = new MenuItem { Header = "Copy As" };
        foreach (var f in PasteFormats.All)
        {
            var fmt = f;
            string g = fmt switch { PasteFormat.PlainText => "Shift+Enter", PasteFormat.Markdown => "Alt+Shift+Enter", _ => "" };
            pasteAs.Items.Add(Item(PasteFormats.Title(fmt), () => PasteSelected(fmt), g));
            copyAs.Items.Add(Item(PasteFormats.Title(fmt), () => CopySelected(fmt), fmt == PasteFormat.Original ? "Ctrl+C" : null));
        }
        menu.Items.Add(pasteAs);
        menu.Items.Add(copyAs);
        var special = new MenuItem { Header = "Special Paste" };
        foreach (var t in TextTransforms.All)
        {
            var tr = t;
            special.Items.Add(Item(TextTransforms.Title(tr), () => PasteSelected(PasteFormat.PlainText, tr)));
        }
        special.Items.Add(new Separator());
        special.Items.Add(Item("Stitch Images Side by Side", () => PasteStitchedSelected(StitchDirection.Horizontal)));
        special.Items.Add(Item("Stitch Images Top to Bottom", () => PasteStitchedSelected(StitchDirection.Vertical)));
        menu.Items.Add(special);
        menu.Items.Add(new Separator());

        var stickies = new MenuItem { Header = "Stickies" };
        stickies.Items.Add(Item("Make top sticky", () => { foreach (var id in ids) Store.MakeTopSticky(id, inGroup); }));
        stickies.Items.Add(Item("Make last sticky", () => { foreach (var id in ids) Store.MakeLastSticky(id, inGroup); }));
        stickies.Items.Add(Item("Replace top sticky", () => Store.ReplaceTopSticky(ids[0], inGroup), enabled: single));
        stickies.Items.Add(Item("Remove sticky", () => { foreach (var id in ids) Store.RemoveSticky(id); }));
        stickies.Items.Add(new Separator());
        stickies.Items.Add(Item("New sticky note…", () => { HideForDialog(); ClipActions.NewStickyNote(); }, "Ctrl+Alt+N"));
        menu.Items.Add(stickies);

        var order = new MenuItem { Header = "Order" };
        order.Items.Add(Item("Move to top", () => { foreach (var id in ids.AsEnumerable().Reverse()) Store.MoveToTop(id); }));
        order.Items.Add(Item("Move up", () => { foreach (var id in ids) Store.MoveUp(id, _group); }));
        order.Items.Add(Item("Move down", () => { foreach (var id in ids.AsEnumerable().Reverse()) Store.MoveDown(id, _group); }));
        order.Items.Add(Item("Move to bottom", () => { foreach (var id in ids) Store.MoveToBottom(id); }));
        menu.Items.Add(order);

        var groups = new MenuItem { Header = "Groups" };
        groups.Items.Add(Item("New group from selection…", NewGroupFromSelection, "F7"));
        groups.Items.Add(Item("Move to top level", () => Store.Move(ids, ClipConstants.TopLevelParent), enabled: true));
        try
        {
            var all = Store.Groups().OrderBy(g => g.Text, StringComparer.CurrentCultureIgnoreCase).Take(200).ToList();
            if (all.Count > 0)
            {
                groups.Items.Add(new Separator());
                foreach (var g in all)
                {
                    var gid = g.Id;
                    groups.Items.Add(Item("Move to \"" + (g.Text.Length > 40 ? g.Text[..40] + "…" : g.Text) + "\"", () => Store.Move(ids, gid)));
                }
            }
        }
        catch { }
        menu.Items.Add(groups);
        menu.Items.Add(new Separator());

        menu.Items.Add(Item(allLocked ? "Remove lock…" : (ids.Count == 1 ? "Lock" : $"Lock {ids.Count} clips"),
            async () => { using var _ = AppServices.SuppressPopupAutoHide(); await ClipActions.ToggleLock(ids, this); }, "Ctrl+L"));
        menu.Items.Add(Item("Show as desktop note", async () => { HideForDialog(); await ClipActions.ShowAsDesktopNote(ids[0], null); }, enabled: single));
        menu.Items.Add(Item("Edit…", async () => { HideForDialog(); await ClipActions.Edit(ids[0], null); }, "Ctrl+E", single));
        menu.Items.Add(Item("Preview", PreviewSelected, "F3", single));
        menu.Items.Add(Item("Save as…", () => ClipActions.SaveAs(ids, this), "Ctrl+Shift+S"));
        menu.Items.Add(Item("Properties", async () => { HideForDialog(); await ClipActions.Properties(ids[0], null); }, "Alt+Enter", single));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(ids.Count == 1 ? "Delete" : $"Delete {ids.Count} clips", DeleteSelected, "Del"));
        return menu;
    }

    private void ShowMoreMenu()
    {
        var menu = new ContextMenu { PlacementTarget = MenuButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("New clip…", () => { HideForDialog(); ClipActions.NewClip(); }, "Ctrl+N"));
        menu.Items.Add(Item("New sticky note…", () => { HideForDialog(); ClipActions.NewStickyNote(); }, "Ctrl+Alt+N"));
        menu.Items.Add(Item("New group…", () => { using var _ = AppServices.SuppressPopupAutoHide(); if (ClipActions.NewGroup(_group ?? ClipConstants.TopLevelParent, this) is not null) { LoadGroups(); Reload(true); } }));
        menu.Items.Add(new Separator());
        var mode = new MenuItem { Header = "Search mode" };
        foreach (var (title, value) in new[] { ("Wildcard", "wildcard"), ("Contains", "contains"), ("Regex", "regex") })
        {
            var v = value;
            var mi = Item(title, () =>
            {
                AppServices.Settings.SearchMode = v;
                try { AppServices.Settings.Save(); } catch { }
                ModeButton.Content = ModeTitle(AppServices.Settings.SearchQueryMode);
                Reload(false);
            });
            mi.IsChecked = AppServices.Settings.SearchMode.Equals(v, StringComparison.OrdinalIgnoreCase);
            mode.Items.Add(mi);
        }
        var full = Item("Search full text", () => { AppServices.Ui.SearchFullText = !AppServices.Ui.SearchFullText; AppServices.SaveUiSoon(); Reload(false); });
        full.IsChecked = AppServices.Ui.SearchFullText;
        mode.Items.Add(new Separator());
        mode.Items.Add(full);
        menu.Items.Add(mode);
        if (AppServices.Ui.SearchHistory.Count > 0)
        {
            var hist = new MenuItem { Header = "Recent searches" };
            foreach (var q in AppServices.Ui.SearchHistory)
            {
                var query = q;
                hist.Items.Add(Item(query.Length > 50 ? query[..50] + "…" : query, () => { SearchBox.Text = query; Reload(false); }));
            }
            menu.Items.Add(hist);
        }
        menu.Items.Add(new Separator());
        var v2 = AppServices.Vault;
        menu.Items.Add(Item(v2.IsUnlocked ? "Lock notes now" : "Unlock notes…", ToggleVaultFromButton, v2.IsUnlocked ? "Ctrl+Shift+L" : null, v2.IsSetUp));
        var connected = Item("Connected to clipboard", () =>
        {
            AppServices.Settings.ConnectedToClipboard = !AppServices.Settings.ConnectedToClipboard;
            AppServices.SaveSettings();
            AppServices.Monitor?.ApplySettings();
            UpdateStatus();
        });
        connected.IsChecked = AppServices.Settings.ConnectedToClipboard;
        menu.Items.Add(connected);
        var top = Item("Always on top", () => SetAlwaysOnTop(!AppServices.Ui.AlwaysOnTop), "Ctrl+Space");
        top.IsChecked = AppServices.Ui.AlwaysOnTop;
        menu.Items.Add(top);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Settings…", () => { HidePopup(false); AppServices.ShowSettings(null); }, "Ctrl+,"));
        menu.IsOpen = true;
    }
}

internal static class VisualTreeExtensions
{
    public static T? FindAncestor<T>(this DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T t) return t;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    public static void ShowAndActivate(this Window w)
    {
        if (!w.IsVisible) w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        WinFocus.ForceForeground(new WindowInteropHelper(w).Handle);
    }
}
