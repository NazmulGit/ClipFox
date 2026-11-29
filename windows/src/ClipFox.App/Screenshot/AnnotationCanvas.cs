// AnnotationCanvas.cs — the drawing surface laid exactly over the selection. Owns the annotation list, undo/redo
// (list snapshots, max 500), tool interaction, inline text editing, pixelate/blur over the frozen pixels and the
// flatten to a bitmap at physical-pixel resolution.
using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClipFox.App.Screenshot;

internal sealed class AnnotationCanvas : Canvas, IRegionEffects
{
    const int MaxUndo = 500;

    readonly MonitorSnapshot _snap;
    Int32Rect _selPx;
    double _scale = 1; // physical pixels per DIP

    List<Annotation> _items = [];
    readonly List<List<Annotation>> _undo = [];
    readonly List<List<Annotation>> _redo = [];

    AnnotationTool _tool = AnnotationTool.Select;
    Annotation? _draft;
    Guid? _selectedId;

    enum DragMode { None, Draw, Move, ResizeBox, MoveEndpoint }
    DragMode _drag;
    Point _dragStart;
    Annotation? _dragOriginal;
    int _dragEndpoint;
    ResizeHandle _dragHandle;
    bool _dragPushedUndo;

    TextBox? _editor;
    Guid? _editingId;
    Point _editorAnchor;

    Point? _hover;
    readonly Dictionary<Guid, (Rect Key, double Width, BitmapSource Image, Rect DrawRect)> _fxCache = [];

    public AnnotationCanvas(MonitorSnapshot snap)
    {
        _snap = snap;
        Background = Brushes.Transparent; // hit-testable everywhere
        ClipToBounds = true;
        Focusable = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
    }

    public event Action? StateChanged;
    public event Action<Color>? ColorPicked;

    public Color Color { get; set; } = Color.FromRgb(0xFF, 0x3B, 0x30);
    public double LineWidth { get; set; } = 3;
    public double FontSize { get; set; } = 18;

    public AnnotationTool Tool
    {
        get => _tool;
        set
        {
            if (_tool == value) return;
            CommitText();
            _tool = value;
            if (value != AnnotationTool.Select) _selectedId = null;
            Cursor = value switch
            {
                AnnotationTool.Select => null, // the overlay shows the move cursor while the selection can still move
                AnnotationTool.Text => Cursors.IBeam,
                _ => Cursors.Cross,
            };
            InvalidateVisual();
            StateChanged?.Invoke();
        }
    }

