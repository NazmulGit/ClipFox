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

/// <summary>How <see cref="ClipboardIO.Read(IntPtr, ReadOptions)"/> behaves.</summary>
internal sealed class ReadOptions : ClipboardReadOptions
{
    /// <summary>
    /// Monitor mode: wait up to <see cref="OpenBudgetMs"/> for another app (a second clipboard manager) to close the
    /// clipboard, and repeat the read up to 4 times (150/300/600/1200 ms) while delayed-rendered data isn't ready.
    /// Off for reads on the UI thread.
    /// </summary>
    public bool Patient;
    public int OpenBudgetMs = 3000;
    /// <summary>Virtual files (opt-in, <see cref="ClipboardReadOptions.ReadVirtualFiles"/>): where FileContents are copied and the caps.</summary>
    public VirtualFileCache? VirtualCache;
    public VirtualFileLimits? VirtualLimits;
    /// <summary>"Copy file contents" (opt-in): copied text files also become text, a single image file also an image.</summary>
    public FileContentsOptions? FileContents;

    public ReadOptions() { AnsiEncoding = SystemAnsi.Value; }

    /// <summary>The system ANSI code page (GetACP), used for fWide = 0 CF_HDROP lists; null falls back to Windows-1252.</summary>
    private static readonly Lazy<Encoding?> SystemAnsi = new(() =>
    {
        try { return CodePagesEncodingProvider.Instance.GetEncoding((int)Native.GetACP()) ?? Encoding.GetEncoding((int)Native.GetACP()); }
        catch { return null; }
    });
}

/// <summary>Content to put on the clipboard (fields and the format list are defined in ClipFox.Core: PastePayload / ClipboardWritePlan).</summary>
internal sealed class ClipboardPayload : PastePayload
{
}

