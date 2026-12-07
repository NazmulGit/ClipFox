// Reads one open clipboard into a ClipboardSnapshot. Pure logic over IClipboardSource: no Win32 calls here, so the
// format choices, ignore markers and size caps are covered by unit tests with synthetic data.
namespace ClipFox.Core;

public static class ClipboardSnapshotReader
{
    public const int MaxFormatBytes = 64 * 1024 * 1024;
    /// <summary>Images get a larger per-format cap: a multi-monitor screenshot as a 32-bpp DIB easily exceeds 64 MiB.</summary>
    public const int MaxImageFormatBytes = 256 * 1024 * 1024;

    /// <summary>
    /// One read of an open clipboard. Ignore markers are evaluated first, so password-manager data is never copied into
    /// memory: ClipFox's own writes, ExcludeClipboardContentFromMonitorProcessing and Clipboard Viewer Ignore are
    /// skipped; "CanIncludeInClipboardHistory" = 0 only with <see cref="ClipboardReadOptions.SkipNoHistory"/>.
    /// </summary>
    public static ClipboardSnapshot ReadOpen(IClipboardSource src, ClipboardReadOptions o)
    {
        var snap = new ClipboardSnapshot { Sequence = src.Sequence, Owner = src.Owner };
        int guard = 0;
        foreach (var f in src.EnumFormats())
        {
            if (guard++ >= 4096) break;
            if (snap.Formats.Add(f)) snap.FormatOrder.Add(f);
        }

        uint rtf = src.RegisterFormat(ClipboardFormatIds.Rtf), html = src.RegisterFormat(ClipboardFormatIds.Html);
        uint canHistory = src.RegisterFormat(ClipboardFormatIds.CanIncludeInHistory);
        var imageFormats = ImageFormats(src);
        snap.ImageListed = snap.FormatOrder.Any(f => imageFormats.Any(i => i.Id == f));
        snap.ContentListed = snap.ImageListed || snap.Formats.Contains(ClipboardFormatIds.CF_UNICODETEXT) || snap.Formats.Contains(ClipboardFormatIds.CF_HDROP);
        snap.RichListed = snap.Formats.Contains(rtf) || snap.Formats.Contains(html);

        snap.NoHistory = snap.Formats.Contains(canHistory) && ReadDword(src, canHistory) == 0;
        snap.HasMarker = snap.Formats.Contains(src.RegisterFormat(ClipboardFormatIds.InternalMarker));
        if (snap.HasMarker) snap.IgnoreReason = "own write";
        else if (snap.Formats.Contains(src.RegisterFormat(ClipboardFormatIds.ExcludeFromMonitor))) snap.IgnoreReason = "ExcludeClipboardContentFromMonitorProcessing";
        else if (snap.Formats.Contains(src.RegisterFormat(ClipboardFormatIds.ViewerIgnore))) snap.IgnoreReason = "Clipboard Viewer Ignore";
        else if (o.SkipNoHistory && snap.NoHistory) snap.IgnoreReason = "CanIncludeInClipboardHistory=0 (strict setting)";
        if (snap.IgnoreReason is not null && o.StopAtIgnoreMarkers) return snap;

        long cap = o.MaxTotalBytes > 0 ? Math.Min(o.MaxTotalBytes, MaxFormatBytes) : MaxFormatBytes;
        long imageCap = o.MaxTotalBytes > 0 ? Math.Min(o.MaxTotalBytes, MaxImageFormatBytes) : MaxImageFormatBytes;

        if (snap.Formats.Contains(ClipboardFormatIds.CF_HDROP))
        {
            // Same cap as text (64 MiB, or the user's maximum clip size): a long file list is captured, and one over
            // the limit is reported as oversize instead of being retried and then dropped as "no format".
            var b = Read(src, ClipboardFormatIds.CF_HDROP, cap, snap, retry: true);
            snap.Files = b is null ? null : DropFiles.Parse(b, o.AnsiEncoding);
        }
        if (snap.Formats.Contains(ClipboardFormatIds.CF_UNICODETEXT))
        {
            var b = Read(src, ClipboardFormatIds.CF_UNICODETEXT, cap, snap, retry: true);
            if (b is not null) snap.Text = DecodeUtf16(b);
        }
        if (o.ReadRich && snap.Formats.Contains(rtf)) snap.Rtf = TrimNulls(Read(src, rtf, cap, snap));
        if (o.ReadRich && snap.Formats.Contains(html)) snap.HtmlCf = TrimNulls(Read(src, html, cap, snap));
        if (snap.ImageListed) ReadImages(src, snap, imageFormats, imageCap, o.Note);
        return snap;
    }

    private sealed record ImageFormat(uint Id, string Name, ImageKind Kind);