    public int Count => _items.Count;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public bool IsEditingText => _editor is not null;
    public bool HasSelection => _selectedId is not null && Selected is not null;
    Annotation? Selected => _selectedId is { } id ? _items.FirstOrDefault(a => a.Id == id) : null;
    double PixelsPerDip { get { try { return VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch (InvalidOperationException) { return 1; } } }

    /// <summary>Places the canvas over <paramref name="selPx"/> (monitor pixels) at <paramref name="scale"/> pixels per DIP.</summary>
    public void SetGeometry(Int32Rect selPx, double scale)
    {
        if (selPx == _selPx && Math.Abs(scale - _scale) < 1e-9 && Width > 0) return;
        _selPx = selPx;
        _scale = scale > 0 && double.IsFinite(scale) ? scale : 1;
        Width = Math.Max(1, selPx.Width / _scale);
        Height = Math.Max(1, selPx.Height / _scale);
        SetLeft(this, selPx.X / _scale);
        SetTop(this, selPx.Y / _scale);
        _fxCache.Clear();
        InvalidateVisual();
    }

    // ───────────── colour / width changes recolour the selected annotation ─────────────

    public void ApplyColor(Color c)
    {
        Color = c;
        if (_editor is not null) _editor.Foreground = new SolidColorBrush(c);
        ReplaceSelected(a => a.IsRegion ? a : a with { Color = c });
        StateChanged?.Invoke();
    }

    public void ApplyLineWidth(double w)
    {
        LineWidth = Math.Clamp(w, 1, 40);
        ReplaceSelected(a => a.Kind is AnnotationKind.Text or AnnotationKind.Step ? a : a with { Width = LineWidth });
        StateChanged?.Invoke();
    }

    public void ApplyFontSize(double s)
    {
        FontSize = Math.Clamp(s, 8, 200);
        if (_editor is not null) _editor.FontSize = FontSize;
        ReplaceSelected(a => a.Kind is AnnotationKind.Text or AnnotationKind.Step ? a with { FontSize = FontSize } : a);
        StateChanged?.Invoke();
    }

    void ReplaceSelected(Func<Annotation, Annotation> f)
    {
        if (Selected is not { } s) return;
        var n = f(s);
        if (n == s) return;
        PushUndo();
        _items = _items.Select(a => a.Id == s.Id ? n : a).ToList();
        _fxCache.Remove(s.Id);
        InvalidateVisual();
    }

    // ───────────── undo / redo ─────────────

    void PushUndo()
    {
        _undo.Add(_items.ToList());
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
        _redo.Clear();
    }

    public void Undo()
    {
        CommitText();
        if (_undo.Count == 0) return;
        _redo.Add(_items);
        _items = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        AfterHistoryChange();
    }

    public void Redo()
    {
        CommitText();
        if (_redo.Count == 0) return;
        _undo.Add(_items);
        _items = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        AfterHistoryChange();
    }

    void AfterHistoryChange()
    {
        if (_selectedId is { } id && _items.All(a => a.Id != id)) _selectedId = null;
        _fxCache.Clear();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public bool DeleteSelected()
    {
        if (Selected is not { } s) return false;
        PushUndo();
        _items = _items.Where(a => a.Id != s.Id).ToList();
        _selectedId = null;
        _fxCache.Remove(s.Id);
        InvalidateVisual();
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>Arrow keys with an annotation selected move it (1 DIP, Shift 10). False when nothing is selected.</summary>
    public bool NudgeSelected(double dx, double dy)
    {
        if (Selected is not { } s) return false;
        PushUndo();
        var moved = Clamp(s.Offset(new Vector(dx, dy)));
        _items = _items.Select(a => a.Id == s.Id ? moved : a).ToList();
        _fxCache.Remove(s.Id);
        InvalidateVisual();
        StateChanged?.Invoke();
        return true;
    }

    public void ClearSelection()
    {
        if (_selectedId is null) return;
        _selectedId = null;
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    // ───────────── geometry helpers ─────────────

    Point ClampPoint(Point p) => new(Math.Clamp(p.X, 0, ActualWidthOr(Width)), Math.Clamp(p.Y, 0, ActualHeightOr(Height)));
    double ActualWidthOr(double w) => ActualWidth > 0 ? ActualWidth : (double.IsFinite(w) ? w : 0);
    double ActualHeightOr(double h) => ActualHeight > 0 ? ActualHeight : (double.IsFinite(h) ? h : 0);

    Annotation Clamp(Annotation a)
    {
        if (a.Kind is AnnotationKind.Text or AnnotationKind.Step) return a;
        // Keep the shape on the canvas: shift back if the bounding box left it.
        var b = new Rect(a.Points.Aggregate(a.Points[0], (m, p) => new Point(Math.Min(m.X, p.X), Math.Min(m.Y, p.Y))),
                         a.Points.Aggregate(a.Points[0], (m, p) => new Point(Math.Max(m.X, p.X), Math.Max(m.Y, p.Y))));
        double W = ActualWidthOr(Width), H = ActualHeightOr(Height);
        double dx = 0, dy = 0;
        if (b.Left < 0) dx = -b.Left; else if (b.Right > W) dx = Math.Max(W - b.Right, -b.Left);
        if (b.Top < 0) dy = -b.Top; else if (b.Bottom > H) dy = Math.Max(H - b.Bottom, -b.Top);
        return dx == 0 && dy == 0 ? a : a.Offset(new Vector(dx, dy));
    }

    Annotation? HitAnnotation(Point p)
    {
        var ppd = PixelsPerDip;
        for (var i = _items.Count - 1; i >= 0; i--)
            if (AnnotationRenderer.HitTest(_items[i], p, 4, ppd)) return _items[i];
        return null;
    }

    static readonly ResizeHandle[] BoxHandles = [ResizeHandle.TopLeft, ResizeHandle.TopRight, ResizeHandle.BottomRight, ResizeHandle.BottomLeft];

    // ───────────── mouse ─────────────

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.OriginalSource is DependencyObject d && _editor is not null && IsInside(d, _editor)) return; // clicks inside the text box
        var p = ClampPoint(e.GetPosition(this));
        var hadEditor = _editor is not null;
        CommitText();
        e.Handled = true;

        switch (_tool)
        {
            case AnnotationTool.Select:
                SelectDown(p, e.ClickCount);
                break;
            case AnnotationTool.Text:
                if (HitAnnotation(p) is { Kind: AnnotationKind.Text } t) BeginEdit(t);
                else if (!hadEditor) BeginEdit(null, p);
                break;
            case AnnotationTool.Step:
                PushUndo();
                _items.Add(new Annotation { Kind = AnnotationKind.Step, Color = Color, FontSize = FontSize, Points = [p] });
                InvalidateVisual();
                StateChanged?.Invoke();
                break;
            case AnnotationTool.Eyedropper:
                PickColor(p);
                break;
            default:
                _draft = new Annotation
                {
                    Kind = KindFor(_tool), Color = Color, Width = LineWidth, FontSize = FontSize,
                    Filled = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && _tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse,
                    Points = _tool is AnnotationTool.Pen or AnnotationTool.Marker ? [p] : [p, p],
                };
                _drag = DragMode.Draw;
                _dragStart = p;
                CaptureMouse();
                InvalidateVisual();
                break;
        }
    }

    static bool IsInside(DependencyObject d, DependencyObject container)
    {
        for (var x = d; x is not null; x = VisualTreeHelper.GetParent(x) ?? LogicalTreeHelper.GetParent(x))
            if (ReferenceEquals(x, container)) return true;
        return false;
    }

    static AnnotationKind KindFor(AnnotationTool t) => t switch
    {
        AnnotationTool.Pen => AnnotationKind.Pen,
        AnnotationTool.Line => AnnotationKind.Line,
        AnnotationTool.Arrow => AnnotationKind.Arrow,
        AnnotationTool.Rectangle => AnnotationKind.Rectangle,
        AnnotationTool.Ellipse => AnnotationKind.Ellipse,
        AnnotationTool.Marker => AnnotationKind.Marker,
        AnnotationTool.Pixelate => AnnotationKind.Pixelate,
        AnnotationTool.Blur => AnnotationKind.Blur,
        AnnotationTool.Text => AnnotationKind.Text,
        _ => AnnotationKind.Step,
    };

    void SelectDown(Point p, int clicks)
    {
        // Handles of the current selection first.
        if (Selected is { } sel)
        {
            if (sel.Kind is AnnotationKind.Line or AnnotationKind.Arrow && sel.Points.Length >= 2)
            {
                for (var i = 0; i < 2; i++)
                    if ((sel.Points[i] - p).Length <= 7)
                    {
                        StartDrag(DragMode.MoveEndpoint, p, sel);
                        _dragEndpoint = i;
                        return;
                    }
            }
            else if (sel.IsBox && SelectionGeometry.HitHandle(p, sel.BoxRect, 7) is { } h && SelectionGeometry.IsCorner(h))
            {
                StartDrag(DragMode.ResizeBox, p, sel);
                _dragHandle = h;
                return;
            }
        }
        var hit = HitAnnotation(p);
        if (hit is null)
        {
            ClearSelection();
            return;
        }
        _selectedId = hit.Id;
        if (clicks >= 2 && hit.Kind == AnnotationKind.Text)
        {
            BeginEdit(hit);
            return;
        }
        StartDrag(DragMode.Move, p, hit);
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    void StartDrag(DragMode mode, Point p, Annotation original)
    {
        _drag = mode;
        _dragStart = p;
        _dragOriginal = original;
        _dragPushedUndo = false;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var raw = e.GetPosition(this);
        var p = ClampPoint(raw);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (_tool == AnnotationTool.Eyedropper) { _hover = p; InvalidateVisual(); }

        switch (_drag)
        {
            case DragMode.Draw when _draft is not null && e.LeftButton == MouseButtonState.Pressed:
                if (_draft.Kind is AnnotationKind.Pen or AnnotationKind.Marker)
                {
                    var q = p;
                    if (_draft.Kind == AnnotationKind.Marker && shift) q = new Point(p.X, _draft.Points[0].Y);
                    _draft = _draft with { Points = _draft.Points.Add(q) };
                }
                else
                {
                    var end = p;
                    if (shift)
                        end = _draft.Kind is AnnotationKind.Line or AnnotationKind.Arrow
                            ? ClampPoint(SelectionGeometry.Constrain45(_dragStart, p))
                            : ClampPoint(SelectionGeometry.ConstrainSquare(_dragStart, p));
                    var filled = _draft.Kind is AnnotationKind.Rectangle or AnnotationKind.Ellipse && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
                    _draft = _draft with { Points = [_dragStart, end], Filled = filled };
                }
                InvalidateVisual();
                break;
            case DragMode.Move or DragMode.ResizeBox or DragMode.MoveEndpoint when _dragOriginal is not null && e.LeftButton == MouseButtonState.Pressed:
            {
                var v = p - _dragStart;
                if (!_dragPushedUndo)
                {
                    if (v.Length < 1) return;
                    PushUndo();
                    _dragPushedUndo = true;
                }
                var o = _dragOriginal;
                Annotation n;
                if (_drag == DragMode.Move) n = Clamp(o.Offset(v));
                else if (_drag == DragMode.MoveEndpoint)
                {
                    var other = o.Points[1 - _dragEndpoint];
                    var np = shift ? ClampPoint(SelectionGeometry.Constrain45(other, p)) : p;
                    n = o with { Points = _dragEndpoint == 0 ? [np, o.Points[1]] : [o.Points[0], np] };
                }
                else
                {
                    var r = SelectionGeometry.Resize(o.BoxRect, _dragHandle, p, new Rect(0, 0, ActualWidthOr(Width), ActualHeightOr(Height)), 2,
                        shift ? (o.BoxRect.Height > 0 ? o.BoxRect.Width / o.BoxRect.Height : 1) : null);
                    n = o with { Points = [r.TopLeft, r.BottomRight] };
                }
                _items = _items.Select(a => a.Id == o.Id ? n : a).ToList();
                _fxCache.Remove(o.Id);
                InvalidateVisual();
                break;
            }
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == DragMode.Draw && _draft is not null)
        {
            var d = _draft;
            _draft = null;
            var keep = d.Kind switch
            {
                AnnotationKind.Pen or AnnotationKind.Marker => d.Points.Length >= 1,
                AnnotationKind.Line or AnnotationKind.Arrow => (d.Points[1] - d.Points[0]).Length >= 3,
                _ => d.BoxRect.Width >= 3 && d.BoxRect.Height >= 3,
            };
            if (keep)
            {
                if (d.Kind is AnnotationKind.Pen or AnnotationKind.Marker)
                    d = d with { Points = [.. Smoothing.Decimate(d.Points, d.Kind == AnnotationKind.Pen ? 1.5 : 1)] };
                PushUndo();
                _items.Add(d);
                StateChanged?.Invoke();
            }
        }
        else if (_drag is DragMode.Move or DragMode.ResizeBox or DragMode.MoveEndpoint && _dragPushedUndo)
        {
            StateChanged?.Invoke();
        }
        _drag = DragMode.None;
        _dragOriginal = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover is not null) { _hover = null; InvalidateVisual(); }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag == DragMode.Draw) _draft = null;
        _drag = DragMode.None;
        InvalidateVisual();
    }

    // ───────────── eyedropper ─────────────

    public Color ColorAtCanvasPoint(Point p)
    {
        var x = _selPx.X + (int)Math.Floor(p.X * _scale);
        var y = _selPx.Y + (int)Math.Floor(p.Y * _scale);
        var rgb = _snap.ColorAt(x, y);
        return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    void PickColor(Point p)
    {
        var c = ColorAtCanvasPoint(p);
        ApplyColor(c);
        ColorPicked?.Invoke(c);
    }

    // ───────────── text ─────────────

    void BeginEdit(Annotation? existing, Point? at = null)
    {
        CommitText();
        _editingId = existing?.Id;
        _editorAnchor = existing?.Points[0] ?? at ?? new Point(4, 4);
        var color = existing?.Color ?? Color;
        var size = existing?.FontSize ?? FontSize;
        if (existing is not null) { Color = existing.Color; FontSize = existing.FontSize; }
        var tb = new TextBox
        {
            Text = existing?.Text ?? "",
            FontFamily = AnnotationRenderer.TextFace.FontFamily,
            FontWeight = FontWeights.SemiBold,
            FontSize = size,
            Foreground = new SolidColorBrush(color),
            CaretBrush = new SolidColorBrush(color),
            Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(0),
            AcceptsReturn = true,
            AcceptsTab = false,
            MinWidth = 40,
            TextWrapping = TextWrapping.NoWrap,
        };
        tb.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { CancelText(); e.Handled = true; }
            else if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { CommitText(); e.Handled = true; }
        };
        tb.TextChanged += (_, _) => tb.MaxWidth = Math.Max(40, ActualWidthOr(Width) - GetLeft(tb));
        SetLeft(tb, Math.Max(0, _editorAnchor.X - 3));
        SetTop(tb, Math.Max(0, _editorAnchor.Y - 1));
        _editor = tb;
        Children.Add(tb);
        InvalidateVisual();
        tb.Loaded += (_, _) => { tb.Focus(); Keyboard.Focus(tb); tb.CaretIndex = tb.Text.Length; };
        StateChanged?.Invoke();
    }

    /// <summary>Commits the inline editor (empty text deletes the annotation being edited).</summary>
    public void CommitText()
    {
        if (_editor is not { } tb) return;
        _editor = null;
        var text = tb.Text.Replace("\r\n", "\n").TrimEnd();
        Children.Remove(tb);
        var existing = _editingId is { } id ? _items.FirstOrDefault(a => a.Id == id) : null;
        if (existing is not null)
        {
            if (text.Length == 0)
            {
                PushUndo();
                _items = _items.Where(a => a.Id != existing.Id).ToList();
            }
            else if (text != existing.Text || existing.Color != Color || existing.FontSize != FontSize)
            {
                PushUndo();
                var n = existing with { Text = text, Color = Color, FontSize = FontSize };
                _items = _items.Select(a => a.Id == existing.Id ? n : a).ToList();
            }
        }
        else if (text.Length > 0)
        {
            PushUndo();
            _items.Add(new Annotation { Kind = AnnotationKind.Text, Text = text, Color = Color, FontSize = FontSize, Points = [_editorAnchor] });
        }
        _editingId = null;
        InvalidateVisual();
        StateChanged?.Invoke();
        (Window.GetWindow(this))?.Focus();
    }

    public void CancelText()
    {
        if (_editor is not { } tb) return;
        _editor = null;
        _editingId = null;
        Children.Remove(tb);
        InvalidateVisual();
        StateChanged?.Invoke();
        (Window.GetWindow(this))?.Focus();
    }

    // ───────────── pixelate / blur ─────────────

    public (BitmapSource Image, Rect Rect)? RegionEffect(Annotation a)
    {
        if (!a.IsRegion || a.Points.Length < 2) return null;
        var r = a.BoxRect;
        var strength = PixelEffects.Strength(a.Width);
        if (_fxCache.TryGetValue(a.Id, out var c) && c.Key == r && c.Width == a.Width) return (c.Image, c.DrawRect);

        var x0 = (int)Math.Floor(r.Left * _scale);
        var y0 = (int)Math.Floor(r.Top * _scale);
        var x1 = (int)Math.Ceiling(r.Right * _scale);
        var y1 = (int)Math.Ceiling(r.Bottom * _scale);
        x0 = Math.Clamp(x0, 0, _selPx.Width); x1 = Math.Clamp(x1, 0, _selPx.Width);
        y0 = Math.Clamp(y0, 0, _selPx.Height); y1 = Math.Clamp(y1, 0, _selPx.Height);
        int w = x1 - x0, h = y1 - y0;
        if (w <= 0 || h <= 0) return null;
        var abs = _snap.Clip(new Int32Rect(_selPx.X + x0, _selPx.Y + y0, w, h));
        if (abs.Width <= 0 || abs.Height <= 0) return null;
        var src = _snap.CropPixels(abs);
        var px = Math.Max(1, strength * _scale);
        var processed = a.Kind == AnnotationKind.Pixelate
            ? PixelEffects.Pixelate(src, abs.Width, abs.Height, (int)Math.Round(px))
            : PixelEffects.Blur(src, abs.Width, abs.Height, (int)Math.Round(px / 2));
        var img = MonitorSnapshot.MakeBitmap(processed, abs.Width, abs.Height, abs.Width * 4);
        var drawRect = new Rect((abs.X - _selPx.X) / _scale, (abs.Y - _selPx.Y) / _scale, abs.Width / _scale, abs.Height / _scale);
        _fxCache[a.Id] = (r, a.Width, img, drawRect);
        return (img, drawRect);
    }

    // ───────────── rendering ─────────────

    static readonly Pen SelPen = MakeDash();
    static Pen MakeDash()
    {
        var p = new Pen(new SolidColorBrush(Color.FromRgb(0x00, 0x7A, 0xFF)), 1) { DashStyle = new DashStyle([4, 3], 0) };
        p.Freeze();
        return p;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var ppd = PixelsPerDip;
        AnnotationRenderer.DrawAll(dc, _items, this, ppd, _editingId);
        if (_draft is not null) AnnotationRenderer.Draw(dc, _draft, this, ppd, 0);

        if (Selected is { } s && _editor is null)
        {
            var b = AnnotationRenderer.Bounds(s, ppd);
            if (!b.IsEmpty)
            {
                b.Inflate(3, 3);
                dc.DrawRectangle(null, SelPen, b);
                IEnumerable<Point> handles = s.Kind is AnnotationKind.Line or AnnotationKind.Arrow && s.Points.Length >= 2
                    ? [s.Points[0], s.Points[1]]
                    : s.IsBox ? BoxHandles.Select(h => SelectionGeometry.HandleCenter(h, s.BoxRect)) : [];
                foreach (var h in handles) dc.DrawRectangle(Brushes.White, SelPen, new Rect(h.X - 4, h.Y - 4, 8, 8));
            }
        }

        if (_tool == AnnotationTool.Eyedropper && _hover is { } hp)
        {
            var c = ColorAtCanvasPoint(hp);
            var box = new Rect(hp.X + 14, hp.Y + 14, 86, 24);
            if (box.Right > ActualWidth) box.X = hp.X - 14 - box.Width;
            if (box.Bottom > ActualHeight) box.Y = hp.Y - 14 - box.Height;
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(230, 30, 30, 30)), null, box, 4, 4);
            dc.DrawRectangle(new SolidColorBrush(c), new Pen(Brushes.White, 1), new Rect(box.X + 4, box.Y + 4, 16, 16));
            var ft = new FormattedText($"#{c.R:X2}{c.G:X2}{c.B:X2}", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Consolas"), 12, Brushes.White, ppd);
            dc.DrawText(ft, new Point(box.X + 26, box.Y + (box.Height - ft.Height) / 2));
        }
    }

    // ───────────── flatten ─────────────

    /// <summary>The selection with annotations burned in, at physical-pixel resolution (1 output pixel = 1 screen pixel).</summary>
    public BitmapSource? Flatten()
    {
        CommitText();
        var crop = _snap.Crop(_selPx);
        if (crop is null) return null;
        if (_items.Count == 0) return crop;
        var w = crop.PixelWidth;
        var h = crop.PixelHeight;
        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetEdgeMode(dv, EdgeMode.Unspecified);
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(crop, new Rect(0, 0, w, h));
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
            dc.PushTransform(new ScaleTransform(_scale, _scale));
            AnnotationRenderer.DrawAll(dc, _items, this, _scale);
            dc.Pop();
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}
