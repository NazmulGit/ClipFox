// ScreenCapture.cs — freezes every monitor at hotkey time (GDI BitBlt from the screen DC with CAPTUREBLT, physical
// pixels, Per-Monitor-V2), optional cursor, and the top-level window list for window mode.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static ClipFox.App.Screenshot.ScreenshotNative;

namespace ClipFox.App.Screenshot;

/// <summary>One frozen monitor: physical bounds in virtual-desktop pixels and its BGRA pixels (alpha forced to 255).</summary>
internal sealed class MonitorSnapshot
{
    public required IntPtr Handle { get; init; }
    /// <summary>Physical pixels, virtual-desktop coordinates.</summary>
    public required Int32Rect Bounds { get; init; }
    public required Int32Rect WorkArea { get; init; }
    public required uint Dpi { get; init; }
    public required bool IsPrimary { get; init; }
    public required byte[] Pixels { get; init; }
    public int Width => Bounds.Width;
    public int Height => Bounds.Height;
    public int Stride => Width * 4;
    /// <summary>Monitor DPI scale (1.0 = 96 DPI).</summary>
    public double Scale => Dpi / 96.0;

    BitmapSource? _bitmap;
    /// <summary>Frozen Bgra32 bitmap at 96 DPI (1 bitmap unit = 1 physical pixel).</summary>
    public BitmapSource Bitmap => _bitmap ??= MakeBitmap(Pixels, Width, Height, Stride);

    public static BitmapSource MakeBitmap(byte[] bgra, int w, int h, int stride)
    {
        var b = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
        b.Freeze();
        return b;
    }

    public bool Contains(int x, int y) => x >= Bounds.X && y >= Bounds.Y && x < Bounds.X + Bounds.Width && y < Bounds.Y + Bounds.Height;

    /// <summary>Colour at a pixel relative to the monitor (clamped), as 0xRRGGBB.</summary>
    public int ColorAt(int x, int y)
    {
        x = Math.Clamp(x, 0, Width - 1);
        y = Math.Clamp(y, 0, Height - 1);
        var i = y * Stride + x * 4;
        return (Pixels[i + 2] << 16) | (Pixels[i + 1] << 8) | Pixels[i];
    }

    /// <summary>Independent copy of a pixel rectangle (relative to the monitor), clipped to it. Null when empty.</summary>
    public BitmapSource? Crop(Int32Rect r)
    {
        var c = Clip(r);
        if (c.Width <= 0 || c.Height <= 0) return null;
        return MakeBitmap(CropPixels(c), c.Width, c.Height, c.Width * 4);
    }

    public byte[] CropPixels(Int32Rect c)
    {
        var dst = new byte[c.Width * c.Height * 4];
        for (var row = 0; row < c.Height; row++)
            Buffer.BlockCopy(Pixels, (c.Y + row) * Stride + c.X * 4, dst, row * c.Width * 4, c.Width * 4);
        return dst;
    }

    public Int32Rect Clip(Int32Rect r)
    {
        var x0 = Math.Clamp(r.X, 0, Width);
        var y0 = Math.Clamp(r.Y, 0, Height);
        var x1 = Math.Clamp(r.X + r.Width, 0, Width);
        var y1 = Math.Clamp(r.Y + r.Height, 0, Height);
        return new Int32Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }
}

/// <summary>A visible top-level window for window mode, physical virtual-desktop pixels.</summary>
internal sealed record WindowInfo(IntPtr Handle, Int32Rect Bounds, string Title);

internal static class ScreenCapture
{
    sealed record MonitorDesc(IntPtr Handle, RECT Bounds, RECT Work, bool Primary);

