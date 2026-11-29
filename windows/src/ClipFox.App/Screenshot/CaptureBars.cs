// CaptureBars.cs — the vertical annotation toolbar, the horizontal action bar and the small in-overlay popovers
// (colour palette, line width / font size). Everything is a plain WPF element living inside the overlay window, so
// nothing can open behind the topmost overlay. Buttons are not focusable: keyboard focus stays on the overlay.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipFox.Core.Beautify;

namespace ClipFox.App.Screenshot;

internal static class UiKit
{
    public static readonly Brush PanelBg = Frozen(new SolidColorBrush(Color.FromArgb(0xF5, 0xF8, 0xF8, 0xF8)));
    public static readonly Brush PanelBorder = Frozen(new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xB8)));
    public static readonly Brush IconBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30)));
    public static readonly Brush ActiveBg = Frozen(new SolidColorBrush(Color.FromRgb(0xCF, 0xE3, 0xFF)));
    public static readonly Brush HoverBg = Frozen(new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)));

    static Brush Frozen(Brush b) { b.Freeze(); return b; }

    public static Border Panel(UIElement child) => new()
    {
        Background = PanelBg, BorderBrush = PanelBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
        Padding = new Thickness(3), Child = child, SnapsToDevicePixels = true,
        Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.35, Direction = 270 },
    };

    public static System.Windows.Shapes.Path Icon(string data, bool filled, Brush? brush = null)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        var p = new System.Windows.Shapes.Path
        {
            Data = g, Width = 16, Height = 16, Stretch = Stretch.None, SnapsToDevicePixels = true,
            StrokeThickness = filled ? 0 : 1.6, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        };
        if (filled) p.Fill = brush ?? IconBrush; else p.Stroke = brush ?? IconBrush;
        return p;
    }

    public static Button IconButton(UIElement content, string tooltip, Action onClick, double size = 30)
    {
        var b = new Button
        {
            Content = content, Width = size, Height = size, Margin = new Thickness(1), Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Focusable = false, Cursor = Cursors.Hand,
            ToolTip = tooltip, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetInitialShowDelay(b, 350);
        ToolTipService.SetPlacement(b, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        System.Windows.Automation.AutomationProperties.SetName(b, tooltip);
        b.Template = FlatTemplate();
        b.Click += (_, _) => onClick();
        return b;
    }

    static ControlTemplate? _flat;

    /// <summary>A flat button template: background highlight on hover, no focus visuals.</summary>
    static ControlTemplate FlatTemplate()
    {
        if (_flat is not null) return _flat;
        var t = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border), "bd");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(cp);
        t.VisualTree = border;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, HoverBg, "bd"));
        t.Triggers.Add(hover);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.35));
        t.Triggers.Add(disabled);
        t.Seal();
        return _flat = t;
    }

    public static Border Separator(bool vertical) => new()
    {
        Background = PanelBorder, Margin = vertical ? new Thickness(4, 3, 4, 3) : new Thickness(3, 4, 3, 4),
        Width = vertical ? double.NaN : 1, Height = vertical ? 1 : double.NaN,
    };
}

/// <summary>Vertical tool palette beside the selection.</summary>
internal sealed class AnnotationToolbar : Border
{
    readonly AnnotationCanvas _canvas;
    readonly Dictionary<AnnotationTool, Button> _toolButtons = [];
    readonly Border _swatch;
    readonly Button _undo, _redo;
    readonly TextBlock _widthLabel;

