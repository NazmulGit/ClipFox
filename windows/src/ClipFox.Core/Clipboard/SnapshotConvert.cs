// Snapshot → stored clip formats + description. Moved from the app's ClipboardMonitor.Convert so the decisions are
// covered by Core tests; image decoding (WIC / GDI+) stays in the app and is passed in as a delegate.
using System.Text;

namespace ClipFox.Core;

/// <summary>Result of decoding the image candidates of one copy (the app's decoder chain).</summary>
public sealed record ImageDecodeResult(ClipFormat? Format, (int W, int H)? Size, string? Decoder, bool IsRaw, IReadOnlyList<string> Failures);

public sealed class ConvertedClip
{
    public List<ClipFormat> Formats = new();
    public string Description = "";
    public string? Text;
    public string? ImageDecoder;
    public bool ImageIsRaw;
    public IReadOnlyList<string> ImageFailures = [];
}

public static class SnapshotConvert
{
    /// <summary>A raw EMF is kept next to its PNG rendering only up to this size (it is pasted back by Original).</summary>
    public const int MaxKeptEmfBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Snapshot → formats in the order 2.0.2 stored them (text, RTF, HTML, image, files), then the additive Windows-only
    /// types (HTML context, EMF, cut flag, virtual-file cache marker, custom formats). Clips without the new data get
    /// exactly the formats (and so the CRC) 2.0.2 produced.
    /// </summary>
    public static ConvertedClip Convert(ClipboardSnapshot snap, int descChars,
        Func<IReadOnlyList<ImageCandidate>, ImageDecodeResult>? decodeImages, Action<string>? note = null)
    {
        var b = new ConvertedClip();
        (int W, int H)? imageSize = null;
        bool htmlStored = false;

        if (!string.IsNullOrEmpty(snap.Text))
        {
            b.Text = snap.Text;
            b.Formats.Add(new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(snap.Text)));
        }
        if (snap.Rtf is { Length: > 0 }) b.Formats.Add(new ClipFormat(ClipTypes.Rtf, snap.Rtf));
        if (snap.HtmlCf is { Length: > 0 })
        {
            // Byte offsets in the CF_HTML header refer to the UTF-8 bytes, so extract from the raw buffer.
            var fragment = CfHtml.ExtractFragment(snap.HtmlCf);
            if (!string.IsNullOrEmpty(fragment))
            {
                b.Formats.Add(new ClipFormat(ClipTypes.Html, Encoding.UTF8.GetBytes(fragment)));
                htmlStored = true;
                if (b.Text is null)
                {
                    // HTML-only content (some browsers/apps): derive text locally (no network, bounded converter).
                    try
                    {
                        var md = HtmlToMarkdown.PlainText(fragment);
                        if (!string.IsNullOrWhiteSpace(md))
                        {
                            b.Text = md;
                            b.Formats.Insert(0, new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(md)));
                        }
                    }
                    catch { }
                }
            }
        }
        if (snap.Images.Count > 0 && decodeImages is not null)
        {
            // Decoder chain: PNG → CF_DIBV5 → CF_DIB (managed, GDI+, WIC) → JPEG → CF_BITMAP; raw bytes as a last resort.
            var image = decodeImages(snap.Images);
            b.ImageFailures = image.Failures;
            foreach (var f in image.Failures) note?.Invoke(f);
            if (image.Format is not null)
            {
                b.Formats.Add(image.Format);
                imageSize = image.Size;
                b.ImageDecoder = image.Decoder;
                b.ImageIsRaw = image.IsRaw;
                note?.Invoke($"image: {image.Decoder}{(image.Size is { } sz ? $", {sz.W}×{sz.H}" : "")}");
            }
        }

        bool filesStored = false;
        if (snap.Files is { Count: > 0 })
        {
            var urls = FileUrls.Join(snap.Files);
            int converted = urls.Length == 0 ? 0 : urls.Count(c => c == '\n') + 1;
            if (converted < snap.Files.Count) note?.Invoke($"files: {snap.Files.Count - converted} of {snap.Files.Count} paths are not absolute and were left out");
            if (urls.Length > 0) { b.Formats.Add(new ClipFormat(ClipTypes.FileUrl, Encoding.UTF8.GetBytes(urls))); filesStored = true; }
        }

        b.Formats.AddRange(Extras(snap, htmlStored, filesStored, note));

        b.Description = Describe(b.Text, snap.Files, imageSize, descChars);
        if (b.Description.Length == 0 && b.Formats.Any(f => f.Type is ClipTypes.Png or ClipTypes.Jpeg or ClipTypes.RawDib or ClipTypes.Gif or ClipTypes.Tiff)) b.Description = "Image";
        if (b.Description.Length == 0 && b.Formats.Count > 0) b.Description = ClipTypes.DisplayName(b.Formats[0].Type);
        return b;
    }

    /// <summary>The additive Windows-only formats of a snapshot (all local-only: never synced or exported).</summary>
    public static List<ClipFormat> Extras(ClipboardSnapshot snap, bool htmlStored, bool filesStored, Action<string>? note = null)
    {
        var list = new List<ClipFormat>();
        if (htmlStored && CfHtml.ReadContext(snap.HtmlCf) is { } ctx)
            list.Add(new ClipFormat(ClipTypes.HtmlContext, ctx.Serialize()));
        if (snap.EnhMetafile is { Length: > 0 } emf)
        {
            if (emf.Length <= MaxKeptEmfBytes) list.Add(new ClipFormat(ClipTypes.Emf, emf));
            else note?.Invoke($"CF_ENHMETAFILE: {emf.Length} bytes; only the PNG rendering is kept");
        }
        // Cut (move) of a file list. A plain copy is the default and is not stored, so ordinary file clips keep the
        // exact bytes (and duplicate detection) of 2.0.2.
        if (filesStored && snap.DropEffect is { } effect && IsMove(effect))
            list.Add(new ClipFormat(ClipTypes.DropEffect, BitConverter.GetBytes(effect)));
        if (filesStored && snap.VirtualFileFolder is { Length: > 0 } folder)
            list.Add(new ClipFormat(ClipTypes.VirtualFileCachePrefix + folder, Encoding.UTF8.GetBytes(folder)));
        foreach (var (name, _, data) in snap.CustomFormats)
            if (WinFormats.TypeFor(name) is { } type) list.Add(new ClipFormat(type, data));
        return list;
    }

    /// <summary>DROPEFFECT_MOVE without DROPEFFECT_COPY: the files were cut.</summary>
    public static bool IsMove(uint effect) => (effect & 2) != 0 && (effect & 1) == 0;

    /// <summary>
    /// Applies the user's maximum clip size: drops the optional extras largest-first (Windows-only types first, then RTF /
    /// HTML), and returns false when the clip is still too large.
    /// </summary>
    public static bool FitToMaxSize(List<ClipFormat> formats, long maxBytes)
    {
        if (maxBytes <= 0) return true;
        long total = formats.Sum(f => (long)f.Data.Length);
        if (total <= maxBytes) return true;
        // The virtual-file cache marker is never dropped: without it the sweep would delete the files the clip points to.
        var droppable = formats.Where(f => ClipTypes.IsLocalOnly(f.Type) && !f.Type.StartsWith(ClipTypes.VirtualFileCachePrefix, StringComparison.Ordinal))
            .OrderByDescending(f => f.Data.Length)
            .Concat(formats.Where(f => f.Type is ClipTypes.Rtf or ClipTypes.Html).OrderByDescending(f => f.Data.Length)).ToList();
        foreach (var extra in droppable)
        {
            if (formats.Count == 1) break;
            formats.Remove(extra);
            total -= extra.Data.Length;
            if (total <= maxBytes) return true;
        }
        return total <= maxBytes;
    }

    /// <summary>Same rule as the Mac app: files → "Copied File(s) - a, b"; text → first N chars (leading whitespace dropped); image → "Image (W × H)".</summary>
    public static string Describe(string? text, IReadOnlyList<string>? files, (int W, int H)? imageSize, int maxChars)
    {
        maxChars = Math.Max(maxChars, 20);
        if (files is { Count: > 0 })
        {
            var names = files.Select(f => Path.GetFileName(f.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : f);
            var d = "Copied File(s) - " + string.Join(", ", names);
            return d.Length > maxChars ? d[..maxChars] : d;
        }
        if (!string.IsNullOrEmpty(text))
        {
            var t = text.TrimStart();
            if (t.Length > 0) return t.Length > maxChars ? t[..maxChars] : t;
        }
        if (imageSize is { } sz) return $"Image ({sz.W} × {sz.H})";
        return "";
    }
}
