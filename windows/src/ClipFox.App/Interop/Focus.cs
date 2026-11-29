using System.Runtime.InteropServices;

namespace ClipFox.App.Interop;

/// <summary>Foreground-window and synthetic-keyboard helpers used by paste and the popup.</summary>
internal static class WinFocus
{
    /// <summary>
    /// Brings <paramref name="hwnd"/> to the foreground. Windows only lets the foreground process (or one that got
    /// the last input) do this, so if the plain call fails we attach to the current foreground thread's input
    /// queue and tap ALT (which grants foreground rights), then retry.
    /// </summary>
    public static bool ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;
        if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        if (Native.GetForegroundWindow() == hwnd) return true;
        if (Native.SetForegroundWindow(hwnd) && Native.GetForegroundWindow() == hwnd) return true;

        uint self = Native.GetCurrentThreadId();
        var fg = Native.GetForegroundWindow();
        uint fgThread = fg == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(fg, out _);
        uint targetThread = Native.GetWindowThreadProcessId(hwnd, out _);
        bool attachedFg = false, attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != self) attachedFg = Native.AttachThreadInput(self, fgThread, true);
            if (targetThread != 0 && targetThread != self && targetThread != fgThread) attachedTarget = Native.AttachThreadInput(self, targetThread, true);

            // ALT tap: an ALT key-up/down pair is enough for the foreground lock to be released for us.
            // Only if ALT isn't physically held (otherwise we'd release the user's key).
            if (!Native.IsKeyDown(Native.VK_MENU))
            {
                Native.keybd_event((byte)Native.VK_MENU, 0, Native.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
                Native.keybd_event((byte)Native.VK_MENU, 0, Native.KEYEVENTF_EXTENDEDKEY | Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            Native.BringWindowToTop(hwnd);
            Native.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) Native.AttachThreadInput(self, targetThread, false);
            if (attachedFg) Native.AttachThreadInput(self, fgThread, false);
        }
        return Native.GetForegroundWindow() == hwnd;
    }

    /// <summary>Top-level window of <paramref name="hwnd"/> (so we restore the real app window, not a child).</summary>
    public static IntPtr TopLevel(IntPtr hwnd) => hwnd == IntPtr.Zero ? hwnd : Native.GetAncestor(hwnd, Native.GA_ROOT) is var r && r != IntPtr.Zero ? r : hwnd;

    private static Native.INPUT Key(ushort vk, bool up)
    {
        uint scan = Native.MapVirtualKey(vk, Native.MAPVK_VK_TO_VSC);
        uint flags = up ? Native.KEYEVENTF_KEYUP : 0;
        if (vk is Native.VK_RCONTROL or Native.VK_RMENU or Native.VK_RWIN or Native.VK_LWIN) flags |= Native.KEYEVENTF_EXTENDEDKEY;
        return new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = (ushort)scan, dwFlags = flags } },
        };
    }

    /// <summary>Releases modifier keys the user is still holding (e.g. Shift from Shift+Enter, Ctrl from Ctrl+1).</summary>
    public static int ReleaseHeldModifiers()
    {
        var list = new List<Native.INPUT>();
        foreach (var vk in new[] { Native.VK_LSHIFT, Native.VK_RSHIFT, Native.VK_LCONTROL, Native.VK_RCONTROL,
                     Native.VK_LMENU, Native.VK_RMENU, Native.VK_LWIN, Native.VK_RWIN })
        {
            if (Native.IsKeyDown(vk)) list.Add(Key((ushort)vk, up: true));
        }
        if (list.Count == 0) return 0;
        return (int)Native.SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<Native.INPUT>());
    }

    /// <summary>Ctrl+V (or Ctrl+&lt;vk&gt;). Returns false when SendInput was blocked (UIPI: target runs elevated).</summary>
    public static bool SendCtrlKey(ushort vk = (ushort)Native.VK_V)
    {
        var inputs = new[]
        {
            Key((ushort)Native.VK_LCONTROL, false),
            Key(vk, false),
            Key(vk, true),
            Key((ushort)Native.VK_LCONTROL, true),
        };
        uint sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
        return sent == inputs.Length;
    }

    /// <summary>Caret position (screen pixels) of the foreground thread, if it exposes a system caret.</summary>
    public static Native.POINT? CaretPosition(IntPtr foreground)
    {
        if (foreground == IntPtr.Zero) return null;
        uint tid = Native.GetWindowThreadProcessId(foreground, out _);
        var info = Native.GUITHREADINFO.Create();
        if (!Native.GetGUIThreadInfo(tid, ref info) || info.hwndCaret == IntPtr.Zero) return null;
        var pt = new Native.POINT(info.rcCaret.Left, info.rcCaret.Bottom);
        if (!Native.ClientToScreen(info.hwndCaret, ref pt)) return null;
        if (pt.X == 0 && pt.Y == 0) return null;
        return pt;
    }

    public static Native.POINT CursorPosition() => Native.GetCursorPos(out var p) ? p : new Native.POINT(0, 0);

    /// <summary>Work area (physical pixels) of the monitor containing <paramref name="pt"/>.</summary>
    public static Native.RECT WorkAreaAt(Native.POINT pt)
    {
        var mon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        var mi = Native.MONITORINFO.Create();
        if (mon != IntPtr.Zero && Native.GetMonitorInfo(mon, ref mi)) return mi.rcWork;
        var wa = System.Windows.SystemParameters.WorkArea;
        return new Native.RECT((int)wa.Left, (int)wa.Top, (int)wa.Right, (int)wa.Bottom);
    }

    public static uint DpiAt(Native.POINT pt)
    {
        try
        {
            var mon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero && Native.GetDpiForMonitor(mon, 0, out var x, out _) == 0 && x > 0) return x;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return 96;
    }

    /// <summary>All monitors' work areas (physical pixels).</summary>
    public static List<Native.RECT> MonitorWorkAreas()
    {
        var list = new List<Native.RECT>();
        Native.MonitorEnumProc proc = (IntPtr h, IntPtr hdc, ref Native.RECT r, IntPtr d) =>
        {
            var mi = Native.MONITORINFO.Create();
            if (Native.GetMonitorInfo(h, ref mi)) list.Add(mi.rcWork);
            return true;
        };
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
        GC.KeepAlive(proc);
        return list;
    }
}
