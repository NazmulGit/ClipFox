// ScreenshotOutput.cs — encode (PNG/JPG/BMP), copy, save (dialog or auto-save folder, template names, never
// overwrite), print, history, and the AppServices glue (settings save, secrets, HUD).
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipFox.App.Services;
using ClipFox.Core;
using ClipFox.Core.Upload;

namespace ClipFox.App.Screenshot;

internal static class ScreenshotOutput
{
    public static AppSettings Settings => AppServices.Settings;

    public static void SaveSettings()
    {
        try { AppServices.Settings.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            Hud("Could not save settings: " + e.Message);
        }
    }

    public static void Hud(string text)
    {
        try { AppServices.ShowMessage(text); } catch (Exception e) when (e is InvalidOperationException or NullReferenceException) { }
    }

    // ───────────── encoding ─────────────

    public static byte[] EncodePng(BitmapSource b)
    {
        var enc = new PngBitmapEncoder { Interlace = PngInterlaceOption.Off };
        enc.Frames.Add(BitmapFrame.Create(b));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>JPG/BMP have no alpha: the image is composited onto white first.</summary>
    public static byte[] Encode(BitmapSource b, string format, double jpegQuality)
    {
        format = ScreenshotFormats.Sanitize(format);
        if (format == ScreenshotFormats.Png) return EncodePng(b);
        var opaque = OntoWhite(b);
        BitmapEncoder enc = format == ScreenshotFormats.Jpg
            ? new JpegBitmapEncoder { QualityLevel = (int)Math.Round(ScreenshotFormats.ClampJpegQuality(jpegQuality) * 100) }
            : new BmpBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(opaque));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    static BitmapSource OntoWhite(BitmapSource b)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, b.PixelWidth, b.PixelHeight));
            dc.DrawImage(b, new Rect(0, 0, b.PixelWidth, b.PixelHeight));
        }
        var rtb = new RenderTargetBitmap(b.PixelWidth, b.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var bgr = new FormatConvertedBitmap(rtb, PixelFormats.Bgr24, null, 0);
        bgr.Freeze();
        return bgr;
    }

    // ───────────── copy / history ─────────────

    public static void Copy(byte[] png, BitmapSource image)
    {
        try
        {
            if (AppServices.Paste is { } paste) { paste.CopyImage(png); return; }
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or InvalidOperationException) { }
        // Fallback when the App agent's paste service is not available.
        try { Clipboard.SetImage(image); }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            Hud("The clipboard is busy. Try again.");
        }
    }

    public static void AddToHistory(byte[] png, int width, int height)
    {
        if (!Settings.ScreenshotAddToHistory) return;
        try { AppServices.AddScreenshotToHistory(png, width, height); }
        catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException)
        {
            Hud("The screenshot could not be added to the history: " + e.Message);
        }
    }

    // ───────────── save ─────────────

    public static string DefaultFileName(DateTime now) => ScreenshotFileName.Format(Settings.ScreenshotNameTemplate, now);

    public static string FolderForAutoSave()
    {
        var folder = Settings.GetScreenshotSaveFolder();
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Saves without asking into the configured folder; returns the path. Throws on I/O errors.</summary>
    public static string AutoSave(BitmapSource image, byte[]? pngIfAny = null)
    {
        var fmt = ScreenshotFormats.Sanitize(Settings.ScreenshotFormat);
        var bytes = fmt == ScreenshotFormats.Png && pngIfAny is not null ? pngIfAny : Encode(image, fmt, Settings.ScreenshotJpegQuality);
        var folder = FolderForAutoSave();
        var baseName = DefaultFileName(DateTime.Now);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var path = ScreenshotFileName.UniquePath(folder, baseName, fmt);
            try
            {
                using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); // never overwrite, even on a race
                fs.Write(bytes);
                return path;
            }
            catch (IOException) when (File.Exists(path)) { /* taken in the meantime: next number */ }
        }
        throw new IOException("Could not find a free file name.");
    }

    /// <summary>Save dialog (format chosen by the filter). Null when cancelled. Throws on I/O errors.</summary>
    public static string? SaveWithDialog(BitmapSource image, byte[]? pngIfAny = null)
    {
        var fmt = ScreenshotFormats.Sanitize(Settings.ScreenshotFormat);
        string folder;
        try { folder = FolderForAutoSave(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { folder = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures); }
        var baseName = DefaultFileName(DateTime.Now);
        var proposed = Path.GetFileNameWithoutExtension(ScreenshotFileName.UniquePath(folder, baseName, fmt));
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save screenshot",
            FileName = proposed,
            InitialDirectory = folder,
            Filter = "PNG image (*.png)|*.png|JPEG image (*.jpg)|*.jpg;*.jpeg|Bitmap (*.bmp)|*.bmp",
            FilterIndex = fmt switch { ScreenshotFormats.Jpg => 2, ScreenshotFormats.Bmp => 3, _ => 1 },
            DefaultExt = "." + fmt,
            AddExtension = true,
            OverwritePrompt = true,
            CheckPathExists = true,
            ValidateNames = true,
        };
        if (dlg.ShowDialog() != true) return null;
        var chosen = dlg.FilterIndex switch { 2 => ScreenshotFormats.Jpg, 3 => ScreenshotFormats.Bmp, _ => ScreenshotFormats.Png };
        var ext = Path.GetExtension(dlg.FileName).TrimStart('.').ToLowerInvariant();
        if (ext is "png" or "jpg" or "jpeg" or "bmp") chosen = ScreenshotFormats.Sanitize(ext);
        var bytes = chosen == ScreenshotFormats.Png && pngIfAny is not null ? pngIfAny : Encode(image, chosen, Settings.ScreenshotJpegQuality);
        // The user confirmed any replacement in the dialog's own overwrite prompt.
        var tmp = dlg.FileName + ".clipfox-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, dlg.FileName, overwrite: true);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
        return dlg.FileName;
    }

    // ───────────── print ─────────────

    /// <summary>Shows the print dialog and prints the image scaled to fit the page. False when cancelled.</summary>
    public static bool Print(BitmapSource image)
    {
        var pd = new PrintDialog { UserPageRangeEnabled = false };
        if (pd.ShowDialog() != true) return false;
        double pw = pd.PrintableAreaWidth, ph = pd.PrintableAreaHeight;
        if (pw <= 0 || ph <= 0) { pw = 8.27 * 96; ph = 11.69 * 96; }
        var margin = 36.0; // 3/8 inch
        double iw = image.PixelWidth, ih = image.PixelHeight;
        var s = Math.Min(1.0, Math.Min((pw - 2 * margin) / iw, (ph - 2 * margin) / ih));
        var img = new Image { Source = image, Width = iw * s, Height = ih * s, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        var page = new Grid { Width = pw, Height = ph, Background = Brushes.White };
        img.HorizontalAlignment = HorizontalAlignment.Center;
        img.VerticalAlignment = VerticalAlignment.Top;
        img.Margin = new Thickness(0, margin, 0, 0);
        page.Children.Add(img);
        page.Measure(new Size(pw, ph));
        page.Arrange(new Rect(0, 0, pw, ph));
        page.UpdateLayout();
        pd.PrintVisual(page, "ClipFox screenshot");
        return true;
    }
}

