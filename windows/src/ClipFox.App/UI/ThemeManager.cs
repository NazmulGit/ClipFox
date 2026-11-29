using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.App.Services;
using Microsoft.Win32;

namespace ClipFox.App.UI;

/// <summary>
/// Applies AppSettings.Theme (System/Light/Dark), the accent colour, font size and row density live. "System"
/// follows HKCU\…\Themes\Personalize\AppsUseLightTheme and updates when Windows' app theme changes.
/// </summary>
internal static class ThemeManager
{
    private static readonly Uri LightUri = new("pack://application:,,,/ClipFox;component/Themes/Light.xaml");
    private static readonly Uri DarkUri = new("pack://application:,,,/ClipFox;component/Themes/Dark.xaml");
    private static bool _listening;

    public static bool IsDark { get; private set; }
    public static event Action? ThemeChanged;

    public static void Initialize()
    {
        if (!_listening)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _listening = true;
        }
        Apply();
    }

    public static void Shutdown()
    {
        if (_listening) SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _listening = false;
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            Application.Current?.Dispatcher.BeginInvoke(Apply);
    }

    public static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch { return true; }
    }

    public static Color SystemAccent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int abgr)
            {
                uint v = unchecked((uint)abgr);
                return Color.FromRgb((byte)(v & 0xFF), (byte)((v >> 8) & 0xFF), (byte)((v >> 16) & 0xFF));
            }
        }
        catch { }
        return Color.FromRgb(0x00, 0x5F, 0xB8);
    }

    public static void Apply()
    {
        var app = Application.Current;
        if (app is null) return;
        var s = AppServices.Settings;
        IsDark = s.Theme switch
        {
            "Dark" => true,
            "Light" => false,
            _ => !SystemUsesLightTheme(),
        };

        var dicts = app.Resources.MergedDictionaries;
        var palette = new ResourceDictionary { Source = IsDark ? DarkUri : LightUri };
        if (dicts.Count > 0) dicts[0] = palette; else dicts.Add(palette);

        // Accent: user colour, else the Windows accent (lightened in dark mode like Windows 11 does).
        Color accent = ImageConvert.ParseHexColor(s.Accent) ?? SystemAccent();
        accent.A = 255;
        Color accentUi = IsDark ? Mix(accent, Colors.White, 0.45) : Mix(accent, Colors.Black, 0.12);
        var res = app.Resources;
        res["Brush.Accent"] = Frozen(accentUi);
        res["Brush.AccentHover"] = Frozen(IsDark ? Mix(accentUi, Colors.Black, 0.1) : Mix(accentUi, Colors.White, 0.12));
        res["Brush.AccentText"] = Frozen(Luminance(accentUi) > 0.55 ? Colors.Black : Colors.White);
        var sel = accentUi; sel.A = IsDark ? (byte)0x55 : (byte)0x33;
        res["Brush.Selection"] = Frozen(sel);

        double fs = Math.Clamp(s.FontSize, 9, 24);
        res["App.FontSize"] = fs;
        res["App.FontSizeSmall"] = Math.Max(9, fs - 2);
        (Thickness pad, double minH) = AppServices.Ui.Density switch
        {
            "Compact" => (new Thickness(6, 2, 6, 2), 20.0),
            "Spacious" => (new Thickness(11, 9, 11, 9), 34.0),
            _ => (new Thickness(9, 5, 9, 5), 26.0),
        };
        res["Row.Padding"] = pad;
        res["Row.MinHeight"] = minH;

        foreach (Window w in app.Windows) ApplyWindowFrame(w);
        ThemeChanged?.Invoke();
    }

    /// <summary>Theme brushes + font on a window (call in the constructor) and dark title bar once it has a handle.</summary>
    public static void Attach(Window w)
    {
        w.SetResourceReference(Window.BackgroundProperty, "Brush.Window");
        w.SetResourceReference(Window.ForegroundProperty, "Brush.Text");
        w.SetResourceReference(Window.FontFamilyProperty, "Font.Text");
        w.SetResourceReference(Window.FontSizeProperty, "App.FontSize");
        w.SourceInitialized += (_, _) => ApplyWindowFrame(w);
    }

    public static void ApplyWindowFrame(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = IsDark ? 1 : 0;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch (DllNotFoundException) { }
    }

    /// <summary>Windows 11 rounded corners (ignored on Windows 10).</summary>
    public static void RoundCorners(IntPtr hwnd, bool small = false)
    {
        try
        {
            int pref = small ? Native.DWMWCP_ROUNDSMALL : Native.DWMWCP_ROUND;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch (DllNotFoundException) { }
    }

    /// <summary>
    /// Mica / acrylic backdrop on Windows 11 22H2+ (build 22621). Returns false (caller keeps a solid background) when
    /// unsupported. The window's WPF background must be transparent for the backdrop to show.
    /// </summary>
    public static bool TryBackdrop(Window w, string kind)
    {
        if (kind == "None" || Environment.OSVersion.Version.Build < 22621) return false;
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget is null) return false;
            src.CompositionTarget.BackgroundColor = Colors.Transparent;
            var margins = new Native.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Native.DwmExtendFrameIntoClientArea(hwnd, ref margins);
            int type = kind == "Acrylic" ? Native.DWMSBT_TRANSIENTWINDOW : Native.DWMSBT_MAINWINDOW;
            int hr = Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));
            return hr == 0;
        }
        catch (Exception ex)
        {
            Log.Warn($"Backdrop failed: {ex.GetType().Name}");
            return false;
        }
    }

    private static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    public static Brush Brush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
}
