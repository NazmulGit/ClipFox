using System.Runtime.InteropServices;
using System.Text;
using ClipFox.App.Infrastructure;

namespace ClipFox.App.Services;

/// <summary>
/// The last capture decisions of the clipboard monitor (format names, retries, decoder and outcome only — never
/// contents), shown on Settings › Diagnostics, copied by "Copy report" and written to the log at Info level.
/// </summary>
internal static class CaptureDiagnostics
{
    public const int Capacity = 30;

    public sealed record Entry(DateTime Time, string Trigger, string Formats, string Decision, IReadOnlyList<string> Details)
    {
        public override string ToString()
        {
            var sb = new StringBuilder($"{Time:HH:mm:ss.fff}  {Decision}  [{Trigger}]");
            if (Formats.Length > 0) sb.Append("  formats: ").Append(Formats);
            foreach (var d in Details) sb.Append(Environment.NewLine).Append("              · ").Append(d);
            return sb.ToString();
        }
    }

    private static readonly object Gate = new();
    private static readonly LinkedList<Entry> Entries = new();

    /// <summary>Clipboard changes seen through WM_CLIPBOARDUPDATE / through sequence-number polling.</summary>
    public static long ListenerEvents, PollEvents;
    /// <summary>Decisions recorded since start (the list keeps only the last <see cref="Capacity"/>).</summary>
    public static long Total;
    /// <summary>Since start: reads that had to wait for another app to close the clipboard / that were repeated
    /// because delayed-rendered data wasn't ready / captures re-queued because the clipboard stayed busy.</summary>
    public static long BusyWaits, ContentRetries, BusyRequeues;

    public static event Action? Changed;

    public static void Record(string trigger, string formats, string decision, IReadOnlyList<string>? details = null)
    {
        var e = new Entry(DateTime.Now, trigger, formats, decision, details?.ToArray() ?? []);
        lock (Gate)
        {
            Entries.AddFirst(e);
            Total++;
            while (Entries.Count > Capacity) Entries.RemoveLast();
        }
        // G7 R4: custom clipboard format names stay in the on-screen list only; the log gets standard names + <format>.
        // G7 R7: decision and notes are redacted too (source-app exe names, file names, paths); the on-screen list keeps them.
        Log.Info(LogRedact.Text($"Capture: {decision} [{trigger}]" + (formats.Length > 0 ? $" formats: {LogRedact.Formats(formats)}" : "")
                 + (e.Details.Count > 0 ? " | " + string.Join(" | ", e.Details) : "")));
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
        BusyWaits = 0;
        ContentRetries = 0;
        BusyRequeues = 0;
    }

    /// <summary>
    /// Plain-text report for support: version, OS, change detection, capture settings that affect decisions, counters
    /// and the recent decisions with their retry / decoder notes. Contains format names and outcomes only — never clip
    /// contents, app lists or file names.
    /// </summary>
    public static string Report(string detection)
    {
        var sb = new StringBuilder();
        var ver = typeof(CaptureDiagnostics).Assembly.GetName().Version;
        sb.AppendLine($"ClipFox {ver?.ToString(3)} clipboard diagnostics report");
        sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"System: {RuntimeInformation.OSDescription} · {RuntimeInformation.ProcessArchitecture}");
        sb.AppendLine($"Change detection: {detection}");
        sb.AppendLine($"Changes seen: {Interlocked.Read(ref ListenerEvents)} by the listener, {Interlocked.Read(ref PollEvents)} by polling; " +
                      $"decisions: {Interlocked.Read(ref Total)}");
        sb.AppendLine($"Contention: {Interlocked.Read(ref BusyWaits)} reads waited for another app, " +
                      $"{Interlocked.Read(ref ContentRetries)} reads repeated for delayed rendering, " +
                      $"{Interlocked.Read(ref BusyRequeues)} captures re-queued while the clipboard was busy");
        try
        {
            var s = AppServices.Settings;
            var u = AppServices.Ui;
            sb.AppendLine($"Settings: recording {(s.ConnectedToClipboard ? "on" : "off")}, wait after copy {u.CaptureDebounceMs} ms, " +
                          $"rich formats {(u.KeepRichFormats ? "kept" : "dropped")}, " +
                          $"max clip size {(s.MaxClipSizeBytes > 0 ? $"{s.MaxClipSizeBytes / (1024 * 1024)} MB" : "none")}, " +
                          $"skip 'don't show in clipboard history' copies {(u.SkipNoHistoryCopies ? "on (stricter than other clipboard managers)" : "off")}, " +
                          $"ignore list {(string.IsNullOrWhiteSpace(s.ExcludeApps) ? "empty" : "set")}, " +
                          $"record-only list {(string.IsNullOrWhiteSpace(u.IncludeApps) ? "empty" : "set")}, " +
                          $"copy rules {s.CopyRules?.Count ?? 0}");
        }
        catch { }
        sb.AppendLine();
        var recent = Recent();
        sb.AppendLine(recent.Count == 0 ? "No clipboard changes seen since ClipFox started." : $"Last {recent.Count} decisions (newest first):");
        foreach (var e in recent) sb.AppendLine(LogRedact.Text(e.ToString())); // G7 R4: the copied report is redacted like the log
        return sb.ToString();
    }
}
