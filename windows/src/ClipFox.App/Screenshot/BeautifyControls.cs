// BeautifyControls.cs — preset grid + sliders + live preview for a BeautifyStyle. Used by the per-capture popover
// (Ctrl+B) and by Settings › Screenshots (defaults). Editing any control renames the style "Custom".
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipFox.Core.Beautify;

namespace ClipFox.App.Screenshot;

internal sealed class BeautifyControls : UserControl
{
    static readonly Dictionary<string, BitmapSource> ThumbCache = [];
    static BitmapSource? _sample;

    readonly Func<BitmapSource?>? _previewSource;
    readonly double _previewScale;
    readonly Image _preview = new() { Stretch = Stretch.Uniform, MaxHeight = 200, Margin = new Thickness(0, 8, 0, 0) };
    readonly DispatcherTimer _debounce;
    readonly CheckBox? _enable;
    readonly ComboBox _bgKind = new() { Width = 130 };
    readonly TextBox _start = HexBox(), _end = HexBox(), _solid = HexBox(), _outlineColor = HexBox();
    readonly Slider _angle = MakeSlider(0, 360), _padding = MakeSlider(0, 160), _corner = MakeSlider(0, 40), _shadow = MakeSlider(0, 80),
        _shadowOpacity = MakeSlider(0, 1, 0.05), _offset = MakeSlider(0, 40), _outline = MakeSlider(0, 6, 0.5);
    readonly ComboBox _frame = new() { Width = 170 }, _aspect = new() { Width = 90 };
    readonly StackPanel _gradientRow, _solidRow;
    bool _loading;

    public BeautifyStyle CurrentStyle { get; private set; }
    public event Action<BeautifyStyle>? Changed;

