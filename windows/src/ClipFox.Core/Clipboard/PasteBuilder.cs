// Stored clips → what goes on the clipboard. Moved from the app's PasteService so Original paste (custom formats,
// CF_HTML context, cut flag, EMF), multi-paste merging and image stitching are covered by Core tests.
using System.Text;

namespace ClipFox.Core;

/// <summary>RTF / HTML conversions the paste builder needs (the app uses WPF's RichTextBox; tests use <see cref="BasicRichText"/>).</summary>
public interface IRichTextOps
{
    string? RtfToPlainText(byte[] rtf);
    byte[] PlainTextToRtf(string text);
    string PlainTextToHtml(string text);
    string? RtfToMarkdown(byte[] rtf);
}

/// <summary>Dependency-free conversions (Core): a small RTF text extractor and escapers.</summary>
public sealed class BasicRichText : IRichTextOps
{
    public static readonly BasicRichText Instance = new();
    public string? RtfToPlainText(byte[] rtf) => RtfText.ToPlain(rtf);
    public byte[] PlainTextToRtf(string text) => Encoding.ASCII.GetBytes(RtfText.FromPlain(text));
    public string PlainTextToHtml(string text) => HtmlText.FromPlain(text);
    public string? RtfToMarkdown(byte[] rtf) => RtfText.ToPlain(rtf);
}

/// <summary>Content to put on the clipboard (the app's ClipboardPayload derives from this).</summary>
public class PastePayload
{
    public string? Text;
    public byte[]? Rtf;
    public string? HtmlFragment;
    /// <summary>SourceURL + surrounding HTML captured with the fragment (Original paste of one clip).</summary>
    public CfHtmlContext? HtmlContext;
    public byte[]? Image;           // PNG (or any decodable image; converted)
    /// <summary>Raw CF_DIB bytes of an image no decoder could read (ClipTypes.RawDib); written back unchanged.</summary>
    public byte[]? RawDib;
    /// <summary>Raw EMF (ClipTypes.Emf), written back as CF_ENHMETAFILE (Original only).</summary>
    public byte[]? Emf;
    public IReadOnlyList<string>? Files;
    /// <summary>"Preferred DropEffect" written with <see cref="Files"/> (null = DROPEFFECT_COPY).</summary>
    public uint? DropEffect;
    /// <summary>Custom formats (ClipTypes.WinFormatPrefix types), written back under their registered names (Original only).</summary>
    public IReadOnlyList<ClipFormat>? CustomFormats;
    /// <summary>Locked notes: also tell other clipboard managers / Windows history not to record this.</summary>
    public bool Concealed;
    public bool IsEmpty => Text is null && Rtf is null && HtmlFragment is null && Image is null && RawDib is null && Emf is null
                           && (Files is null || Files.Count == 0) && (CustomFormats is null || CustomFormats.Count == 0);
}

/// <summary>One stored clip, loaded for pasting.</summary>
public sealed class PasteClip
{
    public string? Text, Html;
    public byte[]? Rtf, Image, RawDib, Emf;
    public List<string>? Files;
    public CfHtmlContext? HtmlContext;
    public uint? DropEffect;
    public List<ClipFormat> Custom { get; } = new();
    public bool Locked;

    public static PasteClip Load(IEnumerable<ClipFormat> formats, bool locked = false)
    {
        var d = new PasteClip { Locked = locked };
        foreach (var f in formats)
        {
            switch (f.Type)
            {
                case ClipTypes.PlainText: d.Text ??= Encoding.UTF8.GetString(f.Data); break;
                case ClipTypes.Utf16PlainText: d.Text ??= Encoding.Unicode.GetString(f.Data); break;
                case ClipTypes.Rtf: d.Rtf ??= f.Data; break;
                case ClipTypes.Html: d.Html ??= Encoding.UTF8.GetString(f.Data); break;
                case ClipTypes.Png: d.Image = f.Data; break;                 // PNG wins over other image types
                case ClipTypes.Jpeg or ClipTypes.Gif or ClipTypes.Tiff: d.Image ??= f.Data; break;
                case ClipTypes.RawDib: d.RawDib ??= f.Data; break;          // undecodable image: CF_DIB back as is
                case ClipTypes.FileUrl: d.Files ??= FileUrls.Split(Encoding.UTF8.GetString(f.Data)); break;
                case ClipTypes.HtmlContext: d.HtmlContext ??= CfHtmlContext.Deserialize(f.Data); break;
                case ClipTypes.DropEffect: if (f.Data.Length >= 4) d.DropEffect ??= BitConverter.ToUInt32(f.Data, 0); break;
                case ClipTypes.Emf: d.Emf ??= f.Data; break;
                default:
                    if (f.Type.StartsWith(ClipTypes.WinFormatPrefix, StringComparison.Ordinal)) d.Custom.Add(f);
                    break;
            }
        }
        return d;
    }

