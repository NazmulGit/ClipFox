using System.Text;
using System.Threading;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>
/// Clipboard listener: AddClipboardFormatListener on the hidden message window → WM_CLIPBOARDUPDATE → debounce →
/// read on a worker thread (clipboard opened with retries) → convert → ClipStore.AddClip → retention (debounced).
/// </summary>
internal sealed class ClipboardMonitor : IDisposable
{
    private readonly MessageWindow _window;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _debounce;
    private readonly DispatcherTimer _retention;
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private bool _listening;
    private uint _lastSequence;

    /// <summary>When set, the next captured clip is filed into this group (quick-copy into group).</summary>
    public long? CaptureNextIntoGroup { get; set; }

    public event Action<long>? ClipCaptured;

    public ClipboardMonitor(MessageWindow window)
    {
        _window = window;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _debounce = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = CaptureAsync(force: false); };
        _retention = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(3) };
        _retention.Tick += (_, _) => { _retention.Stop(); RunRetention(); };
        _window.Subscribe(OnMessage);
    }

    public bool IsListening => _listening;

    public void Start()
    {
        if (_listening) return;
        if (Native.AddClipboardFormatListener(_window.Handle))
        {
            _listening = true;
            _lastSequence = Native.GetClipboardSequenceNumber();
            Log.Info("Clipboard listener started");
        }
        else Log.Warn($"AddClipboardFormatListener failed ({System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
    }

    public void Stop()
    {
        if (!_listening) return;
        Native.RemoveClipboardFormatListener(_window.Handle);
        _listening = false;
        _debounce.Stop();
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
        // Several updates arrive in a burst while an app writes format after format: wait until it settles.
        _debounce.Stop();
        _debounce.Interval = TimeSpan.FromMilliseconds(AppServices.Ui.CaptureDebounceMs);
        _debounce.Start();
        return true;
    }

    /// <summary>"Save current clipboard": records the clipboard even when disconnected.</summary>
    public Task SaveCurrentClipboardAsync() => CaptureAsync(force: true);

    private async Task CaptureAsync(bool force)
    {
        if (!force && !AppServices.Settings.ConnectedToClipboard) return;
        uint seq = Native.GetClipboardSequenceNumber();
        if (!force && seq == _lastSequence) return;
        _lastSequence = seq;

        // Source app: the clipboard owner's process, else the foreground window (captured now, on the UI thread).
        IntPtr owner = Native.GetClipboardOwner();
        string sourceApp = SourceApps.FromWindow(owner);
        if (sourceApp.Length == 0 || IsOwnProcess(sourceApp)) sourceApp = SourceApps.FromWindow(Native.GetForegroundWindow());
        if (IsOwnProcess(sourceApp) && !force) sourceApp = "";

        var s = AppServices.Settings;
        var ui = AppServices.Ui;
        if (!force)
        {
            if (sourceApp.Length > 0 && AppMatcher.Matches(s.ExcludeApps, sourceApp)) { Log.Info("Capture skipped: excluded app"); return; }
            if (!string.IsNullOrWhiteSpace(ui.IncludeApps) && !AppMatcher.Matches(ui.IncludeApps, sourceApp)) { Log.Info("Capture skipped: not in include list"); return; }
        }

        if (!await _captureGate.WaitAsync(0)) { _debounce.Start(); return; } // a capture is running: retry after it
        try
        {
            long maxBytes = s.MaxClipSizeBytes > 0 ? s.MaxClipSizeBytes : 0;
            bool rich = ui.KeepRichFormats;
            // Reading needs no window (OpenClipboard(NULL) is fine for reads), so it runs off the UI thread.
            var snap = await Task.Run(() => ClipboardIO.Read(IntPtr.Zero, maxBytes, rich));
            if (snap is null) { Log.Warn("Clipboard busy: capture skipped"); return; }
            if (snap.IgnoreReason is not null)
            {
                if (!snap.HasMarker) Log.Info($"Capture skipped: {snap.IgnoreReason}");
                return;
            }

            var built = await Task.Run(() => Convert(snap, s.DescTextSize));
            if (built.Formats.Count == 0)
            {
                if (snap.SkippedOversize) AppServices.ShowMessage("Clip not saved: it is larger than the maximum clip size");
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

            long total = built.Formats.Sum(f => (long)f.Data.Length);
            if (maxBytes > 0 && total > maxBytes)
            {
                // Drop rich extras largest-first, then give up (as the Mac app).
                foreach (var extra in built.Formats.Where(f => f.Type is ClipTypes.Rtf or ClipTypes.Html).OrderByDescending(f => f.Data.Length).ToList())
                {
                    built.Formats.Remove(extra);
                    total -= extra.Data.Length;
                    if (total <= maxBytes) break;
                }
                if (total > maxBytes)
                {
                    AppServices.ShowMessage("Clip not saved: it is larger than the maximum clip size");
                    return;
                }
            }

            long parent = CaptureNextIntoGroup ?? Ditto.TopLevelParent;
            CaptureNextIntoGroup = null;
            var options = new AddOptions { AllowDuplicates = s.AllowDuplicates };

            // Copy Rules (Core CopyRuleEngine; declarative, regex input capped with a timeout).
            bool neverAutoDelete = false;
            if (s.CopyRules is { Count: > 0 } rules)
            {
                var outcome = CopyRuleEngine.Evaluate(rules, built.Text, sourceApp, SourceApps.DisplayName(sourceApp));
                if (outcome.Ignore) { Log.Info("Capture skipped: copy rule"); return; }
                if (outcome.StripToPlain) built.Formats.RemoveAll(f => f.Type != ClipTypes.PlainText);
                if (outcome.Text is not null && built.Text is not null && outcome.Text != built.Text)
                {
                    // Rewritten text no longer matches the rich copies: keep plain text only (as the Mac app).
                    built.Formats.RemoveAll(f => f.Type is ClipTypes.PlainText or ClipTypes.Rtf or ClipTypes.Html);
                    built.Formats.Insert(0, new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(outcome.Text)));
                    built.Description = Describe(outcome.Text, null, null, s.DescTextSize);
                }
                if (built.Formats.Count == 0) return;
                options.MakeTopSticky = outcome.MakeTopSticky;
                options.MakeLastSticky = outcome.MakeLastSticky;
                options.ReplaceTopSticky = outcome.ReplaceTopSticky;
                neverAutoDelete = outcome.NeverAutoDelete;
                if (!string.IsNullOrWhiteSpace(outcome.GroupName))
                {
                    var name = outcome.GroupName.Trim();
                    parent = AppServices.Store.FindGroup(name, Ditto.TopLevelParent) ?? AppServices.Store.CreateGroup(name, Ditto.TopLevelParent);
                }
            }

            var formats = built.Formats;
            var desc = built.Description;
            var result = await Task.Run(() => AppServices.Store.AddClip(formats, desc, sourceApp, parent, options));
            if (result.Kind == AddResultKind.Rejected) return;
            if (neverAutoDelete && AppServices.Store.Clip(result.Id) is { DontAutoDelete: false } kept)
            {
                kept.DontAutoDelete = true;
                AppServices.Store.Update(kept);
            }

            ui.CopyCount++;
            AppServices.SaveUiSoon();
            _retention.Stop();
            _retention.Start();
            ClipCaptured?.Invoke(result.Id);
        }
        catch (Exception ex)
        {
            Log.Error("Capture failed", ex);
        }
        finally { _captureGate.Release(); }
    }

    private static bool IsOwnProcess(string exeName) =>
        exeName.Length > 0 && string.Equals(exeName, System.IO.Path.GetFileName(Paths.ExePath), StringComparison.OrdinalIgnoreCase);

    private sealed class Built
    {
        public List<ClipFormat> Formats = new();
        public string Description = "";
        public string? Text;
    }

    /// <summary>Snapshot → store formats + description. Pure apart from WIC image conversion (thread-safe).</summary>
    private static Built Convert(ClipboardSnapshot snap, int descChars)
    {
        var b = new Built();
        (int W, int H)? imageSize = null;

        if (!string.IsNullOrEmpty(snap.Text))
        {
            b.Text = snap.Text;
            b.Formats.Add(new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(snap.Text)));
        }
        if (snap.Rtf is { Length: > 0 }) b.Formats.Add(new ClipFormat(ClipTypes.Rtf, snap.Rtf));
        if (snap.HtmlCf is { Length: > 0 })
        {
            // Byte offsets in the CF_HTML header refer to the UTF-8 bytes, so extract from the raw buffer.
            var fragment = CfHtml.ExtractFragment(snap.HtmlCf);
            if (!string.IsNullOrEmpty(fragment))
            {
                b.Formats.Add(new ClipFormat(ClipTypes.Html, Encoding.UTF8.GetBytes(fragment)));
                if (b.Text is null)
                {
                    // HTML-only content (some browsers/apps): derive text locally (no network, bounded converter).
                    try
                    {
                        var md = HtmlToMarkdown.PlainText(fragment);
                        if (!string.IsNullOrWhiteSpace(md))
                        {
                            b.Text = md;
                            b.Formats.Insert(0, new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(md)));
                        }
                    }
                    catch { }
                }
            }
        }
        byte[]? png = null;
        if (snap.Png is not null && ImageConvert.PngSize(snap.Png) is { } ps) { png = snap.Png; imageSize = ps; }
        else if (snap.Dib is not null)
        {
            png = ImageConvert.DibToPng(snap.Dib);
            if (png is not null) imageSize = ImageConvert.PngSize(png);
        }
        if (png is not null) b.Formats.Add(new ClipFormat(ClipTypes.Png, png));

        if (snap.Files is { Count: > 0 })
        {
            var urls = snap.Files.Select(f => { try { return new Uri(f).AbsoluteUri; } catch { return null; } })
                .Where(u => u is not null).ToList();
            if (urls.Count > 0) b.Formats.Add(new ClipFormat(ClipTypes.FileUrl, Encoding.UTF8.GetBytes(string.Join("\n", urls))));
        }

        b.Description = Describe(b.Text, snap.Files, imageSize, descChars);
        if (b.Description.Length == 0 && b.Formats.Count > 0) b.Description = ClipTypes.DisplayName(b.Formats[0].Type);
        return b;
    }

    /// <summary>Mac/Ditto rule: files → "Copied File(s) - a, b"; text → first N chars (leading whitespace dropped); image → "Image (W × H)".</summary>
    public static string Describe(string? text, IReadOnlyList<string>? files, (int W, int H)? imageSize, int maxChars)
    {
        maxChars = Math.Max(maxChars, 20);
        if (files is { Count: > 0 })
        {
            var names = files.Select(f => System.IO.Path.GetFileName(f.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : f);
            var d = "Copied File(s) - " + string.Join(", ", names);
            return d.Length > maxChars ? d[..maxChars] : d;
        }
        if (!string.IsNullOrEmpty(text))
        {
            var t = text.TrimStart();
            if (t.Length > 0) return t.Length > maxChars ? t[..maxChars] : t;
        }
        if (imageSize is { } sz) return $"Image ({sz.W} × {sz.H})";
        return "";
    }

    private static void RunRetention()
    {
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
        _window.Unsubscribe(OnMessage);
        _retention.Stop();
    }
}
