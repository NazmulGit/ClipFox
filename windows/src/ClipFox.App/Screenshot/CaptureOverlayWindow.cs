// CaptureOverlayWindow.cs — one borderless topmost tool window per monitor, placed with SetWindowPos in physical
// pixels and pinned there (WM_WINDOWPOSCHANGING), showing the frozen monitor image with Lightshot-style chrome:
// dimming outside the selection, border, 8 handles, live "W × H" badge, magnifier loupe with pixel colour, window
// highlight in window mode. Selections are kept in monitor PIXELS; WPF layout is in DIPs (px / PxPerDip).
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static ClipFox.App.Screenshot.ScreenshotNative;

namespace ClipFox.App.Screenshot;

internal sealed class CaptureOverlayWindow : Window
{
    readonly CaptureSession _session;
    readonly Grid _root = new();
    readonly Image _frozen;
    readonly OverlayChrome _chrome;
    readonly Canvas _layer = new() { ClipToBounds = true };
    IntPtr _hwnd;
    bool _pinRect;

    public MonitorSnapshot Snap { get; }
    public AnnotationCanvas? Canvas { get; private set; }
    public AnnotationToolbar? Toolbar { get; private set; }
    public CaptureActionBar? ActionBar { get; private set; }
    public FrameworkElement? Popover { get; private set; }
    public FrameworkElement? PopoverAnchor { get; private set; }

    /// <summary>Selection in monitor pixels (null = none).</summary>
    public Rect? Selection { get; private set; }
    public bool IsEditing => Canvas is not null && Selection is not null;
    public bool IsFrozen => Canvas is { Count: > 0 };
    Rect Bounds => new(0, 0, Snap.Width, Snap.Height);

    enum Drag { None, Create, Move, Resize }
    Drag _drag;
    Point _dragStartPx;
    Rect _dragOrig;
    ResizeHandle _dragHandle;
    Point? _cursorPx;

    public CaptureOverlayWindow(CaptureSession session, MonitorSnapshot snap)
    {
        _session = session;
        Snap = snap;
        Title = "ClipFox capture";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        AllowsTransparency = false;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // Rough DIP placement; the physical rectangle is applied in SourceInitialized and pinned by the WndProc hook.
        Left = snap.Bounds.X / snap.Scale;
        Top = snap.Bounds.Y / snap.Scale;
        Width = snap.Bounds.Width / snap.Scale;
        Height = snap.Bounds.Height / snap.Scale;
        UseLayoutRounding = false;
        SnapsToDevicePixels = true;
        Cursor = Cursors.Cross;
        Focusable = true;

        _frozen = new Image { Source = snap.Bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(_frozen, BitmapScalingMode.NearestNeighbor);
        _chrome = new OverlayChrome(this);
        _root.Children.Add(_frozen);
        _root.Children.Add(_chrome);
        _root.Children.Add(_layer);
        Content = _root;

        SourceInitialized += OnSourceInitialized;
        PreviewMouseLeftButtonDown += OnDown;
        PreviewMouseMove += OnMove;
        PreviewMouseLeftButtonUp += OnUp;
        PreviewMouseRightButtonDown += OnRightDown;
        PreviewKeyDown += (_, e) => _session.OnKey(this, e);
        Deactivated += (_, _) => _session.OnOverlayDeactivated(this);
        MouseLeave += (_, _) => { _cursorPx = null; _chrome.InvalidateVisual(); };
        SizeChanged += (_, _) => Relayout();
    }

    /// <summary>Physical pixels per DIP in this window (from the actual layout; falls back to the monitor DPI).</summary>
    public double PxPerDip => _root.ActualWidth > 1 ? Snap.Width / _root.ActualWidth : Snap.Scale;

    Point ToPx(Point dip) => new(dip.X * PxPerDip, dip.Y * PxPerDip);
    Rect ToDip(Rect px) => new(px.X / PxPerDip, px.Y / PxPerDip, px.Width / PxPerDip, px.Height / PxPerDip);
    public Point? CursorPx => _cursorPx;

    // ───────────── window placement ─────────────

    void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        MakeToolPopup(_hwnd);
        DisableDwmAnimations(_hwnd);
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        _pinRect = true;
        ApplyPhysicalRect();
    }

