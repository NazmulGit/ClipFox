// CaptureSession.cs — one capture: the overlays (one per monitor), the keyboard map, window mode, Beautify state and
// the actions (copy / save / upload / share / search / print / pin / close). Overlays are hidden (not closed) while a
// modal dialog is up so cancelling Save or Print returns to the still-editable capture.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipFox.Core.Beautify;
using ClipFox.Core.Upload;

namespace ClipFox.App.Screenshot;

internal enum CaptureMode { Area, Window, FullScreen }

internal sealed class CaptureSession
{
    readonly IReadOnlyList<MonitorSnapshot> _snaps;
    readonly IReadOnlyList<WindowInfo> _windows;
    readonly List<CaptureOverlayWindow> _overlays = [];
    CaptureOverlayWindow? _active;
    bool _ended;
    bool _historyAdded;
    BeautifyStyle _beautify;

    public CaptureMode Mode { get; }
    public bool IsModal { get; private set; }
    public bool BeautifyEnabled { get; private set; }
    public double DimOpacity { get; }
    public bool ShowMagnifier { get; }
    public event Action? Ended;

    public CaptureSession(IReadOnlyList<MonitorSnapshot> snaps, IReadOnlyList<WindowInfo> windows, CaptureMode mode)
    {
        _snaps = snaps;
        _windows = windows;
        Mode = mode;
        var s = ScreenshotOutput.Settings;
        DimOpacity = ScreenshotFormats.ClampDimOpacity(s.ScreenshotDimOpacity);
        ShowMagnifier = s.ScreenshotShowMagnifier;
        BeautifyEnabled = s.BeautifyAutoApply;
        _beautify = s.GetBeautifyDefaultStyle();
    }

    public string HintText => Mode == CaptureMode.Window
        ? "Click a window to capture it  ·  drag to select an area  ·  Esc to cancel"
        : "Drag to select an area  ·  Ctrl+A: whole screen  ·  Esc to cancel";

