using System.Threading;
using System.Windows.Threading;
using ClipFox.App.Interop;

namespace ClipFox.App.Services;

/// <summary>
/// A dedicated STA thread with its own dispatcher and hidden window. The clipboard monitor reads the clipboard
/// (OpenClipboard with a real window handle) and converts images (WIC) here, so neither runs on a thread-pool MTA
/// thread nor blocks the UI thread.
/// </summary>
internal sealed class StaWorker : IDisposable
{
    private readonly Thread _thread;
    private Dispatcher? _dispatcher;
    private Exception? _startError;

    /// <summary>The worker's hidden window (owner for OpenClipboard).</summary>
    public IntPtr Hwnd { get; private set; }

    public StaWorker(string name)
    {
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            MessageWindow? window = null;
            try
            {
                _dispatcher = Dispatcher.CurrentDispatcher;
                window = new MessageWindow(name);
                Hwnd = window.Handle;
            }
            catch (Exception ex) { _startError = ex; }
            finally { ready.Set(); }
            if (_startError is not null) return;
            try { Dispatcher.Run(); }
            finally { window?.Dispose(); }
        })
        { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
        if (_startError is not null) throw new InvalidOperationException($"{name} could not start", _startError);
    }

    public Task<T> Run<T>(Func<T> work) =>
        _dispatcher is { HasShutdownStarted: false } d
            ? d.InvokeAsync(work, DispatcherPriority.Normal).Task
            : Task.FromException<T>(new ObjectDisposedException(nameof(StaWorker)));

    public void Dispose()
    {
        try { _dispatcher?.InvokeShutdown(); } catch { }
    }
}