    public bool IsImageOnly => (Image is not null || RawDib is not null) && Text is null && Html is null && Rtf is null && Files is null;
}

public sealed class PasteBuildOptions
{
    public string Separator = "[LF]";
    public bool Reverse = true;
    public IRichTextOps Rich = BasicRichText.Instance;
}

public static class PasteBuilder
{
    public static string? PlainOf(PasteClip d, IRichTextOps rich)
    {
        if (d.Text is not null) return d.Text;
        if (d.Rtf is not null && rich.RtfToPlainText(d.Rtf) is { } r) return r;
        if (d.Html is not null) { try { return HtmlToMarkdown.PlainText(d.Html); } catch { } }
        if (d.Files is { Count: > 0 }) return string.Join(Environment.NewLine, d.Files);
        return null;
    }

    private static string? Converted(PasteClip d, PasteFormat f, IRichTextOps rich) => f switch
    {
        PasteFormat.Markdown => d.Html is not null ? SafeMarkdown(d.Html) : d.Rtf is not null ? rich.RtfToMarkdown(d.Rtf) ?? PlainOf(d, rich) : PlainOf(d, rich),
        PasteFormat.HtmlSource => d.Html ?? (PlainOf(d, rich) is { } t ? rich.PlainTextToHtml(t) : null),
        _ => PlainOf(d, rich),
    };

    private static string? SafeMarkdown(string html)
    {
        try { return HtmlToMarkdown.Convert(html); } catch { return null; }
    }

