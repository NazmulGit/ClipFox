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

    private static void AfterUse(IReadOnlyList<long> ids, ClipboardPayload payload, bool pasted)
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

    private sealed class ClipData
    {
        public string? Text, Html;
        public byte[]? Rtf, Image, RawDib;
        public List<string>? Files;
        public bool Locked;
    }

    private static ClipData Load(long id)
    {
        var store = AppServices.Store;
        var d = new ClipData { Locked = store.Clip(id)?.IsLocked == true };
        foreach (var f in store.Formats(id))
        {
            switch (f.Type)
            {
                case ClipTypes.PlainText: d.Text ??= Encoding.UTF8.GetString(f.Data); break;
                case ClipTypes.Utf16PlainText: d.Text ??= Encoding.Unicode.GetString(f.Data); break;
                case ClipTypes.Rtf: d.Rtf ??= f.Data; break;
                case ClipTypes.Html: d.Html ??= Encoding.UTF8.GetString(f.Data); break;
                case ClipTypes.Png: d.Image = f.Data; break;                 // PNG wins over other image types
                case ClipTypes.Jpeg or ClipTypes.Gif or ClipTypes.Tiff: d.Image ??= f.Data; break;
                case ClipTypes.RawDib: d.RawDib ??= f.Data; break;          // undecodable image: CF_DIB back as is
                case ClipTypes.FileUrl: d.Files ??= FileUrlsToPaths(Encoding.UTF8.GetString(f.Data)); break;
            }
        }
        return d;
    }

    public static List<string> FileUrlsToPaths(string joined)
    {
        var list = new List<string>();
        foreach (var line in joined.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Uri.TryCreate(line, UriKind.Absolute, out var u) && u.IsFile) list.Add(u.LocalPath);
        }
        return list;
    }

    private static string? PlainOf(ClipData d)
    {
        if (d.Text is not null) return d.Text;
        if (d.Rtf is not null && RichText.RtfToPlainText(d.Rtf) is { } r) return r;
        if (d.Html is not null) { try { return HtmlToMarkdown.PlainText(d.Html); } catch { } }
        if (d.Files is { Count: > 0 }) return string.Join(Environment.NewLine, d.Files);
        return null;
    }

    private static string? Converted(ClipData d, PasteFormat f) => f switch
    {
        PasteFormat.Markdown => d.Html is not null ? SafeMarkdown(d.Html) : d.Rtf is not null ? RichText.RtfToMarkdown(d.Rtf) ?? PlainOf(d) : PlainOf(d),
        PasteFormat.HtmlSource => d.Html ?? (PlainOf(d) is { } t ? RichText.PlainTextToHtml(t) : null),
        _ => PlainOf(d),
    };

    private static string? SafeMarkdown(string html)
    {
        try { return HtmlToMarkdown.Convert(html); } catch { return null; }
    }

    /// <summary>Builds the clipboard payload for one or more clips in the requested format.</summary>
    public static ClipboardPayload? Build(IReadOnlyList<long> ids, PasteFormat format, TextTransform? transform)
    {
        var clips = ids.Select(Load).ToList();
        bool concealed = clips.Any(c => c.Locked);
        var s = AppServices.Settings;

        if (transform is { } t)
        {
            var parts = clips.Select(PlainOf).Where(x => x is not null).Select(x => TextTransforms.Apply(t, x!)).ToList();
            if (parts.Count == 0) return null;
            var text = parts.Count == 1 ? parts[0] : MultiPaste.Join(parts, s.MultiPasteSeparator, s.MultiPasteReverse);
            return new ClipboardPayload { Text = text, Concealed = concealed };
        }

        if (clips.Count == 1)
        {
            var d = clips[0];
            switch (format)
            {
                case PasteFormat.Original:
                    return new ClipboardPayload
                    {
                        Text = d.Text ?? (d.Image is null && d.RawDib is null && d.Files is null ? PlainOf(d) : null),
                        Rtf = d.Rtf, HtmlFragment = d.Html, Image = d.Image, RawDib = d.Image is null ? d.RawDib : null,
                        Files = d.Files, Concealed = concealed,
                    };
                case PasteFormat.PlainText:
                    return new ClipboardPayload { Text = PlainOf(d), Concealed = concealed };
                case PasteFormat.RichText:
                {
                    var plain = PlainOf(d);
                    var rtf = d.Rtf ?? (plain is not null ? RichText.PlainTextToRtf(plain) : null);
                    return new ClipboardPayload { Text = plain, Rtf = rtf, Concealed = concealed };
                }
                default:
                    return new ClipboardPayload { Text = Converted(d, format), Concealed = concealed };
            }
        }

        // Multi-paste: file-only selections merge their files; everything else joins text.
        if (format == PasteFormat.Original && clips.All(c => c.Files is { Count: > 0 } && c.Text is null))
        {
            var files = clips.SelectMany(c => c.Files!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return new ClipboardPayload { Files = files, Concealed = concealed };
        }
        var texts = clips.Select(c => Converted(c, format)).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList();
        if (texts.Count == 0) return null;
        var joined = MultiPaste.Join(texts, s.MultiPasteSeparator, s.MultiPasteReverse);
        return format == PasteFormat.RichText
            ? new ClipboardPayload { Text = joined, Rtf = RichText.PlainTextToRtf(joined), Concealed = concealed }
            : new ClipboardPayload { Text = joined, Concealed = concealed };
    }
}
