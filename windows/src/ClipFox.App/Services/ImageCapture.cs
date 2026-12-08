using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>
/// The clipboard image decoder chain. Candidates arrive in preference order (PNG, CF_DIBV5, CF_DIB, JPEG, CF_BITMAP) and
/// each is tried with every decoder that applies: a complete PNG is stored as is; a DIB goes through the managed decoder
/// (ClipFox.Core.DibCodec), then GDI+, then WIC; JPEG through WIC, then GDI+. Images are never silently discarded: when
/// every decoder fails, the raw CF_DIB (else the raw JPEG / PNG bytes) is kept so the clip still appears as
/// "Image (W × H)" and pastes back. Runs on the reader's STA thread, after the clipboard has been closed.
/// </summary>
internal static class ImageCapture
{
    public sealed record Result(ClipFormat? Format, (int W, int H)? Size, string? Decoder, IReadOnlyList<string> Failures)
    {
        /// <summary>True when only the undecodable raw bytes could be kept.</summary>
        public bool IsRaw { get; init; }
    }

    public static Result Decode(IReadOnlyList<ImageCandidate> candidates)
    {
        var failures = new List<string>();
        foreach (var c in candidates)
        {
            switch (c.Kind)
            {
                case ImageKind.Png:
                {
                    if (ImageSniff.TrimPng(c.Data) is { } png && ImageSniff.PngSize(png) is { } size)
                        return new Result(new ClipFormat(ClipTypes.Png, png), size, c.Source, failures);
                    if (ImageConvert.EncodedToPng(c.Data, out var dec) is { } re && ImageSniff.PngSize(re) is { } rs)
                        return new Result(new ClipFormat(ClipTypes.Png, re), rs, $"{c.Source} re-encoded by {dec}", failures);
                    failures.Add($"{c.Source}: not a decodable PNG ({c.Data.Length} bytes)");
                    break;
                }
                case ImageKind.Dib:
                {
                    if (ImageConvert.DibToPng(c.Data, out var dec) is { } png && ImageSniff.PngSize(png) is { } size)
                        return new Result(new ClipFormat(ClipTypes.Png, png), size, $"{c.Source} via {dec}", failures);
                    var info = DibCodec.Probe(c.Data);
                    failures.Add($"{c.Source}: no decoder could read it ({(info is null ? $"unreadable header, {c.Data.Length} bytes" : info.Summary)})");
                    break;
                }
                case ImageKind.Jpeg:
                {
                    if (ImageConvert.EncodedToPng(c.Data, out var dec) is { } png && ImageSniff.PngSize(png) is { } size)
                        return new Result(new ClipFormat(ClipTypes.Png, png), size, $"{c.Source} → PNG via {dec}", failures);
                    failures.Add($"{c.Source}: not a decodable JPEG ({c.Data.Length} bytes)");
                    break;
                }
                case ImageKind.Encoded:
                {
                    // GIF / TIFF offered without PNG or DIB: stored as PNG (first frame), like JPEG.
                    if (ImageConvert.EncodedToPng(c.Data, out var dec) is { } png && ImageSniff.PngSize(png) is { } size)
                        return new Result(new ClipFormat(ClipTypes.Png, png), size, $"{c.Source} → PNG via {dec}", failures);
                    failures.Add($"{c.Source}: not a decodable image ({c.Data.Length} bytes)");
                    break;
                }
            }
        }

        // Every decoder failed: keep the raw bytes (never drop the copy).
        var rawDib = candidates.FirstOrDefault(c => c.Kind == ImageKind.Dib && c.Source == "CF_DIB")
                     ?? candidates.FirstOrDefault(c => c.Kind == ImageKind.Dib);
        if (rawDib is not null)
            return new Result(new ClipFormat(ClipTypes.RawDib, rawDib.Data), DibCodec.HeaderSize(rawDib.Data),
                $"raw {rawDib.Source} kept (no decoder could read it)", failures) { IsRaw = true };
        if (candidates.FirstOrDefault(c => c.Kind == ImageKind.Jpeg) is { } jpeg)
            return new Result(new ClipFormat(ClipTypes.Jpeg, jpeg.Data), null, $"raw {jpeg.Source} kept (no decoder could read it)", failures) { IsRaw = true };
        if (candidates.FirstOrDefault(c => c.Kind == ImageKind.Png) is { } rawPng)
            return new Result(new ClipFormat(ClipTypes.Png, rawPng.Data), ImageSniff.PngSize(rawPng.Data),
                $"raw {rawPng.Source} kept (no decoder could read it)", failures) { IsRaw = true };
        if (candidates.FirstOrDefault(c => c.Kind == ImageKind.Encoded && (ImageSniff.IsGif(c.Data) || ImageSniff.IsTiff(c.Data))) is { } enc)
            return new Result(new ClipFormat(ImageSniff.IsGif(enc.Data) ? ClipTypes.Gif : ClipTypes.Tiff, enc.Data), null,
                $"raw {enc.Source} kept (no decoder could read it)", failures) { IsRaw = true };
        return new Result(null, null, null, failures);
    }
}
