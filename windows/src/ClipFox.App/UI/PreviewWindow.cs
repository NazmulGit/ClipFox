using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.UI;

/// <summary>
/// Description / preview window: plain text, RTF (WPF reader, read-only), HTML as sanitized text (bounded converter,
/// never rendered, never fetches), image with zoom (Ctrl+wheel, fit, 100%). Never loads remote content.
/// </summary>
internal sealed class PreviewWindow : Window
{
    private static PreviewWindow? _current;
    private long _id;
    private readonly StackPanel _modes;
    private readonly ContentControl _host;
    private readonly TextBlock _formats;
    private double _zoom = 1;
    private BitmapSource? _image;
    private Image? _imageView;

    public static void ShowFor(long id)
    {
        _current ??= new PreviewWindow();
        _current.Load(id);
        _current.ShowAndActivate();
    }

    private PreviewWindow()
    {
        ThemeManager.Attach(this);
        Title = "Preview";
        Width = 640; Height = 520; MinWidth = 320; MinHeight = 220;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _modes = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 8, 10, 6) };
        _host = new ContentControl { Margin = new Thickness(10, 0, 10, 0) };
        _formats = new TextBlock { Margin = new Thickness(10, 6, 10, 8), Style = (Style)FindResource("Secondary"), TextTrimming = TextTrimming.CharacterEllipsis };
        var dock = new DockPanel();
        DockPanel.SetDock(_modes, Dock.Top);
        DockPanel.SetDock(_formats, Dock.Bottom);
        dock.Children.Add(_modes);
        dock.Children.Add(_formats);
        dock.Children.Add(_host);
        Content = dock;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.F3 || (e.Key == Key.Space && _host.Content is not TextBox)) { e.Handled = true; Close(); }
            else if (e.Key == Key.W && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Close(); }
            else if (_image is not null && Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.OemPlus or Key.Add) { SetZoom(_zoom * 1.25); e.Handled = true; }
            else if (_image is not null && Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.OemMinus or Key.Subtract) { SetZoom(_zoom / 1.25); e.Handled = true; }
            else if (_image is not null && Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.D0) { SetZoom(1); e.Handled = true; }
        };
        Closed += (_, _) => { if (_current == this) _current = null; AppServices.Vault.Changed -= OnVaultChanged; };
        AppServices.Vault.Changed += OnVaultChanged;
    }

    private void OnVaultChanged()
    {
        if (AppServices.Store.Clip(_id) is { IsLocked: true } && AppServices.Store.VaultKey is null)
        {
            _host.Content = null; _image = null;
            Close();
        }
    }

    private void Load(long id)
    {
        _id = id;
        var store = AppServices.Store;
        var clip = store.Clip(id);
        if (clip is null) { Close(); return; }
        Title = "Preview · " + (clip.Text.Length > 60 ? clip.Text[..60] + "…" : clip.Text).Replace('\n', ' ');
        var types = store.FormatTypes(id);
        _formats.Text = "Formats: " + string.Join(", ", types.Select(t => $"{ClipTypes.DisplayName(t.Type)} ({FormatSize(t.Size)})"))
            + $"   ·   Copied {clip.Date.LocalDateTime:g}" + (clip.SourceApp.Length > 0 ? $" from {SourceApps.DisplayName(clip.SourceApp)}" : "");

        var modes = new List<(string Title, Func<UIElement?> Make)>();
        var set = types.Select(t => t.Type).ToHashSet();
        if (set.Overlaps(ClipTypes.ImageTypes)) modes.Add(("Image", MakeImage));
        if (set.Contains(ClipTypes.Rtf)) modes.Add(("Rich Text", MakeRtf));
        if (set.Contains(ClipTypes.Html)) modes.Add(("HTML (as text)", MakeHtml));
        if (set.Contains(ClipTypes.PlainText) || set.Contains(ClipTypes.FileUrl) || modes.Count == 0) modes.Add(("Text", MakeText));

        _modes.Children.Clear();
        RadioButton? first = null;
        foreach (var (title, make) in modes)
        {
            var rb = new RadioButton { Content = title, GroupName = "mode", Margin = new Thickness(0, 0, 16, 0) };
            var factory = make;
            rb.Checked += (_, _) => { _image = null; _host.Content = factory() ?? new TextBlock { Text = "Nothing to show." }; };
            _modes.Children.Add(rb);
            first ??= rb;
        }
        if (first is not null) { first.IsChecked = false; first.IsChecked = true; }
    }

    private static string FormatSize(int bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / 1048576.0:0.#} MB";

    private TextBox ReadOnlyText(string text) => new()
    {
        Text = text, IsReadOnly = true, Style = (Style)FindResource("TextArea"), FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private UIElement? MakeText()
    {
        var store = AppServices.Store;
        var t = store.Data(_id, ClipTypes.PlainText) is { } b ? Encoding.UTF8.GetString(b) : null;
        if (t is null && store.Data(_id, ClipTypes.FileUrl) is { } f) t = string.Join(Environment.NewLine, PasteService.FileUrlsToPaths(Encoding.UTF8.GetString(f)));
        if (t is null) return null;
        if (t.Length > 2_000_000) t = t[..2_000_000] + "\n… (truncated in preview)";
        var tb = ReadOnlyText(t);
        tb.FontFamily = (FontFamily)FindResource("Font.Text");
        return tb;
    }

    private UIElement? MakeRtf()
    {
        var rtf = AppServices.Store.Data(_id, ClipTypes.Rtf);
        if (rtf is null || RichText.LoadRtf(rtf) is not { } doc) return null;
        // Links are inert: hyperlinks keep their text but can't navigate from the preview.
        foreach (var h in FindHyperlinks(doc)) h.NavigateUri = null;
        var box = new RichTextBox { Document = doc, IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(1) };
        box.SetResourceReference(Control.BorderBrushProperty, "Brush.ControlBorder");
        box.Background = Brushes.White; // RTF colours assume a white page
        doc.Foreground = Brushes.Black;
        return box;
    }

    private static IEnumerable<Hyperlink> FindHyperlinks(FlowDocument doc)
    {
        var list = new List<Hyperlink>();
        void Walk(DependencyObject o)
        {
            foreach (var c in LogicalTreeHelper.GetChildren(o).OfType<DependencyObject>())
            {
                if (c is Hyperlink h) list.Add(h);
                Walk(c);
            }
        }
        Walk(doc);
        return list;
    }

    private UIElement? MakeHtml()
    {
        var html = AppServices.Store.Data(_id, ClipTypes.Html);
        if (html is null) return null;
        string text;
        try { text = HtmlToMarkdown.Convert(html); }
        catch { text = "(this HTML couldn't be converted)"; }
        return ReadOnlyText(text);
    }

    private UIElement? MakeImage()
    {
        var store = AppServices.Store;
        foreach (var t in ClipTypes.ImageTypes)
        {
            if (store.Data(_id, t) is not { } d) continue;
            _image = ImageConvert.Decode(d);
            if (_image is not null) break;
        }
        if (_image is null) return null;
        _imageView = new Image { Source = _image, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(_imageView, BitmapScalingMode.HighQuality);
        var sv = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _imageView };
        sv.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            SetZoom(e.Delta > 0 ? _zoom * 1.15 : _zoom / 1.15);
            e.Handled = true;
        };
        var fit = new Button { Content = "Fit", Margin = new Thickness(0, 0, 6, 0) };
        var actual = new Button { Content = "100%" };
        fit.Click += (_, _) => SetZoom(Math.Min(1, Math.Min((sv.ActualWidth - 20) / _image.PixelWidth, (sv.ActualHeight - 20) / _image.PixelHeight)));
        actual.Click += (_, _) => SetZoom(1);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(fit); bar.Children.Add(actual);
        bar.Children.Add(new TextBlock { Text = $"{_image.PixelWidth} × {_image.PixelHeight} px · Ctrl+wheel to zoom", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Style = (Style)FindResource("Secondary") });
        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);
        dock.Children.Add(sv);
        Dispatcher.BeginInvoke(() => fit.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)), System.Windows.Threading.DispatcherPriority.Loaded);
        return dock;
    }

    private void SetZoom(double z)
    {
        if (_image is null || _imageView is null) return;
        _zoom = Math.Clamp(z, 0.05, 16);
        _imageView.Width = _image.PixelWidth * _zoom;
        _imageView.Height = _image.PixelHeight * _zoom;
    }
}
