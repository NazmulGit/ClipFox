using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.SelfTest;

/// <summary>
/// <c>ClipFox.exe --self-test [--report &lt;file&gt;]</c>: headless checks for CI on a real Windows runner. Opens no visible
/// window (only a message-only HWND), uses a temp store / temp settings / a throwaway credential, restores the
/// clipboard, and deletes everything it created. Prints a summary to stdout and exits 0 (all passed) or 1.
/// </summary>
internal static class SelfTestRunner
{
    private sealed record Result(string Name, string Status, string Detail, long Ms);

    private static readonly List<Result> Results = new();
    private static TextWriter _out = TextWriter.Null;

    public static int Run(string[] args)
    {
        Log.Disable();
        SetUpConsole();
        string? report = null;
        int ri = Array.FindIndex(args, a => a.Equals("--report", StringComparison.OrdinalIgnoreCase));
        if (ri >= 0 && ri + 1 < args.Length) report = args[ri + 1];

        var tempDir = Path.Combine(Path.GetTempPath(), "ClipFox-selftest-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempDir);
        _out.WriteLine($"ClipFox self-test · {typeof(SelfTestRunner).Assembly.GetName().Version} · {RuntimeInformation.OSDescription} · {RuntimeInformation.ProcessArchitecture}");
        _out.WriteLine();

        MessageWindow? window = null;
        try
        {
            Check("Store: add / read / delete", () => StoreBasics(tempDir));
            Check("Store: lock / placeholder / unlock / delete-protection", () => StoreVault(tempDir));
            Check("CfHtml round trip", CfHtmlRoundTrip);
            Check("Image: PNG → DIB → PNG", ImageRoundTrip);
            Check("Wildcard app matcher", Wildcards);
            Check("Clip shortcut encoding (Ditto format)", ShortcutEncoding);
            Check("Settings save / load", () => SettingsRoundTrip(tempDir));
            Check("Message-only window", () =>
            {
                window = new MessageWindow("ClipFoxSelfTest");
                return window.Handle != IntPtr.Zero ? "hwnd created" : throw new Exception("no handle");
            });
            if (window is not null)
            {
                var w = window;
                Check("Clipboard: write text / HTML / PNG with marker, read back", () => ClipboardRoundTrip(w.Handle));
                Check("Hotkey: register + unregister on the message window", () => HotkeyRoundTrip(w));
            }
            Check("Monitors: enumerate + BitBlt 1×1", ScreenCapture);
            Check("Credential Manager: write / read / delete", CredentialRoundTrip);
        }
        finally
        {
            window?.Dispose();
            try { Directory.Delete(tempDir, recursive: true); }
            catch { Thread.Sleep(300); try { Directory.Delete(tempDir, recursive: true); } catch { } }
        }

        int failed = Results.Count(r => r.Status == "FAIL");
        int skipped = Results.Count(r => r.Status == "SKIP");
        _out.WriteLine();
        _out.WriteLine($"{Results.Count - failed - skipped} passed, {failed} failed, {skipped} skipped");
        _out.WriteLine(failed == 0 ? "SELF-TEST PASSED" : "SELF-TEST FAILED");
        _out.Flush();
        if (report is not null)
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var r in Results) sb.AppendLine($"{r.Status}\t{r.Name}\t{r.Ms} ms\t{r.Detail}");
                sb.AppendLine(failed == 0 ? "PASSED" : "FAILED");
                File.WriteAllText(report, sb.ToString());
            }
            catch { }
        }
        return failed == 0 ? 0 : 1;
    }

    private sealed class SkipException(string reason) : Exception(reason);

    private static void Check(string name, Func<string> body)
    {
        var sw = Stopwatch.StartNew();
        string status, detail;
        try { detail = body(); status = "PASS"; }
        catch (SkipException s) { status = "SKIP"; detail = s.Message; }
        catch (Exception ex) { status = "FAIL"; detail = $"{ex.GetType().Name}: {ex.Message}"; }
        sw.Stop();
        Results.Add(new Result(name, status, detail, sw.ElapsedMilliseconds));
        _out.WriteLine($"[{status}] {name} ({sw.ElapsedMilliseconds} ms){(detail.Length > 0 ? " — " + detail : "")}");
        _out.Flush();
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

    /// <summary>
    /// A WinExe has no console. If stdout is redirected (CI pipes) we use it as is; otherwise attach to the parent
    /// console (cmd / PowerShell) so the summary is visible.
    /// </summary>
    private static void SetUpConsole()
    {
        try
        {
            // FILE_TYPE_DISK (1) / FILE_TYPE_PIPE (3): stdout is redirected (CI capture, "> file", "| Out-Host"): use it.
            // Otherwise (no handle, or the parent's console handle, which a GUI process can't write to until it attaches),
            // attach to the parent console and write to CONOUT$.
            var h = Native.GetStdHandle(Native.STD_OUTPUT_HANDLE);
            uint type = h != IntPtr.Zero && h != new IntPtr(-1) ? Native.GetFileType(h) : 0;
            if (type is 1 or 3)
            {
                _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                return;
            }
            if (Native.AttachConsole(Native.ATTACH_PARENT_PROCESS))
            {
                try
                {
                    var con = new FileStream("CONOUT$", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    _out = new StreamWriter(con, new UTF8Encoding(false)) { AutoFlush = true };
                    _out.WriteLine();
                    return;
                }
                catch { /* fall through */ }
            }
            _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch { _out = TextWriter.Null; }
    }

    // ------------------------------------------------------------------ checks

    private static string StoreBasics(string dir)
    {
        using var store = new ClipStore(Path.Combine(dir, "basic.db"));
        var r = store.AddClip(new[] { new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes("hello self-test")) }, "hello self-test", "selftest.exe");
        Assert(r.Kind == AddResultKind.Inserted, $"insert returned {r.Kind}");
        var dup = store.AddClip(new[] { new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes("hello self-test")) }, "hello self-test", "selftest.exe");
        Assert(dup.Kind == AddResultKind.DuplicateBumped, $"duplicate returned {dup.Kind}");
        var c = store.Clip(r.Id);
        Assert(c is not null && c.Text == "hello self-test", "read back failed");
        Assert(Encoding.UTF8.GetString(store.Data(r.Id, ClipTypes.PlainText)!) == "hello self-test", "data mismatch");
        var g = store.CreateGroup("Self-test group");
        store.Move(new[] { r.Id }, g);
        Assert(store.Clip(r.Id)!.ParentId == g, "move to group failed");
        Assert(store.Clips(new ClipFilter { Search = new SearchQuery("self*") }).Count == 1, "search failed");
        Assert(store.Delete(new[] { r.Id }) == 1, "delete failed");
        Assert(store.Clip(r.Id) is null, "clip still present");
        return "insert, dedupe, group, search, delete ok";
    }

    private static string StoreVault(string dir)
    {
        using var store = new ClipStore(Path.Combine(dir, "vault.db"));
        var id = store.AddClip(new[] { new ClipFormat(ClipTypes.PlainText, Encoding.UTF8.GetBytes("secret note")) }, "secret note", "").Id;
        var key = VaultCrypto.NewKey();
        Assert(store.Lock(new[] { id }, key) == 1, "lock failed");
        Assert(store.Clip(id)!.Text == ClipStore.LockedPlaceholder, "placeholder not shown while locked");
        Assert(store.Formats(id).Count == 0, "formats readable while locked");
        Assert(store.Delete(new[] { id }) == 0, "locked clip was deleted");
        store.VaultKey = key;
        Assert(store.Clip(id)!.Text == "secret note", "decrypt failed");
        Assert(store.RemoveLock(new[] { id }) == 1, "remove lock failed");
        store.Lock(new[] { id });
        Assert(store.DeleteLocked(new[] { id }) == 1, "deliberate delete failed");
        store.VaultKey = null;
        var wrapped = VaultCrypto.WrapWithPassword(key, "correct horse battery", VaultCrypto.MinIterations);
        Assert(VaultCrypto.UnwrapWithPassword(wrapped, "correct horse battery").AsSpan().SequenceEqual(key), "password unwrap failed");
        bool wrongRejected = false;
        try { VaultCrypto.UnwrapWithPassword(wrapped, "wrong password!"); } catch (VaultException) { wrongRejected = true; }
        Assert(wrongRejected, "wrong password accepted");
        var dp = System.Security.Cryptography.ProtectedData.Protect(key, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        Assert(System.Security.Cryptography.ProtectedData.Unprotect(dp, null, System.Security.Cryptography.DataProtectionScope.CurrentUser).AsSpan().SequenceEqual(key), "DPAPI round trip failed");
        return "AES-GCM lock, delete protection, PBKDF2 wrap, DPAPI ok";
    }

    private static string CfHtmlRoundTrip()
    {
        const string fragment = "<b>Hello</b> <i>wörld</i> ✓ <a href=\"https://example.com\">link</a>";
        var wrapped = CfHtml.Wrap(fragment);
        Assert(wrapped.StartsWith("Version:", StringComparison.Ordinal), "missing CF_HTML header");
        var back = CfHtml.ExtractFragment(wrapped);
        Assert(back == fragment, $"fragment mismatch: {back}");
        return "header + UTF-8 offsets ok";
    }

    private static byte[] TestPng(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 0x20; px[i + 1] = 0x80; px[i + 2] = 0xF0; px[i + 3] = 0xFF; }
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, w * 4);
        return ImageConvert.EncodePng(bmp) ?? throw new Exception("PNG encode failed");
    }

    private static string ImageRoundTrip()
    {
        var png = TestPng(7, 5);
        Assert(ImageConvert.PngSize(png) == (7, 5), "PNG header size");
        var (dib, v5) = ImageConvert.ToDibs(png);
        Assert(dib is not null && v5 is not null, "DIB conversion failed");
        var back = ImageConvert.DibToPng(dib!);
        Assert(back is not null && ImageConvert.PngSize(back) == (7, 5), "CF_DIB → PNG failed");
        var back5 = ImageConvert.DibToPng(v5!);
        Assert(back5 is not null && ImageConvert.PngSize(back5) == (7, 5), "CF_DIBV5 → PNG failed");
        Assert(ImageConvert.DibToPng(new byte[60]) is null, "garbage DIB accepted");
        return "24-bpp and V5 32-bpp ok; malformed rejected";
    }

    private static string Wildcards()
    {
        Assert(AppMatcher.Matches("keepass*.exe; 1password", "C:\\Program Files\\KeePass\\KeePassXC.exe"), "wildcard path match");
        Assert(AppMatcher.Matches("1password", "1Password.exe"), "bare name match");
        Assert(!AppMatcher.Matches("notepad", "chrome.exe"), "false positive");
        Assert(AppMatcher.Wildcard("a*b?c", "aXXbYc") && !AppMatcher.Wildcard("a*b?c", "aXXbc"), "glob");
        return "ok";
    }

    private static string ShortcutEncoding()
    {
        var hk = new Hotkey(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, 'V');
        int code = HotkeyService.EncodeClipShortcut(hk);
        Assert(code == ((0x03 << 8) | 'V'), $"encoded {code:X}");
        Assert(HotkeyService.DecodeClipShortcut(code) == hk, "decode mismatch");
        return $"Ctrl+Shift+V = 0x{code:X4}";
    }

    private static string SettingsRoundTrip(string dir)
    {
        var path = Path.Combine(dir, "settings.json");
        var s = AppSettings.Load(path);
        s.MaxEntries = 1234;
        s.Hotkeys["activate"] = new Hotkey(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, 'Q');
        s.Save();
        var t = AppSettings.Load(path);
        Assert(t.MaxEntries == 1234, "MaxEntries not persisted");
        Assert(t.GetHotkey("activate") == new Hotkey(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, 'Q'), "hotkey not persisted");
        var upath = Path.Combine(dir, "app-settings.json");
        var u = UiSettings.Load(upath);
        u.Density = "Compact"; u.NoteColors[42] = "blue";
        u.Save();
        var u2 = UiSettings.Load(upath);
        Assert(u2.Density == "Compact" && u2.NoteColors.GetValueOrDefault(42) == "blue", "app settings not persisted");
        return "settings.json + app-settings.json ok";
    }

    private static string ClipboardRoundTrip(IntPtr hwnd)
    {
        var backup = ClipboardIO.Backup(hwnd);
        if (backup is null) throw new SkipException("clipboard is held by another process");
        try
        {
            const string text = "ClipFox self-test ✓ €";
            const string html = "<p><b>ClipFox</b> self-test ✓</p>";
            var png = TestPng(3, 2);
            Assert(ClipboardIO.Write(hwnd, new ClipboardPayload { Text = text, HtmlFragment = html, Image = png }), "clipboard write failed");
            Assert(ClipboardIO.HasMarker(), "ClipFoxInternal marker missing");
            var snap = ClipboardIO.Read(IntPtr.Zero, 0, readRich: true);
            Assert(snap is not null, "clipboard read failed");
            Assert(snap!.HasMarker && snap.IgnoreReason is not null, "monitor would not ignore our own write");
            // Read the content directly (the monitor path stops at the marker by design).
            Assert(ReadUnicodeText(hwnd) == text, "CF_UNICODETEXT mismatch");
            var cf = ReadFormat(hwnd, ClipFormats.Html);
            Assert(cf is not null && CfHtml.ExtractFragment(cf) == html, "HTML Format mismatch");
            var pngBack = ReadFormat(hwnd, ClipFormats.Png);
            Assert(pngBack is not null && ImageConvert.PngSize(pngBack) == (3, 2), "PNG mismatch");
            Assert(Native.IsClipboardFormatAvailable(Native.CF_DIB), "CF_DIB missing");

            // Password-manager semantics: concealed writes carry the exclusion formats.
            Assert(ClipboardIO.Write(hwnd, new ClipboardPayload { Text = "concealed", Concealed = true }), "concealed write failed");
            Assert(Native.IsClipboardFormatAvailable(ClipFormats.ExcludeFromMonitor), "exclusion format missing");
            return "text, HTML Format, PNG + DIB, marker and exclusion formats ok";
        }
        finally
        {
            ClipboardIO.Restore(hwnd, backup);
        }
    }

    private static byte[]? ReadFormat(IntPtr hwnd, uint format)
    {
        if (!ClipboardIO.TryOpen(hwnd)) return null;
        try
        {
            var h = Native.GetClipboardData(format);
            if (h == IntPtr.Zero) return null;
            long size = (long)(ulong)Native.GlobalSize(h);
            var p = Native.GlobalLock(h);
            if (p == IntPtr.Zero || size <= 0) return null;
            try { var b = new byte[size]; Marshal.Copy(p, b, 0, (int)size); return b; }
            finally { Native.GlobalUnlock(h); }
        }
        finally { Native.CloseClipboard(); }
    }

    private static string? ReadUnicodeText(IntPtr hwnd) =>
        ReadFormat(hwnd, Native.CF_UNICODETEXT) is { } b ? ClipboardIO.DecodeUtf16(b) : null;

    private static string HotkeyRoundTrip(MessageWindow window)
    {
        using var svc = new HotkeyService(window);
        // Obscure combinations so a real user/CI binding is never stolen.
        var candidates = new[] { Native.VK_F24, Native.VK_F23, Native.VK_F22 };
        foreach (var vk in candidates)
        {
            var hk = new Hotkey(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Shift, vk);
            if (svc.Register("selftest", hk, () => { }))
            {
                Assert(svc.IsRegistered("selftest"), "not tracked");
                svc.Unregister("selftest");
                Assert(!svc.IsRegistered("selftest"), "unregister failed");
                return $"{HotkeyService.Format(hk)} registered and released";
            }
        }
        var err = svc.Failures.TryGetValue("selftest", out var f) ? f.Error : 0;
        throw new Exception($"RegisterHotKey failed for all candidates (error {err})");
    }

    private static string ScreenCapture()
    {
        var areas = WinFocus.MonitorWorkAreas();
        if (areas.Count == 0) throw new SkipException("no display attached to this session");
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new Exception("GetDC(NULL) failed");
        IntPtr mem = IntPtr.Zero, bmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            mem = Native.CreateCompatibleDC(screen);
            bmp = Native.CreateCompatibleBitmap(screen, 1, 1);
            Assert(mem != IntPtr.Zero && bmp != IntPtr.Zero, "GDI allocation failed");
            old = Native.SelectObject(mem, bmp);
            var a = areas[0];
            bool ok = Native.BitBlt(mem, 0, 0, 1, 1, screen, a.Left, a.Top, Native.SRCCOPY | Native.CAPTUREBLT);
            Assert(ok, $"BitBlt failed ({Marshal.GetLastWin32Error()})");
            return $"{areas.Count} monitor(s); 1×1 BitBlt ok";
        }
        finally
        {
            if (old != IntPtr.Zero) Native.SelectObject(mem, old);
            if (bmp != IntPtr.Zero) Native.DeleteObject(bmp);
            if (mem != IntPtr.Zero) Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static string CredentialRoundTrip()
    {
        var store = new CredentialManagerSecretStore();
        var name = "selftest-" + Guid.NewGuid().ToString("N")[..12];
        var value = "throwaway ✓ " + Guid.NewGuid().ToString("N");
        if (!store.Set(name, value))
        {
            if (store.LastError == 1312) throw new SkipException("no logon session for Credential Manager (service account)");
            throw new Exception($"CredWrite failed ({store.LastError})");
        }
        try
        {
            Assert(store.Get(name) == value, "read back mismatch");
        }
        finally
        {
            Assert(store.Delete(name), "delete failed");
        }
        Assert(store.Get(name) is null, "credential still present");
        return "ClipFox/selftest-… written, read, deleted";
    }
}