    public void Start()
    {
        foreach (var snap in _snaps)
        {
            var w = new CaptureOverlayWindow(this, snap);
            _overlays.Add(w);
            w.Show();
        }
        var under = OverlayUnderCursor();
        if (under is null) { End(); return; }
        if (Mode == CaptureMode.FullScreen) SelectWholeMonitor(under);
        if (Mode == CaptureMode.Window)
        {
            var (x, y) = ScreenCapture.CursorPosition();
            UpdateHover(under, new Point(x - under.Snap.Bounds.X, y - under.Snap.Bounds.Y));
        }
        under.ActivateOverlay();
        // Activation can race with the hotkey's key-up; try once more when idle.
        under.Dispatcher.BeginInvoke(() => { if (!_ended && !IsModal) (_active ?? under).ActivateOverlay(); }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    CaptureOverlayWindow? OverlayUnderCursor()
    {
        if (_overlays.Count == 0) return null;
        var (x, y) = ScreenCapture.CursorPosition();
        return _overlays.FirstOrDefault(o => o.Snap.Contains(x, y)) ?? _overlays.FirstOrDefault(o => o.Snap.IsPrimary) ?? _overlays[0];
    }

    // ───────────── selection coordination ─────────────

    public void BeginSelectionOn(CaptureOverlayWindow w)
    {
        foreach (var o in _overlays) if (!ReferenceEquals(o, w)) { o.ClearSelection(); o.HoverWindowPx = null; o.InvalidateChrome(); }
        w.HoverWindowPx = null;
        _active = w;
    }

    void SelectWholeMonitor(CaptureOverlayWindow w)
    {
        if (w.IsFrozen) return;
        BeginSelectionOn(w);
        w.SetSelection(new Rect(0, 0, w.Snap.Width, w.Snap.Height), beginEditing: true);
    }

    public void UpdateHover(CaptureOverlayWindow w, Point px)
    {
        if (Mode != CaptureMode.Window || w.Selection is not null) return;
        var dx = w.Snap.Bounds.X + (int)px.X;
        var dy = w.Snap.Bounds.Y + (int)px.Y;
        Rect? found = null;
        foreach (var win in _windows)
        {
            var b = win.Bounds;
            if (dx < b.X || dy < b.Y || dx >= b.X + b.Width || dy >= b.Y + b.Height) continue;
            var r = new Rect(b.X - w.Snap.Bounds.X, b.Y - w.Snap.Bounds.Y, b.Width, b.Height);
            r.Intersect(new Rect(0, 0, w.Snap.Width, w.Snap.Height));
            if (!r.IsEmpty && r.Width >= 1 && r.Height >= 1) found = r;
            break;
        }
        found ??= new Rect(0, 0, w.Snap.Width, w.Snap.Height); // the desktop: whole monitor
        if (w.HoverWindowPx != found)
        {
            foreach (var o in _overlays) if (!ReferenceEquals(o, w) && o.HoverWindowPx is not null) { o.HoverWindowPx = null; o.InvalidateChrome(); }
            w.HoverWindowPx = found;
            w.InvalidateChrome();
        }
    }

    public void OnClickWithoutDrag(CaptureOverlayWindow w, Point px)
    {
        if (Mode != CaptureMode.Window) { w.ClearSelection(); return; }
        UpdateHover(w, px);
        var r = w.HoverWindowPx ?? new Rect(0, 0, w.Snap.Width, w.Snap.Height);
        BeginSelectionOn(w);
        w.SetSelection(r, beginEditing: false);
        var action = ScreenshotActions.Sanitize(ScreenshotOutput.Settings.ScreenshotWindowAction, ScreenshotActions.Editor);
        if (action == ScreenshotActions.Editor) w.BeginEditing();
        else RunNamedAction(action);
    }

    public AnnotationCanvas CreateCanvas(CaptureOverlayWindow w)
    {
        var s = ScreenshotOutput.Settings;
        var c = new AnnotationCanvas(w.Snap)
        {
            Color = BeautifyRenderer.ToColor(s.ScreenshotLastColor, Color.FromRgb(0xFF, 0x3B, 0x30)),
            LineWidth = double.IsFinite(s.ScreenshotLastLineWidth) ? Math.Clamp(s.ScreenshotLastLineWidth, 1, 40) : 3,
            FontSize = double.IsFinite(s.ScreenshotLastFontSize) ? Math.Clamp(s.ScreenshotLastFontSize, 8, 200) : 18,
        };
        if (s.ScreenshotRememberTool) c.Tool = AnnotationTools.Parse(s.ScreenshotLastTool);
        c.ColorPicked += color =>
        {
            var hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            try { Clipboard.SetText(hex); ScreenshotOutput.Hud($"Copied {hex}"); }
            catch (System.Runtime.InteropServices.ExternalException) { ScreenshotOutput.Hud(hex); }
        };
        return c;
    }

    // ───────────── popovers ─────────────

    public void ShowPalette(CaptureOverlayWindow w, FrameworkElement anchor)
    {
        if (w.Canvas is not { } c) return;
        if (w.Popover is ColorPopover) { w.ClosePopover(); return; }
        w.ShowPopover(new ColorPopover(c.Color, color => { c.ApplyColor(color); w.ClosePopover(); }), anchor);
    }

    public void ShowWidths(CaptureOverlayWindow w, FrameworkElement anchor)
    {
        if (w.Canvas is not { } c) return;
        if (w.Popover is WidthPopover) { w.ClosePopover(); return; }
        w.ShowPopover(new WidthPopover(c.LineWidth, c.FontSize, v => { c.ApplyLineWidth(v); w.ClosePopover(); }, v => { c.ApplyFontSize(v); w.ClosePopover(); }), anchor);
    }

    sealed class BeautifyPopover : Border;

    void ToggleBeautify(CaptureOverlayWindow w)
    {
        if (w.Popover is BeautifyPopover) { w.ClosePopover(); return; }
        BitmapSource? small = null;
        double scale = w.Snap.Scale;
        try
        {
            var flat = w.Canvas?.Flatten() ?? w.Snap.Crop(w.SelectionInt32);
            if (flat is not null) { small = BeautifyRenderer.Downscale(flat, 360, out var f); scale = w.Snap.Scale * f; }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or OutOfMemoryException) { }
        var controls = new BeautifyControls(_beautify with { Enabled = BeautifyEnabled }, showEnableToggle: true, small is null ? null : () => small, scale);
        controls.Changed += s =>
        {
            _beautify = s;
            BeautifyEnabled = s.Enabled;
            w.SetBeautifyActive(BeautifyEnabled);
        };
        var scroller = new ScrollViewer { Content = controls, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 560, Padding = new Thickness(6) };
        var pop = new BeautifyPopover { Child = UiKit.Panel(scroller) };
        w.ShowPopover(pop, (FrameworkElement?)w.ActionBar ?? w);
    }

    // ───────────── keyboard ─────────────

    public void OnKey(CaptureOverlayWindow w, KeyEventArgs e)
    {
        if (_ended || IsModal) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        var ctrl = mods.HasFlag(ModifierKeys.Control);
        var shift = mods.HasFlag(ModifierKeys.Shift);
        var alt = mods.HasFlag(ModifierKeys.Alt);
        var target = _active ?? w;

        // Controls inside a popover (sliders, hex fields, combo boxes) own the keyboard; Esc closes the popover.
        if (target.Popover is { } pop && Keyboard.FocusedElement is DependencyObject focused && IsDescendant(focused, pop))
        {
            if (key == Key.Escape) { target.ClosePopover(); e.Handled = true; }
            return;
        }
        // The inline text annotation editor owns the keyboard (it handles Enter/Esc itself).
        if (Keyboard.FocusedElement is TextBoxBase) return;

        var canvas = target.Canvas;
        e.Handled = true;
        switch (key)
        {
            case Key.Escape:
                if (target.Popover is not null) target.ClosePopover();
                else Cancel();
                return;
            case Key.Enter:
                if (target.Selection is not null) RunNamedAction(ScreenshotActions.Sanitize(ScreenshotOutput.Settings.ScreenshotDefaultAction, ScreenshotActions.Copy));
                return;
            case Key.A when ctrl:
                SelectWholeMonitor(OverlayUnderCursor() ?? w);
                return;
            case Key.C when ctrl: Perform(CaptureAction.Copy); return;
            case Key.S when ctrl: Perform(CaptureAction.Save); return;
            case Key.D when ctrl: Perform(CaptureAction.Upload); return;
            case Key.G when ctrl: Perform(CaptureAction.Search); return;
            case Key.P when ctrl: Perform(CaptureAction.Print); return;
            case Key.B when ctrl: Perform(CaptureAction.Beautify); return;
            case Key.T when ctrl: Perform(CaptureAction.Pin); return;
            case Key.W when ctrl: Cancel(); return;
            case Key.Z when ctrl && shift: canvas?.Redo(); return;
            case Key.Z when ctrl: canvas?.Undo(); return;
            case Key.Y when ctrl: canvas?.Redo(); return;
            case Key.Delete or Key.Back:
                canvas?.DeleteSelected();
                return;
            case Key.Left or Key.Right or Key.Up or Key.Down:
            {
                var step = shift ? 10 : 1;
                double dx = key == Key.Left ? -step : key == Key.Right ? step : 0;
                double dy = key == Key.Up ? -step : key == Key.Down ? step : 0;
                if (canvas is not null && canvas.NudgeSelected(dx, dy)) return;
                target.NudgeSelection(dx, dy);
                return;
            }
        }
        if (!ctrl && !alt && canvas is not null && key is >= Key.A and <= Key.Z)
        {
            var letter = (char)('A' + (key - Key.A));
            var tool = AnnotationTools.Order.FirstOrDefault(t => AnnotationTools.Shortcut(t) == letter, (AnnotationTool)(-1));
            if ((int)tool >= 0) { canvas.Tool = tool; return; }
        }
        e.Handled = false;
    }

    static bool IsDescendant(DependencyObject d, DependencyObject container)
    {
        for (var x = d; x is not null; x = x is Visual ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (ReferenceEquals(x, container)) return true;
        return false;
    }

    /// <summary>Cancels the capture when the user switches to another application (Alt+Tab, Win+D, a click on the
    /// taskbar of another monitor…), so no stale topmost overlay is left behind.</summary>
    public void OnOverlayDeactivated(CaptureOverlayWindow w)
    {
        if (_ended || IsModal) return;
        w.Dispatcher.BeginInvoke(() =>
        {
            if (_ended || IsModal) return;
            var fg = ScreenshotNative.GetForegroundWindow();
            if (fg == IntPtr.Zero) return;
            ScreenshotNative.GetWindowThreadProcessId(fg, out var pid);
            if (pid != (uint)Environment.ProcessId) Cancel();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    // ───────────── actions ─────────────

    void RunNamedAction(string action)
    {
        switch (action)
        {
            case ScreenshotActions.Copy: Perform(CaptureAction.Copy); break;
            case ScreenshotActions.Save: Perform(CaptureAction.Save); break;
            case ScreenshotActions.Upload: Perform(CaptureAction.Upload); break;
            default: (_active)?.BeginEditing(); break;
        }
    }

    public void Perform(CaptureAction action)
    {
        if (_ended || IsModal) return;
        if (action == CaptureAction.Close) { Cancel(); return; }
        var w = _active;
        if (w?.Selection is null) return;
        switch (action)
        {
            case CaptureAction.Beautify: ToggleBeautify(w); return;
            case CaptureAction.Copy: DoCopy(w); return;
            case CaptureAction.Save: DoSave(w); return;
            case CaptureAction.Print: DoPrint(w); return;
            case CaptureAction.Pin: DoPin(w); return;
            case CaptureAction.Upload: DoUpload(w, ShareIntent.Upload); return;
            case CaptureAction.Share: DoUpload(w, ShareIntent.Share); return;
            case CaptureAction.Search: DoUpload(w, ShareIntent.SearchSimilar); return;
        }
    }

    sealed record Output(BitmapSource Image, byte[] Png);

    Output? Compose(CaptureOverlayWindow w, bool annotations = true)
    {
        try
        {
            var img = annotations ? w.Canvas?.Flatten() ?? w.Snap.Crop(w.SelectionInt32) : w.Snap.Crop(w.SelectionInt32);
            if (img is null) return null;
            if (BeautifyEnabled) img = BeautifyRenderer.Render(img, w.Snap.Scale, _beautify with { Enabled = true });
            return new Output(img, ScreenshotOutput.EncodePng(img));
        }
        catch (Exception e) when (e is OutOfMemoryException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            ScreenshotOutput.Hud("The screenshot could not be created: " + e.Message);
            return null;
        }
    }

    void History(Output o)
    {
        if (_historyAdded) return;
        _historyAdded = true;
        ScreenshotOutput.AddToHistory(o.Png, o.Image.PixelWidth, o.Image.PixelHeight);
    }

    public void InstantCopy(CaptureOverlayWindow w)
    {
        _active = w;
        if (Compose(w, annotations: false) is not { } o) return;
        ScreenshotOutput.Copy(o.Png, o.Image);
        History(o);
        End();
        ScreenshotOutput.Hud("Screenshot copied");
    }

    void DoCopy(CaptureOverlayWindow w)
    {
        if (Compose(w) is not { } o) return;
        ScreenshotOutput.Copy(o.Png, o.Image);
        History(o);
        End();
        ScreenshotOutput.Hud("Screenshot copied");
    }

    void DoSave(CaptureOverlayWindow w)
    {
        if (Compose(w) is not { } o) return;
        if (!ScreenshotOutput.Settings.ScreenshotAskWhereToSave)
        {
            try
            {
                var path = ScreenshotOutput.AutoSave(o.Image, o.Png);
                History(o);
                End();
                ScreenshotOutput.Hud("Saved to " + System.IO.Path.GetFileName(path));
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                ScreenshotOutput.Hud("Could not save the screenshot: " + e.Message);
            }
            return;
        }
        string? saved = null;
        RunModal(() =>
        {
            try { saved = ScreenshotOutput.SaveWithDialog(o.Image, o.Png); }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                ScreenshotOutput.Hud("Could not save the screenshot: " + e.Message);
            }
        });
        if (saved is null) return; // cancelled (or failed): back to the editor
        History(o);
        End();
        ScreenshotOutput.Hud("Saved to " + System.IO.Path.GetFileName(saved));
    }

    void DoPrint(CaptureOverlayWindow w)
    {
        if (Compose(w) is not { } o) return;
        var printed = false;
        RunModal(() =>
        {
            try { printed = ScreenshotOutput.Print(o.Image); }
            catch (Exception e) when (e is InvalidOperationException or System.Printing.PrintSystemException or System.Runtime.InteropServices.COMException)
            {
                ScreenshotOutput.Hud("Printing failed: " + e.Message);
            }
        });
        if (!printed) return;
        History(o);
        End();
    }

    void DoPin(CaptureOverlayWindow w)
    {
        if (Compose(w) is not { } o) return;
        var at = w.SelectionOnDesktop;
        History(o);
        End();
        new PinnedScreenshotWindow(o.Image, at.X, at.Y, w.Snap.Scale).Show();
    }

    void DoUpload(CaptureOverlayWindow w, ShareIntent intent)
    {
        if (Compose(w) is not { } o) return;
        var work = w.Snap.WorkArea;
        History(o);
        End();
        SharePanel.Open(o.Image, o.Png, intent, work);
    }

    /// <summary>Hides the overlays while a modal dialog runs, then shows them again unless the session ended.</summary>
    void RunModal(Action dialog)
    {
        IsModal = true;
        foreach (var o in _overlays) o.Hide();
        try { dialog(); }
        finally
        {
            IsModal = false;
            if (!_ended)
            {
                foreach (var o in _overlays) o.Show();
                (_active ?? _overlays.FirstOrDefault())?.ActivateOverlay();
            }
        }
    }

    public void Cancel() => End();

    void End()
    {
        if (_ended) return;
        _ended = true;
        RememberTool();
        foreach (var o in _overlays)
        {
            try { o.PrepareForClose(); o.Close(); }
            catch (InvalidOperationException) { }
        }
        _overlays.Clear();
        Ended?.Invoke();
    }

    void RememberTool()
    {
        var c = _active?.Canvas;
        if (c is null) return;
        var s = ScreenshotOutput.Settings;
        var changed = false;
        if (s.ScreenshotRememberTool && s.ScreenshotLastTool != c.Tool.ToString().ToLowerInvariant()) { s.ScreenshotLastTool = c.Tool.ToString().ToLowerInvariant(); changed = true; }
        var hex = $"#{c.Color.R:X2}{c.Color.G:X2}{c.Color.B:X2}";
        if (s.ScreenshotLastColor != hex) { s.ScreenshotLastColor = hex; changed = true; }
        if (Math.Abs(s.ScreenshotLastLineWidth - c.LineWidth) > 0.01) { s.ScreenshotLastLineWidth = c.LineWidth; changed = true; }
        if (Math.Abs(s.ScreenshotLastFontSize - c.FontSize) > 0.01) { s.ScreenshotLastFontSize = c.FontSize; changed = true; }
        if (changed) ScreenshotOutput.SaveSettings();
    }
}