/// <summary>Raw Win32 clipboard access with retries (other apps often hold the clipboard for a few ms).</summary>
internal static class ClipboardIO
{
    public const int MaxFormatBytes = ClipboardSnapshotReader.MaxFormatBytes;
    /// <summary>Images get a larger per-format cap: a multi-monitor screenshot as a 32-bpp DIB easily exceeds 64 MiB.</summary>
    public const int MaxImageFormatBytes = ClipboardSnapshotReader.MaxImageFormatBytes;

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
    /// <see cref="ReadOptions.SkipNoHistory"/>; "CanUploadToCloudClipboard" = 0 only opts out of cloud sync.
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
        // Metafile-only copy: render the EMF to pixels (GDI) after the clipboard is closed; Core decided the size.
        if (snap is not null && snap.EnhMetafile is not null && snap.IgnoreReason is null)
            MetafileCapture.AddRendering(snap, RenderEnhMetafile, o.Note);
        // Virtual files (opt-in): copy FileContents into ClipFox's capped cache through OLE, after the clipboard is closed.
        if (snap is not null && snap.VirtualFiles is { Count: > 0 } && snap.Files is null && snap.IgnoreReason is null
            && o.VirtualCache is { } cache)
        {
            if (Native.GetClipboardSequenceNumber() != snap.Sequence)
                o.Note?.Invoke("virtual files: the clipboard changed before the contents were read; not copied");
            else
                using (var reader = OleVirtualFileReader.Open(o.Note))
                    if (reader is not null) cache.Materialize(snap, reader, o.VirtualLimits ?? new VirtualFileLimits(), o.Note);
        }
        // Copy file contents (opt-in): local files only, bounded reads, after the clipboard is closed.
        if (snap is not null && o.FileContents is { } fc && snap.Files is { Count: > 0 } && snap.IgnoreReason is null)
            FileContentsCapture.Apply(snap, LocalFileReader.Instance, fc, o.Note);
        return snap;
    }

    /// <summary>Bounded read of a local file, shared with other writers; directories and unreadable files give null.</summary>
    private sealed class LocalFileReader : ILocalFileReader
    {
        public static readonly LocalFileReader Instance = new();

        /// <summary>Fixed and RAM drives only: network, removable and optical drives can block for a long time.</summary>
        public static bool IsLocalDrive(string path)
        {
            try
            {
                var root = System.IO.Path.GetPathRoot(path);
                return root is { Length: > 0 } && new System.IO.DriveInfo(root).DriveType is System.IO.DriveType.Fixed or System.IO.DriveType.Ram;
            }
            catch (Exception) { return false; }
        }

        public byte[]? Read(string path, long cap, out bool oversize)
        {
            oversize = false;
            try
            {
                if (!System.IO.File.Exists(path)) return null;
                using var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                    System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete, 1 << 16, System.IO.FileOptions.SequentialScan);
                if (fs.Length > cap) { oversize = true; return null; }
                var b = new byte[fs.Length];
                int total = 0;
                while (total < b.Length)
                {
                    int n = fs.Read(b, total, b.Length - total);
                    if (n <= 0) break;
                    total += n;
                }
                return total == b.Length ? b : b[..total];
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
        }
    }

    /// <summary>Caps of "Copy file contents": the user's maximum clip size applies to each file too.</summary>
    public static FileContentsOptions FileContentsOptions(long maxClipBytes)
    {
        var o = new FileContentsOptions { IsLocal = LocalFileReader.IsLocalDrive };
        if (maxClipBytes > 0)
        {
            o.MaxTextBytes = Math.Min(o.MaxTextBytes, maxClipBytes);
            o.MaxImageBytes = Math.Min(o.MaxImageBytes, maxClipBytes);
            o.MaxTotalBytes = Math.Min(o.MaxTotalBytes, maxClipBytes);
        }
        return o;
    }

    /// <summary>
    /// FileContents through the OLE clipboard (OleGetClipboard → IDataObject.GetData with lindex = item, TYMED_HGLOBAL or
    /// TYMED_ISTREAM; TYMED_ISTORAGE is not supported). Every read is capped at <c>cap + 1</c> bytes, and all reads of one
    /// copy share a time budget: a slow source (phone, network share, mail server) cannot stall capture for long.
    /// </summary>
    private sealed class OleVirtualFileReader : IVirtualFileContents, IDisposable
    {
        public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
        private static readonly Lazy<uint> FileContentsId = new(() => Native.RegisterClipboardFormat(ClipboardFormatIds.FileContents));
        private readonly ComTypes.IDataObject _data;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

        private OleVirtualFileReader(ComTypes.IDataObject data) => _data = data;

        public static OleVirtualFileReader? Open(Action<string>? note)
        {
            try
            {
                Native.OleInitialize(IntPtr.Zero);
                if (Native.OleGetClipboard(out var data) == 0 && data is not null) return new OleVirtualFileReader(data);
                note?.Invoke("virtual files: OleGetClipboard failed");
            }
            catch (Exception ex) { note?.Invoke($"virtual files: OLE clipboard unavailable ({ex.GetType().Name})"); }
            return null;
        }

        public byte[]? Read(int index, long cap, out bool oversize)
        {
            oversize = false;
            if (_clock.Elapsed > Budget) throw new TimeoutException("virtual-file time budget used up");
            var fe = new ComTypes.FORMATETC
            {
                cfFormat = unchecked((short)FileContentsId.Value), dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT, lindex = index,
                tymed = ComTypes.TYMED.TYMED_HGLOBAL | ComTypes.TYMED.TYMED_ISTREAM,
            };
            _data.GetData(ref fe, out var medium);
            try
            {
                if (medium.tymed == ComTypes.TYMED.TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
                {
                    long size = (long)(ulong)Native.GlobalSize(medium.unionmember);
                    if (size > cap) { oversize = true; return null; }
                    if (size <= 0) return [];
                    var p = Native.GlobalLock(medium.unionmember);
                    if (p == IntPtr.Zero) return null;
                    try { var b = new byte[size]; Marshal.Copy(p, b, 0, (int)size); return b; }
                    finally { Native.GlobalUnlock(medium.unionmember); }
                }
                if (medium.tymed == ComTypes.TYMED.TYMED_ISTREAM && medium.unionmember != IntPtr.Zero
                    && Marshal.GetObjectForIUnknown(medium.unionmember) is ComTypes.IStream stream)
                {
                    try { return ReadStream(stream, cap, out oversize); }
                    finally { Marshal.ReleaseComObject(stream); }
                }
                return null;
            }
            finally { Native.ReleaseStgMedium(ref medium); }
        }

        /// <summary>Reads from the stream's current position until the end, stopping at <paramref name="cap"/> + 1 bytes.</summary>
        private byte[]? ReadStream(ComTypes.IStream stream, long cap, out bool oversize)
        {
            oversize = false;
            using var ms = new System.IO.MemoryStream();
            var chunk = new byte[1 << 20];
            var readPtr = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                while (true)
                {
                    if (_clock.Elapsed > Budget) throw new TimeoutException("virtual-file time budget used up");
                    long want = Math.Min(chunk.Length, cap + 1 - ms.Length);
                    stream.Read(chunk, (int)want, readPtr);
                    int n = Marshal.ReadInt32(readPtr);
                    if (n <= 0) break;
                    ms.Write(chunk, 0, n);
                    if (ms.Length > cap) { oversize = true; return null; }
                }
            }
            finally { Marshal.FreeHGlobal(readPtr); }
            return ms.ToArray();
        }

        public void Dispose()
        {
            try { Marshal.ReleaseComObject(_data); } catch { }
        }
    }

    /// <summary>
    /// EMF → top-down 32-bpp BI_RGB DIB of <paramref name="w"/> × <paramref name="h"/> (white background, opaque):
    /// SetEnhMetaFileBits, CreateDIBSection, PlayEnhMetaFile. Runs on the reader's STA thread with the clipboard closed.
    /// </summary>
    internal static byte[]? RenderEnhMetafile(byte[] emf, int w, int h)
    {
        if (w <= 0 || h <= 0 || (long)w * h > Emf.MaxRenderPixels) return null;
        var hemf = Native.SetEnhMetaFileBits((uint)emf.Length, emf);
        if (hemf == IntPtr.Zero) return null;
        IntPtr screen = IntPtr.Zero, dc = IntPtr.Zero, section = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            screen = Native.GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return null;
            dc = Native.CreateCompatibleDC(screen);
            if (dc == IntPtr.Zero) return null;
            var bmi = new byte[40];
            WriteInfoHeader(bmi, w, h);
            section = Native.CreateDIBSection(dc, bmi, Native.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
            if (section == IntPtr.Zero || bits == IntPtr.Zero) return null;
            old = Native.SelectObject(dc, section);
            int stride = w * 4;
            var white = new byte[stride];
            Array.Fill(white, (byte)0xFF);
            for (int y = 0; y < h; y++) Marshal.Copy(white, 0, bits + y * stride, stride);
            var rect = new Native.RECT { Left = 0, Top = 0, Right = w, Bottom = h };
            if (!Native.PlayEnhMetaFile(dc, hemf, ref rect)) return null;
            Native.GdiFlush();
            var dib = new byte[40 + (long)stride * h];
            WriteInfoHeader(dib, w, h);
            Marshal.Copy(bits, dib, 40, stride * h);
            for (int i = 40 + 3; i < dib.Length; i += 4) dib[i] = 0xFF;   // GDI leaves alpha undefined: opaque
            return dib;
        }
        catch { return null; }
        finally
        {
            if (old != IntPtr.Zero) Native.SelectObject(dc, old);
            if (section != IntPtr.Zero) Native.DeleteObject(section);
            if (dc != IntPtr.Zero) Native.DeleteDC(dc);
            if (screen != IntPtr.Zero) Native.ReleaseDC(IntPtr.Zero, screen);
            Native.DeleteEnhMetaFile(hemf);
        }
    }

    /// <summary>One read of an open clipboard (the logic lives in ClipFox.Core.ClipboardSnapshotReader).</summary>
    private static ClipboardSnapshot ReadOpen(ReadOptions o) => ClipboardSnapshotReader.ReadOpen(Win32Source.Instance, o);

    /// <summary>The open Win32 clipboard as an <see cref="IClipboardSource"/>. Valid only between OpenClipboard and CloseClipboard.</summary>
    private sealed class Win32Source : IClipboardSource
    {
        public static readonly Win32Source Instance = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, uint> Registered = new();

        public uint Sequence => Native.GetClipboardSequenceNumber();
        public IntPtr Owner => Native.GetClipboardOwner();

        public IEnumerable<uint> EnumFormats()
        {
            uint f = 0;
            while ((f = Native.EnumClipboardFormats(f)) != 0) yield return f;
        }

        public uint RegisterFormat(string name) => Registered.GetOrAdd(name, n => Native.RegisterClipboardFormat(n));

        public byte[]? ReadBytes(uint format, long cap, bool retry, out bool oversize)
        {
            var b = ClipboardIO.ReadBytes(format, cap, null, retry, out oversize);
            return b;
        }

        public ImageCandidate? ReadBitmap(long cap, ClipboardSnapshot snap, Action<string>? note)
        {
            var dib = ReadBitmapAsDib(cap, snap, note);
            if (dib is not null) return new("CF_BITMAP", ImageKind.Dib, dib);
            return ReadBitmapWithGdiPlus(note) is { } png ? new("CF_BITMAP (GDI+)", ImageKind.Png, png) : null;
        }

        /// <summary>CF_ENHMETAFILE (also synthesized by Windows from CF_METAFILEPICT) → EMF bits. The handle belongs to
        /// the clipboard: copied with GetEnhMetaFileBits, never deleted here.</summary>
        public byte[]? ReadEnhMetafile(long cap, out bool oversize)
        {
            oversize = false;
            var h = GetData(Native.CF_ENHMETAFILE, retry: true);
            if (h == IntPtr.Zero) return null;
            uint size = Native.GetEnhMetaFileBits(h, 0, null);
            if (size == 0) return null;
            if (size > cap) { oversize = true; return null; }
            var b = new byte[size];
            return Native.GetEnhMetaFileBits(h, size, b) == size ? b : null;
        }

        /// <summary>SHGetPathFromIDListEx on a copy of the absolute ITEMIDLIST (validated by Core: bounded, cb-terminated).</summary>
        public string? ResolveIdList(byte[] absolutePidl)
        {
            var p = Marshal.AllocCoTaskMem(absolutePidl.Length);
            try
            {
                Marshal.Copy(absolutePidl, 0, p, absolutePidl.Length);
                var sb = new StringBuilder(32768);
                return Native.SHGetPathFromIDListEx(p, sb, (uint)sb.Capacity, 0) && sb.Length > 0 ? sb.ToString() : null;
            }
            catch { return null; }
            finally { Marshal.FreeCoTaskMem(p); }
        }

        public string? FormatName(uint format)
        {
            if (format < 0xC000) return null;
            var sb = new StringBuilder(256);
            int n = Native.GetClipboardFormatName(format, sb, sb.Capacity);
            return n > 0 ? sb.ToString(0, n) : null;
        }
    }

    /// <summary>True when the clipboard currently carries ClipFox's own marker (used by the self-test).</summary>
    public static bool HasMarker() => Native.IsClipboardFormatAvailable(ClipFormats.Marker);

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

    private static byte[]? ReadBytes(uint format, long cap, ClipboardSnapshot? snap, bool retry = false) =>
        ReadBytes(format, cap, snap, retry, out _);

    private static byte[]? ReadBytes(uint format, long cap, ClipboardSnapshot? snap, bool retry, out bool oversize)
    {
        oversize = false;
        if (!ClipFormats.IsHGlobalFormat(format)) return null;
        var h = GetData(format, retry);
        if (h == IntPtr.Zero) return null;
        long size = (long)(ulong)Native.GlobalSize(h);
        if (size <= 0) return null;
        if (size > cap)
        {
            oversize = true;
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

    /// <summary>Parses a DROPFILES block (see ClipFox.Core.DropFiles).</summary>
    public static List<string>? ParseDropFiles(byte[] b) => DropFiles.Parse(b);

    public static string DecodeUtf16(byte[] b) => ClipboardSnapshotReader.DecodeUtf16(b);

    // ------------------------------------------------------------------ writing

    /// <summary>
    /// Replaces the clipboard with <paramref name="payload"/>, tagged with the ClipFoxInternal marker so our own
    /// monitor ignores it. Must be called on a thread that owns <paramref name="hwnd"/> (the UI thread).
    /// </summary>
    public static bool Write(IntPtr hwnd, PastePayload payload)
    {
        // Build every buffer before opening the clipboard: keep the open window as short as possible. The format list
        // (order, NULs, markers, custom formats, Preferred DropEffect) is decided in Core.
        var items = ClipboardWritePlan.Build(payload, name => Native.RegisterClipboardFormat(name), image =>
        {
            var png = ImageConvert.ToPng(image);
            var (dib, v5) = ImageConvert.ToDibs(png ?? image);
            return (png, v5, dib);
        });

        if (!TryOpen(hwnd)) return false;
        try
        {
            if (!Native.EmptyClipboard()) return false;
            bool any = false;
            foreach (var item in items)
            {
                bool set = item.Kind == ClipboardWriteKind.EnhMetafile ? SetEnhMetafile(item.Data) : SetHGlobal(item.Format, item.Data);
                if (set && item.Format != ClipFormats.Marker) any = true;
            }
            return any;
        }
        finally { Native.CloseClipboard(); }
    }

    private static bool SetHGlobal(uint format, byte[] data)
    {
        var h = ToHGlobal(data);
        if (h == IntPtr.Zero) return false;
        if (Native.SetClipboardData(format, h) != IntPtr.Zero) return true;
        Native.GlobalFree(h); // ownership not transferred
        return false;
    }

    /// <summary>CF_ENHMETAFILE from EMF bits (SetEnhMetaFileBits); the clipboard owns the handle once set.</summary>
    private static bool SetEnhMetafile(byte[] emf)
    {
        var h = Native.SetEnhMetaFileBits((uint)emf.Length, emf);
        if (h == IntPtr.Zero) return false;
        if (Native.SetClipboardData(Native.CF_ENHMETAFILE, h) != IntPtr.Zero) return true;
        Native.DeleteEnhMetaFile(h);
        return false;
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

    internal static byte[] Utf16Z(string s) => ClipboardWritePlan.Utf16Z(s);

    /// <summary>DROPFILES header (20 bytes, fWide = 1) + UTF-16 paths (see ClipFox.Core.DropFiles).</summary>
    public static byte[] BuildDropFiles(IReadOnlyList<string> files) => DropFiles.Build(files);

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
