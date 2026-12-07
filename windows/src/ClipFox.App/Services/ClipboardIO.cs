using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ClipFox.App.Interop;
using ClipFox.Core;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace ClipFox.App.Services;

/// <summary>Registered clipboard format ids (RegisterClipboardFormat is idempotent per session).</summary>
internal static class ClipFormats
{
    public const string InternalMarkerName = "ClipFoxInternal";

    private static readonly Lazy<uint> _rtf = new(() => Native.RegisterClipboardFormat("Rich Text Format"));
    private static readonly Lazy<uint> _html = new(() => Native.RegisterClipboardFormat("HTML Format"));
    private static readonly Lazy<uint> _png = new(() => Native.RegisterClipboardFormat("PNG"));
    private static readonly Lazy<uint> _pngMime = new(() => Native.RegisterClipboardFormat("image/png"));
    private static readonly Lazy<uint> _jfif = new(() => Native.RegisterClipboardFormat("JFIF"));
    private static readonly Lazy<uint> _jpegMime = new(() => Native.RegisterClipboardFormat("image/jpeg"));
    private static readonly Lazy<uint> _marker = new(() => Native.RegisterClipboardFormat(InternalMarkerName));
    private static readonly Lazy<uint> _exclude = new(() => Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"));
    private static readonly Lazy<uint> _viewerIgnore = new(() => Native.RegisterClipboardFormat("Clipboard Viewer Ignore"));
    private static readonly Lazy<uint> _canHistory = new(() => Native.RegisterClipboardFormat("CanIncludeInClipboardHistory"));
    private static readonly Lazy<uint> _canCloud = new(() => Native.RegisterClipboardFormat("CanUploadToCloudClipboard"));

    public static uint Rtf => _rtf.Value;
    public static uint Html => _html.Value;
    public static uint Png => _png.Value;
    public static uint PngMime => _pngMime.Value;
    public static uint Jfif => _jfif.Value;
    public static uint JpegMime => _jpegMime.Value;
    public static uint Marker => _marker.Value;
    public static uint ExcludeFromMonitor => _exclude.Value;
    public static uint ViewerIgnore => _viewerIgnore.Value;
    public static uint CanIncludeInHistory => _canHistory.Value;
    public static uint CanUploadToCloud => _canCloud.Value;

    /// <summary>Formats that carry an image ClipFox can record.</summary>
    public static bool IsImageFormat(uint f) =>
        f is Native.CF_DIB or Native.CF_DIBV5 or Native.CF_BITMAP || f == Png || f == PngMime || f == Jfif || f == JpegMime;

    /// <summary>
    /// Formats whose handle is an HGLOBAL. GDI objects, metafiles, owner display and private / GDI-object ranges are
    /// not, and must never be GlobalLock'ed. Registered formats ("PNG", "HTML Format", "Rich Text Format", …) are ids
    /// 0xC000–0xFFFF and are HGLOBALs.
    /// </summary>
    public static bool IsHGlobalFormat(uint f) =>
        f is not (Native.CF_BITMAP or Native.CF_METAFILEPICT or Native.CF_PALETTE or Native.CF_ENHMETAFILE
            or Native.CF_OWNERDISPLAY or Native.CF_DSPBITMAP or Native.CF_DSPMETAFILEPICT or Native.CF_DSPENHMETAFILE)
        && !(f >= Native.CF_GDIOBJFIRST && f <= Native.CF_GDIOBJLAST)
        && !(f >= Native.CF_PRIVATEFIRST && f <= Native.CF_PRIVATELAST);

    private static readonly string[] StandardNames =
    [
        "", "CF_TEXT", "CF_BITMAP", "CF_METAFILEPICT", "CF_SYLK", "CF_DIF", "CF_TIFF", "CF_OEMTEXT", "CF_DIB", "CF_PALETTE",
        "CF_PENDATA", "CF_RIFF", "CF_WAVE", "CF_UNICODETEXT", "CF_ENHMETAFILE", "CF_HDROP", "CF_LOCALE", "CF_DIBV5",
    ];

    /// <summary>Human-readable format name for diagnostics ("CF_UNICODETEXT", "PNG", "0x0082").</summary>
    public static string Name(uint f)
    {
        if (f > 0 && f < StandardNames.Length) return StandardNames[f];
        if (f >= 0xC000)
        {
            var sb = new StringBuilder(128);
            int n = Native.GetClipboardFormatName(f, sb, sb.Capacity);
            if (n > 0) return sb.ToString(0, n);
        }
        return $"0x{f:X4}";
    }

    /// <summary>Comma-separated names, in clipboard order, capped (diagnostics only; no contents).</summary>
    public static string Names(IEnumerable<uint> formats, int max = 24)
    {
        var list = formats.ToList();
        var names = list.Take(max).Select(Name);
        return string.Join(", ", names) + (list.Count > max ? $", … (+{list.Count - max})" : "");
    }
}

internal enum ImageKind { Png, Jpeg, Dib }

/// <summary>One image representation read from the clipboard (raw bytes; decoded later, after the clipboard is closed).</summary>
internal sealed record ImageCandidate(string Source, ImageKind Kind, byte[] Data);

/// <summary>What was read from the clipboard (raw, before conversion). Built while the clipboard is open.</summary>
internal sealed class ClipboardSnapshot
{
    public HashSet<uint> Formats { get; } = new();
    /// <summary>Formats in the order the clipboard listed them (for diagnostics).</summary>
    public List<uint> FormatOrder { get; } = new();
    public string? Text;
    public byte[]? Rtf;
    public byte[]? HtmlCf;          // raw "HTML Format" bytes (UTF-8, CF_HTML header)
    /// <summary>Image representations in decoder-chain order (PNG, CF_DIBV5, CF_DIB, JPEG, CF_BITMAP).</summary>
    public List<ImageCandidate> Images { get; } = new();
    public List<string>? Files;
    public IntPtr Owner;
    public string? IgnoreReason;    // set when the content must not be recorded
    public bool HasMarker;
    /// <summary>"CanIncludeInClipboardHistory" = 0 was present (recorded by default, like other clipboard managers; see UiSettings).</summary>
    public bool NoHistory;
    /// <summary>"CanUploadToCloudClipboard" = 0 was present: recorded as usual, and the clip is stored with NoCloud = 1 so
    /// account sync (preview) never uploads it. Folder sync is unchanged.</summary>
    public bool NoCloud;
    public long TotalBytes;
    public bool SkippedOversize;
    /// <summary>GetClipboardSequenceNumber while the clipboard was open: the exact change this snapshot shows.</summary>
    public uint Sequence;
    /// <summary>How many times the whole read was repeated because delayed-rendered data wasn't ready.</summary>
    public int ReadAttempts = 1;