    /// <summary>Builds the clipboard payload for one or more clips in the requested format.</summary>
    public static PastePayload? Build(IReadOnlyList<PasteClip> clips, PasteFormat format, TextTransform? transform, PasteBuildOptions o)
    {
        if (clips.Count == 0) return null;
        bool concealed = clips.Any(c => c.Locked);
        var rich = o.Rich;

        if (transform is { } t)
        {
            var parts = clips.Select(c => PlainOf(c, rich)).Where(x => x is not null).Select(x => TextTransforms.Apply(t, x!)).ToList();
            if (parts.Count == 0) return null;
            var text = parts.Count == 1 ? parts[0] : MultiPaste.Join(parts, o.Separator, o.Reverse);
            return new PastePayload { Text = text, Concealed = concealed };
        }

        if (clips.Count == 1)
        {
            var d = clips[0];
            switch (format)
            {
                case PasteFormat.Original:
                    return new PastePayload
                    {
                        Text = d.Text ?? (d.Image is null && d.RawDib is null && d.Files is null ? PlainOf(d, rich) : null),
                        Rtf = d.Rtf, HtmlFragment = d.Html, HtmlContext = d.Html is null ? null : d.HtmlContext,
                        Image = d.Image, RawDib = d.Image is null ? d.RawDib : null, Emf = d.Emf,
                        Files = d.Files, DropEffect = d.Files is null ? null : d.DropEffect,
                        CustomFormats = d.Custom.Count > 0 ? d.Custom.ToList() : null, Concealed = concealed,
                    };
                case PasteFormat.PlainText:
                    return new PastePayload { Text = PlainOf(d, rich), Concealed = concealed };
                case PasteFormat.RichText:
                {
                    var plain = PlainOf(d, rich);
                    var rtf = d.Rtf ?? (plain is not null ? rich.PlainTextToRtf(plain) : null);
                    return new PastePayload { Text = plain, Rtf = rtf, Concealed = concealed };
                }
                default:
                    return new PastePayload { Text = Converted(d, format, rich), Concealed = concealed };
            }
        }

        // Multi-paste: file-only selections merge their files; everything else joins text.
        if (format == PasteFormat.Original && clips.All(c => c.Files is { Count: > 0 } && c.Text is null))
        {
            var files = clips.SelectMany(c => c.Files!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // Cut only when every selected clip was cut; otherwise a copy (never move files the user only copied).
            uint? effect = clips.All(c => c.DropEffect is { } e && SnapshotConvert.IsMove(e)) ? clips[0].DropEffect : null;
            return new PastePayload { Files = files, DropEffect = effect, Concealed = concealed };
        }
        var texts = clips.Select(c => Converted(c, format, rich)).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList();
        if (texts.Count == 0) return null;
        var joined = MultiPaste.Join(texts, o.Separator, o.Reverse);
        if (format == PasteFormat.RichText)
            return new PastePayload { Text = joined, Rtf = rich.PlainTextToRtf(joined), Concealed = concealed };
        var payload = new PastePayload { Text = joined, Concealed = concealed };
        if (format == PasteFormat.Original) MergeRich(clips, o, payload);
        return payload;
    }

    /// <summary>
    /// Original multi-paste of clips that carry HTML or RTF: one CF_HTML fragment and one RTF document (plain-text clips
    /// are converted), in the same order and with the same separator as the joined plain text.
    /// </summary>
    private static void MergeRich(IReadOnlyList<PasteClip> clips, PasteBuildOptions o, PastePayload payload)
    {
        // Same items and order as the joined text (clips without text are left out there too).
        var items = clips.Select(c => (Clip: c, Text: PlainOf(c, o.Rich))).Where(x => !string.IsNullOrEmpty(x.Text)).ToList();
        if (!items.Any(x => x.Clip.Html is not null || x.Clip.Rtf is not null)) return;
        if (o.Reverse) items.Reverse();
        var sep = MultiPaste.Expand(o.Separator);
        if (items.Any(x => x.Clip.Html is not null))
            payload.HtmlFragment = RichMerge.Html(items.Select(x => x.Clip.Html ?? o.Rich.PlainTextToHtml(x.Text!)).ToList(), sep);
        if (items.Any(x => x.Clip.Rtf is not null))
            payload.Rtf = RichMerge.Rtf(items.Select(x => (x.Clip.Rtf, x.Text!)).ToList(), sep);
    }

    /// <summary>"Stitch images": the selected image clips side by side or top to bottom, as one PNG (see <see cref="ImageStitch"/>).</summary>
    public static (PastePayload? Payload, StitchResult Result) BuildStitched(IReadOnlyList<PasteClip> clips, StitchDirection dir,
        Func<byte[], DibCodec.Image?> decode)
    {
        var r = ImageStitch.Stitch(clips, dir, decode);
        return (r.Png is null ? null : new PastePayload { Image = r.Png, Concealed = clips.Any(c => c.Locked) }, r);
    }
}

public enum ClipboardWriteKind { HGlobal, EnhMetafile }

/// <summary>One clipboard format to set: id, bytes (HGLOBAL contents, or EMF bits for <see cref="ClipboardWriteKind.EnhMetafile"/>).</summary>
public readonly record struct ClipboardWriteItem(uint Format, byte[] Data, ClipboardWriteKind Kind, string Name);

/// <summary>
/// Payload → the exact list of clipboard formats to set, in order, ClipFoxInternal marker included. Pure logic: the app
/// executes the list (GlobalAlloc / SetClipboardData / SetEnhMetaFileBits).
/// </summary>
public static class ClipboardWritePlan
{
    public const uint DropEffectCopy = 1;

