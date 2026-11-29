using System.Security.Principal;
using System.Threading;

namespace ClipFox.App.Infrastructure;

/// <summary>
/// One ClipFox per user: a named mutex in the session namespace, keyed by the user's SID. A second launch sets a
/// named event; the first instance waits on it and opens Quick Paste.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private RegisteredWaitHandle? _wait;
    private readonly bool _owned;

    public bool IsFirstInstance => _owned;

    private SingleInstance(Mutex mutex, bool owned, EventWaitHandle activate)
    {
        _mutex = mutex; _owned = owned; _activate = activate;
    }

    private static string Suffix()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        return sid.Replace('\\', '_');
    }

    public static SingleInstance Acquire()
    {
        var suffix = Suffix();
        var mutex = new Mutex(initiallyOwned: true, $"Local\\ClipFox.SingleInstance.{suffix}", out var createdNew);
        bool owned = createdNew;
        if (!createdNew)
        {
            // The previous owner may have crashed (abandoned mutex): try to take it over.
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
        }
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\ClipFox.Activate.{suffix}");
        return new SingleInstance(mutex, owned, ev);
    }

    /// <summary>Second instance: ask the running one to open Quick Paste (and let it take the foreground).</summary>
    public void SignalFirstInstance()
    {
        try
        {
            Interop.Native.AllowSetForegroundWindow(Interop.Native.ASFW_ANY);
            _activate.Set();
        }
        catch (Exception ex) { Log.Warn($"Could not signal running instance: {ex.GetType().Name}"); }
    }

    /// <summary>First instance: invoke <paramref name="onActivate"/> (thread pool) whenever a second launch signals.</summary>
    public void ListenForActivation(Action onActivate)
    {
        _wait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, timedOut) =>
        {
            if (!timedOut) onActivate();
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        try { _wait?.Unregister(null); } catch { }
        try { if (_owned) _mutex.ReleaseMutex(); } catch { }
        _mutex.Dispose();
        _activate.Dispose();
    }
}