    public AnnotationToolbar(AnnotationCanvas canvas, Action<FrameworkElement> showPalette, Action<FrameworkElement> showWidths)
    {
        _canvas = canvas;
        var sp = new StackPanel { Orientation = Orientation.Vertical };
        foreach (var t in AnnotationTools.Order)
        {
            var tool = t;
            var b = UiKit.IconButton(UiKit.Icon(AnnotationTools.IconPath(t), AnnotationTools.IconFilled(t)),
                $"{AnnotationTools.Title(t)}  ({AnnotationTools.Shortcut(t)})", () => _canvas.Tool = tool);
            _toolButtons[t] = b;
            sp.Children.Add(b);
        }
        sp.Children.Add(UiKit.Separator(vertical: true));
        _swatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), BorderBrush = Brushes.White, BorderThickness = new Thickness(2) };
        var swatchHost = new Border { Child = _swatch, BorderBrush = UiKit.PanelBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };
        Button? colorButton = null;
        colorButton = UiKit.IconButton(swatchHost, "Colour", () => showPalette(colorButton!));
        sp.Children.Add(colorButton);
        _widthLabel = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = UiKit.IconBrush, HorizontalAlignment = HorizontalAlignment.Center };
        Button? widthButton = null;
        widthButton = UiKit.IconButton(_widthLabel, "Line width / text size", () => showWidths(widthButton!));
        sp.Children.Add(widthButton);
        sp.Children.Add(UiKit.Separator(vertical: true));
        _undo = UiKit.IconButton(UiKit.Icon("M5,3 L2,6 L5,9 M2,6 L10,6 A4,4 0 0 1 10,14 L6,14", false), "Undo  (Ctrl+Z)", () => _canvas.Undo());
        _redo = UiKit.IconButton(UiKit.Icon("M11,3 L14,6 L11,9 M14,6 L6,6 A4,4 0 0 0 6,14 L10,14", false), "Redo  (Ctrl+Y)", () => _canvas.Redo());
        sp.Children.Add(_undo);
        sp.Children.Add(_redo);
        var panel = UiKit.Panel(sp);
        Child = panel;
        canvas.StateChanged += Refresh;
        Refresh();
    }

    public void Refresh()
    {
        foreach (var (t, b) in _toolButtons) b.Background = t == _canvas.Tool ? UiKit.ActiveBg : Brushes.Transparent;
        _swatch.Background = new SolidColorBrush(_canvas.Color);
        _widthLabel.Text = _canvas.Tool is AnnotationTool.Text or AnnotationTool.Step
            ? ((int)_canvas.FontSize).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : ((int)_canvas.LineWidth).ToString(System.Globalization.CultureInfo.InvariantCulture) + "px";
        _undo.IsEnabled = _canvas.CanUndo;
        _redo.IsEnabled = _canvas.CanRedo;
    }
}

internal enum CaptureAction { Upload, Share, Search, Print, Beautify, Pin, Copy, Save, Close }

/// <summary>Horizontal action bar under (or above / inside) the selection.</summary>
internal sealed class CaptureActionBar : Border
{
    readonly Dictionary<CaptureAction, Button> _buttons = [];

    public CaptureActionBar(Action<CaptureAction> onAction)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        void Add(CaptureAction a, string icon, bool filled, string tip)
        {
            var b = UiKit.IconButton(UiKit.Icon(icon, filled), tip, () => onAction(a));
            _buttons[a] = b;
            sp.Children.Add(b);
        }
        Add(CaptureAction.Upload, "M8,12 L8,3 M4.5,6.5 L8,3 L11.5,6.5 M2.5,10 L2.5,14 L13.5,14 L13.5,10", false, "Upload and copy link  (Ctrl+D)");
        Add(CaptureAction.Share, "M10,2.5 L14,6 L10,9.5 M14,6 L8,6 C4.5,6 2.5,8 2.5,11.5 L2.5,13.5", false, "Share…");
        Add(CaptureAction.Search, "M7,2 A5,5 0 1 1 7,12 A5,5 0 1 1 7,2 Z M10.5,10.5 L14.5,14.5", false, "Search similar images  (Ctrl+G)");
        Add(CaptureAction.Print, "M4.5,6 L4.5,2 L11.5,2 L11.5,6 M2.5,6 L13.5,6 L13.5,11 L2.5,11 Z M5,9 L11,9 L11,14 L5,14 Z", false, "Print  (Ctrl+P)");
        sp.Children.Add(UiKit.Separator(vertical: false));
        Add(CaptureAction.Beautify, "M8,1 L9.5,6.5 L15,8 L9.5,9.5 L8,15 L6.5,9.5 L1,8 L6.5,6.5 Z", true, "Beautify  (Ctrl+B)");
        Add(CaptureAction.Pin, "M6,2 L10,2 L10,7 L12,9 L4,9 L6,7 Z M8,9 L8,15", false, "Pin to screen  (Ctrl+T)");
        sp.Children.Add(UiKit.Separator(vertical: false));
        Add(CaptureAction.Copy, "M5.5,5 L13.5,5 L13.5,14.5 L5.5,14.5 Z M2.5,11 L2.5,1.5 L10.5,1.5", false, "Copy  (Ctrl+C)");
        Add(CaptureAction.Save, "M2,2 L12,2 L14,4 L14,14 L2,14 Z M5,2 L5,6 L11,6 L11,2 M5,14 L5,9.5 L11,9.5 L11,14", false, "Save  (Ctrl+S)");
        sp.Children.Add(UiKit.Separator(vertical: false));
        Add(CaptureAction.Close, "M3.5,3.5 L12.5,12.5 M12.5,3.5 L3.5,12.5", false, "Close  (Esc)");
        Child = UiKit.Panel(sp);
    }

    public void SetBeautifyActive(bool on)
    {
        if (_buttons.TryGetValue(CaptureAction.Beautify, out var b)) b.Background = on ? UiKit.ActiveBg : Brushes.Transparent;
    }
}

