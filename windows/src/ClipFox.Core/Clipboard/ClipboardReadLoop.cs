// Opening the clipboard while another app holds it, and re-reading while delayed-rendered data is not ready. Moved
// from the app's ClipboardIO so the waits, retries and counters are covered by Core tests (virtual clock); the app
// passes thin Win32 calls (OpenClipboard, CloseClipboard, GetClipboardSequenceNumber, Sleep).
namespace ClipFox.Core;

/// <summary>The clipboard as the read loop needs it (the app: Win32; tests: a fake with a virtual clock).</summary>
public interface IClipboardAccess
{
    /// <summary>One OpenClipboard attempt.</summary>
    bool TryOpen();
    void Close();
    uint SequenceNumber();
    /// <summary>Who holds the clipboard right now (diagnostics).</summary>
    string Holder();
    void Sleep(int ms);
    long NowMs { get; }
    /// <summary>Reads the snapshot while the clipboard is open.</summary>
    ClipboardSnapshot ReadOpen(ClipboardReadOptions o);
}

/// <summary>Busy / retry counters of reads (shown in the capture diagnostics).</summary>
public sealed class ReadCounters
{
    public int OpenRetries, BusyWaits, BusyGiveUps, ContentRetries, GaveUp, ChangedWhileWaiting;
}

public static class ClipboardReadLoop
{
    /// <summary>Retry delays of a whole read whose delayed-rendered data wasn't ready (ms).</summary>
    public static readonly int[] ContentRetryDelaysMs = [150, 300, 600, 1200];

    /// <summary>Quick open: up to <paramref name="attempts"/> tries (10 ms, then 40 ms apart; about 0.5 s).</summary>
    public static bool TryOpen(IClipboardAccess a, int attempts = 12)
    {
        for (int i = 0; i < attempts; i++)
        {
            if (a.TryOpen()) return true;
            a.Sleep(i < 4 ? 10 : 40);
        }
        return false;
    }

    /// <summary>
    /// Opens the clipboard, waiting up to <paramref name="budgetMs"/> with backoff (10, 20, 40, 80, then 100 ms) while
    /// another app — typically a second clipboard manager reading the same copy — holds it. Notes who held it and for
    /// how long. Caller must <see cref="IClipboardAccess.Close"/> when this returns true.
    /// </summary>
    public static bool TryOpenPatient(IClipboardAccess a, int budgetMs, Action<string>? note, ReadCounters? counters = null)
    {
        if (a.TryOpen()) return true;
        long start = a.NowMs;
        string holder = a.Holder();
        int retries = 0;
        while (true)
        {
            a.Sleep(retries < 4 ? 10 << retries : 100);
            retries++;
            if (counters is not null) counters.OpenRetries++;
            if (a.TryOpen())
            {
                if (counters is not null) counters.BusyWaits++;
                note?.Invoke($"clipboard was held by {holder}; opened after {a.NowMs - start} ms ({retries} open retries)");
                return true;
            }
            if (a.NowMs - start >= budgetMs)
            {
                if (counters is not null) counters.BusyGiveUps++;
                note?.Invoke($"clipboard still held by {a.Holder()} after {a.NowMs - start} ms ({retries} open retries)");
                return false;
            }
        }
    }

    /// <summary>
    /// Opens, reads and closes. In patient mode a read whose delayed-rendered data isn't ready yet is repeated
    /// (<see cref="ContentRetryDelaysMs"/>); when the clipboard changed meanwhile, the newer content is what gets read.
    /// Ignored copies (ClipFox's own writes, privacy markers) are never retried. Null when the clipboard couldn't be opened.
    /// </summary>
    public static ClipboardSnapshot? Read(IClipboardAccess a, ClipboardReadOptions o, bool patient, int openBudgetMs, ReadCounters? counters = null)
    {
        int attempts = patient ? 1 + ContentRetryDelaysMs.Length : 1;
        ClipboardSnapshot? snap = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0 && snap is not null)
            {
                int delay = ContentRetryDelaysMs[attempt - 1];
                if (counters is not null) counters.ContentRetries++;
                o.Note?.Invoke($"retry {attempt}/{ContentRetryDelaysMs.Length} in {delay} ms: {snap.IncompleteReason(o.ReadRich)}");
                a.Sleep(delay);
                if (a.SequenceNumber() != snap.Sequence)
                {
                    if (counters is not null) counters.ChangedWhileWaiting++;
                    o.Note?.Invoke("the clipboard changed while waiting: reading the newer content");
                }
            }
            bool opened = patient ? TryOpenPatient(a, openBudgetMs, o.Note, counters) : TryOpen(a);
            if (!opened)
            {
                if (snap is null) return null;
                o.Note?.Invoke("could not reopen the clipboard for the retry: keeping what was read");
                break;
            }
            ClipboardSnapshot current;
            try { current = a.ReadOpen(o); }
            finally { a.Close(); }
            current.ReadAttempts = attempt + 1;
            snap = current;
            if (snap.IgnoreReason is not null) return snap;
            if (snap.IncompleteReason(o.ReadRich) is null) break;
            if (attempt == attempts - 1)
            {
                if (counters is not null) counters.GaveUp++;
                o.Note?.Invoke($"gave up waiting after {attempts} reads: {snap.IncompleteReason(o.ReadRich)}");
            }
        }
        return snap;
    }
}
