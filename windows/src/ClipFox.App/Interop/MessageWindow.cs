using System.Windows.Interop;

namespace ClipFox.App.Interop;

/// <summary>
/// Hidden message-only window (HWND_MESSAGE parent) owned by the UI thread. Receives WM_CLIPBOARDUPDATE, WM_HOTKEY
/// and anything else a service subscribes to. Message-only windows are never shown and never get focus.
/// </summary>
internal sealed class MessageWindow : IDisposable
{
    public delegate bool MessageHandler(int msg, IntPtr wParam, IntPtr lParam);

    private readonly HwndSource _source;
    private readonly List<MessageHandler> _handlers = new();
    private bool _disposed;

    public IntPtr Handle => _source.Handle;

    public MessageWindow(string name = "ClipFoxMessageWindow")
    {
        var p = new HwndSourceParameters(name)
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            ParentWindow = Native.HWND_MESSAGE,
        };
        _source = new HwndSource(p);
        _source.AddHook(Hook);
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
        try { _source.RemoveHook(Hook); _source.Dispose(); } catch { }
    }
}
