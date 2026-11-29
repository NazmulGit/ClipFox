// SharePanel.cs — upload (after the per-host consent notice), progress + cancel, then the link (copied), Open, the
// web-intent networks (ShareLinks) and "Search similar" (Google Lens by URL). Also the consent dialog.
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipFox.App.Services;
using ClipFox.Core.Share;
using ClipFox.Core.Upload;

namespace ClipFox.App.Screenshot;

internal enum ShareIntent { Upload, Share, SearchSimilar }

internal sealed class SharePanel : Window
{
    static SharePanel? _current;

    readonly BitmapSource _image;
    readonly byte[] _png;
    readonly ShareIntent _intent;
    readonly Int32Rect _workArea;
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 380, Margin = new Thickness(0, 0, 0, 8) };
    readonly ProgressBar _progress = new() { Height = 6, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 0, 0, 8) };
    readonly Button _cancel = new() { Content = "Cancel", Padding = new Thickness(12, 3, 12, 3), HorizontalAlignment = HorizontalAlignment.Right };
    readonly StackPanel _uploading = new();
    readonly StackPanel _done = new() { Visibility = Visibility.Collapsed };
    readonly StackPanel _failed = new() { Visibility = Visibility.Collapsed, Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    readonly TextBox _link = new() { IsReadOnly = true, Width = 300, FontFamily = new FontFamily("Consolas"), VerticalContentAlignment = VerticalAlignment.Center };
    CancellationTokenSource? _cts;
    string? _url;

    public static void Open(BitmapSource image, byte[] png, ShareIntent intent, Int32Rect workArea)
    {
        try { _current?.Close(); } catch (InvalidOperationException) { }
        var p = new SharePanel(image, png, intent, workArea);
        _current = p;
        p.Closed += (_, _) => { if (ReferenceEquals(_current, p)) _current = null; };
        p.Show();
        p.Activate();
    }

    SharePanel(BitmapSource image, byte[] png, ShareIntent intent, Int32Rect workArea)
    {
        _image = image;
        _png = png;
        _intent = intent;
        _workArea = workArea;
        Title = intent == ShareIntent.SearchSimilar ? "ClipFox — Search similar images" : "ClipFox — Share screenshot";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        Topmost = true;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = SystemColors.WindowBrush;

        var thumb = new Image { Source = image, MaxWidth = 380, MaxHeight = 170, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 0, 10), HorizontalAlignment = HorizontalAlignment.Left };
        RenderOptions.SetBitmapScalingMode(thumb, BitmapScalingMode.HighQuality);
        _cancel.Click += (_, _) => _cts?.Cancel();
        _uploading.Children.Add(_progress);
        _uploading.Children.Add(_cancel);

        var linkRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        linkRow.Children.Add(_link);
        linkRow.Children.Add(Btn("Copy link", () => CopyLink(true), 6));
        linkRow.Children.Add(Btn("Open", () => OpenUrl(_url), 4));
        _done.Children.Add(linkRow);
        _done.Children.Add(new TextBlock { Text = "Share on", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 4) });
        var nets = new WrapPanel { MaxWidth = 400 };
        foreach (var n in ShareLinks.All)
        {
            var net = n;
            nets.Children.Add(Btn(ShareLinks.Title(n), () => OpenUrl(_url is null ? null : ShareLinks.Url(net, _url)), 0, new Thickness(0, 0, 4, 4)));
        }
        _done.Children.Add(nets);
        _done.Children.Add(Btn("Search similar images (Google Lens)", () => OpenUrl(_url is null ? null : ShareLinks.SimilarImageSearch(_url)), 0, new Thickness(0, 6, 0, 0)));
        _done.Children.Add(new TextBlock
        {
            Text = "Anyone with the link can view this image.", Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(0, 8, 0, 0),
        });

        _failed.Children.Add(Btn("Settings…", () => { try { AppServices.ShowSettings("Screenshots"); } catch (InvalidOperationException) { } Close(); }, 0));
        _failed.Children.Add(Btn("Retry", () => _ = RunAsync(), 6));
        _failed.Children.Add(Btn("Close", Close, 6));

        var root = new StackPanel { Margin = new Thickness(14), MinWidth = 380 };
        root.Children.Add(thumb);
        root.Children.Add(_status);
        root.Children.Add(_uploading);
        root.Children.Add(_done);
        root.Children.Add(_failed);
        Content = root;

        Loaded += (_, _) => { CenterOnWorkArea(); _ = RunAsync(); };
        Closing += (_, _) => _cts?.Cancel();
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); } };
    }

    static Button Btn(string text, Action click, double left, Thickness? margin = null)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 3, 10, 3), Margin = margin ?? new Thickness(left, 0, 0, 0) };
        b.Click += (_, _) => click();
        return b;
    }

    void CenterOnWorkArea()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _workArea.Width <= 0) return;
        if (!ScreenshotNative.GetWindowRect(hwnd, out var r)) return;
        var x = _workArea.X + (_workArea.Width - r.Width) / 2;
        var y = _workArea.Y + (_workArea.Height - r.Height) / 3;
        ScreenshotNative.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, ScreenshotNative.SWP_NOSIZE | ScreenshotNative.SWP_NOZORDER | ScreenshotNative.SWP_NOACTIVATE);
    }

    void SetState(string status, bool uploading, bool done, bool failed)
    {
        _status.Text = status;
        _uploading.Visibility = uploading ? Visibility.Visible : Visibility.Collapsed;
        _done.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
        _failed.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
    }

    async Task RunAsync()
    {
        var service = ScreenshotUploads.Service;
        var plan = service.TryCurrentPlan(out var error);
        if (plan is null)
        {
            SetState(error?.Message ?? "Uploading is not set up.", false, false, true);
            return;
        }

        ConsentToken? token = null;
        if (service.Consent.NeedsPrompt(plan.Host))
        {
            var dlg = new ConsentDialog(plan, ScreenshotOutput.Settings.UploadLitterboxTime) { Owner = this };
            if (dlg.ShowDialog() != true)
            {
                service.Consent.Decline();
                Close();
                return;
            }
            token = service.Consent.Confirm(plan.Host, dlg.DontAskAgain);
        }

        var bytes = _png;
        var mime = "image/png";
        var ext = "png";
        if (bytes.Length > UploadLimits.MaxRequestBytes)
        {
            try { bytes = ScreenshotOutput.Encode(_image, ScreenshotFormats.Jpg, 0.9); mime = "image/jpeg"; ext = "jpg"; }
            catch (Exception e) when (e is InvalidOperationException or OutOfMemoryException) { }
        }
        var name = ScreenshotOutput.DefaultFileName(DateTime.Now) + "." + ext;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _progress.Value = 0;
        SetState($"Uploading to {plan.DisplayName}…", true, false, false);
        try
        {
            var entry = await service.UploadAsync(bytes, name, mime, token, new Progress<double>(v => _progress.Value = v), _cts.Token);
            _url = entry.Url;
            _link.Text = entry.Url;
            CopyLink(false);
            SetState($"Uploaded to {entry.Provider}. The link is on the clipboard.", false, true, false);
            ScreenshotOutput.Hud("Link copied");
            if (_intent == ShareIntent.SearchSimilar) OpenUrl(ShareLinks.SimilarImageSearch(entry.Url));
        }
        catch (UploadException e) when (e.Kind == UploadFailureKind.Cancelled)
        {
            if (IsLoaded) Close();
        }
        catch (UploadException e)
        {
            SetState(e.Message, false, false, true);
        }
    }

    void CopyLink(bool hud)
    {
        if (_url is null) return;
        for (var i = 0; i < 3; i++)
        {
            try
            {
                Clipboard.SetText(_url);
                if (hud) ScreenshotOutput.Hud("Link copied");
                return;
            }
            catch (System.Runtime.InteropServices.ExternalException) { Thread.Sleep(40); }
        }
        ScreenshotOutput.Hud("The clipboard is busy. Use Copy link again.");
    }

    /// <summary>Opens only the https / mailto URLs this app built (ShareLinks) or validated (upload result).</summary>
    static void OpenUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        if (!url.StartsWith("https://", StringComparison.Ordinal) && !url.StartsWith("mailto:", StringComparison.Ordinal)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ScreenshotOutput.Hud("Could not open the link: " + e.Message);
        }
    }
}

/// <summary>"Uploading sends this image to &lt;host&gt;…" with "Don't ask again for this host".</summary>
internal sealed class ConsentDialog : Window
{
    readonly CheckBox _dontAsk = new() { Content = "Don't ask again for this host", Margin = new Thickness(0, 10, 0, 0) };
    public bool DontAskAgain => _dontAsk.IsChecked == true;

    public ConsentDialog(UploadPlan plan, string? litterboxTime)
    {
        Title = "ClipFox — Upload";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Topmost = true;
        ShowInTaskbar = false;
        var root = new StackPanel { Margin = new Thickness(16), MaxWidth = 440 };
        root.Children.Add(new TextBlock { Text = $"Upload this image to {plan.Host}?", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        root.Children.Add(new TextBlock { Text = ImageUploadService.ConsentText(plan, litterboxTime), TextWrapping = TextWrapping.Wrap });
        root.Children.Add(_dontAsk);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "Continue", IsDefault = true, Padding = new Thickness(14, 3, 14, 3) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 3, 14, 3), Margin = new Thickness(8, 0, 0, 0) };
        ok.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;
    }
}