    /// <param name="previewSource">Image for the live preview (null = synthetic sample).</param>
    /// <param name="previewScale">Pixels per DIP of the preview image.</param>
    public BeautifyControls(BeautifyStyle initial, bool showEnableToggle, Func<BitmapSource?>? previewSource = null, double previewScale = 1)
    {
        CurrentStyle = initial.Sanitized();
        _previewSource = previewSource;
        _previewScale = previewScale > 0 ? previewScale : 1;
        _debounce = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(120) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); RenderPreview(); };

        var root = new StackPanel { Orientation = Orientation.Vertical };
        if (showEnableToggle)
        {
            _enable = new CheckBox { Content = "Beautify this screenshot", IsChecked = CurrentStyle.Enabled, Margin = new Thickness(0, 0, 0, 6), FontWeight = FontWeights.SemiBold };
            _enable.Click += (_, _) => Update(CurrentStyle with { Enabled = _enable.IsChecked == true }, rename: false);
            root.Children.Add(_enable);
        }

        var presets = new WrapPanel { Orientation = Orientation.Horizontal, MaxWidth = 440 };
        foreach (var p in BeautifyPresets.All)
        {
            var thumb = new Image { Width = 64, Height = 44, Stretch = Stretch.Uniform };
            var forThumb = p;
            // Thumbnails render lazily so opening Settings / the popover stays instant.
            Dispatcher.BeginInvoke(() => thumb.Source = Thumbnail(forThumb), DispatcherPriority.Background);
            var b = new Button
            {
                Content = thumb,
                ToolTip = p.Name, Margin = new Thickness(2), Padding = new Thickness(2), Cursor = System.Windows.Input.Cursors.Hand,
            };
            AutomationName(b, p.Name);
            var preset = p;
            b.Click += (_, _) => { Update(preset with { Aspect = CurrentStyle.Aspect }, rename: false); Load(); };
            presets.Children.Add(b);
        }
        root.Children.Add(Label("Presets"));
        root.Children.Add(presets);

        foreach (var k in Enum.GetValues<BeautifyBackground>()) _bgKind.Items.Add(k.ToString());
        _bgKind.SelectionChanged += (_, _) =>
        {
            if (_loading || _bgKind.SelectedIndex < 0) return;
            Update(CurrentStyle with { Background = (BeautifyBackground)_bgKind.SelectedIndex });
            ShowBgRows();
        };
        root.Children.Add(Row("Background", _bgKind));
        _gradientRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        _gradientRow.Children.Add(Small("From")); _gradientRow.Children.Add(_start);
        _gradientRow.Children.Add(Small("To")); _gradientRow.Children.Add(_end);
        _gradientRow.Children.Add(Small("Angle")); _angle.Width = 110; _gradientRow.Children.Add(_angle);
        root.Children.Add(_gradientRow);
        _solidRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        _solidRow.Children.Add(Small("Colour")); _solidRow.Children.Add(_solid);
        root.Children.Add(_solidRow);

        root.Children.Add(Row("Padding", _padding));
        root.Children.Add(Row("Corners", _corner));
        root.Children.Add(Row("Shadow", _shadow));
        root.Children.Add(Row("Shadow opacity", _shadowOpacity));
        root.Children.Add(Row("Shadow offset", _offset));
        var outlineRow = Row("Outline", _outline);
        _outlineColor.Margin = new Thickness(6, 0, 0, 0);
        ((StackPanel)outlineRow).Children.Add(_outlineColor);
        root.Children.Add(outlineRow);

        foreach (var f in Enum.GetValues<BeautifyFrame>()) _frame.Items.Add(BeautifyEnums.Title(f));
        foreach (var a in Enum.GetValues<BeautifyAspect>()) _aspect.Items.Add(BeautifyEnums.Title(a));
        _frame.SelectionChanged += (_, _) => { if (!_loading && _frame.SelectedIndex >= 0) Update(CurrentStyle with { Frame = (BeautifyFrame)_frame.SelectedIndex }); };
        _aspect.SelectionChanged += (_, _) => { if (!_loading && _aspect.SelectedIndex >= 0) Update(CurrentStyle with { Aspect = (BeautifyAspect)_aspect.SelectedIndex }, rename: false); };
        root.Children.Add(Row("Window frame", _frame));
        root.Children.Add(Row("Aspect", _aspect));

        _angle.ValueChanged += (_, e) => { if (!_loading) Update(CurrentStyle with { GradientAngle = Math.Round(e.NewValue) }); };
        _padding.ValueChanged += (_, e) => { if (!_loading) Update(CurrentStyle with { Padding = Math.Round(e.NewValue) }); };
        _corner.ValueChanged += (_, e) => { if (!_loading) Update(CurrentStyle with { CornerRadius = Math.Round(e.NewValue) }); };
        _shadow.ValueChanged += (_, e) => { if (!_loading) Update(CurrentStyle with { ShadowRadius = Math.Round(e.NewValue) }); };
        _shadowOpacity.ValueChanged += (_, e) => { if (!_loading) Update(CurrentStyle with { ShadowOpacity = Math.Round(e.NewValue, 2) }); };
        _offset.ValueChanged += (_, e) => { if (!_loading) Update(CurrentStyle with { ShadowOffsetY = Math.Round(e.NewValue) }); };
        _outline.ValueChanged += (_, e) => { if (!_loading) Update(CurrentStyle with { OutlineWidth = Math.Round(e.NewValue * 2) / 2 }); };
        HookHex(_start, v => CurrentStyle with { GradientStart = v });
        HookHex(_end, v => CurrentStyle with { GradientEnd = v });
        HookHex(_solid, v => CurrentStyle with { SolidColor = v });
        HookHex(_outlineColor, v => CurrentStyle with { OutlineColor = v });

        root.Children.Add(_preview);
        Content = root;
        Load();
        Loaded += (_, _) => RenderPreview();
        Unloaded += (_, _) => _debounce.Stop();
    }

    static void AutomationName(DependencyObject d, string name) => System.Windows.Automation.AutomationProperties.SetName(d, name);

    public void SetStyle(BeautifyStyle s)
    {
        CurrentStyle = s.Sanitized();
        Load();
        SchedulePreview();
    }

    void Load()
    {
        _loading = true;
        try
        {
            if (_enable is not null) _enable.IsChecked = CurrentStyle.Enabled;
            _bgKind.SelectedIndex = (int)CurrentStyle.Background;
            _start.Text = CurrentStyle.GradientStart;
            _end.Text = CurrentStyle.GradientEnd;
            _solid.Text = CurrentStyle.SolidColor;
            _outlineColor.Text = CurrentStyle.OutlineColor;
            _angle.Value = ((CurrentStyle.GradientAngle % 360) + 360) % 360;
            _padding.Value = Math.Min(CurrentStyle.Padding, _padding.Maximum);
            _corner.Value = Math.Min(CurrentStyle.CornerRadius, _corner.Maximum);
            _shadow.Value = Math.Min(CurrentStyle.ShadowRadius, _shadow.Maximum);
            _shadowOpacity.Value = CurrentStyle.ShadowOpacity;
            _offset.Value = Math.Clamp(CurrentStyle.ShadowOffsetY, 0, _offset.Maximum);
            _outline.Value = Math.Min(CurrentStyle.OutlineWidth, _outline.Maximum);
            _frame.SelectedIndex = (int)CurrentStyle.Frame;
            _aspect.SelectedIndex = (int)CurrentStyle.Aspect;
            ShowBgRows();
        }
        finally { _loading = false; }
    }

    void ShowBgRows()
    {
        _gradientRow.Visibility = CurrentStyle.Background == BeautifyBackground.Gradient ? Visibility.Visible : Visibility.Collapsed;
        _solidRow.Visibility = CurrentStyle.Background == BeautifyBackground.Solid ? Visibility.Visible : Visibility.Collapsed;
    }

    void Update(BeautifyStyle s, bool rename = true)
    {
        if (rename) s = s with { Name = "Custom", Enabled = true };
        CurrentStyle = s.Sanitized();
        if (_enable is not null && _enable.IsChecked != CurrentStyle.Enabled) { _loading = true; _enable.IsChecked = CurrentStyle.Enabled; _loading = false; }
        Changed?.Invoke(CurrentStyle);
        SchedulePreview();
    }

    void HookHex(TextBox tb, Func<string, BeautifyStyle> apply)
    {
        tb.LostKeyboardFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        void Commit()
        {
            if (_loading) return;
            var v = tb.Text.Trim();
            if (!v.StartsWith('#')) v = "#" + v;
            if (HexColor.Parse(v) is { } c) { tb.Text = c.Hex; Update(apply(c.Hex)); }
            else Load(); // revert invalid input
        }
    }

    void SchedulePreview() { _debounce.Stop(); _debounce.Start(); }

    void RenderPreview()
    {
        try
        {
            var src = _previewSource?.Invoke() ?? (_sample ??= BeautifyRenderer.Sample());
            var scale = _previewSource is null ? 1 : _previewScale;
            var style = CurrentStyle with { Enabled = true };
            _preview.Source = (_enable is null || CurrentStyle.Enabled) ? BeautifyRenderer.Render(src, scale, style) : src;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { }
    }

    static BitmapSource Thumbnail(BeautifyStyle p)
    {
        if (ThumbCache.TryGetValue(p.Name, out var t)) return t;
        _sample ??= BeautifyRenderer.Sample();
        var img = BeautifyRenderer.Render(_sample, 1, p);
        var small = BeautifyRenderer.Downscale(img, 128, out _);
        ThumbCache[p.Name] = small;
        return small;
    }

    static TextBox HexBox() => new() { Width = 78, Margin = new Thickness(4, 0, 8, 0), FontFamily = new FontFamily("Consolas"), VerticalContentAlignment = VerticalAlignment.Center };

    static Slider MakeSlider(double min, double max, double tick = 1) => new()
    {
        Minimum = min, Maximum = max, Width = 200, SmallChange = tick, LargeChange = tick * 5, TickFrequency = tick,
        IsSnapToTickEnabled = false, VerticalAlignment = VerticalAlignment.Center, AutoToolTipPlacement = AutoToolTipPlacement.TopLeft,
        AutoToolTipPrecision = tick < 1 ? 2 : 0,
    };

    static TextBlock Label(string s) => new() { Text = s, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 4) };
    static TextBlock Small(string s) => new() { Text = s, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };

    static UIElement Row(string label, FrameworkElement control)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
        sp.Children.Add(new TextBlock { Text = label, Width = 110, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(control);
        return sp;
    }

    internal static string Format(double v) => v.ToString("0.##", CultureInfo.CurrentCulture);
}
