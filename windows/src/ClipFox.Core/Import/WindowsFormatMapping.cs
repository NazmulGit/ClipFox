// Stored Windows clipboard format NAME + bytes (as another clipboard manager keeps them) -> ClipFox format types.
// Names: standard formats by their CF_* names, others by their registered name
// (https://learn.microsoft.com/windows/win32/dataxchg/standard-clipboard-formats). See docs/kb/rich-formats.md (D02).
using System.Buffers.Binary;
using System.Text;

namespace ClipFox.Core;

internal enum SourceFormatKind { Skip, UnicodeText, AnsiText, Rtf, Html, PngLegacy, PngMime, DibV5, Dib, Jpeg, Gif, Tiff, HDrop, Custom }

/// Converted formats of one clip, plus what the description needs.
internal sealed class ConvertedFormats
{
    public readonly List<ClipFormat> Formats = new();
    /// True when a format came from a mapping row added in 2.1.0 (image / file list / custom formats): such clips are
    /// also de-duplicated inside groups.
    public bool UsesNewMapping;
    public List<string>? Files;
    public (int W, int H)? ImageSize;
    public bool HasImage;
}

internal static class WindowsFormatMapping
{
    /// Longest format name accepted (longer = malformed).
    internal const int MaxNameChars = 256;
    /// Largest CF_HDROP blob converted (bounds the URL strings built from it; more = blob-too-large).
    internal const long MaxFileListBytes = 8L * 1024 * 1024;
    /// Longest path in a file list (the Win32 extended-length limit); longer = malformed-file-list.
    internal const int MaxPathChars = 32_767;

