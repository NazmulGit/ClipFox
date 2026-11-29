using ClipFox.App.Infrastructure;

namespace ClipFox.App.Services;

/// <summary>
/// The last capture decisions of the clipboard monitor (format names and outcome only, never contents), shown in
/// Settings › Advanced › Clipboard diagnostics and written to the log at Info level.
/// </summary>
internal static class CaptureDiagnostics
{
    public const int Capacity = 30;

    public sealed record Entry(DateTime Time, string Trigger, string Formats, string Decision)
    {
        public override string ToString() =>
            $"{Time:HH:mm:ss.fff}  {Decision}  [{Trigger}]" + (Formats.Length > 0 ? $"  formats: {Formats}" : "");
    }

    private static readonly object Gate = new();
    private static readonly LinkedList<Entry> Entries = new();

    /// <summary>Clipboard changes seen through WM_CLIPBOARDUPDATE / through sequence-number polling.</summary>
    public static long ListenerEvents, PollEvents;
    /// <summary>Decisions recorded since start (the list keeps only the last <see cref="Capacity"/>).</summary>
    public static long Total;

    public static event Action? Changed;

    public static void Record(string trigger, string formats, string decision)
    {
        var e = new Entry(DateTime.Now, trigger, formats, decision);
        lock (Gate)
        {
            Entries.AddFirst(e);
            Total++;
            while (Entries.Count > Capacity) Entries.RemoveLast();
        }
        Log.Info($"Capture: {decision} [{trigger}]" + (formats.Length > 0 ? $" formats: {formats}" : ""));
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>Newest first.</summary>
    public static IReadOnlyList<Entry> Recent()
    {
        lock (Gate) return Entries.ToList();
    }

    public static Entry? Latest()
    {
        lock (Gate) return Entries.First?.Value;
    }

    public static void Clear()
    {
        lock (Gate) { Entries.Clear(); Total = 0; }
        ListenerEvents = 0;
        PollEvents = 0;
    }
}
