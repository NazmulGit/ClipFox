using System.Text;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>
/// Writes clips to the clipboard (tagged ClipFoxInternal) and sends Ctrl+V to the window that was in front before
/// Quick Paste opened. Must be used on the UI thread (clipboard ownership + RTF conversions need the STA thread).
/// </summary>
internal sealed class PasteService : IPasteService
{
    private readonly IntPtr _owner;

    public PasteService(IntPtr clipboardOwnerHwnd) { _owner = clipboardOwnerHwnd; }

    /// <summary>Default format for Enter/double-click/Ctrl+1…0 into <paramref name="target"/> (plain text for listed apps).</summary>
    public static PasteFormat DefaultFormatFor(IntPtr target)
    {
        var s = AppServices.Settings;
        if (target != IntPtr.Zero && !string.IsNullOrWhiteSpace(s.PlainTextApps))
        {
            var exe = Native.ProcessPathFromWindow(target);
            var name = exe is null ? "" : System.IO.Path.GetFileName(exe);
            if (PasteFormats.AppMatches(s.PlainTextApps, name, SourceApps.DisplayName(name)) || AppMatcher.Matches(s.PlainTextApps, exe))
                return PasteFormat.PlainText;
        }
        return s.DefaultPasteFormatValue;
    }

    // ------------------------------------------------------------------ public API

    /// <summary>Puts <paramref name="ids"/> on the clipboard and (unless SendPaste is off) pastes into <paramref name="target"/>.</summary>
    public async Task<bool> PasteClipsAsync(IReadOnlyList<long> ids, PasteFormat? format, TextTransform? transform, IntPtr target)
    {
        if (ids.Count == 0) return false;
        if (!await EnsureUnlockedAsync(ids)) return false;
        var fmt = format ?? DefaultFormatFor(target);
        var payload = Build(ids, fmt, transform);
        if (payload is null || payload.IsEmpty) { AppServices.ShowMessage("Nothing to paste"); return false; }
        if (!ClipboardIO.Write(_owner, payload)) { AppServices.ShowMessage("The clipboard is busy. Try again."); return false; }

        AfterUse(ids, payload, pasted: true);
        if (!AppServices.Ui.SendPaste || target == IntPtr.Zero)
        {
            AppServices.ShowMessage("Copied to the clipboard");
            return true;
        }
        await SendPasteAsync(target);
        return true;
    }

    /// <summary>
    /// Special Paste ▸ Stitch Images: the selected image clips as one image, side by side or top to bottom (Core
    /// <see cref="ImageStitch"/>: selection order, at most 16384 pixels per side), then pasted like any image.
    /// </summary>
    public async Task<bool> PasteStitchedAsync(IReadOnlyList<long> ids, StitchDirection dir, IntPtr target)
    {
        if (ids.Count == 0) return false;
        if (!await EnsureUnlockedAsync(ids)) return false;
        var (payload, r) = PasteBuilder.BuildStitched(ids.Select(Load).ToList(), dir, ImageConvert.DecodeRgba);
        if (payload is null) { AppServices.ShowMessage(r.Error ?? "Nothing to stitch"); return false; }
        if (!ClipboardIO.Write(_owner, payload)) { AppServices.ShowMessage("The clipboard is busy. Try again."); return false; }
        AfterUse(ids, payload, pasted: true);
        if (r.Skipped.Count > 0)
        {
            Log.Info($"Stitch: {r.Used} images used; skipped: {string.Join("; ", r.Skipped)}");
            AppServices.ShowMessage($"Stitched {r.Used} images ({r.Skipped.Count} selected items are not usable images)");
        }
        if (!AppServices.Ui.SendPaste || target == IntPtr.Zero)
        {
            if (r.Skipped.Count == 0) AppServices.ShowMessage("Stitched image copied to the clipboard");
            return true;
        }
        await SendPasteAsync(target);
        return true;
    }

    /// <summary>Copy only (Ctrl+C in the popup, Copy As ▸).</summary>
    public async Task<bool> CopyClipsAsync(IReadOnlyList<long> ids, PasteFormat format, TextTransform? transform = null)
    {
        if (ids.Count == 0) return false;
        if (!await EnsureUnlockedAsync(ids)) return false;
        var payload = Build(ids, format, transform);
        if (payload is null || payload.IsEmpty) { AppServices.ShowMessage("Nothing to copy"); return false; }
        if (!ClipboardIO.Write(_owner, payload)) { AppServices.ShowMessage("The clipboard is busy. Try again."); return false; }
        AfterUse(ids, payload, pasted: false);
        return true;
    }