    /// What a stored format name is, and the reason it is skipped (null when it may be used).
    internal static (SourceFormatKind Kind, string? Reason) Classify(string? name, ImportOptions o)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameChars) return (SourceFormatKind.Skip, ImportSkipReasons.Malformed);
        switch (name)
        {
            case "CF_UNICODETEXT": return (SourceFormatKind.UnicodeText, null);
            case "CF_TEXT": return (SourceFormatKind.AnsiText, null);
            case "Rich Text Format": return (SourceFormatKind.Rtf, null);
            case "HTML Format": return (SourceFormatKind.Html, null);
            case "PNG": return (SourceFormatKind.PngLegacy, null);
            case "image/png": return (SourceFormatKind.PngMime, null);
            case "CF_DIBV5": return (SourceFormatKind.DibV5, null);
            case "CF_DIB": return (SourceFormatKind.Dib, null);
            case "JFIF" or "image/jpeg": return (SourceFormatKind.Jpeg, null);
            case "GIF" or "image/gif": return (SourceFormatKind.Gif, null);
            case "CF_TIFF" or "TIFF" or "image/tiff": return (SourceFormatKind.Tiff, null);
            case "CF_HDROP": return (SourceFormatKind.HDrop, null);
            // Metafiles (F15): what another manager stored for these handle-based formats is unverified, and rendering
            // needs GDI (App side). Always skipped and counted, also with custom formats on; never kept as raw bytes.
            case "CF_ENHMETAFILE" or "CF_METAFILEPICT" or "CF_DSPENHMETAFILE" or "CF_DSPMETAFILEPICT":
                return (SourceFormatKind.Skip, ImportSkipReasons.UnsupportedFormat);
        }
        if (name.StartsWith("CF_", StringComparison.Ordinal) && WinFormats.StandardId(name) is null)
            return (SourceFormatKind.Skip, ImportSkipReasons.UnsupportedFormat);
        // Registered names and the standard HGLOBAL formats (CF_SYLK, CF_DIF, CF_PENDATA, CF_RIFF, CF_WAVE): the live
        // "Keep all formats" rules (WinFormats), opt-in.
        if (WinFormats.Exclusion(name, o.ExcludedFormats) is not null) return (SourceFormatKind.Skip, ImportSkipReasons.ExcludedFormat);
        if (!o.KeepCustomFormats) return (SourceFormatKind.Skip, ImportSkipReasons.CustomFormatDisabled);
        if (WinFormats.TypeFor(name) is null) return (SourceFormatKind.Skip, ImportSkipReasons.Malformed);
        return (SourceFormatKind.Custom, null);
    }

    /// Converts the formats of one clip (Type = stored format name). `skip` receives one reason per format left out.
    internal static ConvertedFormats Convert(IReadOnlyList<ClipFormat> formats, ImportOptions o, Action<string> skip, CancellationToken ct = default)
    {
        string? text = null, ansi = null;
        byte[]? rtf = null, html = null, png = null, drop = null;
        var images = new SortedDictionary<SourceFormatKind, byte[]>();   // first of each image kind, in decoder-chain order
        var custom = new List<ClipFormat>();
        long customBytes = 0;
        foreach (var f in formats)
        {
            var (kind, reason) = Classify(f.Type, o);
            if (reason is not null) { skip(reason); continue; }
            switch (kind)
            {
                case SourceFormatKind.UnicodeText: if (text is null) text = HistoryImport.DecodeUtf16Le(f.Data); else skip(ImportSkipReasons.Redundant); break;
                case SourceFormatKind.AnsiText: if (ansi is null) ansi = HistoryImport.DecodeWindows1252(f.Data); else skip(ImportSkipReasons.Redundant); break;
                case SourceFormatKind.Rtf: if (rtf is null) rtf = HistoryImport.StripTrailingNuls(f.Data); else skip(ImportSkipReasons.Redundant); break;
                case SourceFormatKind.Html:
                    if (html is null) html = CfHtml.ExtractFragment(f.Data) is { } frag ? Encoding.UTF8.GetBytes(frag) : null;
                    else skip(ImportSkipReasons.Redundant);
                    break;
                case SourceFormatKind.PngLegacy: if (png is null) png = f.Data; else skip(ImportSkipReasons.Redundant); break;
                case SourceFormatKind.HDrop: if (drop is null) drop = f.Data; else skip(ImportSkipReasons.Redundant); break;
                case SourceFormatKind.Custom:
                    // Same caps as capture: per format, per clip count, per clip total; LOCAL-ONLY type (ClipTypes.IsLocalOnly).
                    if (f.Data.Length == 0) skip(ImportSkipReasons.Malformed);
                    else if (f.Data.Length > WinFormats.MaxCustomFormatBytes) skip(ImportSkipReasons.BlobTooLarge);
                    else if (custom.Count >= WinFormats.MaxCustomFormats || customBytes + f.Data.Length > WinFormats.MaxCustomTotalBytes) skip(ImportSkipReasons.CustomCap);
                    else
                    {
                        custom.Add(new ClipFormat(WinFormats.TypeFor(f.Type)!, f.Data));
                        customBytes += f.Data.Length;
                    }
                    break;
                default: if (!images.TryAdd(kind, f.Data)) skip(ImportSkipReasons.Redundant); break;
            }
        }
        var r = new ConvertedFormats();
        if ((text ?? ansi) is { } t) r.Formats.Add(new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(t)));
        if (text is not null && ansi is not null) skip(ImportSkipReasons.Redundant);
        if (rtf is { Length: > 0 }) r.Formats.Add(new ClipFormat(ClipTypes.Rtf, rtf));
        if (html is { Length: > 0 }) r.Formats.Add(new ClipFormat(ClipTypes.Html, html));
        if (png is { Length: > 0 })
        {
            r.Formats.Add(new ClipFormat(ClipTypes.Png, png));
            r.HasImage = true;
            Repeat(skip, ImportSkipReasons.Redundant, images.Count);   // "PNG" is used as stored, as before 2.1.0
        }
        else
        {
            // Decoder chain like capture: PNG, DIBV5, DIB, JPEG, GIF, TIFF. The first that converts wins.
            var tried = 0;
            foreach (var (kind, data) in images)
            {
                ct.ThrowIfCancellationRequested();
                tried++;
                var (image, size, reason) = ConvertImage(kind, data, o);
                if (image is null) { skip(reason!); continue; }
                r.Formats.Add(image);
                r.HasImage = r.UsesNewMapping = true;
                r.ImageSize = size;
                Repeat(skip, ImportSkipReasons.Redundant, images.Count - tried);
                break;
            }
        }
        if (drop is not null)
        {
            ct.ThrowIfCancellationRequested();
            if (drop.Length > MaxFileListBytes) skip(ImportSkipReasons.BlobTooLarge);
            else if (ConvertFileList(drop) is { } files)
            {
                r.Formats.Add(new ClipFormat(ClipTypes.FileUrl, Encoding.UTF8.GetBytes(files.Urls)));
                r.Files = files.Paths;
                r.UsesNewMapping = true;
            }
            else skip(ImportSkipReasons.MalformedFileList);
        }
        if (custom.Count > 0)
        {
            r.Formats.AddRange(custom);
            r.UsesNewMapping = true;
        }
        return r;
    }

    /// CF_HDROP bytes (DROPFILES + double-NUL-terminated paths; an ANSI list is read as Windows-1252, the source PC's code
    /// page being unknown) -> newline-joined file:// URLs. PATH STRINGS ONLY: the listed files are never opened, stat'ed or
    /// probed. Null when the header is invalid, the list is empty, reaches DropFiles.MaxEntries (it may have been cut),
    /// contains a control character or a path longer than MaxPathChars, or has no absolute path. Callers bound the blob by
    /// MaxFileListBytes first.
    internal static (string Urls, List<string> Paths)? ConvertFileList(byte[] data)
    {
        var list = DropFiles.Parse(data);
        if (list is null || list.Count == 0 || list.Count >= DropFiles.MaxEntries) return null;
        foreach (var path in list)
        {
            if (path.Length > MaxPathChars) return null;
            foreach (var c in path)
                if (c < 0x20 || c == 0x7F) return null;
        }
        var urls = FileUrls.Join(list);
        return urls.Length == 0 ? null : (urls, list);
    }

    private static void Repeat(Action<string> s, string reason, int count)
    {
        for (var i = 0; i < count; i++) s(reason);
    }

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// One stored image format -> a ClipFox image format, or the reason it can't be used.
    internal static (ClipFormat? Format, (int W, int H)? Size, string? Reason) ConvertImage(SourceFormatKind kind, byte[] data, ImportOptions o)
    {
        switch (kind)
        {
            case SourceFormatKind.PngMime:
                return CheckPng(data, o);
            case SourceFormatKind.Jpeg:
                return IsJpeg(data) ? (new ClipFormat(ClipTypes.Jpeg, data), null, null) : (null, null, ImportSkipReasons.UndecodableImage);
            case SourceFormatKind.Gif:
                return data.AsSpan().StartsWith("GIF87a"u8) || data.AsSpan().StartsWith("GIF89a"u8)
                    ? (new ClipFormat(ClipTypes.Gif, data), null, null) : (null, null, ImportSkipReasons.UndecodableImage);
            case SourceFormatKind.Tiff:
                return data.AsSpan().StartsWith("II*\0"u8) || data.AsSpan().StartsWith("MM\0*"u8)
                    ? (new ClipFormat(ClipTypes.Tiff, data), null, null) : (null, null, ImportSkipReasons.UndecodableImage);
            case SourceFormatKind.DibV5 or SourceFormatKind.Dib:
                return ConvertDib(data, o);
            default:
                return (null, null, ImportSkipReasons.UnsupportedFormat);
        }
    }

    private static bool IsJpeg(ReadOnlySpan<byte> b) => b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    /// Packed DIB (BITMAPINFOHEADER / V4 / V5, https://learn.microsoft.com/windows/win32/api/wingdi/ns-wingdi-bitmapinfoheader)
    /// -> PNG. The size the header claims is checked before DibCodec allocates anything (decompression-bomb guard); DibCodec
    /// then validates the full layout against the bytes that are really there.
    internal static (ClipFormat? Format, (int W, int H)? Size, string? Reason) ConvertDib(byte[] dib, ImportOptions o)
    {
        const string Undecodable = ImportSkipReasons.UndecodableImage;
        if (dib.Length < 16) return (null, null, Undecodable);
        uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (biSize is >= 40 and <= 1024 && dib.Length >= 20)
        {
            int w = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4));
            int h = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8));
            if (h == int.MinValue) return (null, null, Undecodable);
            h = Math.Abs(h);
            if (w > 0 && h > 0 && (w > DibCodec.MaxDimension || h > DibCodec.MaxDimension || (long)w * h > o.EffectiveImagePixels))
                return (null, null, ImportSkipReasons.ImageTooLarge);
            uint compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
            if (compression == DibCodec.BI_JPEG && biSize < dib.Length)
            {
                // JPEG-in-DIB: the JPEG stream follows the header; kept as JPEG (not decoded).
                var jpeg = dib.AsSpan((int)biSize);
                return IsJpeg(jpeg) && w > 0 && h > 0 ? (new ClipFormat(ClipTypes.Jpeg, jpeg.ToArray()), (w, h), null) : (null, null, Undecodable);
            }
        }
        else if (biSize != 12) return (null, null, Undecodable);
        if (DibCodec.Probe(dib) is not { } info) return (null, null, Undecodable);
        if (info.Width > DibCodec.MaxDimension || info.Height > DibCodec.MaxDimension || (long)info.Width * info.Height > o.EffectiveImagePixels)
            return (null, null, ImportSkipReasons.ImageTooLarge);
        if (DibCodec.ToPng(dib) is not { Length: > 0 } png) return (null, null, Undecodable);
        var checkedPng = CheckPng(png, o);   // BI_PNG: the embedded stream's own size counts too
        return checkedPng.Format is null ? checkedPng : (checkedPng.Format, (info.Width, info.Height), null);
    }

    /// A PNG stream kept as stored: signature, IHDR first, and the size IHDR claims within the same limits as a DIB
    /// (the stream is not decoded here; a viewer would decode it later).
    internal static (ClipFormat? Format, (int W, int H)? Size, string? Reason) CheckPng(byte[] data, ImportOptions o)
    {
        var b = data.AsSpan();
        if (b.Length < 24 || !b.StartsWith(PngSignature) || !b.Slice(12, 4).SequenceEqual("IHDR"u8))
            return (null, null, ImportSkipReasons.UndecodableImage);
        int w = BinaryPrimitives.ReadInt32BigEndian(b[16..]), h = BinaryPrimitives.ReadInt32BigEndian(b[20..]);
        if (w <= 0 || h <= 0) return (null, null, ImportSkipReasons.UndecodableImage);
        if (w > DibCodec.MaxDimension || h > DibCodec.MaxDimension || (long)w * h > o.EffectiveImagePixels)
            return (null, null, ImportSkipReasons.ImageTooLarge);
        return (new ClipFormat(ClipTypes.Png, data), (w, h), null);
    }
}
