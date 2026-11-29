using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.App.Screenshot;
using ClipFox.App.Services;
using ClipFox.Core;
using WinForms = System.Windows.Forms;

namespace ClipFox.App.UI;

/// <summary>Notification-area icon (WinForms NotifyIcon) with the ClipFox menu, rebuilt each time it opens.</summary>
internal sealed class TrayIcon : IDisposable
{
    public const string ReleasesUrl = "https://github.com/NazmulGit/ClipFox/releases";

    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly Icon _iconImage;
    private readonly IntPtr _generatedHandle;

    public TrayIcon()
    {
        (_iconImage, _generatedHandle) = LoadIcon();
        _menu = new WinForms.ContextMenuStrip { ShowImageMargin = false };
        _menu.Opening += (_, _) => Build();
        _menu.Items.Add("…"); // non-empty so Opening fires
        _icon = new WinForms.NotifyIcon
        {
            Icon = _iconImage,
            Text = "ClipFox",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) Application.Current?.Dispatcher.BeginInvoke(() => App.Current?.ShowQuickPaste());
        };
    }

    private static (Icon Icon, IntPtr Handle) LoadIcon()
    {
#if HAS_APP_ICON
        try
        {
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/ClipFox;component/Assets/ClipFox.ico"));
            if (res is not null)
            {
                using var s = res.Stream;
                return (new Icon(s, WinForms.SystemInformation.SmallIconSize), IntPtr.Zero);
            }
        }
        catch (Exception ex) { Log.Warn($"Tray icon resource failed: {ex.GetType().Name}"); }
#endif
        return Generate();
    }

    /// <summary>Fallback: an orange rounded square with a white clipboard, drawn at the small-icon size.</summary>
    private static (Icon, IntPtr) Generate()
    {
        var size = WinForms.SystemInformation.SmallIconSize;
        int n = Math.Max(16, size.Width);
        using var bmp = new Bitmap(n, n, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            float r = n * 0.22f;
            using var path = RoundRect(new RectangleF(0.5f, 0.5f, n - 1, n - 1), r);
            using var bg = new SolidBrush(System.Drawing.Color.FromArgb(255, 0xF2, 0x6B, 0x1D));
            g.FillPath(bg, path);
            using var white = new SolidBrush(System.Drawing.Color.White);
            var board = new RectangleF(n * 0.27f, n * 0.22f, n * 0.46f, n * 0.6f);
            using var bp = RoundRect(board, n * 0.06f);
            g.FillPath(white, bp);
            using var clip = new SolidBrush(System.Drawing.Color.FromArgb(255, 0xF2, 0x6B, 0x1D));
            g.FillRectangle(clip, n * 0.38f, n * 0.16f, n * 0.24f, n * 0.12f);
            using var line = new Pen(System.Drawing.Color.FromArgb(255, 0xF2, 0x6B, 0x1D), Math.Max(1, n / 16f));
            for (int i = 0; i < 3; i++) g.DrawLine(line, n * 0.34f, n * (0.42f + i * 0.12f), n * 0.66f, n * (0.42f + i * 0.12f));
        }
        var h = bmp.GetHicon();
        return (Icon.FromHandle(h), h);
    }

    private static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static void OnUi(Action a) => Application.Current?.Dispatcher.BeginInvoke(a);

    /// <summary>Screenshot actions run after the menu has closed so it isn't captured.</summary>
    private static void Later(Action a) => Application.Current?.Dispatcher.BeginInvoke(async () =>
    {
        await Task.Delay(200);
        try { a(); } catch (Exception ex) { Log.Error("Tray action failed", ex); }
    });

    private void Build()
    {
        _menu.Items.Clear();
        var show = new WinForms.ToolStripMenuItem("Show Quick Paste", null, (_, _) => OnUi(() => App.Current?.ShowQuickPaste()))
        {
            Font = new Font(_menu.Font, System.Drawing.FontStyle.Bold),
            ShortcutKeyDisplayString = Shortcut("activate"),
        };
        _menu.Items.Add(show);

        var recent = new WinForms.ToolStripMenuItem("Recent clips");
        try
        {
            var clips = AppServices.Store.Clips(new ClipFilter { Limit = 10 }).Where(c => !c.IsGroup).Take(10).ToList();
            bool unlocked = AppServices.Store.VaultKey is not null;
            int i = 0;
            foreach (var c in clips)
            {
                i++;
                long id = c.Id;
                string text = c.IsLocked && !unlocked ? "\U0001F512 Locked note"
                    : (c.IsLocked ? "\U0001F513 " : "") + OneLine(c.Text);
                recent.DropDownItems.Add(new WinForms.ToolStripMenuItem($"&{i % 10}  {text}", null, (_, _) => OnUi(async () =>
                {
                    await ClipActions.Copy(new[] { id });
                })) { ToolTipText = "Copies the clip; press Ctrl+V to paste" });
            }
            if (clips.Count == 0) recent.DropDownItems.Add(new WinForms.ToolStripMenuItem("(no clips yet)") { Enabled = false });
        }
        catch (Exception ex) { Log.Error("Tray recent list failed", ex); }
        _menu.Items.Add(recent);
        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _menu.Items.Add(new WinForms.ToolStripMenuItem("Capture Area", null, (_, _) => Later(ScreenshotService.CaptureArea))
            { ShortcutKeyDisplayString = Shortcut("captureArea") });
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Capture Window", null, (_, _) => Later(ScreenshotService.CaptureWindow))
            { ShortcutKeyDisplayString = Shortcut("captureWindow") });
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Capture Full Screen", null, (_, _) => Later(ScreenshotService.CaptureFullScreen))
            { ShortcutKeyDisplayString = Shortcut("captureFullScreen") });
        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _menu.Items.Add(new WinForms.ToolStripMenuItem("New Sticky Note…", null, (_, _) => OnUi(ClipActions.NewStickyNote)));
        var vault = AppServices.Vault;
        if (vault.IsSetUp)
        {
            _menu.Items.Add(new WinForms.ToolStripMenuItem(vault.IsUnlocked ? "Lock Notes" : "Unlock Notes…", null, (_, _) => OnUi(async () =>
            {
                if (vault.IsUnlocked) vault.LockNow(); else await vault.RequestUnlockAsync("show your locked notes");
            })));
        }
        var sync = AppServices.Sync;
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Sync Now", null, (_, _) => OnUi(async () => { if (sync is not null) await sync.SyncNowAsync(manual: true); }))
            { Enabled = sync is not null && !sync.IsRunning, ToolTipText = sync?.StatusText });
        var connected = new WinForms.ToolStripMenuItem("Connected to Clipboard", null, (_, _) => OnUi(() =>
        {
            AppServices.Settings.ConnectedToClipboard = !AppServices.Settings.ConnectedToClipboard;
            AppServices.SaveSettings();
            AppServices.ShowMessage(AppServices.Settings.ConnectedToClipboard ? "Recording the clipboard" : "Disconnected: copies aren't recorded");
        })) { Checked = AppServices.Settings.ConnectedToClipboard };
        _menu.Items.Add(connected);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Settings…", null, (_, _) => OnUi(() => SettingsWindow.ShowTab(null))));
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Clipboard diagnostics…", null, (_, _) => OnUi(() => SettingsWindow.ShowTab("Diagnostics")))
            { ToolTipText = "What ClipFox did with each recent copy; Copy report for bug reports" });
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Check for Updates…", null, (_, _) => OpenUrl(ReleasesUrl)));
        _menu.Items.Add(new WinForms.ToolStripMenuItem("About ClipFox", null, (_, _) => OnUi(() => SettingsWindow.ShowTab("About"))));
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Exit", null, (_, _) => OnUi(() => App.Current?.ExitApp())));
        _icon.Text = AppServices.Settings.ConnectedToClipboard ? "ClipFox" : "ClipFox [Disconnected]";
    }

    private static string Shortcut(string name)
    {
        var hk = AppServices.Settings.GetHotkey(name);
        return hk.IsEmpty ? "" : HotkeyService.Format(hk);
    }

    private static string OneLine(string s)
    {
        var t = (s ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        while (t.Contains("  ")) t = t.Replace("  ", " ");
        t = t.Replace("&", "&&");
        return t.Length > 50 ? t[..50] + "…" : t.Length == 0 ? "(empty)" : t;
    }

    public static void OpenUrl(string url)
    {
        // Only fixed https URLs are opened (no user data, no other schemes).
        if (!url.StartsWith("https://", StringComparison.Ordinal)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Opening URL failed", ex); }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _iconImage.Dispose();
        if (_generatedHandle != IntPtr.Zero) Native.DestroyIcon(_generatedHandle);
    }
}