    /// <summary>Global "text only paste": current clipboard → plain text → Ctrl+V into the foreground window.</summary>
    public async Task TextOnlyPasteAsync()
    {
        var target = Native.GetForegroundWindow();
        var snap = ClipboardIO.Read(IntPtr.Zero, 0, readRich: true, stopAtIgnoreMarkers: false);
        string? text = snap?.Text;
        if (text is null && snap?.Rtf is not null) text = RichText.RtfToPlainText(snap.Rtf);
        if (text is null && snap?.HtmlCf is not null)
        {
            var frag = CfHtml.ExtractFragment(snap.HtmlCf);
            if (frag is not null) text = HtmlToMarkdown.PlainText(frag);
        }
        if (string.IsNullOrEmpty(text)) { AppServices.ShowMessage("The clipboard has no text"); return; }
        // Private source data stays private: re-written text keeps the exclusion / no-history markers.
        bool concealed = snap is { IgnoreReason: not null, HasMarker: false } || snap is { NoHistory: true, HasMarker: false };
        if (!ClipboardIO.Write(_owner, new ClipboardPayload { Text = text, Concealed = concealed })) return;
        await SendPasteAsync(target);
    }

    public void CopyImage(byte[] png)
    {
        if (!Dispatch(() => CopyImage(png))) return;
        if (!ClipboardIO.Write(_owner, new ClipboardPayload { Image = png }))
            AppServices.ShowMessage("The clipboard is busy. Try again.");
    }

    public void PasteImage(byte[] png)
    {
        if (!Dispatch(() => PasteImage(png))) return;
        var target = Native.GetForegroundWindow();
        if (!ClipboardIO.Write(_owner, new ClipboardPayload { Image = png })) { AppServices.ShowMessage("The clipboard is busy. Try again."); return; }
        _ = SendPasteAsync(target);
    }

    /// <summary>Restores <paramref name="target"/>, waits ~80 ms, releases held modifiers, sends Ctrl+V.</summary>
    public static async Task SendPasteAsync(IntPtr target)
    {
        try
        {
            target = WinFocus.TopLevel(target);
            if (target != IntPtr.Zero && !WinFocus.ForceForeground(target))
                Log.Warn("Could not bring the paste target to the foreground");
            await Task.Delay(80);
            WinFocus.ReleaseHeldModifiers();
            await Task.Delay(15);
            if (!WinFocus.SendCtrlKey())
                AppServices.ShowMessage("Copied. Press Ctrl+V to paste (the target app may be running as administrator).");
        }
        catch (Exception ex)
        {
            Log.Error("Send paste failed", ex);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static bool Dispatch(Action again)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) return true;
        d.BeginInvoke(again);
        return false;
    }

    private static async Task<bool> EnsureUnlockedAsync(IReadOnlyList<long> ids)
    {
        var store = AppServices.Store;
        bool anyLocked = ids.Any(id => store.Clip(id)?.IsLocked == true);
        if (!anyLocked) return true;
        if (store.VaultKey is null && !await AppServices.Vault.RequestUnlockAsync("paste a locked note")) return false;
        AppServices.Vault.NoteActivity();
        return true;
    }

    private static void AfterUse(IReadOnlyList<long> ids, PastePayload payload, bool pasted)
    {
        var s = AppServices.Settings;
        var ui = AppServices.Ui;
        if (pasted)
        {
            ui.PasteCount++;
            AppServices.SaveUiSoon();
        }
        bool moveToTop = s.UpdateOrderOnPaste;
        var idsCopy = ids.ToArray();
        bool saveMulti = pasted && ui.SaveMultiPaste && idsCopy.Length > 1 && payload.Text is not null;
        string? joined = payload.Text;
        Task.Run(() =>
        {
            try
            {
                foreach (var id in idsCopy) AppServices.Store.MarkPasted(id, moveToTop);
                if (saveMulti && joined is not null)
                    AppServices.Store.AddClip(new[] { new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes(joined)) },
                        ClipboardMonitor.Describe(joined, null, null, s.DescTextSize), "", ClipConstants.TopLevelParent,
                        new AddOptions { AllowDuplicates = true });
            }
            catch (Exception ex) { Log.Error("MarkPasted failed", ex); }
        });
    }

    // ------------------------------------------------------------------ content conversion

    /// <summary>WPF-backed RTF / HTML conversions for the Core paste builder.</summary>
    private sealed class WpfRichText : IRichTextOps
    {
        public static readonly WpfRichText Instance = new();
        public string? RtfToPlainText(byte[] rtf) => RichText.RtfToPlainText(rtf);
        public byte[] PlainTextToRtf(string text) => RichText.PlainTextToRtf(text);
        public string PlainTextToHtml(string text) => RichText.PlainTextToHtml(text);
        public string? RtfToMarkdown(byte[] rtf) => RichText.RtfToMarkdown(rtf);
    }

    private static PasteClip Load(long id)
    {
        var store = AppServices.Store;
        return PasteClip.Load(store.Formats(id), store.Clip(id)?.IsLocked == true);
    }

    public static List<string> FileUrlsToPaths(string joined) => FileUrls.Split(joined);

    /// <summary>Builds the clipboard payload for one or more clips in the requested format (Core <see cref="PasteBuilder"/>).</summary>
    public static PastePayload? Build(IReadOnlyList<long> ids, PasteFormat format, TextTransform? transform)
    {
        var s = AppServices.Settings;
        return PasteBuilder.Build(ids.Select(Load).ToList(), format, transform,
            new PasteBuildOptions { Separator = s.MultiPasteSeparator, Reverse = s.MultiPasteReverse, Rich = WpfRichText.Instance });
    }
}