/// <summary>12 colours + custom hex field.</summary>
internal sealed class ColorPopover : Border
{
    public static readonly string[] Palette =
    [
        "#FF3B30", "#FF9500", "#FFCC00", "#34C759", "#00C7BE", "#007AFF",
        "#5856D6", "#AF52DE", "#FF2D55", "#FFFFFF", "#8E8E93", "#000000",
    ];

    public ColorPopover(Color current, Action<Color> pick)
    {
        var root = new StackPanel { Margin = new Thickness(4) };
        var grid = new UniformGrid6();
        foreach (var hex in Palette)
        {
            var c = BeautifyRenderer.ToColor(hex, Colors.Red);
            var sw = new Border
            {
                Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(c),
                BorderBrush = c == current ? UiKit.IconBrush : UiKit.PanelBorder, BorderThickness = new Thickness(c == current ? 2 : 1),
            };
            grid.Children.Add(UiKit.IconButton(sw, hex, () => pick(c), 26));
        }
        root.Children.Add(grid);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        row.Children.Add(new TextBlock { Text = "Hex", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0) });
        var tb = new TextBox { Width = 80, Text = $"#{current.R:X2}{current.G:X2}{current.B:X2}", FontFamily = new FontFamily("Consolas") };
        var ok = new Button { Content = "OK", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 1, 8, 1), IsDefault = false };
        void Apply()
        {
            var v = tb.Text.Trim();
            if (!v.StartsWith('#')) v = "#" + v;
            if (HexColor.Parse(v) is { } h) pick(Color.FromArgb(255, h.R8, h.G8, h.B8));
            else tb.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xE0, 0xE0));
        }
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Apply(); e.Handled = true; } };
        ok.Click += (_, _) => Apply();
        row.Children.Add(tb);
        row.Children.Add(ok);
        root.Children.Add(row);
        Child = UiKit.Panel(root);
    }

    sealed class UniformGrid6 : System.Windows.Controls.Primitives.UniformGrid { public UniformGrid6() { Columns = 6; } }
}

/// <summary>Line widths and text sizes.</summary>
internal sealed class WidthPopover : Border
{
    public static readonly double[] Widths = [1, 2, 3, 5, 8, 12];
    public static readonly double[] FontSizes = [12, 16, 20, 28, 36, 48];

    public WidthPopover(double currentWidth, double currentFont, Action<double> pickWidth, Action<double> pickFont)
    {
        var root = new StackPanel { Margin = new Thickness(4) };
        root.Children.Add(new TextBlock { Text = "Line width", FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 2) });
        var w = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var v in Widths)
        {
            var val = v;
            var dot = new Border
            {
                Width = Math.Min(20, v + 2), Height = Math.Min(20, v + 2), CornerRadius = new CornerRadius(10), Background = UiKit.IconBrush,
            };
            var b = UiKit.IconButton(dot, $"{v} px", () => pickWidth(val), 28);
            if (Math.Abs(v - currentWidth) < 0.01) b.Background = UiKit.ActiveBg;
            w.Children.Add(b);
        }
        root.Children.Add(w);
        root.Children.Add(new TextBlock { Text = "Text / step size", FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 6, 0, 2) });
        var f = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var v in FontSizes)
        {
            var val = v;
            var b = UiKit.IconButton(new TextBlock { Text = v.ToString(System.Globalization.CultureInfo.InvariantCulture), FontSize = 11 }, $"{v} pt", () => pickFont(val), 28);
            if (Math.Abs(v - currentFont) < 0.01) b.Background = UiKit.ActiveBg;
            f.Children.Add(b);
        }
        root.Children.Add(f);
        Child = UiKit.Panel(root);
    }
}