    /// <summary>Image formats in decoder-chain order (CF_BITMAP is read last, separately).</summary>
    private static List<ImageFormat> ImageFormats(IClipboardSource src) =>
    [
        new(src.RegisterFormat(ClipboardFormatIds.Png), "PNG", ImageKind.Png),
        new(src.RegisterFormat(ClipboardFormatIds.PngMime), "image/png", ImageKind.Png),
        new(ClipboardFormatIds.CF_DIBV5, "CF_DIBV5", ImageKind.Dib),
        new(ClipboardFormatIds.CF_DIB, "CF_DIB", ImageKind.Dib),
        new(src.RegisterFormat(ClipboardFormatIds.Jfif), "JFIF", ImageKind.Jpeg),
        new(src.RegisterFormat(ClipboardFormatIds.JpegMime), "image/jpeg", ImageKind.Jpeg),
        // Encoded files some apps offer alone (decoded to PNG by WIC / GDI+ after the clipboard is closed).
        new(src.RegisterFormat(ClipboardFormatIds.Gif), "GIF", ImageKind.Encoded),
        new(src.RegisterFormat(ClipboardFormatIds.GifMime), "image/gif", ImageKind.Encoded),
        new(ClipboardFormatIds.CF_TIFF, "CF_TIFF", ImageKind.Encoded),
        new(src.RegisterFormat(ClipboardFormatIds.Tiff), "TIFF", ImageKind.Encoded),
        new(src.RegisterFormat(ClipboardFormatIds.TiffMime), "image/tiff", ImageKind.Encoded),
        new(ClipboardFormatIds.CF_BITMAP, "CF_BITMAP", ImageKind.Dib),
    ];

    /// <summary>
    /// Reads image representations in decoder-chain order and stops at the first one that will certainly decode (a
    /// complete PNG, a DIB the managed decoder accepts, a JPEG). Others are kept as fallbacks. Each read is a plain copy;
    /// decoding happens after the clipboard is closed.
    /// </summary>
    private static void ReadImages(IClipboardSource src, ClipboardSnapshot snap, List<ImageFormat> formats, long cap, Action<string>? note)
    {
        bool certain = false;
        foreach (var (fmt, name, kind) in formats)
        {
            if (certain || fmt == ClipboardFormatIds.CF_BITMAP || !snap.Formats.Contains(fmt)) continue;
            var b = Read(src, fmt, cap, snap, retry: true);
            if (b is null) { note?.Invoke($"{name}: listed but no data"); continue; }
            switch (kind)
            {
                case ImageKind.Png:
                    if (ImageSniff.TrimPng(b) is { } png) { snap.Images.Add(new(name, ImageKind.Png, png)); certain = true; }
                    else
                    {
                        note?.Invoke($"{name}: {b.Length} bytes that are not a complete PNG; trying the other formats");
                        snap.Images.Add(new(name, ImageKind.Png, b));
                    }
                    break;
                case ImageKind.Dib:
                {
                    var info = DibCodec.Probe(b);
                    snap.Images.Add(new(name, ImageKind.Dib, b));
                    if (info is { ManagedDecodable: true }) certain = true;
                    else note?.Invoke($"{name}: {(info is null ? $"{b.Length} bytes with an unreadable header" : info.Summary)}; " +
                                      "the system decoders will try it");
                    break;
                }
                case ImageKind.Jpeg:
                    snap.Images.Add(new(name, ImageKind.Jpeg, b));
                    if (ImageSniff.IsJpeg(b)) certain = true;
                    break;
                case ImageKind.Encoded:
                    snap.Images.Add(new(name, ImageKind.Encoded, b));
                    if (ImageSniff.IsGif(b) || ImageSniff.IsTiff(b)) certain = true;
                    break;
            }
        }
        // Windows synthesizes CF_BITMAP from CF_DIB (and vice versa), so this also covers DIBs our decoders reject.
        if (!certain && snap.Formats.Contains(ClipboardFormatIds.CF_BITMAP) && src.ReadBitmap(cap, snap, note) is { } bmp)
            snap.Images.Add(bmp);
    }

    private static byte[]? Read(IClipboardSource src, uint format, long cap, ClipboardSnapshot snap, bool retry = false)
    {
        var b = src.ReadBytes(format, cap, retry, out bool oversize);
        if (oversize) snap.SkippedOversize = true;
        if (b is not null) snap.TotalBytes += b.Length;
        return b;
    }

    private static uint? ReadDword(IClipboardSource src, uint format)
    {
        var b = src.ReadBytes(format, 64, false, out _);
        return b is { Length: >= 4 } ? BitConverter.ToUInt32(b, 0) : null;
    }

    /// <summary>CF_UNICODETEXT bytes → string, cut at the first NUL.</summary>
    public static string DecodeUtf16(byte[] b)
    {
        var s = System.Text.Encoding.Unicode.GetString(b, 0, b.Length & ~1);
        int nul = s.IndexOf('\0');
        return nul >= 0 ? s[..nul] : s;
    }

    private static byte[]? TrimNulls(byte[]? b)
    {
        if (b is null) return null;
        int n = b.Length;
        while (n > 0 && b[n - 1] == 0) n--;
        return n == b.Length ? b : b[..n];
    }
}