    public static List<(IntPtr Handle, Int32Rect Bounds, Int32Rect Work, bool Primary, uint Dpi)> Monitors()
    {
        var list = new List<MonitorDesc>();
        MonitorEnumProc proc = (IntPtr h, IntPtr hdc, ref RECT rect, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
            if (GetMonitorInfo(h, ref mi) && mi.rcMonitor.Width > 0 && mi.rcMonitor.Height > 0)
                list.Add(new MonitorDesc(h, mi.rcMonitor, mi.rcWork, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0));
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
        GC.KeepAlive(proc);
        return list.Select(m => (m.Handle, ToRect(m.Bounds), ToRect(m.Work), m.Primary, DpiForMonitor(m.Handle))).ToList();
    }

    static Int32Rect ToRect(RECT r) => new(r.Left, r.Top, Math.Max(0, r.Width), Math.Max(0, r.Height));

    /// <summary>Freezes every monitor. Returns an empty list when nothing could be captured (e.g. secure desktop).</summary>
    public static List<MonitorSnapshot> CaptureAll(bool includeCursor)
    {
        EnsurePerMonitorV2();
        var result = new List<MonitorSnapshot>();
        var monitors = Monitors();
        if (monitors.Count == 0) return result;

        CURSORINFO? cursor = null;
        if (includeCursor)
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (GetCursorInfo(ref ci) && (ci.flags & CURSOR_SHOWING) != 0 && ci.hCursor != IntPtr.Zero) cursor = ci;
        }

        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return result;
        try
        {
            foreach (var m in monitors)
            {
                try
                {
                    var px = CaptureRect(screen, m.Bounds, cursor);
                    if (px is null) continue;
                    result.Add(new MonitorSnapshot
                    {
                        Handle = m.Handle, Bounds = m.Bounds, WorkArea = m.Work, Dpi = m.Dpi, IsPrimary = m.Primary, Pixels = px,
                    });
                }
                catch (Exception e) when (e is OutOfMemoryException or OverflowException or ArgumentException)
                {
                    Debug.WriteLine("ClipFox capture: monitor skipped: " + e.Message);
                }
            }
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screen);
        }
        return result;
    }

    /// <summary>BitBlt of one physical rectangle into a top-down 32-bit DIB section; BGRA with alpha forced to 255.</summary>
    static byte[]? CaptureRect(IntPtr screen, Int32Rect r, CURSORINFO? cursor)
    {
        if (r.Width <= 0 || r.Height <= 0 || (long)r.Width * r.Height > 300_000_000L / 4) return null;
        var mem = CreateCompatibleDC(screen);
        if (mem == IntPtr.Zero) return null;
        var bmi = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = r.Width, biHeight = -r.Height, biPlanes = 1, biBitCount = 32, biCompression = BI_RGB,
        };
        var dib = CreateDIBSection(screen, ref bmi, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            DeleteDC(mem);
            return null;
        }
        var old = SelectObject(mem, dib);
        try
        {
            if (!BitBlt(mem, 0, 0, r.Width, r.Height, screen, r.X, r.Y, SRCCOPY | CAPTUREBLT)) return null;
            if (cursor is { } c) DrawCursor(mem, c, r);
            GdiFlush();
            var size = r.Width * r.Height * 4;
            var px = new byte[size];
            Marshal.Copy(bits, px, 0, size);
            for (var i = 3; i < size; i += 4) px[i] = 255;
            return px;
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(dib);
            DeleteDC(mem);
        }
    }

    static void DrawCursor(IntPtr mem, CURSORINFO c, Int32Rect r)
    {
        var x = c.ptScreenPos.X;
        var y = c.ptScreenPos.Y;
        if (x < r.X - 64 || y < r.Y - 64 || x > r.X + r.Width + 64 || y > r.Y + r.Height + 64) return;
        var icon = CopyIcon(c.hCursor);
        if (icon == IntPtr.Zero) return;
        try
        {
            int hx = 0, hy = 0;
            if (GetIconInfo(icon, out var info))
            {
                hx = info.xHotspot;
                hy = info.yHotspot;
                if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
                if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
            }
            DrawIconEx(mem, x - hx - r.X, y - hy - r.Y, icon, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        }
        finally
        {
            DestroyIcon(icon);
        }
    }

    public static (int X, int Y) CursorPosition()
    {
        EnsurePerMonitorV2();
        return GetCursorPos(out var p) ? (p.X, p.Y) : (0, 0);
    }

    /// <summary>Snapshot containing the cursor (nearest/primary as fallback).</summary>
    public static MonitorSnapshot? UnderCursor(IReadOnlyList<MonitorSnapshot> snaps)
    {
        if (snaps.Count == 0) return null;
        var (x, y) = CursorPosition();
        return snaps.FirstOrDefault(s => s.Contains(x, y)) ?? snaps.FirstOrDefault(s => s.IsPrimary) ?? snaps[0];
    }

    // ───────────── window list ─────────────

    static readonly HashSet<string> SkipClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "SHELLDLL_DefView", "Windows.UI.Core.CoreWindow", "ForegroundStaging", "MultitaskingViewFrame",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
    };

    /// <summary>Visible, non-cloaked, non-minimised top-level windows of other processes, front to back (EnumWindows z-order),
    /// with their DWM extended frame bounds (no invisible resize borders).</summary>
    public static List<WindowInfo> Windows()
    {
        EnsurePerMonitorV2();
        var own = (uint)Environment.ProcessId;
        var list = new List<WindowInfo>();
        var cls = new char[256];
        var title = new char[256];
        EnumWindowsProc proc = (hwnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out var pid);
                if (pid == own) return true;
                if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((ex & WS_EX_TRANSPARENT) != 0) return true; // click-through overlays (game bars, notifications)
                var n = GetClassName(hwnd, cls, cls.Length);
                var className = n > 0 ? new string(cls, 0, n) : "";
                if (SkipClasses.Contains(className)) return true;
                var t = GetWindowText(hwnd, title, title.Length);
                var text = t > 0 ? new string(title, 0, t) : "";
                if (text.Length == 0 && (ex & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0 && className != "Shell_TrayWnd" && className != "Shell_SecondaryTrayWnd")
                    return true;
                RECT r;
                if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf<RECT>()) != 0 || r.Width <= 0 || r.Height <= 0)
                    if (!GetWindowRect(hwnd, out r)) return true;
                if (r.Width < 8 || r.Height < 8) return true;
                list.Add(new WindowInfo(hwnd, new Int32Rect(r.Left, r.Top, r.Width, r.Height), text));
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
            return list.Count < 1000;
        };
        EnumWindows(proc, IntPtr.Zero);
        GC.KeepAlive(proc);
        return list;
    }
}
