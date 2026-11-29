// PinnedScreenshotWindow.cs — "Pin to screen" (Ctrl+T): a topmost borderless window showing the screenshot at its
// original physical size and place. Drag to move, mouse wheel to zoom, Esc or double-click closes, right-click menu.
// Also the delayed-capture countdown window.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static ClipFox.App.Screenshot.ScreenshotNative;

namespace ClipFox.App.Screenshot;

internal sealed class PinnedScreenshotWindow : Window
{
    readonly BitmapSource _image;
    readonly int _x, _y;
    double _zoom = 1;
    IntPtr _hwnd;

    public PinnedScreenshotWindow(BitmapSource image, int physicalX, int physicalY, double monitorScale)
    {
        _image = image;
        _x = physicalX;
        _y = physicalY;
        Title = "ClipFox pinned screenshot";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var s = monitorScale > 0 ? monitorScale : 1;
        Left = physicalX / s;
        Top = physicalY / s;
        Width = image.PixelWidth / s + 2;
        Height = image.PixelHeight / s + 2;
        Background = new SolidColorBrush(Color.FromRgb(0x60, 0x60, 0x60));
        var img = new Image { Source = image, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        Content = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(0x00, 0x7A, 0xFF)), BorderThickness = new Thickness(1), Child = img };
        ToolTip = "Drag to move · scroll to zoom · double-click or Esc to close";

        var menu = new ContextMenu();
        menu.Items.Add(Item("Copy", () => { var png = ScreenshotOutput.EncodePng(_image); ScreenshotOutput.Copy(png, _image); ScreenshotOutput.Hud("Screenshot copied"); }));
        menu.Items.Add(Item("Save…", Save));
        menu.Items.Add(Item("Actual size", () => SetZoom(1)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Close", Close));
        ContextMenu = menu;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            MakeToolPopup(_hwnd);
            ApplyPhysical();
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount >= 2) { Close(); return; }
            try { DragMove(); } catch (InvalidOperationException) { }
        };
        MouseWheel += (_, e) => SetZoom(_zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1));
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if ((e.Key == Key.D0 || e.Key == Key.NumPad0) && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) SetZoom(1);
            else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { var png = ScreenshotOutput.EncodePng(_image); ScreenshotOutput.Copy(png, _image); }
        };
    }

    static MenuItem Item(string header, Action a)
    {
        var m = new MenuItem { Header = header };
        m.Click += (_, _) => a();
        return m;
    }

    void ApplyPhysical()
    {
        if (_hwnd == IntPtr.Zero) return;
        var w = Math.Max(16, (int)Math.Round(_image.PixelWidth * _zoom)) + 2;
        var h = Math.Max(16, (int)Math.Round(_image.PixelHeight * _zoom)) + 2;
        SetWindowPos(_hwnd, HWND_TOPMOST, _x - 1, _y - 1, w, h, SWP_NOACTIVATE);
    }

    void SetZoom(double z)
    {
        z = Math.Clamp(z, 0.1, 8);
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out var r)) { _zoom = z; return; }
        // Zoom around the window centre.
        var cx = r.Left + r.Width / 2.0;
        var cy = r.Top + r.Height / 2.0;
        _zoom = z;
        var w = Math.Max(16, (int)Math.Round(_image.PixelWidth * _zoom)) + 2;
        var h = Math.Max(16, (int)Math.Round(_image.PixelHeight * _zoom)) + 2;
        SetWindowPos(_hwnd, HWND_TOPMOST, (int)Math.Round(cx - w / 2.0), (int)Math.Round(cy - h / 2.0), w, h, SWP_NOACTIVATE);
    }

    void Save()
    {
        try
        {
            var path = ScreenshotOutput.Settings.ScreenshotAskWhereToSave ? ScreenshotOutput.SaveWithDialog(_image) : ScreenshotOutput.AutoSave(_image);
            if (path is not null) ScreenshotOutput.Hud("Saved to " + System.IO.Path.GetFileName(path));
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            ScreenshotOutput.Hud("Could not save the screenshot: " + e.Message);
        }
    }
}

/// <summary>Delayed capture countdown (3/5/10 s). Esc, the close button or pressing a capture hotkey again cancels.</summary>
internal sealed class CaptureCountdown : Window
{
    readonly DispatcherTimer _timer;
    readonly TextBlock _number = new() { FontSize = 54, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center };
    int _remaining;
    bool _done;
    readonly Action _onElapsed;
    readonly Action _onCancel;

    public CaptureCountdown(int seconds, Action onElapsed, Action onCancel)
    {
        _remaining = Math.Max(1, seconds);
        _onElapsed = onElapsed;
        _onCancel = onCancel;
        Title = "ClipFox capture countdown";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var panel = new StackPanel { Margin = new Thickness(26, 14, 26, 14) };
        panel.Children.Add(_number);
        panel.Children.Add(new TextBlock { Text = "Capturing… Esc to cancel", Foreground = Brushes.White, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center });
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12, 2, 12, 2), HorizontalAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => Cancel();
        panel.Children.Add(cancel);
        Content = new Border { Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x20, 0x20, 0x20)), CornerRadius = new CornerRadius(14), Child = panel };
        _number.Text = _remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Cancel(); };
        SourceInitialized += (_, _) => MakeToolPopup(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    void Tick()
    {
        if (_done) return;
        _remaining--;
        if (_remaining > 0)
        {
            _number.Text = _remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return;
        }
        _done = true;
        _timer.Stop();
        Hide();
        // Give DWM a moment to remove the countdown from the screen before the snapshot.
        var wait = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(220) };
        wait.Tick += (_, _) =>
        {
            wait.Stop();
            Close();
            _onElapsed();
        };
        wait.Start();
    }

    public void Cancel()
    {
        if (_done) return;
        _done = true;
        _timer.Stop();
        Close();
        _onCancel();
    }
}
