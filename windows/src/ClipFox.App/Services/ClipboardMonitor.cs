using System.Text;
using System.Threading;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>
/// Clipboard listener: AddClipboardFormatListener on the hidden window → WM_CLIPBOARDUPDATE → debounce → read on a
/// dedicated STA thread (clipboard opened with that thread's window, with retries) → convert → ClipStore.AddClip →
/// retention (debounced). A 500 ms GetClipboardSequenceNumber poll backs up the listener, so a lost or undelivered
/// WM_CLIPBOARDUPDATE never means a lost copy. Every decision is recorded in <see cref="CaptureDiagnostics"/>.
/// A busy clipboard never drops a copy: the reader waits up to ~3 s for another app (e.g. a second clipboard manager)
/// to close it, repeats reads whose delayed-rendered data isn't ready, and if the clipboard stays busy the capture is
/// re-queued (the sequence number is not consumed). Updates that arrive while a capture runs are queued and handled
/// right after it.
/// </summary>
internal sealed class ClipboardMonitor : IDisposable
{
    private readonly MessageWindow _window;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _debounce;
    private readonly DispatcherTimer _retention;
    private readonly DispatcherTimer _poll;
    private readonly DispatcherTimer _busyRetry;
    private readonly StaWorker _reader;
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private bool _listening, _listenerRegistered, _capturing, _pollNoticeLogged;
    private uint _lastSequence;
    private string _pendingTrigger = "listener";
    private bool _queuedWhileCapturing;
    private string _queuedTrigger = "listener";
    private int _busyRequeues;
    /// <summary>How often a capture is re-queued while the clipboard stays busy (each try already waits ~3 s).</summary>
    public const int MaxBusyRequeues = 3;

    /// <summary>When set, the next captured clip is filed into this group (quick-copy into group).</summary>
    public long? CaptureNextIntoGroup { get; set; }

    public event Action<long>? ClipCaptured;