    public bool ImageListed => FormatOrder.Any(ClipFormats.IsImageFormat);

    /// <summary>
    /// Why the read looks unfinished (the source app still rendering delayed formats), or null when it is complete:
    /// formats are listed but every content read came back empty, or images are listed but none could be read.
    /// </summary>
    public string? IncompleteReason(bool readRich)
    {
        if (SkippedOversize || IgnoreReason is not null) return null;
        bool contentListed = FormatOrder.Any(f => f is Native.CF_UNICODETEXT or Native.CF_HDROP || ClipFormats.IsImageFormat(f)
            || (readRich && (f == ClipFormats.Rtf || f == ClipFormats.Html)));
        if (!contentListed) return null;
        bool anyContent = Text is not null || Rtf is not null || HtmlCf is not null || Files is not null || Images.Count > 0;
        if (!anyContent) return "formats are listed but every read returned nothing (delayed rendering not ready)";
        if (ImageListed && Images.Count == 0) return "image formats are listed but no image data was returned yet";
        return null;
    }
}

/// <summary>How <see cref="ClipboardIO.Read(IntPtr, ReadOptions)"/> behaves.</summary>
internal sealed class ReadOptions
{
    public long MaxTotalBytes;
    public bool ReadRich = true;
    /// <summary>The monitor never copies ignored content into memory; explicit user actions (text-only paste) may.</summary>
    public bool StopAtIgnoreMarkers = true;
    /// <summary>Also treat "CanIncludeInClipboardHistory" = 0 as a skip marker (stricter than other clipboard managers; off by default).</summary>
    public bool SkipNoHistory;
    /// <summary>
    /// Monitor mode: wait up to <see cref="OpenBudgetMs"/> for another app (a second clipboard manager) to close the
    /// clipboard, and repeat the read up to 4 times (150/300/600/1200 ms) while delayed-rendered data isn't ready.
    /// Off for reads on the UI thread.
    /// </summary>
    public bool Patient;
    public int OpenBudgetMs = 3000;
    /// <summary>Receives retry / decoder notes for diagnostics (format names and timings only, never contents).</summary>
    public Action<string>? Note;
}

/// <summary>Content to put on the clipboard.</summary>
internal sealed class ClipboardPayload
{
    public string? Text;
    public byte[]? Rtf;
    public string? HtmlFragment;
    public byte[]? Image;           // PNG (or any decodable image; converted)
    /// <summary>Raw CF_DIB bytes of an image no decoder could read (ClipTypes.RawDib); written back unchanged.</summary>
    public byte[]? RawDib;
    public IReadOnlyList<string>? Files;
    /// <summary>Locked notes: also tell other clipboard managers / Windows history not to record this.</summary>
    public bool Concealed;
    public bool IsEmpty => Text is null && Rtf is null && HtmlFragment is null && Image is null && RawDib is null && (Files is null || Files.Count == 0);
}

/// <summary>Raw Win32 clipboard access with retries (other apps often hold the clipboard for a few ms).</summary>
internal static class ClipboardIO
{
    public const int MaxFormatBytes = 64 * 1024 * 1024;
    /// <summary>Images get a larger per-format cap: a multi-monitor screenshot as a 32-bpp DIB easily exceeds 64 MiB.</summary>
    public const int MaxImageFormatBytes = 256 * 1024 * 1024;