    void ApplyPhysicalRect()
    {
        if (_hwnd == IntPtr.Zero) return;
        var b = Snap.Bounds;
        SetWindowPos(_hwnd, HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_NOOWNERZORDER);
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && _pinRect && lParam != IntPtr.Zero)
        {
            // Keep the window exactly on its monitor (WPF's DPI-change handling would otherwise resize it).
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            var b = Snap.Bounds;
            if ((wp.flags & SWP_NOMOVE) == 0 || (wp.flags & SWP_NOSIZE) == 0 || wp.x != b.X || wp.y != b.Y || wp.cx != b.Width || wp.cy != b.Height)
            {
                wp.x = b.X; wp.y = b.Y; wp.cx = b.Width; wp.cy = b.Height;
                wp.flags &= ~(SWP_NOMOVE | SWP_NOSIZE);
                Marshal.StructureToPtr(wp, lParam, false);
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>Brings the overlay to the foreground with keyboard focus.</summary>
    public void ActivateOverlay()
    {
        try
        {
            Activate();
            if (_hwnd != IntPtr.Zero)
            {
                BringWindowToTop(_hwnd);
                SetForegroundWindow(_hwnd);
            }
            Focus();
            Keyboard.Focus(this);
        }
        catch (InvalidOperationException) { }
    }

    public void PrepareForClose() => _pinRect = false;

    // ───────────── selection API (used by the session) ─────────────

    public void ClearSelection()
    {
        Selection = null;
        _drag = Drag.None;
        RemoveEditingUi();
        Cursor = Cursors.Cross;
        _chrome.InvalidateVisual();
    }

    public void SetSelection(Rect px, bool beginEditing)
    {
        var r = SelectionGeometry.Integral(px, Bounds);
        if (r.Width < 1 || r.Height < 1) { ClearSelection(); return; }
        Selection = r;
        if (beginEditing) BeginEditing();
        else Relayout();
        _chrome.InvalidateVisual();
    }

    public Int32Rect SelectionInt32 => Selection is { } s ? new Int32Rect((int)s.X, (int)s.Y, (int)s.Width, (int)s.Height) : Int32Rect.Empty;

    /// <summary>Selection rectangle in virtual-desktop physical pixels.</summary>
    public Int32Rect SelectionOnDesktop
    {
        get
        {
            var s = SelectionInt32;
            return new Int32Rect(Snap.Bounds.X + s.X, Snap.Bounds.Y + s.Y, s.Width, s.Height);
        }
    }

    public void BeginEditing()
    {
        if (Selection is null) return;
        if (Canvas is null)
        {
            Canvas = _session.CreateCanvas(this);
            _layer.Children.Add(Canvas);
            Toolbar = new AnnotationToolbar(Canvas, a => _session.ShowPalette(this, a), a => _session.ShowWidths(this, a));
            ActionBar = new CaptureActionBar(a => _session.Perform(a));
            ActionBar.SetBeautifyActive(_session.BeautifyEnabled);
            _layer.Children.Add(Toolbar);
            _layer.Children.Add(ActionBar);
            Canvas.StateChanged += () => { Cursor = Canvas.Tool == AnnotationTool.Select ? Cursors.Arrow : Cursors.Cross; _chrome.InvalidateVisual(); };
        }
        Relayout();
    }

    void RemoveEditingUi()
    {
        ClosePopover();
        if (Canvas is not null) { Canvas.CommitText(); _layer.Children.Remove(Canvas); }
        if (Toolbar is not null) _layer.Children.Remove(Toolbar);
        if (ActionBar is not null) _layer.Children.Remove(ActionBar);
        Canvas = null; Toolbar = null; ActionBar = null;
    }

    public void SetBeautifyActive(bool on) => ActionBar?.SetBeautifyActive(on);

    public void ShowPopover(FrameworkElement content, FrameworkElement anchor)
    {
        ClosePopover();
        Popover = content;
        PopoverAnchor = anchor;
        _layer.Children.Add(content);
        Relayout();
    }

    public void ClosePopover()
    {
        if (Popover is null) return;
        _layer.Children.Remove(Popover);
        Popover = null;
        PopoverAnchor = null;
        ActivateOverlay();
    }

    /// <summary>Positions the canvas over the selection and the bars/popover around it (flipping to stay on screen).</summary>
    public void Relayout()
    {
        if (Selection is not { } sel || Canvas is null) return;
        var scale = PxPerDip;
        Canvas.SetGeometry(SelectionInt32, scale);
        var selDip = ToDip(sel);
        var bounds = new Rect(4, 4, Math.Max(0, _root.ActualWidth - 8), Math.Max(0, _root.ActualHeight - 8));
        if (bounds.Width <= 0) bounds = new Rect(0, 0, Snap.Width / Snap.Scale, Snap.Height / Snap.Scale);
        var hide = _drag is Drag.Move or Drag.Resize or Drag.Create;
        if (Toolbar is not null)
        {
            Toolbar.Visibility = hide ? Visibility.Hidden : Visibility.Visible;
            Toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var (f, _) = SelectionGeometry.PlacePanel(Toolbar.DesiredSize, selDip, bounds, [PanelSide.Right, PanelSide.Left, PanelSide.InsideRight], PanelAlign.Leading);
            System.Windows.Controls.Canvas.SetLeft(Toolbar, f.X);
            System.Windows.Controls.Canvas.SetTop(Toolbar, f.Y);
        }
        if (ActionBar is not null)
        {
            ActionBar.Visibility = hide ? Visibility.Hidden : Visibility.Visible;
            ActionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var (f, _) = SelectionGeometry.PlacePanel(ActionBar.DesiredSize, selDip, bounds, [PanelSide.Below, PanelSide.Above, PanelSide.InsideBottom], PanelAlign.Trailing);
            System.Windows.Controls.Canvas.SetLeft(ActionBar, f.X);
            System.Windows.Controls.Canvas.SetTop(ActionBar, f.Y);
        }
        if (Popover is not null)
        {
            Popover.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var anchor = selDip;
            if (PopoverAnchor is not null && PopoverAnchor.IsVisible)
            {
                try
                {
                    var tl = PopoverAnchor.TranslatePoint(new Point(0, 0), _root);
                    anchor = new Rect(tl, new Size(PopoverAnchor.ActualWidth, PopoverAnchor.ActualHeight));
                }
                catch (InvalidOperationException) { }
            }
            var size = new Size(Math.Min(Popover.DesiredSize.Width, bounds.Width), Math.Min(Popover.DesiredSize.Height, bounds.Height));
            var (f, _) = SelectionGeometry.PlacePanel(size, anchor, bounds, [PanelSide.Right, PanelSide.Left, PanelSide.Below, PanelSide.Above], PanelAlign.Center);
            System.Windows.Controls.Canvas.SetLeft(Popover, f.X);
            System.Windows.Controls.Canvas.SetTop(Popover, f.Y);
            Popover.MaxHeight = bounds.Height;
        }
        _chrome.InvalidateVisual();
    }

    /// <summary>Arrow-key nudge of the selection (1 px, Shift 10 px); only before annotating.</summary>
    public void NudgeSelection(double dx, double dy)
    {
        if (Selection is not { } s || IsFrozen) return;
        Selection = SelectionGeometry.Nudge(s, dx, dy, Bounds);
        Relayout();
        _chrome.InvalidateVisual();
    }

    // ───────────── mouse ─────────────

    bool IsOverUi(object? source)
    {
        for (var d = source as DependencyObject; d is not null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (ReferenceEquals(d, Toolbar) || ReferenceEquals(d, ActionBar) || (Popover is not null && ReferenceEquals(d, Popover))) return true;
            if (ReferenceEquals(d, _root)) return false;
        }
        return false;
    }

    double Tol => 7 * PxPerDip;

    void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (_session.IsModal) { e.Handled = true; return; }
        if (IsOverUi(e.OriginalSource)) return;
        if (Popover is not null) { ClosePopover(); e.Handled = true; return; } // a click outside only dismisses the popover
        if (Canvas?.IsEditingText == true && e.OriginalSource is DependencyObject d && IsInsideTextBox(d)) return;

        var px = ToPx(e.GetPosition(_root));
        if (Selection is { } sel && sel.Width > 0)
        {
            if (!IsFrozen && Canvas?.IsEditingText != true)
            {
                if (SelectionGeometry.HitHandle(px, sel, Tol) is { } h) { StartDrag(Drag.Resize, px, sel, h); e.Handled = true; return; }
                var inside = sel.Contains(px);
                if (SelectionGeometry.IsOnBorder(px, sel, 3 * PxPerDip) || (inside && (Canvas is null || Canvas.Tool == AnnotationTool.Select)))
                {
                    StartDrag(Drag.Move, px, sel, default);
                    e.Handled = true;
                    return;
                }
            }
            if (sel.Contains(px)) return; // the annotation canvas handles it
            if (IsFrozen || Canvas?.IsEditingText == true) { Canvas?.CommitText(); e.Handled = true; return; } // annotated: selection is fixed
        }
        // Start a new selection on this monitor.
        _session.BeginSelectionOn(this);
        RemoveEditingUi();
        Selection = null;
        StartDrag(Drag.Create, px, Rect.Empty, default);
        e.Handled = true;
    }

    static bool IsInsideTextBox(DependencyObject d)
    {
        for (var x = d; x is not null; x = x is Visual ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is TextBox) return true;
        return false;
    }

    void StartDrag(Drag mode, Point px, Rect orig, ResizeHandle h)
    {
        _drag = mode;
        _dragStartPx = px;
        _dragOrig = orig;
        _dragHandle = h;
        CaptureMouse();
        Relayout();
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        var px = ToPx(e.GetPosition(_root));
        _cursorPx = new Point(Math.Clamp(Math.Floor(px.X), 0, Snap.Width - 1), Math.Clamp(Math.Floor(px.Y), 0, Snap.Height - 1));
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (_drag)
        {
            case Drag.Create when e.LeftButton == MouseButtonState.Pressed:
                Selection = SelectionGeometry.Integral(SelectionGeometry.Normalized(_dragStartPx, px), Bounds);
                break;
            case Drag.Move when e.LeftButton == MouseButtonState.Pressed:
                Selection = SelectionGeometry.Integral(SelectionGeometry.Nudge(_dragOrig, Math.Round(px.X - _dragStartPx.X), Math.Round(px.Y - _dragStartPx.Y), Bounds), Bounds);
                break;
            case Drag.Resize when e.LeftButton == MouseButtonState.Pressed:
                Selection = SelectionGeometry.Integral(SelectionGeometry.Resize(_dragOrig, _dragHandle, px, Bounds, 2,
                    shift && _dragOrig.Height > 0 ? _dragOrig.Width / _dragOrig.Height : null), Bounds);
                break;
            default:
                UpdateCursor(px);
                if (Selection is null) _session.UpdateHover(this, px);
                break;
        }
        if (_drag != Drag.None && Canvas is not null && Selection is not null) Canvas.SetGeometry(SelectionInt32, PxPerDip);
        _chrome.InvalidateVisual();
    }

    void UpdateCursor(Point px)
    {
        if (Selection is not { } sel || IsFrozen) { Cursor = Selection is null ? Cursors.Cross : null; return; }
        if (SelectionGeometry.HitHandle(px, sel, Tol) is { } h)
        {
            Cursor = h switch
            {
                ResizeHandle.TopLeft or ResizeHandle.BottomRight => Cursors.SizeNWSE,
                ResizeHandle.TopRight or ResizeHandle.BottomLeft => Cursors.SizeNESW,
                ResizeHandle.Left or ResizeHandle.Right => Cursors.SizeWE,
                _ => Cursors.SizeNS,
            };
            return;
        }
        if (SelectionGeometry.IsOnBorder(px, sel, 3 * PxPerDip) || (sel.Contains(px) && (Canvas is null || Canvas.Tool == AnnotationTool.Select)))
        {
            Cursor = Cursors.SizeAll;
            return;
        }
        Cursor = sel.Contains(px) ? null : Cursors.Cross; // null = the canvas's own cursor
    }

    void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag == Drag.None) return;
        var mode = _drag;
        _drag = Drag.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (mode == Drag.Create)
        {
            if (Selection is not { } s || s.Width < 3 || s.Height < 3)
            {
                Selection = null;
                _session.OnClickWithoutDrag(this, ToPx(e.GetPosition(_root)));
            }
            else if (ctrl) _session.InstantCopy(this);
            else BeginEditing();
        }
        else Relayout();
        _chrome.InvalidateVisual();
    }

    void OnRightDown(object sender, MouseButtonEventArgs e)
    {
        if (Canvas?.IsEditingText == true) return;
        e.Handled = true;
        if (_session.IsModal) return;
        if (Popover is not null) { ClosePopover(); return; }
        _session.Cancel();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag != Drag.None && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            var wasCreate = _drag == Drag.Create;
            _drag = Drag.None;
            if (wasCreate && Selection is { Width: >= 3, Height: >= 3 }) BeginEditing();
            else Relayout();
        }
    }

    // ───────────── chrome data for rendering ─────────────

    public Rect? HoverWindowPx { get; set; }
    public bool ShowsResizeChrome => Selection is not null && !IsFrozen;
    public bool IsDragging => _drag != Drag.None;
    public bool IsCreating => _drag == Drag.Create;
    public void InvalidateChrome() => _chrome.InvalidateVisual();
    public double DimOpacity => _session.DimOpacity;
    public bool ShowMagnifier => _session.ShowMagnifier;
    public string HintText => _session.HintText;
}