    public ClipboardMonitor(MessageWindow window)
    {
        _window = window;
        _dispatcher = Dispatcher.CurrentDispatcher;
        // Normal priority: Background timers can be starved while the UI thread is busy.
        _debounce = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromMilliseconds(120) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Run(force: false, _pendingTrigger); };
        _retention = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(3) };
        _retention.Tick += (_, _) => { _retention.Stop(); RunRetention(); };
        _poll = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
        _poll.Tick += (_, _) => OnPoll();
        _busyRetry = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
        _busyRetry.Tick += (_, _) => { _busyRetry.Stop(); Run(force: false, "busy retry"); };
        _reader = new StaWorker("ClipFox clipboard reader");
        _window.Subscribe(OnMessage);
    }

    public bool IsListening => _listening;
    /// <summary>True when AddClipboardFormatListener succeeded (otherwise only polling detects changes).</summary>
    public bool ListenerRegistered => _listenerRegistered;

    public void Start()
    {
        if (_listening) return;
        _listening = true;
        _lastSequence = Native.GetClipboardSequenceNumber();
        if (Native.AddClipboardFormatListener(_window.Handle))
        {
            _listenerRegistered = true;
            Log.Info($"Clipboard listener started (hwnd 0x{_window.Handle.ToInt64():X})");
        }
        else Log.Warn($"AddClipboardFormatListener failed (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}); using polling only");
        _poll.Start();
    }

    public void Stop()
    {
        if (!_listening) return;
        if (_listenerRegistered) Native.RemoveClipboardFormatListener(_window.Handle);
        _listenerRegistered = false;
        _listening = false;
        _debounce.Stop();
        _poll.Stop();
        _busyRetry.Stop();
        Log.Info("Clipboard listener stopped");
    }

    /// <summary>Applies AppSettings.ConnectedToClipboard.</summary>
    public void ApplySettings()
    {
        if (AppServices.Settings.ConnectedToClipboard) Start(); else Stop();
        _debounce.Interval = TimeSpan.FromMilliseconds(AppServices.Ui.CaptureDebounceMs);
    }

    private bool OnMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != Native.WM_CLIPBOARDUPDATE) return false;
        Interlocked.Increment(ref CaptureDiagnostics.ListenerEvents);
        Schedule("listener");
        return true;
    }

    private void OnPoll()
    {
        if (!_listening || _capturing || _debounce.IsEnabled) return;
        if (Native.GetClipboardSequenceNumber() == _lastSequence) return;
        Interlocked.Increment(ref CaptureDiagnostics.PollEvents);
        if (!_pollNoticeLogged && Interlocked.Read(ref CaptureDiagnostics.ListenerEvents) == 0)
        {
            _pollNoticeLogged = true;
            Log.Warn("Clipboard change found by polling before any WM_CLIPBOARDUPDATE arrived (listener " +
                     (_listenerRegistered ? "registered" : "not registered") + ")");
        }
        Schedule("poll");
    }

    /// <summary>Several updates arrive in a burst while an app writes format after format: wait until it settles.</summary>
    private void Schedule(string trigger)
    {
        _pendingTrigger = trigger;
        _debounce.Stop();
        _debounce.Interval = TimeSpan.FromMilliseconds(Math.Clamp(AppServices.Ui.CaptureDebounceMs, 20, 2000));
        _debounce.Start();
    }

    /// <summary>"Save current clipboard": records the clipboard even when disconnected.</summary>
    public Task SaveCurrentClipboardAsync() => CaptureSafeAsync(force: true, "save");

    private void Run(bool force, string trigger) => _ = CaptureSafeAsync(force, trigger);

    /// <summary>Never throws and never fails silently: every exception is logged and recorded.</summary>
    private async Task CaptureSafeAsync(bool force, string trigger)
    {
        try { await CaptureAsync(force, trigger); }
        catch (Exception ex)
        {
            Log.Error("Capture failed", ex);
            CaptureDiagnostics.Record(trigger, "", $"failed: {ex.GetType().Name} (0x{ex.HResult:X8})"); // G7 R1b: no exception message
        }
    }

    private async Task CaptureAsync(bool force, string trigger)
    {
        if (!force && !AppServices.Settings.ConnectedToClipboard) return;
        // Take the gate before looking at the sequence number, so a copy made while a capture runs is queued (handled
        // as soon as this capture ends), not lost.
        if (!await _captureGate.WaitAsync(0))
        {
            _queuedWhileCapturing = true;
            _queuedTrigger = trigger;
            return;
        }
        _capturing = true;
        try
        {
            uint seq = Native.GetClipboardSequenceNumber();
            if (!force && seq == _lastSequence) return;
            uint previousSequence = _lastSequence;
            _lastSequence = seq;

            // Source app: the clipboard owner's process, else the foreground window (captured now, on the UI thread).
            string sourceApp = "";
            try
            {
                sourceApp = SourceApps.FromWindow(Native.GetClipboardOwner());
                if (sourceApp.Length == 0 || IsOwnProcess(sourceApp)) sourceApp = SourceApps.FromWindow(Native.GetForegroundWindow());
                if (IsOwnProcess(sourceApp) && !force) sourceApp = "";
            }
            catch (Exception ex) { Log.Warn($"Source app lookup failed: {ex.GetType().Name}"); sourceApp = ""; }

            var s = AppServices.Settings;
            var ui = AppServices.Ui;
            if (!force)
            {
                if (sourceApp.Length > 0 && AppMatcher.Matches(s.ExcludeApps, sourceApp))
                { CaptureDiagnostics.Record(trigger, "", $"skipped: {sourceApp} is in the ignore list"); return; }
                if (!string.IsNullOrWhiteSpace(ui.IncludeApps) && !AppMatcher.Matches(ui.IncludeApps, sourceApp))
                { CaptureDiagnostics.Record(trigger, "", $"skipped: {(sourceApp.Length > 0 ? sourceApp : "unknown app")} is not in the record-only list"); return; }
            }

            long maxBytes = s.MaxClipSizeBytes > 0 ? s.MaxClipSizeBytes : 0;
            var notes = new List<string>();
            var readOptions = new ReadOptions
            {
                MaxTotalBytes = maxBytes,
                ReadRich = ui.KeepRichFormats,
                SkipNoHistory = ui.SkipNoHistoryCopies,
                KeepAllFormats = s.KeepAllFormats,
                ExcludedFormats = s.ExcludedFormatList,
                ReadVirtualFiles = s.CaptureVirtualFiles,
                FileContents = s.CopyFileContents ? ClipboardIO.FileContentsOptions(maxBytes) : null,
                VirtualCache = s.CaptureVirtualFiles ? VirtualFiles : null,
                VirtualLimits = new VirtualFileLimits
                {
                    PerFileBytes = maxBytes > 0 ? Math.Min(maxBytes, new VirtualFileLimits().PerFileBytes) : new VirtualFileLimits().PerFileBytes,
                },
                Patient = true,
                Counters = new ReadCounters(),
                Note = n => { lock (notes) notes.Add(n); },
            };
            var reader = _reader;
            var snap = await reader.Run(() => ClipboardIO.Read(reader.Hwnd, readOptions));
            // Contention counters of the Core read loop (ClipboardReadLoop) → capture diagnostics.
            Interlocked.Add(ref CaptureDiagnostics.BusyWaits, readOptions.Counters.BusyWaits);
            Interlocked.Add(ref CaptureDiagnostics.ContentRetries, readOptions.Counters.ContentRetries);
            if (snap is null)
            {
                // Never drop a copy because the clipboard is busy: un-consume the sequence number and try again.
                if (!force && _busyRequeues < MaxBusyRequeues)
                {
                    _busyRequeues++;
                    _lastSequence = previousSequence;
                    Interlocked.Increment(ref CaptureDiagnostics.BusyRequeues);
                    CaptureDiagnostics.Record(trigger, "", $"clipboard busy: capture re-queued ({_busyRequeues}/{MaxBusyRequeues})", Snapshot(notes));
                    _busyRetry.Stop();
                    _busyRetry.Start();
                    return;
                }
                _busyRequeues = 0;
                CaptureDiagnostics.Record(trigger, "", "skipped: clipboard busy (another app kept it open through every retry)", Snapshot(notes));
                return;
            }
            _busyRequeues = 0;
            if (snap.Sequence != 0) _lastSequence = snap.Sequence;   // the change actually read (newer if it changed meanwhile)
            var formatNames = ClipFormats.Names(snap.FormatOrder);
            if (snap.IgnoreReason is not null)
            {
                CaptureDiagnostics.Record(trigger, formatNames, $"skipped: {snap.IgnoreReason}", Snapshot(notes));
                return;
            }
            if (snap.NoHistory)
                lock (notes) notes.Add("marked CanIncludeInClipboardHistory=0: recorded by default (Settings › Advanced › Skip copies that apps keep out of Windows clipboard history)");

            int descChars = s.DescTextSize;
            var built = await reader.Run(() => Convert(snap, descChars, n => { lock (notes) notes.Add(n); }));
            if (built.Formats.Count == 0)
            {
                if (snap.SkippedOversize)
                {
                    AppServices.ShowMessage("Clip not saved: it is larger than the maximum clip size");
                    CaptureDiagnostics.Record(trigger, formatNames, "skipped: larger than the maximum clip size", Snapshot(notes));
                }
                else CaptureDiagnostics.Record(trigger, formatNames,
                    snap.ShellIdListSkip is { } shellSkip ? $"skipped: {shellSkip}"
                    : snap.MetafileSkip is { } metaSkip ? $"skipped: {metaSkip}"
                    : snap.ImageListed ? "skipped: image formats are listed but no image data could be read" : "skipped: no format ClipFox records",
                    Snapshot(notes));
                return;
            }

            // Rich-only copies (RTF without text): derive plain text for description/search (needs the STA thread).
            if (built.Text is null && snap.Rtf is not null)
            {
                var derived = RichText.RtfToPlainText(snap.Rtf);
                if (!string.IsNullOrEmpty(derived))
                {
                    built.Formats.Insert(0, new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(derived)));
                    built.Description = Describe(derived, null, null, s.DescTextSize);
                }
            }

            // Drop optional extras largest-first (Windows-only types, then RTF / HTML), then give up (as the Mac app).
            if (!SnapshotConvert.FitToMaxSize(built.Formats, maxBytes))
            {
                AppServices.ShowMessage("Clip not saved: it is larger than the maximum clip size");
                CaptureDiagnostics.Record(trigger, formatNames, "skipped: larger than the maximum clip size", Snapshot(notes));
                return;
            }

            long parent = CaptureNextIntoGroup ?? ClipConstants.TopLevelParent;
            CaptureNextIntoGroup = null;
            var options = new AddOptions { AllowDuplicates = s.AllowDuplicates };

            // Copy Rules (Core CopyRuleEngine; declarative, regex input capped with a timeout).
            bool neverAutoDelete = false;
            if (s.CopyRules is { Count: > 0 } rules)
            {
                var outcome = CopyRuleEngine.Evaluate(rules, built.Text, sourceApp, SourceApps.DisplayName(sourceApp));
                if (outcome.Ignore) { CaptureDiagnostics.Record(trigger, formatNames, "skipped: copy rule", Snapshot(notes)); return; }
                if (outcome.StripToPlain) built.Formats.RemoveAll(f => f.Type != ClipTypes.PlainText);
                if (outcome.Text is not null && built.Text is not null && outcome.Text != built.Text)
                {
                    // Rewritten text no longer matches the rich copies: keep plain text only (as the Mac app).
                    built.Formats.RemoveAll(f => f.Type is ClipTypes.PlainText or ClipTypes.Rtf or ClipTypes.Html);
                    built.Formats.Insert(0, new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(outcome.Text)));
                    built.Description = Describe(outcome.Text, null, null, s.DescTextSize);
                }
                if (built.Formats.Count == 0) { CaptureDiagnostics.Record(trigger, formatNames, "skipped: copy rule left no format", Snapshot(notes)); return; }
                options.MakeTopSticky = outcome.MakeTopSticky;
                options.MakeLastSticky = outcome.MakeLastSticky;
                options.ReplaceTopSticky = outcome.ReplaceTopSticky;
                neverAutoDelete = outcome.NeverAutoDelete;
                if (!string.IsNullOrWhiteSpace(outcome.GroupName))
                {
                    var name = outcome.GroupName.Trim();
                    parent = AppServices.Store.FindGroup(name, ClipConstants.TopLevelParent) ?? AppServices.Store.CreateGroup(name, ClipConstants.TopLevelParent);
                }
            }

            var formats = built.Formats;
            var desc = built.Description;
            var store = AppServices.Store;
            var result = await Task.Run(() => store.AddClip(formats, desc, sourceApp, parent, options));
            if (result.Kind == AddResultKind.Rejected) { CaptureDiagnostics.Record(trigger, formatNames, "rejected by the store", Snapshot(notes)); return; }
            if (snap.NoCloud)
            {
                // CanUploadToCloudClipboard = 0: keep the clip, but never let account sync upload it (metadata only).
                try { store.SetNoCloud(result.Id, true); }
                catch (Exception ex) { Log.Warn($"Could not store the no-cloud flag: {ex.GetType().Name}"); }
                lock (notes) notes.Add("marked CanUploadToCloudClipboard=0: recorded; account sync will never upload it");
            }
            if (neverAutoDelete && store.Clip(result.Id) is { DontAutoDelete: false } kept)
            {
                kept.DontAutoDelete = true;
                store.Update(kept);
            }
            var what = string.Join("+", formats.Select(f => ClipTypes.DisplayName(f.Type)));
            if (built.ImageDecoder is not null) what += $" from {built.ImageDecoder}";
            if (snap.ReadAttempts > 1) what += $", read {snap.ReadAttempts}×";
            CaptureDiagnostics.Record(trigger, formatNames, result.Kind == AddResultKind.Inserted
                ? $"stored #{result.Id} ({what})" : $"already in history: moved #{result.Id} to the top ({what})", Snapshot(notes));

            ui.CopyCount++;
            AppServices.SaveUiSoon();
            _retention.Stop();
            _retention.Start();
            ClipCaptured?.Invoke(result.Id);
        }
        finally
        {
            _capturing = false;
            _captureGate.Release();
            if (_queuedWhileCapturing)
            {
                // A clipboard update arrived while this capture ran: handle it now (the sequence check skips it when
                // this capture already read that content).
                _queuedWhileCapturing = false;
                Schedule(_queuedTrigger);
            }
        }
    }

    private static List<string> Snapshot(List<string> notes)
    {
        lock (notes) return notes.ToList();
    }

    private static bool IsOwnProcess(string exeName) =>
        exeName.Length > 0 && string.Equals(exeName, System.IO.Path.GetFileName(Paths.ExePath), StringComparison.OrdinalIgnoreCase);

    /// <summary>Snapshot → store formats + description (Core <see cref="SnapshotConvert"/>). Runs on the reader's STA
    /// thread (image conversion through WIC / GDI+).</summary>
    private static ConvertedClip Convert(ClipboardSnapshot snap, int descChars, Action<string>? note = null)
    {
        var b = SnapshotConvert.Convert(snap, descChars, candidates =>
        {
            // Decoder chain: PNG → CF_DIBV5 → CF_DIB (managed, GDI+, WIC) → JPEG → CF_BITMAP; raw bytes as a last resort.
            var image = ImageCapture.Decode(candidates);
            return new ImageDecodeResult(image.Format, image.Size, image.Decoder, image.IsRaw, image.Failures);
        }, note);
        if (b.ImageIsRaw) Log.Warn($"Clipboard image could not be decoded ({string.Join("; ", b.ImageFailures)}); kept the raw data");
        return b;
    }

    /// <summary>Same rule as the Mac app (Core <see cref="SnapshotConvert.Describe"/>).</summary>
    public static string Describe(string? text, IReadOnlyList<string>? files, (int W, int H)? imageSize, int maxChars) =>
        SnapshotConvert.Describe(text, files, imageSize, maxChars);

    /// <summary>ClipFox's cache of copied virtual files (%LOCALAPPDATA%\ClipFox\VirtualFiles).</summary>
    internal static readonly VirtualFileCache VirtualFiles = new(Paths.VirtualFilesDir);

    /// <summary>Removes cache folders no clip references any more (bounded; off the UI thread).</summary>
    internal static void SweepVirtualFiles()
    {
        if (!System.IO.Directory.Exists(VirtualFiles.Root)) return;
        Task.Run(() =>
        {
            try
            {
                int n = VirtualFiles.Sweep(AppServices.Store, DateTimeOffset.UtcNow);
                if (n > 0) Log.Info($"Virtual-file cache: removed {n} unused folders");
            }
            catch (Exception ex) { Log.Error("Virtual-file cache sweep failed", ex); }
        });
    }

    private static void RunRetention()
    {
        SweepVirtualFiles();
        var (max, days) = AppServices.Settings.Retention;
        if (max is null && days is null) return;
        Task.Run(() =>
        {
            try
            {
                int n = AppServices.Store.ApplyRetention(max, days);
                if (n > 0) Log.Info($"Retention removed {n} clips");
            }
            catch (Exception ex) { Log.Error("Retention failed", ex); }
        });
    }

    public void Dispose()
    {
        Stop();
        _busyRetry.Stop();
        _window.Unsubscribe(OnMessage);
        _retention.Stop();
        _reader.Dispose();
    }
}
