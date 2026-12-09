// "Copy file contents" (opt-in, default off): when files are copied in Explorer, a copied text file also becomes the
// clip's text and a single copied image file also becomes its image, so it can be pasted where files are not accepted.
// The file list is kept. Only local, fully qualified paths are read, with per-file and total caps.
using System.Text;

namespace ClipFox.Core;

/// <summary>Bounded read of a local file (the app: FileStream; tests: a fake).</summary>
public interface ILocalFileReader
{
    /// <summary>At most <paramref name="cap"/> bytes; null with <paramref name="oversize"/> when the file is larger; null when unreadable.</summary>
    byte[]? Read(string path, long cap, out bool oversize);
}

public sealed class FileContentsOptions
{
    public int MaxFiles = 16;
    public long MaxTextBytes = 4L * 1024 * 1024;
    public long MaxImageBytes = 32L * 1024 * 1024;
    public long MaxTotalBytes = 64L * 1024 * 1024;
    /// <summary>False for paths on network or removable drives (the app checks the drive type).</summary>
    public Func<string, bool>? IsLocal;
}

public static class FileContentsCapture
{
    /// <summary>Adds text and/or an image candidate from the copied files. True when something was added.</summary>
    public static bool Apply(ClipboardSnapshot snap, ILocalFileReader reader, FileContentsOptions o, Action<string>? note = null)
    {
        if (snap.IgnoreReason is not null || snap.Files is not { Count: > 0 } files) return false;
        if (files.Count > o.MaxFiles) { note?.Invoke($"file contents: more than {o.MaxFiles} files; not read"); return false; }
        bool wantText = string.IsNullOrEmpty(snap.Text), wantImage = snap.Images.Count == 0;
        if (!wantText && !wantImage) return false;

        var texts = new List<string>();
        var images = new List<ImageCandidate>();
        long total = 0;
        foreach (var path in files)
        {
            if (!IsLocalPath(path) || o.IsLocal?.Invoke(path) == false) { note?.Invoke("file contents: a network or relative path was not read"); continue; }
            long cap = Math.Min(Math.Max(o.MaxTextBytes, o.MaxImageBytes), o.MaxTotalBytes - total);
            if (cap <= 0) { note?.Invoke("file contents: total size limit reached"); break; }
            byte[]? data;
            bool oversize;
            try { data = reader.Read(path, cap, out oversize); }
            catch (Exception ex) { note?.Invoke($"file contents: read failed ({ex.GetType().Name})"); continue; }
            if (oversize || data is null || data.Length == 0) continue;
            if (ImageOf(path, data) is { } img)
            {
                if (data.Length <= o.MaxImageBytes) { images.Add(img); total += data.Length; }
                continue;
            }
            if (data.Length <= o.MaxTextBytes && DecodeText(data) is { } t) { texts.Add(t); total += data.Length; }
        }

        bool added = false;
        if (wantText && texts.Count > 0)
        {
            snap.Text = string.Join("\n", texts);
            note?.Invoke($"file contents: {texts.Count} text file(s) kept as text");
            added = true;
        }
        if (wantImage && images.Count == 1)
        {
            snap.Images.Add(images[0]);
            note?.Invoke("file contents: the image file is kept as an image");
            added = true;
        }
        else if (wantImage && images.Count > 1) note?.Invoke($"file contents: {images.Count} image files; none is used as the clip's image");
        return added;
    }

    /// <summary>"C:\…" style paths only: no UNC (\\server, \\?\), no relative paths.</summary>
    public static bool IsLocalPath(string p) =>
        p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] is '\\' or '/';

    private static ImageCandidate? ImageOf(string path, byte[] d)
    {
        const string name = "file contents (image)"; // G7 R5: the copied file's name stays out of notes and the log
        if (ImageSniff.IsPng(d)) return new(name, ImageKind.Png, d);
        if (ImageSniff.IsJpeg(d)) return new(name, ImageKind.Jpeg, d);
        if (ImageSniff.IsGif(d) || ImageSniff.IsTiff(d)) return new(name, ImageKind.Encoded, d);
        if (d.Length > 14 + 40 && d[0] == 'B' && d[1] == 'M' && DibCodec.Probe(d[14..]) is not null) return new(name, ImageKind.Dib, d[14..]);
        return null;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UnicodeEncoding StrictUtf16 = new(false, false, true), StrictUtf16Be = new(true, false, true);

    /// <summary>Text with a UTF-8 / UTF-16 byte-order mark, or strict UTF-8 without one; never text with NUL characters.</summary>
    public static string? DecodeText(byte[] d)
    {
        try
        {
            string s;
            if (d.Length >= 3 && d[0] == 0xEF && d[1] == 0xBB && d[2] == 0xBF) s = StrictUtf8.GetString(d, 3, d.Length - 3);
            else if (d.Length >= 2 && d[0] == 0xFF && d[1] == 0xFE) s = StrictUtf16.GetString(d, 2, d.Length - 2);
            else if (d.Length >= 2 && d[0] == 0xFE && d[1] == 0xFF) s = StrictUtf16Be.GetString(d, 2, d.Length - 2);
            else s = StrictUtf8.GetString(d);
            return s.Length == 0 || s.Contains('\0') ? null : s;
        }
        catch (DecoderFallbackException) { return null; }
    }
}
