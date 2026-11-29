using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.UI;

/// <summary>Desktop sticky notes: one floating window per clip, colours, remembered frames, restore at launch.</summary>
internal static class StickyNotes
{
    public static readonly string[] ColorNames = { "yellow", "green", "pink", "blue", "purple", "grey" };
    private static readonly Dictionary<long, StickyNoteWindow> Open = new();

    public static (Color Paper, Color Bar, Color Text) Palette(string? name, bool dark)
    {
        string P(string l, string d) => dark ? d : l;
        (string paper, string bar) = (name ?? "yellow").ToLowerInvariant() switch
        {
            "green" => (P("#CDEFC4", "#2E4D2E"), P("#AEE3A1", "#385C38")),
            "pink" => (P("#FFD3E2", "#5A2E43"), P("#FFB6CE", "#6B3752")),
            "blue" => (P("#CFE5FF", "#28405C"), P("#A9D0FF", "#304D6E")),
            "purple" => (P("#E3D6FF", "#44315C"), P("#CDB8FF", "#523B6E")),
            "grey" or "gray" => (P("#E9E9EB", "#3A3A3C"), P("#D5D5D8", "#48484A")),
            _ => (P("#FFF3A6", "#5C5321"), P("#FFE873", "#6E6328")),
        };
        return ((Color)ColorConverter.ConvertFromString(paper), (Color)ColorConverter.ConvertFromString(bar),
            (Color)ColorConverter.ConvertFromString(dark ? "#F2F2F2" : "#2B2B2B"));
    }

    public static string ColorOf(long id) => AppServices.Ui.NoteColors.TryGetValue(id, out var c) ? c : "yellow";

    public static Brush BarBrush(long id)
    {
        var (_, bar, _) = Palette(ColorOf(id), dark: false);
        var b = new SolidColorBrush(ThemeManager.Mix(bar, Colors.Black, 0.25)); b.Freeze();
        return b;
    }

    public static void SetColor(long id, string color)
    {
        AppServices.Ui.NoteColors[id] = ColorNames.Contains(color) ? color : "yellow";
        AppServices.SaveUiSoon();
        if (Open.TryGetValue(id, out var w)) w.ApplyColors();
    }

    public static void Show(long id)
    {
        if (Open.TryGetValue(id, out var existing)) { existing.ShowAndActivate(); return; }
        if (AppServices.Store.Clip(id) is not { IsGroup: false }) return;
        var w = new StickyNoteWindow(id);
        Open[id] = w;
        w.Closed += (_, _) => Open.Remove(id);
        var ids = AppServices.Ui.OpenNoteIds;
        if (!ids.Contains(id)) { ids.Add(id); if (ids.Count > 50) ids.RemoveAt(0); AppServices.SaveUiSoon(); }
        w.Show();
    }

    /// <summary>User closed a note: it no longer reopens at launch.</summary>
    public static void Closed(long id)
    {
        AppServices.Ui.OpenNoteIds.Remove(id);
        AppServices.SaveUiSoon();
    }

    /// <summary>Clip deleted: close the window and forget colour, frame and open state.</summary>
    public static void Forget(long id)
    {
        if (Open.TryGetValue(id, out var w)) w.CloseSilently();
        var ui = AppServices.Ui;
        ui.NoteColors.Remove(id); ui.NoteFrames.Remove(id); ui.OpenNoteIds.Remove(id); ui.NotesNotTopmost.Remove(id);
        AppServices.SaveUiSoon();
    }

    public static void Restore()
    {
        if (!AppServices.Ui.RestoreDesktopNotes) return;
        foreach (var id in AppServices.Ui.OpenNoteIds.ToList())
        {
            if (AppServices.Store.Clip(id) is null) { AppServices.Ui.OpenNoteIds.Remove(id); continue; }
            try { Show(id); } catch (Exception ex) { Log.Error("Restoring a desktop note failed", ex); }
        }
    }

    public static void OnStoreChanged()
    {
        foreach (var (id, w) in Open.ToList())
        {
            if (AppServices.Store.Clip(id) is null) Forget(id);
        }
    }

    public static void OnVaultChanged()
    {
        foreach (var w in Open.Values.ToList()) w.RefreshLockState();
    }

