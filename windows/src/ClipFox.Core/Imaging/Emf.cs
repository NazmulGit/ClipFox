// Enhanced metafiles (ENHMETAHEADER: https://learn.microsoft.com/windows/win32/api/wingdi/ns-wingdi-enhmetaheader).
// Core validates the header and decides the render size; the app renders with GDI (SetEnhMetaFileBits + PlayEnhMetaFile).
namespace ClipFox.Core;

public static class Emf
{
    public const int MaxEmfBytes = 64 * 1024 * 1024;
    public const int MaxRenderDimension = 8192;
    public const long MaxRenderPixels = 16L * 1024 * 1024;
    private const int HeaderBytes = 88;           // ENHMETAHEADER up to szlMillimeters
    private const uint EmrHeader = 1, Signature = 0x464D4520; // " EMF"

    /// <summary>rclBounds (device units, inclusive), rclFrame (0.01 mm) and nBytes.</summary>
    public sealed record Header(int Left, int Top, int Right, int Bottom, int FrameLeft, int FrameTop, int FrameRight, int FrameBottom, uint Bytes);

    /// <summary>The header of a plausible EMF (EMR_HEADER record, " EMF" signature, nBytes within the data), else null.</summary>
    public static Header? Probe(byte[] emf)
    {
        if (emf is null || emf.Length < HeaderBytes) return null;
        uint I(int o) => BitConverter.ToUInt32(emf, o);
        int S(int o) => BitConverter.ToInt32(emf, o);
        if (I(0) != EmrHeader || I(4) < HeaderBytes || I(4) > emf.Length || I(40) != Signature) return null;
        uint bytes = I(48);
        if (bytes < HeaderBytes || bytes > emf.Length) return null;
        return new Header(S(8), S(12), S(16), S(20), S(24), S(28), S(32), S(36), bytes);
    }

    /// <summary>
    /// Pixel size to render at: rclBounds (inclusive device units); when empty, rclFrame at 96 dpi. Scaled down (aspect
    /// kept) to at most <see cref="MaxRenderDimension"/> per side and <see cref="MaxRenderPixels"/>. Null when unusable.
    /// </summary>
    public static (int W, int H)? RenderSize(Header h)
    {
        double w = (double)h.Right - h.Left + 1, ht = (double)h.Bottom - h.Top + 1;
        if (w <= 1 && ht <= 1 || w <= 0 || ht <= 0)
        {
            w = ((double)h.FrameRight - h.FrameLeft) / 2540.0 * 96.0;
            ht = ((double)h.FrameBottom - h.FrameTop) / 2540.0 * 96.0;
        }
        if (!(w >= 1 && ht >= 1) || double.IsInfinity(w) || double.IsInfinity(ht)) return null;
        double scale = Math.Min(1.0, Math.Min(MaxRenderDimension / w, MaxRenderDimension / ht));
        scale = Math.Min(scale, Math.Sqrt(MaxRenderPixels / (w * ht)));
        int rw = Math.Max(1, (int)Math.Round(w * scale)), rh = Math.Max(1, (int)Math.Round(ht * scale));
        while ((long)rw * rh > MaxRenderPixels) { rw = Math.Max(1, rw - 1); rh = Math.Max(1, (int)Math.Round(rw * ht / w)); }
        return (Math.Min(rw, MaxRenderDimension), Math.Min(rh, MaxRenderDimension));
    }
}

/// <summary>Turns the EMF of a metafile-only copy into an image candidate (the app renders with GDI; Core decides the size).</summary>
public static class MetafileCapture
{
    /// <summary>
    /// Renders <see cref="ClipboardSnapshot.EnhMetafile"/> with <paramref name="render"/> (EMF, width, height → a top-down
    /// 32-bpp DIB) and adds it as the image candidate. Only when the snapshot has no other image. True when added.
    /// </summary>
    public static bool AddRendering(ClipboardSnapshot snap, Func<byte[], int, int, byte[]?> render, Action<string>? note = null)
    {
        if (snap.EnhMetafile is not { } emf || snap.Images.Count > 0) return false;
        if (Emf.Probe(emf) is not { } h || Emf.RenderSize(h) is not { } size) { note?.Invoke("CF_ENHMETAFILE: no usable size; not rendered"); return false; }
        byte[]? dib;
        try { dib = render(emf, size.W, size.H); }
        catch (Exception e) { note?.Invoke($"CF_ENHMETAFILE: rendering failed ({e.GetType().Name})"); return false; }
        if (dib is null) { note?.Invoke("CF_ENHMETAFILE: rendering failed"); return false; }
        snap.Images.Add(new ImageCandidate("CF_ENHMETAFILE (rendered)", ImageKind.Dib, dib));
        note?.Invoke($"CF_ENHMETAFILE: rendered at {size.W}×{size.H}");
        return true;
    }
}