/// <summary>Credential Manager access through the App agent's AppServices.Secrets; failures read as "not stored".</summary>
internal static class ScreenshotSecrets
{
    public static string? Get(string key)
    {
        try { return AppServices.Secrets.Get(key); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public static bool Set(string key, string value)
    {
        try { AppServices.Secrets.Set(key, value); return true; }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    public static void Delete(string key)
    {
        try { AppServices.Secrets.Delete(key); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public static bool Has(string key) => !string.IsNullOrEmpty(Get(key));
}

/// <summary>Consent hosts stored in AppSettings.UploadConsentHosts.</summary>
internal sealed class SettingsConsentStore : IUploadConsentStore
{
    public bool IsRemembered(string host) =>
        ScreenshotOutput.Settings.UploadConsentHosts?.Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase)) == true;

    public void Remember(string host)
    {
        var s = ScreenshotOutput.Settings;
        s.UploadConsentHosts ??= [];
        if (!IsRemembered(host)) s.UploadConsentHosts.Add(host.ToLowerInvariant());
        ScreenshotOutput.SaveSettings();
    }

    public void Reset()
    {
        ScreenshotOutput.Settings.UploadConsentHosts = [];
        ScreenshotOutput.SaveSettings();
    }
}

/// <summary>The single upload service of the app (settings + Credential Manager + uploads.json).</summary>
internal static class ScreenshotUploads
{
    static ImageUploadService? _service;

    public static string UserAgent
    {
        get
        {
            var v = typeof(ScreenshotUploads).Assembly.GetName().Version;
            return v is null ? UploadPlanner.DefaultUserAgent : $"ClipFox/{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    public static ImageUploadService Service => _service ??= new ImageUploadService(
        () => ScreenshotOutput.Settings.ToUploadConfig(ScreenshotSecrets.Get, UserAgent),
        new SettingsConsentStore(),
        new UploadHistory(UploadHistory.DefaultPath));

    /// <summary>Plan for display/validation without reading secrets (placeholder when one is stored). Never used to send.</summary>
    public static UploadPlan? DisplayPlan(out UploadException? error)
    {
        var cfg = ScreenshotOutput.Settings.ToUploadConfig(k => ScreenshotSecrets.Has(k) ? "placeholder0" : null, UserAgent);
        if (cfg is null) { error = new UploadException(UploadFailureKind.NotConfigured); return null; }
        if (cfg.Kind == UploadProviderKind.Custom && ScreenshotSecrets.Has(UploadSecretKeys.CustomHeader)) cfg.HeaderValue = "placeholder";
        return UploadPlanner.TryPlan(cfg, out error);
    }
}