    /// <summary>Exit: flush pending edits but keep OpenNoteIds so notes come back next launch.</summary>
    public static void SaveAllForExit()
    {
        foreach (var w in Open.Values.ToList()) w.FlushForExit();
    }
}

/// <summary>Floating desktop note window (plain-text editing, 0.6 s autosave, locked view).</summary>
internal sealed class StickyNoteWindow : Window
{
    private readonly long _id;
    private readonly TextBox _editor;
    private readonly Border _bar;
    private readonly Border _paper;
    private readonly StackPanel _lockedView;
    private readonly TextBlock _title;
    private readonly ToggleButton _pin;
    private readonly Button _lockButton;
    private readonly DispatcherTimer _autosave;
    private string? _pendingText;
    private bool _loadingText;
    private bool _silentClose;

    public StickyNoteWindow(long id)
    {
        _id = id;
        _autosave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _autosave.Tick += (_, _) => { _autosave.Stop(); Save(); };
        Title = "Sticky note";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        MinWidth = 180; MinHeight = 140;
        Width = 260; Height = 220;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SetResourceReference(FontFamilyProperty, "Font.Text");
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(5), GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false });

        _title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), FontWeight = FontWeights.SemiBold, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        var colorBtn = BarButton("", "Colour");
        colorBtn.Click += (_, _) => ShowColorMenu(colorBtn);
        _pin = new ToggleButton { Content = "", ToolTip = "Keep above other windows", Style = (Style)FindResource("IconToggle"), Width = 26, Height = 24 };
        _pin.Click += (_, _) => SetTopmost(_pin.IsChecked == true);
        _lockButton = BarButton("", "Lock");
        _lockButton.Click += async (_, _) => await LockButtonClicked();
        var closeBtn = BarButton("", "Close");
        closeBtn.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(colorBtn); buttons.Children.Add(_pin); buttons.Children.Add(_lockButton); buttons.Children.Add(closeBtn);
        var barGrid = new Grid();
        barGrid.Children.Add(_title);
        barGrid.Children.Add(buttons);
        _bar = new Border { Height = 28, Child = barGrid, Background = Brushes.Transparent };
        _bar.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 1) { try { DragMove(); } catch (InvalidOperationException) { } } };

        _editor = new TextBox
        {
            AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, Padding = new Thickness(8, 4, 8, 8), VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 14,
        };
        _editor.Style = (Style)FindResource("TextArea");
        _editor.Background = Brushes.Transparent;
        _editor.BorderThickness = new Thickness(0);
        _editor.TextChanged += (_, _) => { if (!_loadingText) { _autosave.Stop(); _autosave.Start(); AppServices.Vault.NoteActivity(); } };

        var unlock = new Button { Content = "Unlock…", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        unlock.Click += async (_, _) => { if (await AppServices.Vault.RequestUnlockAsync("show this note", this)) RefreshLockState(); };
        _lockedView = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _lockedView.Children.Add(new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("Font.Icons"), FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center });
        _lockedView.Children.Add(new TextBlock { Text = "Locked note", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), FontWeight = FontWeights.SemiBold });
        _lockedView.Children.Add(unlock);

        var body = new Grid();
        body.Children.Add(_editor);
        body.Children.Add(_lockedView);
        var dock = new DockPanel();
        DockPanel.SetDock(_bar, Dock.Top);
        dock.Children.Add(_bar);
        dock.Children.Add(body);
        _paper = new Border { Child = dock, BorderThickness = new Thickness(1) };
        Content = _paper;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            ThemeManager.RoundCorners(hwnd);
            RestoreFrame(hwnd);
        };
        LocationChanged += (_, _) => RememberFrame();
        SizeChanged += (_, _) => RememberFrame();
        ThemeManager.ThemeChanged += ApplyColors;
        Closing += OnClosing;
        Closed += (_, _) => ThemeManager.ThemeChanged -= ApplyColors;

        _pin.IsChecked = !AppServices.Ui.NotesNotTopmost.Contains(id);
        Topmost = _pin.IsChecked == true;
        ApplyColors();
        RefreshLockState();
    }

    private Button BarButton(string glyph, string tip) =>
        new() { Content = glyph, ToolTip = tip, Style = (Style)FindResource("IconButton"), Width = 26, Height = 24 };

    public void ApplyColors()
    {
        var (paper, bar, text) = StickyNotes.Palette(StickyNotes.ColorOf(_id), ThemeManager.IsDark);
        _paper.Background = new SolidColorBrush(paper);
        _paper.BorderBrush = new SolidColorBrush(ThemeManager.Mix(bar, Colors.Black, 0.1));
        _bar.Background = new SolidColorBrush(bar);
        var fg = new SolidColorBrush(text);
        Foreground = fg; _editor.Foreground = fg; _editor.CaretBrush = fg; _title.Foreground = fg;
        foreach (var b in new Control[] { _pin, _lockButton }) b.Foreground = fg;
    }

    private bool IsHiddenLocked => AppServices.Store.Clip(_id) is { IsLocked: true } && AppServices.Store.VaultKey is null;

    public void RefreshLockState()
    {
        var clip = AppServices.Store.Clip(_id);
        if (clip is null) return;
        bool hidden = clip.IsLocked && AppServices.Store.VaultKey is null;
        _lockButton.Content = clip.IsLocked ? (hidden ? "" : "") : "";
        _lockButton.ToolTip = clip.IsLocked ? (hidden ? "Unlock" : "Lock notes now / remove lock") : "Lock this note";
        if (hidden)
        {
            // The note's text is never put in the window while locked.
            if (_autosave.IsEnabled) { _autosave.Stop(); _pendingText = _editor.Text; }
            _loadingText = true; _editor.Clear(); _loadingText = false;
            _editor.Visibility = Visibility.Collapsed;
            _lockedView.Visibility = Visibility.Visible;
            _title.Text = "Locked note";
            Title = "Locked note";
            return;
        }
        _editor.Visibility = Visibility.Visible;
        _lockedView.Visibility = Visibility.Collapsed;
        if (_pendingText is not null) { var p = _pendingText; _pendingText = null; LoadText(p); Save(); }
        else LoadText(ReadText());
        var title = clip.Text.Split('\n')[0];
        _title.Text = title.Length > 40 ? title[..40] : title;
        Title = "Sticky note";
    }

    private string ReadText()
    {
        var data = AppServices.Store.Data(_id, ClipTypes.PlainText);
        if (data is not null) return Encoding.UTF8.GetString(data);
        var rtf = AppServices.Store.Data(_id, ClipTypes.Rtf);
        return rtf is not null ? RichText.RtfToPlainText(rtf) ?? "" : "";
    }

    private void LoadText(string text)
    {
        if (_editor.Text == text) return;
        _loadingText = true;
        _editor.Text = text;
        _editor.CaretIndex = text.Length;
        _loadingText = false;
    }

    private void Save()
    {
        if (_editor.Visibility != Visibility.Visible) return;
        var store = AppServices.Store;
        var clip = store.Clip(_id);
        if (clip is null) return;
        var text = _editor.Text;
        try
        {
            var old = ReadText();
            if (old == text) return;
            // Keep non-text formats; drop stale RTF/HTML copies (the note is edited as plain text).
            var keep = store.Formats(_id).Where(f => f.Type is not (ClipTypes.PlainText or ClipTypes.Rtf or ClipTypes.Html or ClipTypes.Utf16PlainText)).ToList();
            keep.Insert(0, new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(text)));
            int max = AppServices.Settings.DescTextSize;
            bool autoDescription = clip.Text == ClipboardMonitor.Describe(old, null, null, max) || clip.Text.Length == 0;
            store.ReplaceFormats(_id, keep, autoDescription ? ClipboardMonitor.Describe(text, null, null, max) : null);
            AppServices.Vault.NoteActivity();
        }
        catch (ClipStoreException ex) when (ex.Kind == ClipStoreException.Reason.Locked)
        {
            _pendingText = text; // written after the next unlock
        }
        catch (Exception ex) { Log.Error("Sticky note save failed", ex); }
    }

    private async Task LockButtonClicked()
    {
        var clip = AppServices.Store.Clip(_id);
        if (clip is null) return;
        var vault = AppServices.Vault;
        if (!clip.IsLocked) { Save(); await vault.LockClipsAsync(new[] { _id }, this); RefreshLockState(); return; }
        if (IsHiddenLocked) { if (await vault.RequestUnlockAsync("show this note", this)) RefreshLockState(); return; }
        var menu = new ContextMenu { PlacementTarget = _lockButton, Placement = PlacementMode.Bottom };
        var lockNow = new MenuItem { Header = "Lock notes now" };
        lockNow.Click += (_, _) => { Save(); vault.LockNow(); };
        var remove = new MenuItem { Header = "Remove lock…" };
        remove.Click += async (_, _) => { await vault.RemoveLockAsync(new[] { _id }, this); RefreshLockState(); };
        menu.Items.Add(lockNow); menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    private void ShowColorMenu(UIElement anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var c in StickyNotes.ColorNames)
        {
            var name = c;
            var (paper, _, _) = StickyNotes.Palette(name, ThemeManager.IsDark);
            var item = new MenuItem
            {
                Header = char.ToUpperInvariant(name[0]) + name[1..],
                IsChecked = StickyNotes.ColorOf(_id) == name,
                Icon = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(paper), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1) },
            };
            item.Click += (_, _) => StickyNotes.SetColor(_id, name);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void SetTopmost(bool on)
    {
        Topmost = on;
        var list = AppServices.Ui.NotesNotTopmost;
        if (on) list.Remove(_id); else if (!list.Contains(_id)) list.Add(_id);
        AppServices.SaveUiSoon();
    }

    private void RestoreFrame(IntPtr hwnd)
    {
        if (!AppServices.Ui.NoteFrames.TryGetValue(_id, out var f))
        {
            // New note: near the cursor.
            var c = WinFocus.CursorPosition();
            Native.SetWindowPos(hwnd, IntPtr.Zero, c.X - 40, c.Y - 20, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            return;
        }
        // Frames are physical pixels. Ignore absurd sizes and frames no longer on any monitor.
        int w = (int)Math.Clamp(f.Width, 120, 4000), h = (int)Math.Clamp(f.Height, 100, 4000);
        var rect = new Native.RECT((int)f.Left, (int)f.Top, (int)f.Left + w, (int)f.Top + h);
        var areas = WinFocus.MonitorWorkAreas();
        bool visible = areas.Any(a => rect.Left < a.Right - 40 && rect.Right > a.Left + 40 && rect.Top < a.Bottom - 30 && rect.Top >= a.Top - 10);
        if (!visible && areas.Count > 0)
        {
            var a = WinFocus.WorkAreaAt(WinFocus.CursorPosition());
            rect = new Native.RECT(a.Left + 40, a.Top + 40, a.Left + 40 + w, a.Top + 40 + h);
        }
        Native.SetWindowPos(hwnd, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    private void RememberFrame()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !IsVisible || WindowState != WindowState.Normal) return;
        if (!Native.GetWindowRect(hwnd, out var r)) return;
        AppServices.Ui.NoteFrames[_id] = new NoteFrame { Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height };
        AppServices.SaveUiSoon();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_autosave.IsEnabled) { _autosave.Stop(); Save(); }
        if (_pendingText is not null && !_silentClose)
        {
            int choice = Dialogs.Choose(this, "Unlock to save your changes?", "This note is locked, so your last edit hasn't been saved yet.",
                new[] { "Unlock and save", "Discard my changes" }, ok: "Continue");
            if (choice < 0) { e.Cancel = true; return; }
            if (choice == 0)
            {
                e.Cancel = true;
                _ = UnlockAndSaveThenClose();
                return;
            }
            _pendingText = null;
        }
        if (!_silentClose) StickyNotes.Closed(_id);
    }

    private async Task UnlockAndSaveThenClose()
    {
        if (!await AppServices.Vault.RequestUnlockAsync("save this note", this)) return;
        RefreshLockState();
        Close();
    }

    public void CloseSilently() { _silentClose = true; _pendingText = null; Close(); }

    public void FlushForExit()
    {
        if (_autosave.IsEnabled) { _autosave.Stop(); Save(); }
        _silentClose = true;
    }
}
