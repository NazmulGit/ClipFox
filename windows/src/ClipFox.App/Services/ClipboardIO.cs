using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ClipFox.App.Interop;

namespace ClipFox.App.Services;

/// <summary>Registered clipboard format ids (RegisterClipboardFormat is idempotent per session).</summary>
internal static class ClipFormats
{
    public const string InternalMarkerName = "ClipFoxInternal";

    private static readonly Lazy<uint> _rtf = new(() => Native.RegisterClipboardFormat("Rich Text Format"));
    private static readonly Lazy<uint> _html = new(() => Native.RegisterClipboardFormat("HTML Format"));
    private static readonly Lazy<uint> _png = new(() => Native.RegisterClipboardFormat("PNG"));
    private static readonly Lazy<uint> _marker = new(() => Native.RegisterClipboardFormat(InternalMarkerName));
    private static readonly Lazy<uint> _exclude = new(() => Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"));
    private static readonly Lazy<uint> _viewerIgnore = new(() => Native.RegisterClipboardFormat("Clipboard Viewer Ignore"));
    private static readonly Lazy<uint> _canHistory = new(() => Native.RegisterClipboardFormat("CanIncludeInClipboardHistory"));
    private static readonly Lazy<uint> _canCloud = new(() => Native.RegisterClipboardFormat("CanUploadToCloudClipboard"));

    public static uint Rtf => _rtf.Value;
    public static uint Html => _html.Value;
    public static uint Png => _png.Value;
    public static uint Marker => _marker.Value;
    public static uint ExcludeFromMonitor => _exclude.Value;
    public static uint ViewerIgnore => _viewerIgnore.Value;
    public static uint CanIncludeInHistory => _canHistory.Value;
    public static uint CanUploadToCloud => _canCloud.Value;

    /// <summary>Formats whose handle is not an HGLOBAL (GDI objects, metafiles, owner display); never GlobalLock these.</summary>
    public static bool IsHGlobalFormat(uint f) =>
        f is not (Native.CF_BITMAP or Native.CF_METAFILEPICT or Native.CF_PALETTE or Native.CF_ENHMETAFILE
            or Native.CF_OWNERDISPLAY or Native.CF_DSPBITMAP or Native.CF_DSPMETAFILEPICT or Native.CF_DSPENHMETAFILE)
        && !(f >= Native.CF_GDIOBJFIRST && f <= Native.CF_GDIOBJLAST)
        && !(f >= Native.CF_PRIVATEFIRST && f <= Native.CF_PRIVATELAST);
}

/// <summary>What was read from the clipboard (raw, before conversion). Built while the clipboard is open.</summary>
internal sealed class ClipboardSnapshot
{
    public HashSet<uint> Formats { get; } = new();
    public string? Text;
    public byte[]? Rtf;
    public byte[]? HtmlCf;          // raw "HTML Format" bytes (UTF-8, CF_HTML header)
    public byte[]? Png;
    public byte[]? Dib;             // CF_DIBV5 if present, else CF_DIB
    public List<string>? Files;
    public IntPtr Owner;
    public string? IgnoreReason;    // set when the content must not be recorded
    public bool HasMarker;
    public long TotalBytes;
    public bool SkippedOversize;
}

/// <summary>Content to put on the clipboard.</summary>
internal sealed class ClipboardPayload
{
    public string? Text;
    public byte[]? Rtf;
    public string? HtmlFragment;
    public byte[]? Image;           // PNG (or any decodable image; converted)
    public IReadOnlyList<string>? Files;
    /// <summary>Locked notes: also tell other clipboard managers / Windows history not to record this.</summary>
    public bool Concealed;
    public bool IsEmpty => Text is null && Rtf is null && HtmlFragment is null && Image is null && (Files is null || Files.Count == 0);
}

/// <summary>Raw Win32 clipboard access with retries (other apps often hold the clipboard for a few ms).</summary>
internal static class ClipboardIO
{
    public const int MaxFormatBytes = 64 * 1024 * 1024;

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

    // ------------------------------------------------------------------ reading

