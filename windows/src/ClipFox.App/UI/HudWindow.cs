using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ClipFox.App.Interop;

namespace ClipFox.App.UI;

/// <summary>
/// Toast shown near the bottom of the monitor under the cursor. Never takes focus (WS_EX_NOACTIVATE), click-through,
/// fades out after a few seconds. One shared instance; a new message replaces the current one.
/// </summary>
internal sealed class HudWindow : Window
{
    private static HudWindow? _instance;
    private readonly TextBlock _text;
    private readonly TextBlock _title;
    private readonly DispatcherTimer _timer;

    private HudWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(FontFamilyProperty, "Font.Text");

        _title = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, 0, 0, 2), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        _text = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
        _title.SetResourceReference(TextBlock.ForegroundProperty, "Brush.HudText");
        _text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.HudText");
        var stack = new StackPanel();
        stack.Children.Add(_title);
        stack.Children.Add(_text);
        var border = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 12, 18, 12),
            Margin = new Thickness(12),
            Child = stack,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.3 },
        };
        border.SetResourceReference(Border.BackgroundProperty, "Brush.Hud");
        Content = border;

        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) => { _timer.Stop(); FadeOut(); };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT);
        };
    }

    public static void Toast(string message, string? title = null, double seconds = 2.2)
    {
        var app = Application.Current;
        if (app is null) return;
        if (!app.Dispatcher.CheckAccess()) { app.Dispatcher.BeginInvoke(() => Toast(message, title, seconds)); return; }
        _instance ??= new HudWindow();
        _instance.ShowMessage(message, title, seconds);
    }

    private void ShowMessage(string message, string? title, double seconds)
    {
        _title.Text = title ?? "";
        _title.Visibility = string.IsNullOrEmpty(title) ? Visibility.Collapsed : Visibility.Visible;
        _text.Text = message;
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        if (!IsVisible) Show();
        UpdateLayout();
        Position();
        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 15));
        _timer.Start();
    }

    private void Position()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var cursor = WinFocus.CursorPosition();
        var work = WinFocus.WorkAreaAt(cursor);
        Native.GetWindowRect(hwnd, out var r);
        int x = work.Left + (work.Width - r.Width) / 2;
        int y = work.Bottom - r.Height - (int)(work.Height * 0.08);
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    private void FadeOut()
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300));
        anim.Completed += (_, _) => { if (Opacity < 0.05) Hide(); };
        BeginAnimation(OpacityProperty, anim);
    }
}
