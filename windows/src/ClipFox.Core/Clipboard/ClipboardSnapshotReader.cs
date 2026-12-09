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
        uint rtfNoObjects = src.RegisterFormat(ClipboardFormatIds.RtfNoObjects), rtfTextObjects = src.RegisterFormat(ClipboardFormatIds.RtfTextAndObjects);
        uint canHistory = src.RegisterFormat(ClipboardFormatIds.CanIncludeInHistory);
        uint descriptor = src.RegisterFormat(ClipboardFormatIds.FileGroupDescriptorW);
        var imageFormats = ImageFormats(src);
        snap.ImageListed = snap.FormatOrder.Any(f => imageFormats.Any(i => i.Id == f));
        snap.ContentListed = snap.ImageListed || snap.Formats.Contains(ClipboardFormatIds.CF_UNICODETEXT) || snap.Formats.Contains(ClipboardFormatIds.CF_HDROP)
            || (o.ReadVirtualFiles && snap.Formats.Contains(descriptor));
        snap.RichListed = snap.Formats.Contains(rtf) || snap.Formats.Contains(html) || snap.Formats.Contains(rtfNoObjects) || snap.Formats.Contains(rtfTextObjects);

        snap.NoHistory = snap.Formats.Contains(canHistory) && ReadDword(src, canHistory) == 0;
        uint canCloud = src.RegisterFormat(ClipboardFormatIds.CanUploadToCloud);
        snap.NoCloud = snap.Formats.Contains(canCloud) && ReadDword(src, canCloud) == 0;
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
        if (o.ReadRich) ReadRtf(src, snap, cap, [(rtf, ClipboardFormatIds.Rtf), (rtfNoObjects, ClipboardFormatIds.RtfNoObjects), (rtfTextObjects, ClipboardFormatIds.RtfTextAndObjects)], o.Note);
        if (o.ReadRich && snap.Formats.Contains(html)) snap.HtmlCf = TrimNulls(Read(src, html, cap, snap));
        if (snap.ImageListed) ReadImages(src, snap, imageFormats, imageCap, o.Note);

        // Cut vs copy of a file list: "Preferred DropEffect" (a DWORD). Only kept next to files.
        if (snap.Files is { Count: > 0 } && snap.Formats.Contains(src.RegisterFormat(ClipboardFormatIds.PreferredDropEffect)))
            snap.DropEffect = ReadDword(src, src.RegisterFormat(ClipboardFormatIds.PreferredDropEffect));

        // Virtual files (mail attachments, items inside a zip folder): no CF_HDROP, only a descriptor + FileContents.
        if (o.ReadVirtualFiles && snap.Files is null && snap.Formats.Contains(descriptor))
        {
            var b = src.ReadBytes(descriptor, FileGroupDescriptor.MaxDescriptorBytes, true, out bool tooBig);
            if (tooBig) o.Note?.Invoke("FileGroupDescriptorW: descriptor larger than the limit; virtual files not read");
            else if (b is not null)
            {
                snap.TotalBytes += b.Length;
                snap.VirtualFiles = FileGroupDescriptor.Parse(b, o.Note);
            }
        }

        bool nothingElse = snap.Text is null && snap.Rtf is null && snap.HtmlCf is null && snap.Files is null
                           && snap.Images.Count == 0 && snap.VirtualFiles is not { Count: > 0 };
        // "Shell IDList Array"-only copies (This PC / Control Panel items, some shell views): record the items that are
        // files or folders. Explorer normally offers CF_HDROP as well, which wins.
        uint idList = src.RegisterFormat(ClipboardFormatIds.ShellIdList);
        if (o.ResolveShellIdList && nothingElse && snap.Formats.Contains(idList))
        {
            var b = src.ReadBytes(idList, ShellIdList.MaxBytes, false, out _);
            if (b is not null)
            {
                var r = ShellIdList.Resolve(b, src.ResolveIdList);
                if (r.Paths.Count > 0)
                {
                    snap.Files = r.Paths;
                    if (r.Unresolved > 0) o.Note?.Invoke($"Shell IDList Array: {r.Unresolved} of {r.Total} items have no file-system path and were left out");
                }
                else snap.ShellIdListSkip = r.Total == 0
                    ? "Shell IDList Array: no readable items"
                    : $"Shell IDList Array: none of the {r.Total} items has a file-system path (e.g. Control Panel or virtual folders)";
            }
            nothingElse = snap.Files is null;
        }

        // Metafile-only copies (charts and shapes from some Office / CAD versions). Only when the copy carries nothing
        // else ClipFox records: Office text copies also offer a metafile, and those must stay text clips.
        if (o.ReadMetafiles && nothingElse && (snap.Formats.Contains(ClipboardFormatIds.CF_ENHMETAFILE) || snap.Formats.Contains(ClipboardFormatIds.CF_METAFILEPICT)))
        {
            // Only CF_ENHMETAFILE is ever requested. For a CF_METAFILEPICT-only copy Windows synthesizes it (Synthesized
            // Clipboard Formats); the METAFILEPICT handle (a GDI HMETAFILE inside an HGLOBAL) is never read or kept.
            bool enhListed = snap.Formats.Contains(ClipboardFormatIds.CF_ENHMETAFILE);
            var emf = src.ReadEnhMetafile(Math.Min(imageCap, Emf.MaxEmfBytes), out bool big);
            if (big)
            {
                o.Note?.Invoke("CF_ENHMETAFILE: larger than the metafile limit; not read");
                snap.MetafileSkip = MetafileSkipReasons.TooLarge;
            }
            else if (emf is not null)
            {
                if (Emf.Probe(emf) is null)
                {
                    o.Note?.Invoke($"CF_ENHMETAFILE: {emf.Length} bytes without a valid EMF header; not used");
                    snap.MetafileSkip = MetafileSkipReasons.InvalidEmf;
                }
                else { snap.EnhMetafile = emf; snap.TotalBytes += emf.Length; }
            }
            else snap.MetafileSkip = enhListed ? MetafileSkipReasons.NoEmfData : MetafileSkipReasons.PictWithoutEmf;
        }

        if (o.KeepAllFormats) ReadCustomFormats(src, snap, o, cap);
        return snap;
    }

    /// <summary>
    /// RTF precedence: "Rich Text Format", then "Rich Text Format Without Objects", then "RichEdit Text and Objects".
    /// The RichEdit variants are used only when they hold an RTF document ("{\rtf"); all are stored as public.rtf.
    /// </summary>
    private static void ReadRtf(IClipboardSource src, ClipboardSnapshot snap, long cap, (uint Id, string Name)[] variants, Action<string>? note)
    {
        foreach (var (id, name) in variants)
        {
            if (!snap.Formats.Contains(id)) continue;
            var b = TrimNulls(Read(src, id, cap, snap));
            if (b is null) continue;
            if (name != ClipboardFormatIds.Rtf && !LooksLikeRtf(b))
            {
                note?.Invoke($"{name}: {b.Length} bytes that are not an RTF document; ignored");
                continue;
            }
            snap.Rtf = b;
            snap.RtfSource = name;
            if (name != ClipboardFormatIds.Rtf) note?.Invoke($"RTF read from \"{name}\"");
            return;
        }
    }

    /// <summary>True when the bytes start (after optional whitespace) with "{\rtf".</summary>
    public static bool LooksLikeRtf(byte[] b)
    {
        int i = 0;
        while (i < b.Length && b[i] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') i++;
        return b.Length - i >= 5 && b[i] == '{' && b[i + 1] == '\\' && b[i + 2] == 'r' && b[i + 3] == 't' && b[i + 4] == 'f';
    }

    /// <summary>
    /// "Keep all formats": every other HGLOBAL format the copy lists (registered names, plus CF_SYLK / CF_DIF / CF_RIFF /
    /// CF_WAVE / CF_PENDATA), byte for byte, within the per-format, total and count caps. Formats ClipFox already reads,
    /// ignore / privacy markers, the user's exclusions and the hard exclusion list (<see cref="WinFormats"/>) are skipped.
    /// A format over its cap is skipped on its own; it never makes the whole clip oversize.
    /// </summary>
    private static void ReadCustomFormats(IClipboardSource src, ClipboardSnapshot snap, ClipboardReadOptions o, long cap)
    {
        var handled = WinFormats.HandledIds(src);
        long perFormat = Math.Min(cap, WinFormats.MaxCustomFormatBytes);
        long total = 0;
        foreach (var f in snap.FormatOrder)
        {
            if (handled.Contains(f)) continue;
            var name = WinFormats.StandardName(f) ?? (f >= 0xC000 ? src.FormatName(f) : null);
            if (name is null) continue;                      // not HGLOBAL (GDI / private / display ranges) or unnamed
            if (WinFormats.Exclusion(name, o.ExcludedFormats) is { } why) { o.Note?.Invoke($"{name}: not kept ({why})"); continue; }
            if (WinFormats.TypeFor(name) is null) { o.Note?.Invoke($"{name}: name too long to keep"); continue; }
            if (snap.CustomFormats.Count >= WinFormats.MaxCustomFormats) { o.Note?.Invoke($"custom formats: more than {WinFormats.MaxCustomFormats}; the rest are not kept"); break; }
            long room = Math.Min(perFormat, WinFormats.MaxCustomTotalBytes - total);
            if (room <= 0) { o.Note?.Invoke("custom formats: total limit reached; the rest are not kept"); break; }
            var b = src.ReadBytes(f, room, false, out bool big);
            if (big) { o.Note?.Invoke($"{name}: larger than the custom format limit; not kept"); continue; }
            if (b is null || b.Length == 0) continue;
            snap.CustomFormats.Add((name, f, b));
            total += b.Length;
            snap.TotalBytes += b.Length;
        }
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

    internal static uint? ReadDword(IClipboardSource src, uint format)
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