    /// <summary>
    /// Reads the formats ClipFox records. Ignore markers are evaluated first, so password-manager data is never
    /// copied into our memory. Returns null when the clipboard couldn't be opened.
    /// </summary>
    public static ClipboardSnapshot? Read(IntPtr hwnd, long maxTotalBytes, bool readRich, bool stopAtIgnoreMarkers = true)
    {
        if (!TryOpen(hwnd)) return null;
        var snap = new ClipboardSnapshot();
        try
        {
            snap.Owner = Native.GetClipboardOwner();
            uint f = 0;
            int guard = 0;
            while ((f = Native.EnumClipboardFormats(f)) != 0 && guard++ < 4096) snap.Formats.Add(f);

            snap.HasMarker = snap.Formats.Contains(ClipFormats.Marker);
            if (snap.HasMarker) snap.IgnoreReason = "own write";
            else if (snap.Formats.Contains(ClipFormats.ExcludeFromMonitor)) snap.IgnoreReason = "ExcludeClipboardContentFromMonitorProcessing";
            else if (snap.Formats.Contains(ClipFormats.ViewerIgnore)) snap.IgnoreReason = "Clipboard Viewer Ignore";
            else if (snap.Formats.Contains(ClipFormats.CanIncludeInHistory) && ReadDword(ClipFormats.CanIncludeInHistory) == 0)
                snap.IgnoreReason = "CanIncludeInClipboardHistory=0";
            else if (snap.Formats.Contains(ClipFormats.CanUploadToCloud) && ReadDword(ClipFormats.CanUploadToCloud) == 0)
                snap.IgnoreReason = "CanUploadToCloudClipboard=0";
            // The monitor never copies ignored content into memory; explicit user actions (text-only paste) may.
            if (snap.IgnoreReason is not null && stopAtIgnoreMarkers) return snap;

            long cap = maxTotalBytes > 0 ? Math.Min(maxTotalBytes, MaxFormatBytes) : MaxFormatBytes;

            if (snap.Formats.Contains(Native.CF_HDROP)) snap.Files = ReadFileDrop();
            if (snap.Formats.Contains(Native.CF_UNICODETEXT))
            {
                var b = ReadBytes(Native.CF_UNICODETEXT, cap, snap);
                if (b is not null) snap.Text = DecodeUtf16(b);
            }
            if (readRich && snap.Formats.Contains(ClipFormats.Rtf)) snap.Rtf = TrimNulls(ReadBytes(ClipFormats.Rtf, cap, snap));
            if (readRich && snap.Formats.Contains(ClipFormats.Html)) snap.HtmlCf = TrimNulls(ReadBytes(ClipFormats.Html, cap, snap));
            if (snap.Formats.Contains(ClipFormats.Png)) snap.Png = ReadBytes(ClipFormats.Png, cap, snap);
            if (snap.Png is null)
            {
                if (snap.Formats.Contains(Native.CF_DIBV5)) snap.Dib = ReadBytes(Native.CF_DIBV5, cap, snap);
                if (snap.Dib is null && snap.Formats.Contains(Native.CF_DIB)) snap.Dib = ReadBytes(Native.CF_DIB, cap, snap);
            }
            return snap;
        }
        finally { Native.CloseClipboard(); }
    }

    /// <summary>True when the clipboard currently carries ClipFox's own marker (used by the self-test).</summary>
    public static bool HasMarker() => Native.IsClipboardFormatAvailable(ClipFormats.Marker);

    private static uint? ReadDword(uint format)
    {
        var b = ReadBytes(format, 64, null);
        return b is { Length: >= 4 } ? BitConverter.ToUInt32(b, 0) : null;
    }

    private static byte[]? ReadBytes(uint format, long cap, ClipboardSnapshot? snap)
    {
        if (!ClipFormats.IsHGlobalFormat(format)) return null;
        var h = Native.GetClipboardData(format);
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

    private static IntPtr ToHGlobal(byte[] data)
    {
        var h = Native.GlobalAlloc(Native.GMEM_MOVEABLE | Native.GMEM_ZEROINIT, (UIntPtr)Math.Max(1, data.Length));
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var p = Native.GlobalLock(h);
        if (p == IntPtr.Zero) { Native.GlobalFree(h); return IntPtr.Zero; }
        try { if (data.Length > 0) Marshal.Copy(data, 0, p, data.Length); }
        finally { Native.GlobalUnlock(h); }
        return h;
    }

    private static byte[] Utf16Z(string s)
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
        if (!TryOpen(hwnd)) return null;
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
        if (!TryOpen(hwnd)) return;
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