    /// <param name="register">RegisterClipboardFormat.</param>
    /// <param name="imageSet">Image → (PNG, CF_DIBV5, CF_DIB) bytes (the app converts with WIC).</param>
    public static List<ClipboardWriteItem> Build(PastePayload p, Func<string, uint> register, Func<byte[], (byte[]? Png, byte[]? DibV5, byte[]? Dib)>? imageSet)
    {
        var items = new List<ClipboardWriteItem>();
        void Add(uint id, byte[] data, string name, ClipboardWriteKind kind = ClipboardWriteKind.HGlobal) => items.Add(new(id, data, kind, name));

        if (p.Text is not null) Add(ClipboardFormatIds.CF_UNICODETEXT, Utf16Z(p.Text), "CF_UNICODETEXT");
        if (p.Rtf is { Length: > 0 }) Add(register(ClipboardFormatIds.Rtf), WithNul(p.Rtf), ClipboardFormatIds.Rtf);
        if (p.HtmlFragment is not null) Add(register(ClipboardFormatIds.Html), WithNul(CfHtml.WrapBytes(p.HtmlFragment, p.HtmlContext)), ClipboardFormatIds.Html);
        if (p.Image is { Length: > 0 } && imageSet is not null)
        {
            var (png, v5, dib) = imageSet(p.Image);
            if (png is not null) Add(register(ClipboardFormatIds.Png), png, ClipboardFormatIds.Png);
            if (v5 is not null) Add(ClipboardFormatIds.CF_DIBV5, v5, "CF_DIBV5");
            if (dib is not null) Add(ClipboardFormatIds.CF_DIB, dib, "CF_DIB");
        }
        else if (p.RawDib is { Length: > 0 })
        {
            // An image no decoder could read at capture time: give it back exactly as the source app provided it.
            Add(ClipboardFormatIds.CF_DIB, p.RawDib, "CF_DIB");
        }
        if (p.Emf is { Length: > 0 } emf && Emf.Probe(emf) is not null) Add(ClipboardFormatIds.CF_ENHMETAFILE, emf, "CF_ENHMETAFILE", ClipboardWriteKind.EnhMetafile);
        if (p.Files is { Count: > 0 })
        {
            Add(ClipboardFormatIds.CF_HDROP, DropFiles.Build(p.Files), "CF_HDROP");
            Add(register(ClipboardFormatIds.PreferredDropEffect), BitConverter.GetBytes(p.DropEffect ?? DropEffectCopy), ClipboardFormatIds.PreferredDropEffect);
        }
        if (p.CustomFormats is { Count: > 0 })
        {
            foreach (var f in p.CustomFormats)
            {
                if (WinFormats.NameFromType(f.Type) is not { } name || f.Data.Length == 0) continue;
                if (WinFormats.Exclusion(name, null) is not null) continue;   // re-checked: never write a marker / volatile format
                uint id = WinFormats.StandardId(name) ?? register(name);
                if (id == 0 || items.Any(i => i.Format == id)) continue;
                Add(id, f.Data, name);
            }
        }
        Add(register(ClipboardFormatIds.InternalMarker), [1, 0, 0, 0], ClipboardFormatIds.InternalMarker);
        if (p.Concealed)
        {
            Add(register(ClipboardFormatIds.ExcludeFromMonitor), [1, 0, 0, 0], ClipboardFormatIds.ExcludeFromMonitor);
            Add(register(ClipboardFormatIds.CanIncludeInHistory), [0, 0, 0, 0], ClipboardFormatIds.CanIncludeInHistory);
            Add(register(ClipboardFormatIds.CanUploadToCloud), [0, 0, 0, 0], ClipboardFormatIds.CanUploadToCloud);
        }
        return items;
    }

    public static byte[] Utf16Z(string s)
    {
        var b = new byte[(s.Length + 1) * 2];
        Encoding.Unicode.GetBytes(s, 0, s.Length, b, 0);
        return b;
    }

    public static byte[] WithNul(byte[] b)
    {
        if (b.Length > 0 && b[^1] == 0) return b;
        var r = new byte[b.Length + 1];
        Buffer.BlockCopy(b, 0, r, 0, b.Length);
        return r;
    }
}
