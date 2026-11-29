using System.Windows.Interop;

namespace ClipFox.App.Interop;

/// <summary>
/// Hidden window owned by the creating thread. Receives WM_CLIPBOARDUPDATE, WM_HOTKEY and anything else a service
/// subscribes to. It is a real top-level tool window (WS_POPUP, WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) that is never
/// shown, rather than a message-only (HWND_MESSAGE) window: top-level windows are what every clipboard listener and
/// hotkey owner on Windows is tested with, and a never-shown tool window has no taskbar / Alt+Tab entry and never
/// takes focus.
/// </summary>
internal sealed class MessageWindow : IDisposable
{
    public delegate bool MessageHandler(int msg, IntPtr wParam, IntPtr lParam);

    private const int WS_POPUP = unchecked((int)0x80000000);

    private readonly HwndSource _source;
    private readonly HwndSourceHook _hook;   // kept in a field: the window must never lose its hook
    private readonly List<MessageHandler> _handlers = new();
    private bool _disposed;

    public IntPtr Handle => _source.Handle;

    public MessageWindow(string name = "ClipFoxMessageWindow")
    {
        var p = new HwndSourceParameters(name)
        {
            Width = 0,
            Height = 0,
            PositionX = -32000,
            PositionY = -32000,
            WindowStyle = WS_POPUP,
            ExtendedWindowStyle = (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE),
            ParentWindow = IntPtr.Zero,
        };
        _source = new HwndSource(p);
        _hook = Hook;
        _source.AddHook(_hook);
    }

    public void Subscribe(MessageHandler handler) => _handlers.Add(handler);
    public void Unsubscribe(MessageHandler handler) => _handlers.Remove(handler);

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Copy: handlers may unsubscribe while running.
        foreach (var h in _handlers.ToArray())
        {
            try
            {
                if (h(msg, wParam, lParam)) { handled = true; break; }
            }
            catch (Exception ex)
            {
                Infrastructure.Log.Error("Message handler failed", ex);
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _source.RemoveHook(_hook); _source.Dispose(); } catch { }
    }
}