    /// <summary>Retry delays of a whole read whose delayed-rendered data wasn't ready (ms).</summary>
    public static readonly int[] ContentRetryDelaysMs = [150, 300, 600, 1200];

    /// <summary>Opens the clipboard, retrying up to ~0.5 s. Caller must CloseClipboard when this returns true.</summary>
    public static bool TryOpen(IntPtr hwnd, int attempts = 12)
    {
        for (int i = 0; i < attempts; i++)
        {
            if (Native.OpenClipboard(hwnd)) return true;
            Thread.Sleep(i < 4 ? 10 : 40);
        }
        return false;
    }

    /// <summary>
    /// Opens the clipboard, waiting up to <paramref name="budgetMs"/> with backoff (10, 20, 40, 80, then 100 ms) while
    /// another app — typically a second clipboard manager reading the same copy — holds it. Notes who held it and for
    /// how long. Caller must CloseClipboard when this returns true.
    /// </summary>
    public static bool TryOpenPatient(IntPtr hwnd, int budgetMs, Action<string>? note)
    {
        if (Native.OpenClipboard(hwnd)) return true;
        var sw = Stopwatch.StartNew();
        string holder = Holder();
        int retries = 0;
        while (true)
        {
            Thread.Sleep(retries < 4 ? 10 << retries : 100);
            retries++;
            if (Native.OpenClipboard(hwnd))
            {
                note?.Invoke($"clipboard was held by {holder}; opened after {sw.ElapsedMilliseconds} ms ({retries} open retries)");
                return true;
            }
            if (sw.ElapsedMilliseconds >= budgetMs)
            {
                note?.Invoke($"clipboard still held by {Holder()} after {sw.ElapsedMilliseconds} ms ({retries} open retries)");
                return false;
            }
        }
    }

    /// <summary>Process that has the clipboard open right now (diagnostics: e.g. another clipboard manager).</summary>
    private static string Holder()
    {
        try
        {
            var w = Native.GetOpenClipboardWindow();
            if (w == IntPtr.Zero) return "another app";
            var name = SourceApps.FromWindow(w);
            return name.Length > 0 ? name : "another app";
        }
        catch { return "another app"; }
    }

    // ------------------------------------------------------------------ reading

    /// <summary>Compatibility overload (quick, non-patient read).</summary>
    public static ClipboardSnapshot? Read(IntPtr hwnd, long maxTotalBytes, bool readRich, bool stopAtIgnoreMarkers = true) =>
        Read(hwnd, new ReadOptions { MaxTotalBytes = maxTotalBytes, ReadRich = readRich, StopAtIgnoreMarkers = stopAtIgnoreMarkers });

    /// <summary>
    /// Reads the formats ClipFox records. Ignore markers are evaluated first, so password-manager data is never
    /// copied into our memory. Returns null when the clipboard couldn't be opened.
    /// Skipped, as other clipboard managers do: ClipFox's own writes, ExcludeClipboardContentFromMonitorProcessing (set by KeePass,
    /// Bitwarden, 1Password, …) and Clipboard Viewer Ignore. "CanIncludeInClipboardHistory" = 0 is skipped only with
    /// <see cref="ReadOptions.SkipNoHistory"/>; "CanUploadToCloudClipboard" = 0 only opts out of cloud sync (kept as NoCloud on the stored clip).
    /// In patient mode a read whose delayed-rendered data isn't ready yet is repeated (150/300/600/1200 ms); when the
    /// clipboard changed meanwhile, the newer content is what gets read.
    /// </summary>
    public static ClipboardSnapshot? Read(IntPtr hwnd, ReadOptions o)
    {
        int attempts = o.Patient ? 1 + ContentRetryDelaysMs.Length : 1;
        ClipboardSnapshot? snap = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0 && snap is not null)
            {
                int delay = ContentRetryDelaysMs[attempt - 1];
                o.Note?.Invoke($"retry {attempt}/{ContentRetryDelaysMs.Length} in {delay} ms: {snap.IncompleteReason(o.ReadRich)}");
                Thread.Sleep(delay);
                if (Native.GetClipboardSequenceNumber() != snap.Sequence)
                    o.Note?.Invoke("the clipboard changed while waiting: reading the newer content");
            }
            bool opened = o.Patient ? TryOpenPatient(hwnd, o.OpenBudgetMs, o.Note) : TryOpen(hwnd);
            if (!opened)
            {
                if (snap is null) return null;
                o.Note?.Invoke("could not reopen the clipboard for the retry: keeping what was read");
                break;
            }
            ClipboardSnapshot current;
            try { current = ReadOpen(o); }
            finally { Native.CloseClipboard(); }
            current.ReadAttempts = attempt + 1;
            snap = current;
            if (snap.IgnoreReason is not null) return snap;
            if (snap.IncompleteReason(o.ReadRich) is null) break;
            if (attempt == attempts - 1) o.Note?.Invoke($"gave up waiting after {attempts} reads: {snap.IncompleteReason(o.ReadRich)}");
        }