/// <summary>Dim, selection border, handles, size badge, loupe, window highlight and the hint line.</summary>
internal sealed class OverlayChrome : FrameworkElement
{
    readonly CaptureOverlayWindow _w;
    static readonly Pen WhitePen = FrozenPen(Colors.White, 1);
    static readonly Pen DashPen = MakeDash();
    static readonly Pen AccentPen = FrozenPen(Color.FromRgb(0x00, 0x7A, 0xFF), 2);
    static readonly Pen HandlePen = FrozenPen(Color.FromRgb(0x20, 0x20, 0x20), 1);
    static readonly Brush BadgeBg = Frozen(new SolidColorBrush(Color.FromArgb(0xD0, 0x10, 0x10, 0x10)));
    static readonly Typeface UiFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    static readonly Typeface MonoFace = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    CroppedBitmap? _loupeBitmap;
    (int X, int Y) _loupeKey = (-1, -1);

    static Brush Frozen(Brush b) { b.Freeze(); return b; }
    static Pen FrozenPen(Color c, double w) { var p = new Pen(Frozen(new SolidColorBrush(c)), w); p.Freeze(); return p; }
    static Pen MakeDash()
    {
        var p = new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20))), 1) { DashStyle = new DashStyle([4, 4], 0) };
        p.Freeze();
        return p;
    }

    public OverlayChrome(CaptureOverlayWindow w)
    {
        _w = w;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        SnapsToDevicePixels = true;
    }

    Rect ToDip(Rect px) { var s = _w.PxPerDip; return new Rect(px.X / s, px.Y / s, px.Width / s, px.Height / s); }

    protected override void OnRender(DrawingContext dc)
    {
        var full = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawRectangle(Brushes.Transparent, null, full); // hit-testable everywhere
        var dim = Frozen(new SolidColorBrush(Color.FromArgb((byte)Math.Round(_w.DimOpacity * 255), 0, 0, 0)));
        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        Rect? hole = _w.Selection is { } s ? ToDip(s) : (_w.HoverWindowPx is { } hw ? ToDip(hw) : null);
        if (hole is { } h && h.Width > 0 && h.Height > 0)
        {
            dc.DrawRectangle(dim, null, new Rect(0, 0, full.Width, Math.Max(0, h.Top)));
            dc.DrawRectangle(dim, null, new Rect(0, h.Bottom, full.Width, Math.Max(0, full.Height - h.Bottom)));
            dc.DrawRectangle(dim, null, new Rect(0, h.Top, Math.Max(0, h.Left), h.Height));
            dc.DrawRectangle(dim, null, new Rect(h.Right, h.Top, Math.Max(0, full.Width - h.Right), h.Height));
        }
        else
        {
            dc.DrawRectangle(dim, null, full);
        }

        if (_w.Selection is { } sel)
        {
            var r = ToDip(sel);
            var px = 1.0 / ppd; // one physical pixel
            var edge = new Rect(r.X - px / 2, r.Y - px / 2, r.Width + px, r.Height + px);
            dc.DrawRectangle(null, WhitePen, edge);
            dc.DrawRectangle(null, DashPen, edge);
            if (_w.ShowsResizeChrome && !_w.IsCreating)
            {
                foreach (var hnd in Enum.GetValues<ResizeHandle>())
                {
                    var c = SelectionGeometry.HandleCenter(hnd, r);
                    dc.DrawRectangle(Brushes.White, HandlePen, new Rect(c.X - 3.5, c.Y - 3.5, 7, 7));
                }
            }
            DrawBadge(dc, r, sel, ppd);
        }
        else if (_w.HoverWindowPx is { } hwin)
        {
            dc.DrawRectangle(null, AccentPen, ToDip(hwin));
        }
        else
        {
            DrawHint(dc, full, ppd);
        }

        if (_w.ShowMagnifier && _w.CursorPx is { } cp && (_w.Selection is null || _w.IsDragging) && _w.Popover is null)
            DrawLoupe(dc, cp, full, ppd);
    }

    void DrawBadge(DrawingContext dc, Rect r, Rect sel, double ppd)
    {
        var text = $"{(int)sel.Width} × {(int)sel.Height}";
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiFace, 12, Brushes.White, ppd);
        var w = ft.Width + 12;
        var h = ft.Height + 6;
        var x = r.X;
        var y = r.Y - h - 4;
        if (y < 2) y = r.Y + 4;
        if (x + w > ActualWidth - 2) x = ActualWidth - 2 - w;
        dc.DrawRoundedRectangle(BadgeBg, null, new Rect(x, y, w, h), 4, 4);
        dc.DrawText(ft, new Point(x + 6, y + 3));
    }

    void DrawHint(DrawingContext dc, Rect full, double ppd)
    {
        var text = _w.HintText;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, UiFace, 13, Brushes.White, ppd);
        var w = ft.Width + 24;
        var h = ft.Height + 12;
        var rect = new Rect((full.Width - w) / 2, 24, w, h);
        dc.DrawRoundedRectangle(BadgeBg, null, rect, 8, 8);
        dc.DrawText(ft, new Point(rect.X + 12, rect.Y + 6));
    }

    void DrawLoupe(DrawingContext dc, Point cpx, Rect full, double ppd)
    {
        const int span = 15;           // pixels sampled (odd)
        const double size = 120;       // DIPs
        var snap = _w.Snap;
        int cx = (int)cpx.X, cy = (int)cpx.Y;
        if (_loupeKey != (cx, cy) || _loupeBitmap is null)
        {
            var src = snap.Clip(new Int32Rect(cx - span / 2, cy - span / 2, span, span));
            if (src.Width <= 0 || src.Height <= 0) return;
            _loupeBitmap = new CroppedBitmap(snap.Bitmap, src);
            _loupeBitmap.Freeze();
            _loupeKey = (cx, cy);
        }
        var cell = size / span;
        var cursorDip = new Point(cpx.X / _w.PxPerDip, cpx.Y / _w.PxPerDip);
        var box = new Rect(cursorDip.X + 20, cursorDip.Y + 20, size, size + 34);
        if (box.Right > full.Width - 4) box.X = cursorDip.X - 20 - box.Width;
        if (box.Bottom > full.Height - 4) box.Y = cursorDip.Y - 20 - box.Height;
        var img = new Rect(box.X, box.Y, size, size);
        dc.DrawRectangle(Brushes.Black, null, img);
        // Place the (possibly edge-clipped) sample so the cursor pixel stays in the centre cell.
        var src2 = _loupeBitmap.SourceRect;
        var dx = (src2.X - (cx - span / 2)) * cell;
        var dy = (src2.Y - (cy - span / 2)) * cell;
        dc.PushClip(new RectangleGeometry(img));
        dc.DrawImage(_loupeBitmap, new Rect(img.X + dx, img.Y + dy, src2.Width * cell, src2.Height * cell));
        dc.Pop();
        var center = new Rect(img.X + (span / 2) * cell, img.Y + (span / 2) * cell, cell, cell);
        dc.DrawRectangle(null, WhitePen, center);
        dc.DrawRectangle(null, DashPen, center);
        dc.DrawRectangle(null, WhitePen, img);
        var rgb = snap.ColorAt(cx, cy);
        var info = new Rect(box.X, img.Bottom, size, 34);
        dc.DrawRectangle(BadgeBg, null, info);
        dc.DrawRectangle(Frozen(new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb))), WhitePen,
            new Rect(info.X + 6, info.Y + 9, 16, 16));
        var hex = new FormattedText($"#{rgb:X6}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoFace, 12, Brushes.White, ppd);
        var pos = new FormattedText($"{cx}, {cy}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoFace, 10, Brushes.LightGray, ppd);
        dc.DrawText(hex, new Point(info.X + 28, info.Y + 3));
        dc.DrawText(pos, new Point(info.X + 28, info.Y + 18));
    }
}
