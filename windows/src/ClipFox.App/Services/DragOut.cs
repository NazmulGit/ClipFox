using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using ClipFox.App.Infrastructure;
using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>
/// Drag clips out of Quick Paste into Explorer / other apps: a WPF DataObject with text, RTF, HTML Format, PNG + DIB,
/// file drops, and a temp file (.png / .txt) under %LOCALAPPDATA%\ClipFox\drag so Explorer can create a file.
/// Locked notes are excluded while the vault is locked. The staging folder is cleaned at launch, on lock and on exit.
/// </summary>
internal static class DragOut
{
    public static DataObject? Build(IReadOnlyList<long> ids)
    {
        var store = AppServices.Store;
        var usable = ids.Where(id => store.Clip(id) is { IsGroup: false } c && (!c.IsLocked || store.VaultKey is not null)).ToList();
        if (usable.Count == 0) return null;

        var payload = PasteService.Build(usable, PasteFormat.Original, null);
        if (payload is null || payload.IsEmpty) return null;
        var data = new DataObject();
        var files = new List<string>();
        if (payload.Text is not null) data.SetData(DataFormats.UnicodeText, payload.Text);
        if (payload.Rtf is not null) data.SetData(DataFormats.Rtf, Encoding.ASCII.GetString(payload.Rtf));
        // Raw UTF-8 CF_HTML bytes (header offsets are byte offsets), not a string WPF would re-encode.
        if (payload.HtmlFragment is not null) data.SetData("HTML Format", new MemoryStream(CfHtml.WrapBytes(payload.HtmlFragment)), autoConvert: false);
        if (payload.Image is not null)
        {
            var png = ImageConvert.ToPng(payload.Image);
            if (png is not null)
            {
                data.SetData("PNG", new MemoryStream(png), autoConvert: false);
                var bmp = ImageConvert.Decode(png);
                if (bmp is not null) data.SetImage(bmp);
                var f = Stage("Image.png", png);
                if (f is not null) files.Add(f);
            }
        }
        if (payload.Files is { Count: > 0 }) files.AddRange(payload.Files.Where(File.Exists).Concat(payload.Files.Where(Directory.Exists)));
        else if (payload.Text is not null && payload.Image is null)
        {
            var name = SafeFileName(usable.Count == 1 ? store.Clip(usable[0])?.Text : null) + ".txt";
            var f = Stage(name, Encoding.UTF8.GetBytes(payload.Text));
            if (f is not null) files.Add(f);
        }
        if (files.Count > 0)
        {
            var sc = new System.Collections.Specialized.StringCollection();
            sc.AddRange(files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            data.SetFileDropList(sc);
        }
        if (payload.Concealed) data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[] { 1, 0, 0, 0 }));
        return data;
    }

    private static string? Stage(string fileName, byte[] bytes)
    {
        try
        {
            var dir = Path.Combine(Paths.DragTempDir, Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, fileName);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (Exception ex)
        {
            Log.Warn($"Drag staging failed: {ex.GetType().Name}");
            return null;
        }
    }

    public static string SafeFileName(string? description)
    {
        var s = (description ?? "").Split('\n')[0].Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, ' ');
        s = string.Join(" ", s.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (s.Length > 60) s = s[..60].Trim();
        return s.Length == 0 || s.Equals("Locked note", StringComparison.Ordinal) ? "Clip" : s;
    }

    /// <summary>Deletes every staged file (launch, vault lock, exit).</summary>
    public static void PurgeAll()
    {
        try { if (Directory.Exists(Paths.DragTempDir)) Directory.Delete(Paths.DragTempDir, recursive: true); }
        catch { /* a drop target may still hold a file open; next purge removes it */ }
    }
}