        // Last resort for "PNG" offered only through OLE (TYMED_ISTREAM) when the Win32 read returned nothing.
        if (snap is not null && o.Patient && snap.Images.Count == 0 && snap.IgnoreReason is null)
        {
            foreach (var (fmt, name) in new[] { (ClipFormats.Png, "PNG"), (ClipFormats.PngMime, "image/png") })
            {
                if (!snap.Formats.Contains(fmt)) continue;
                var png = ReadViaOle(fmt, o.Note);
                if (png is not null && ImageSniff.TrimPng(png) is { } trimmed)
                {
                    snap.Images.Add(new ImageCandidate($"{name} (OLE stream)", ImageKind.Png, trimmed));
                    o.Note?.Invoke($"{name}: read through OLE ({trimmed.Length} bytes)");
                    break;
                }
            }
        }
        return snap;
    }

    /// <summary>One read of an open clipboard.</summary>
    private static ClipboardSnapshot ReadOpen(ReadOptions o)
    {
        var snap = new ClipboardSnapshot { Sequence = Native.GetClipboardSequenceNumber() };
        snap.Owner = Native.GetClipboardOwner();
        uint f = 0;
        int guard = 0;
        while ((f = Native.EnumClipboardFormats(f)) != 0 && guard++ < 4096)
            if (snap.Formats.Add(f)) snap.FormatOrder.Add(f);

        snap.NoHistory = snap.Formats.Contains(ClipFormats.CanIncludeInHistory) && ReadDword(ClipFormats.CanIncludeInHistory) == 0;
        snap.NoCloud = snap.Formats.Contains(ClipFormats.CanUploadToCloud) && ReadDword(ClipFormats.CanUploadToCloud) == 0;
        snap.HasMarker = snap.Formats.Contains(ClipFormats.Marker);
        if (snap.HasMarker) snap.IgnoreReason = "own write";
        else if (snap.Formats.Contains(ClipFormats.ExcludeFromMonitor)) snap.IgnoreReason = "ExcludeClipboardContentFromMonitorProcessing";
        else if (snap.Formats.Contains(ClipFormats.ViewerIgnore)) snap.IgnoreReason = "Clipboard Viewer Ignore";
        else if (o.SkipNoHistory && snap.NoHistory) snap.IgnoreReason = "CanIncludeInClipboardHistory=0 (strict setting)";
        if (snap.IgnoreReason is not null && o.StopAtIgnoreMarkers) return snap;

        long cap = o.MaxTotalBytes > 0 ? Math.Min(o.MaxTotalBytes, MaxFormatBytes) : MaxFormatBytes;
        long imageCap = o.MaxTotalBytes > 0 ? Math.Min(o.MaxTotalBytes, MaxImageFormatBytes) : MaxImageFormatBytes;

        if (snap.Formats.Contains(Native.CF_HDROP)) snap.Files = ReadFileDrop();
        if (snap.Formats.Contains(Native.CF_UNICODETEXT))
        {
            var b = ReadBytes(Native.CF_UNICODETEXT, cap, snap, retry: true);
            if (b is not null) snap.Text = DecodeUtf16(b);
        }
        if (o.ReadRich && snap.Formats.Contains(ClipFormats.Rtf)) snap.Rtf = TrimNulls(ReadBytes(ClipFormats.Rtf, cap, snap));
        if (o.ReadRich && snap.Formats.Contains(ClipFormats.Html)) snap.HtmlCf = TrimNulls(ReadBytes(ClipFormats.Html, cap, snap));
        if (snap.ImageListed) ReadImages(snap, imageCap, o.Note);
        return snap;
    }

    /// <summary>
    /// Reads image representations in decoder-chain order — "PNG" / "image/png", CF_DIBV5, CF_DIB, "JFIF" / "image/jpeg",
    /// CF_BITMAP (+ CF_PALETTE) — and stops at the first one that will certainly decode (a complete PNG, a DIB the managed
    /// decoder accepts, a JPEG). Others are kept as fallbacks. Each read is a plain copy; decoding happens after close.
    /// </summary>
    private static void ReadImages(ClipboardSnapshot snap, long cap, Action<string>? note)
    {
        bool certain = false;

        foreach (var (fmt, name) in new[] { (ClipFormats.Png, "PNG"), (ClipFormats.PngMime, "image/png") })
        {
            if (certain || !snap.Formats.Contains(fmt)) continue;
            var b = ReadBytes(fmt, cap, snap, retry: true);
            if (b is null) { note?.Invoke($"{name}: listed but no data"); continue; }
            if (ImageSniff.TrimPng(b) is { } png) { snap.Images.Add(new(name, ImageKind.Png, png)); certain = true; }
            else
            {
                note?.Invoke($"{name}: {b.Length} bytes that are not a complete PNG; trying the other formats");
                snap.Images.Add(new(name, ImageKind.Png, b));
            }
        }
        foreach (var (fmt, name) in new[] { (Native.CF_DIBV5, "CF_DIBV5"), (Native.CF_DIB, "CF_DIB") })
        {
            if (certain || !snap.Formats.Contains(fmt)) continue;
            var b = ReadBytes(fmt, cap, snap, retry: true);
            if (b is null) { note?.Invoke($"{name}: listed but no data"); continue; }
            var info = DibCodec.Probe(b);
            snap.Images.Add(new(name, ImageKind.Dib, b));
            if (info is { ManagedDecodable: true }) certain = true;
            else note?.Invoke($"{name}: {(info is null ? $"{b.Length} bytes with an unreadable header" : info.Summary)}; " +
                              "the system decoders will try it");
        }
        foreach (var (fmt, name) in new[] { (ClipFormats.Jfif, "JFIF"), (ClipFormats.JpegMime, "image/jpeg") })
        {
            if (certain || !snap.Formats.Contains(fmt)) continue;
            var b = ReadBytes(fmt, cap, snap, retry: true);
            if (b is null) { note?.Invoke($"{name}: listed but no data"); continue; }
            snap.Images.Add(new(name, ImageKind.Jpeg, b));
            if (ImageSniff.IsJpeg(b)) certain = true;
        }
        // Windows synthesizes CF_BITMAP from CF_DIB (and vice versa), so this also covers DIBs our decoders reject.
        if (!certain && snap.Formats.Contains(Native.CF_BITMAP))
        {
            var dib = ReadBitmapAsDib(cap, snap, note);
            if (dib is not null) snap.Images.Add(new("CF_BITMAP", ImageKind.Dib, dib));
            else if (ReadBitmapWithGdiPlus(note) is { } png) snap.Images.Add(new("CF_BITMAP (GDI+)", ImageKind.Png, png));
        }
    }

    /// <summary>True when the clipboard currently carries ClipFox's own marker (used by the self-test).</summary>
    public static bool HasMarker() => Native.IsClipboardFormatAvailable(ClipFormats.Marker);

    private static uint? ReadDword(uint format)
    {
        var b = ReadBytes(format, 64, null);
        return b is { Length: >= 4 } ? BitConverter.ToUInt32(b, 0) : null;
    }

    /// <summary>GetClipboardData; a delayed-rendered format can come back null while its owner is still rendering, so
    /// <paramref name="retry"/> tries once more after 100 ms (the patient read repeats the whole read on top of this).</summary>
    private static IntPtr GetData(uint format, bool retry)
    {
        var h = Native.GetClipboardData(format);
        if (h == IntPtr.Zero && retry)
        {
            Thread.Sleep(100);
            h = Native.GetClipboardData(format);
        }
        return h;
    }

    private static byte[]? ReadBytes(uint format, long cap, ClipboardSnapshot? snap, bool retry = false)
    {
        if (!ClipFormats.IsHGlobalFormat(format)) return null;
        var h = GetData(format, retry);
        if (h == IntPtr.Zero) return null;
        long size = (long)(ulong)Native.GlobalSize(h);
        if (size <= 0) return null;
        if (size > cap)
        {
            if (snap is not null) snap.SkippedOversize = true;
            return null;
        }
        var p = Native.GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try
        {
            var data = new byte[size];
            Marshal.Copy(p, data, 0, (int)size);
            if (snap is not null) snap.TotalBytes += size;
            return data;
        }
        finally { Native.GlobalUnlock(h); }
    }

    /// <summary>
    /// CF_BITMAP (an HBITMAP owned by the clipboard) → packed 32-bpp top-down BI_RGB DIB via GetDIBits. A CF_PALETTE on
    /// the clipboard is selected into the DC first, so paletted bitmaps keep their colours.
    /// </summary>
    internal static byte[]? ReadBitmapAsDib(long cap, ClipboardSnapshot snap, Action<string>? note = null)
    {
        var hbmp = GetData(Native.CF_BITMAP, retry: true);
        if (hbmp == IntPtr.Zero) { note?.Invoke("CF_BITMAP: listed but no data"); return null; }
        if (Native.GetObject(hbmp, Marshal.SizeOf<Native.BITMAP>(), out var bm) == 0) { note?.Invoke("CF_BITMAP: GetObject failed"); return null; }
        int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
        if (w <= 0 || h <= 0 || w > DibCodec.MaxDimension || h > DibCodec.MaxDimension || (long)w * h > DibCodec.MaxPixels)
        {
            note?.Invoke($"CF_BITMAP: unsupported size {w}×{h}");
            return null;
        }
        long bytes = 40 + (long)w * h * 4;
        if (bytes > cap) { snap.SkippedOversize = true; return null; }
        var bmi = new byte[40 + 256 * 4];
        var dib = new byte[bytes];
        WriteInfoHeader(bmi, w, h);
        var bits = new byte[(long)w * h * 4];
        var screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        IntPtr oldPal = IntPtr.Zero;
        try
        {
            var hpal = Native.IsClipboardFormatAvailable(Native.CF_PALETTE) ? Native.GetClipboardData(Native.CF_PALETTE) : IntPtr.Zero;
            if (hpal != IntPtr.Zero)
            {
                oldPal = Native.SelectPalette(screen, hpal, false);
                Native.RealizePalette(screen);
            }
            if (Native.GetDIBits(screen, hbmp, 0, (uint)h, bits, bmi, Native.DIB_RGB_COLORS) != h)
            {
                note?.Invoke($"CF_BITMAP: GetDIBits failed for {w}×{h} {bm.bmBitsPixel}-bpp");
                return null;
            }
        }
        finally
        {
            if (oldPal != IntPtr.Zero) Native.SelectPalette(screen, oldPal, false);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
        WriteInfoHeader(dib, w, h);
        Buffer.BlockCopy(bits, 0, dib, 40, bits.Length);
        snap.TotalBytes += bytes;
        return dib;
    }

    /// <summary>CF_BITMAP (+ CF_PALETTE) → PNG through GDI+ (<c>Image.FromHbitmap</c>), when GetDIBits failed.
    /// Must run while the clipboard is open (the handles belong to it).</summary>
    private static byte[]? ReadBitmapWithGdiPlus(Action<string>? note)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var hbmp = Native.GetClipboardData(Native.CF_BITMAP);
            if (hbmp == IntPtr.Zero) return null;
            var hpal = Native.IsClipboardFormatAvailable(Native.CF_PALETTE) ? Native.GetClipboardData(Native.CF_PALETTE) : IntPtr.Zero;
            using var img = hpal != IntPtr.Zero ? System.Drawing.Image.FromHbitmap(hbmp, hpal) : System.Drawing.Image.FromHbitmap(hbmp);
            if (img.Width <= 0 || img.Height <= 0 || (long)img.Width * img.Height > DibCodec.MaxPixels) return null;
            using var ms = new System.IO.MemoryStream();
            img.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            note?.Invoke($"CF_BITMAP: GDI+ failed ({ex.GetType().Name})");
            return null;
        }
    }

    private static void WriteInfoHeader(byte[] b, int w, int h)
    {
        BitConverter.GetBytes(40u).CopyTo(b, 0);
        BitConverter.GetBytes(w).CopyTo(b, 4);
        BitConverter.GetBytes(-h).CopyTo(b, 8);       // negative = top-down
        BitConverter.GetBytes((ushort)1).CopyTo(b, 12);
        BitConverter.GetBytes((ushort)32).CopyTo(b, 14);
        BitConverter.GetBytes(0u).CopyTo(b, 16);       // BI_RGB
        BitConverter.GetBytes((uint)(w * h * 4)).CopyTo(b, 20);
    }

    /// <summary>
    /// Reads one format through the OLE clipboard (OleGetClipboard → IDataObject.GetData with TYMED_HGLOBAL or
    /// TYMED_ISTREAM). Used only when the Win32 read of a listed "PNG" returned nothing. Runs on the reader's STA thread.
    /// </summary>
    private static byte[]? ReadViaOle(uint format, Action<string>? note)
    {
        ComTypes.IDataObject? data = null;
        try
        {
            Native.OleInitialize(IntPtr.Zero);
            if (Native.OleGetClipboard(out data) != 0 || data is null) return null;
            var fe = new ComTypes.FORMATETC
            {
                cfFormat = unchecked((short)format), dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT, lindex = -1,
                tymed = ComTypes.TYMED.TYMED_HGLOBAL | ComTypes.TYMED.TYMED_ISTREAM,
            };
            data.GetData(ref fe, out var medium);
            try
            {
                if (medium.tymed == ComTypes.TYMED.TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
                {
                    long size = (long)(ulong)Native.GlobalSize(medium.unionmember);
                    if (size <= 0 || size > MaxImageFormatBytes) return null;
                    var p = Native.GlobalLock(medium.unionmember);
                    if (p == IntPtr.Zero) return null;
                    try { var b = new byte[size]; Marshal.Copy(p, b, 0, (int)size); return b; }
                    finally { Native.GlobalUnlock(medium.unionmember); }
                }
                if (medium.tymed == ComTypes.TYMED.TYMED_ISTREAM && medium.unionmember != IntPtr.Zero
                    && Marshal.GetObjectForIUnknown(medium.unionmember) is ComTypes.IStream stream)
                {
                    try
                    {
                        stream.Stat(out var stat, 1 /* STATFLAG_NONAME */);
                        if (stat.cbSize <= 0 || stat.cbSize > MaxImageFormatBytes) return null;
                        stream.Seek(0, 0 /* STREAM_SEEK_SET */, IntPtr.Zero);
                        var b = new byte[stat.cbSize];
                        int total = 0;
                        var readPtr = Marshal.AllocHGlobal(sizeof(int));
                        try
                        {
                            while (total < b.Length)
                            {
                                var chunk = new byte[Math.Min(1 << 20, b.Length - total)];
                                stream.Read(chunk, chunk.Length, readPtr);
                                int n = Marshal.ReadInt32(readPtr);
                                if (n <= 0) break;
                                Buffer.BlockCopy(chunk, 0, b, total, n);
                                total += n;
                            }
                        }
                        finally { Marshal.FreeHGlobal(readPtr); }
                        return total == b.Length ? b : b[..total];
                    }
                    finally { Marshal.ReleaseComObject(stream); }
                }
                return null;
            }
            finally { Native.ReleaseStgMedium(ref medium); }
        }
        catch (Exception ex)
        {
            note?.Invoke($"OLE read of {ClipFormats.Name(format)} failed ({ex.GetType().Name})");
            return null;
        }
        finally
        {
            if (data is not null) try { Marshal.ReleaseComObject(data); } catch { }
        }
    }

    private static List<string>? ReadFileDrop()
    {
        var b = ReadBytes(Native.CF_HDROP, 4 * 1024 * 1024, null);
        return b is null ? null : ParseDropFiles(b);
    }

    /// <summary>Parses a DROPFILES block (offset + wide/ANSI double-null-terminated list). Defensive against bad offsets.</summary>
    public static List<string>? ParseDropFiles(byte[] b)
    {
        if (b.Length < 20) return null;
        uint offset = BitConverter.ToUInt32(b, 0);
        bool wide = BitConverter.ToInt32(b, 16) != 0;
        if (offset < 20 || offset >= b.Length) return null;
        string all = wide
            ? Encoding.Unicode.GetString(b, (int)offset, (b.Length - (int)offset) & ~1)
            : Encoding.Default.GetString(b, (int)offset, b.Length - (int)offset);
        var list = new List<string>();
        foreach (var part in all.Split('\0'))
        {
            if (part.Length == 0) break;
            list.Add(part);
            if (list.Count >= 10_000) break;
        }
        return list.Count > 0 ? list : null;
    }

    public static string DecodeUtf16(byte[] b)
    {
        var s = Encoding.Unicode.GetString(b, 0, b.Length & ~1);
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

    // ------------------------------------------------------------------ writing

    /// <summary>
    /// Replaces the clipboard with <paramref name="payload"/>, tagged with the ClipFoxInternal marker so our own
    /// monitor ignores it. Must be called on a thread that owns <paramref name="hwnd"/> (the UI thread).
    /// </summary>
    public static bool Write(IntPtr hwnd, ClipboardPayload payload)
    {
        // Build every buffer before opening the clipboard: keep the open window as short as possible.
        var items = new List<(uint Format, byte[] Data)>();
        if (payload.Text is not null) items.Add((Native.CF_UNICODETEXT, Utf16Z(payload.Text)));
        if (payload.Rtf is { Length: > 0 }) items.Add((ClipFormats.Rtf, WithNul(payload.Rtf)));
        if (payload.HtmlFragment is not null) items.Add((ClipFormats.Html, WithNul(ClipFox.Core.CfHtml.WrapBytes(payload.HtmlFragment))));
        if (payload.Image is { Length: > 0 })
        {
            var png = ImageConvert.ToPng(payload.Image);
            if (png is not null) items.Add((ClipFormats.Png, png));
            var (dib, v5) = ImageConvert.ToDibs(png ?? payload.Image);
            if (v5 is not null) items.Add((Native.CF_DIBV5, v5));
            if (dib is not null) items.Add((Native.CF_DIB, dib));
        }
        else if (payload.RawDib is { Length: > 0 })
        {
            // An image no decoder could read at capture time: give it back exactly as the source app provided it.
            items.Add((Native.CF_DIB, payload.RawDib));
        }
        if (payload.Files is { Count: > 0 }) items.Add((Native.CF_HDROP, BuildDropFiles(payload.Files)));
        items.Add((ClipFormats.Marker, new byte[] { 1, 0, 0, 0 }));
        if (payload.Concealed)
        {
            items.Add((ClipFormats.ExcludeFromMonitor, new byte[] { 1, 0, 0, 0 }));
            items.Add((ClipFormats.CanIncludeInHistory, new byte[] { 0, 0, 0, 0 }));
            items.Add((ClipFormats.CanUploadToCloud, new byte[] { 0, 0, 0, 0 }));
        }

        if (!TryOpen(hwnd)) return false;
        try
        {
            if (!Native.EmptyClipboard()) return false;
            bool any = false;
            foreach (var (format, data) in items)
            {
                var h = ToHGlobal(data);
                if (h == IntPtr.Zero) continue;
                if (Native.SetClipboardData(format, h) == IntPtr.Zero) Native.GlobalFree(h); // ownership not transferred
                else if (format != ClipFormats.Marker) any = true;
            }
            return any;
        }
        finally { Native.CloseClipboard(); }
    }

    internal static IntPtr ToHGlobal(byte[] data)
    {
        var h = Native.GlobalAlloc(Native.GMEM_MOVEABLE | Native.GMEM_ZEROINIT, (UIntPtr)Math.Max(1, data.Length));
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var p = Native.GlobalLock(h);
        if (p == IntPtr.Zero) { Native.GlobalFree(h); return IntPtr.Zero; }
        try { if (data.Length > 0) Marshal.Copy(data, 0, p, data.Length); }
        finally { Native.GlobalUnlock(h); }
        return h;
    }

    internal static byte[] Utf16Z(string s)
    {
        var b = new byte[(s.Length + 1) * 2];
        Encoding.Unicode.GetBytes(s, 0, s.Length, b, 0);
        return b;
    }

    private static byte[] WithNul(byte[] b)
    {
        if (b.Length > 0 && b[^1] == 0) return b;
        var r = new byte[b.Length + 1];
        Buffer.BlockCopy(b, 0, r, 0, b.Length);
        return r;
    }

    /// <summary>DROPFILES header (20 bytes, fWide = 1) + UTF-16 paths, each NUL-terminated, list double-NUL-terminated.</summary>
    public static byte[] BuildDropFiles(IReadOnlyList<string> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files) sb.Append(f).Append('\0');
        sb.Append('\0');
        var names = Encoding.Unicode.GetBytes(sb.ToString());
        var b = new byte[20 + names.Length];
        BitConverter.GetBytes(20u).CopyTo(b, 0);   // pFiles
        BitConverter.GetBytes(1).CopyTo(b, 16);    // fWide
        Buffer.BlockCopy(names, 0, b, 20, names.Length);
        return b;
    }

    // ------------------------------------------------------------------ backup/restore (self-test only)

    /// <summary>Copies every HGLOBAL-backed format so a test can put the user's clipboard back afterwards.</summary>
    public static List<(uint Format, byte[] Data)>? Backup(IntPtr hwnd)
    {
        if (!TryOpenPatient(hwnd, 3000, null)) return null;
        var list = new List<(uint, byte[])>();
        try
        {
            uint f = 0; int guard = 0;
            while ((f = Native.EnumClipboardFormats(f)) != 0 && guard++ < 4096)
            {
                // Skip formats Windows synthesizes from others (they come back automatically).
                if (f is Native.CF_TEXT or Native.CF_OEMTEXT or Native.CF_LOCALE) continue;
                var b = ReadBytes(f, MaxFormatBytes, null);
                if (b is not null) list.Add((f, b));
            }
            return list;
        }
        finally { Native.CloseClipboard(); }
    }

    public static void Restore(IntPtr hwnd, List<(uint Format, byte[] Data)> items)
    {
        if (!TryOpenPatient(hwnd, 3000, null)) return;
        try
        {
            Native.EmptyClipboard();
            foreach (var (format, data) in items)
            {
                var h = ToHGlobal(data);
                if (h != IntPtr.Zero && Native.SetClipboardData(format, h) == IntPtr.Zero) Native.GlobalFree(h);
            }
        }
        finally { Native.CloseClipboard(); }
    }
}
