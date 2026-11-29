using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.App.Services;
using ClipFox.App.UI;
using ClipFox.Core;
using System.Windows.Threading;
using ComTypes = System.Runtime.InteropServices.ComTypes;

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
            Check("Image decoder chain: Qt BI_BITFIELDS, V5 + profile, palette, 565, RLE, GDI+ / WIC fallbacks, raw keep", DecoderChain);
            Check("Wildcard app matcher", Wildcards);
            Check("Clip shortcut encoding (HOTKEYF format)", ShortcutEncoding);
            Check("Settings save / load", () => SettingsRoundTrip(tempDir));
            Check("Hidden message window", () =>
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
            Check("Clipboard capture end to end (real monitor, as the app wires it)", () => CaptureEndToEnd(tempDir));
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

    private static byte[] TestPng(int w, int h) => TestPng(w, h, 0xF0, 0x80, 0x20);

    private static byte[] TestPng(int w, int h, byte r, byte g, byte b)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 0xFF; }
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

    // ------------------------------------------------------------------ image fixtures (what Qt / Lightshot write)

    /// <summary>Qt-style CF_DIB: 40-byte BITMAPINFOHEADER, BI_BITFIELDS, three DWORD masks AFTER the header, bottom-up,
    /// biSizeImage 0, alpha byte 0 — exactly the layout Lightshot's Copy puts on the clipboard.</summary>
    private static byte[] QtBitfieldsDib(int w, int h, byte r, byte g, byte b)
    {
        var dib = new byte[40 + 12 + w * h * 4];
        var s = dib.AsSpan();
        BitConverter.TryWriteBytes(s, 40u);
        BitConverter.TryWriteBytes(s[4..], w);
        BitConverter.TryWriteBytes(s[8..], h);
        BitConverter.TryWriteBytes(s[12..], (ushort)1);
        BitConverter.TryWriteBytes(s[14..], (ushort)32);
        BitConverter.TryWriteBytes(s[16..], 3u);               // BI_BITFIELDS
        BitConverter.TryWriteBytes(s[40..], 0x00FF0000u);
        BitConverter.TryWriteBytes(s[44..], 0x0000FF00u);
        BitConverter.TryWriteBytes(s[48..], 0x000000FFu);
        for (int i = 52; i < dib.Length; i += 4) { dib[i] = b; dib[i + 1] = g; dib[i + 2] = r; dib[i + 3] = 0; }
        return dib;
    }

    /// <summary>CF_DIBV5: 124-byte header, BI_BITFIELDS with an alpha mask, top-down, opaque, and an embedded colour
    /// profile placed after the pixels (bV5ProfileData / bV5ProfileSize).</summary>
    private static byte[] V5DibWithProfile(int w, int h, byte r, byte g, byte b)
    {
        const int header = 124, profileSize = 96;
        int pixels = w * h * 4;
        var dib = new byte[header + pixels + profileSize];
        var s = dib.AsSpan();
        BitConverter.TryWriteBytes(s, (uint)header);
        BitConverter.TryWriteBytes(s[4..], w);
        BitConverter.TryWriteBytes(s[8..], -h);                // top-down
        BitConverter.TryWriteBytes(s[12..], (ushort)1);
        BitConverter.TryWriteBytes(s[14..], (ushort)32);
        BitConverter.TryWriteBytes(s[16..], 3u);
        BitConverter.TryWriteBytes(s[20..], (uint)pixels);
        BitConverter.TryWriteBytes(s[40..], 0x00FF0000u);
        BitConverter.TryWriteBytes(s[44..], 0x0000FF00u);
        BitConverter.TryWriteBytes(s[48..], 0x000000FFu);
        BitConverter.TryWriteBytes(s[52..], 0xFF000000u);
        BitConverter.TryWriteBytes(s[56..], 0x4D424544u);      // PROFILE_EMBEDDED
        BitConverter.TryWriteBytes(s[108..], 4u);              // LCS_GM_IMAGES
        BitConverter.TryWriteBytes(s[112..], (uint)(header + pixels));
        BitConverter.TryWriteBytes(s[116..], (uint)profileSize);
        for (int i = header; i < header + pixels; i += 4) { dib[i] = b; dib[i + 1] = g; dib[i + 2] = r; dib[i + 3] = 0xFF; }
        for (int i = header + pixels; i < dib.Length; i++) dib[i] = 0xA5;
        return dib;
    }

    /// <summary>Colour of one pixel of an encoded image (WIC), as R, G, B, A.</summary>
    private static (byte R, byte G, byte B, byte A) PixelAt(byte[] image, int x, int y)
    {
        using var ms = new MemoryStream(image, writable: false);
        var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(ms,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat | System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var bgra = new System.Windows.Media.Imaging.FormatConvertedBitmap(dec.Frames[0], System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var px = new byte[4];
        bgra.CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), px, 4, 0);
        return (px[2], px[1], px[0], px[3]);
    }

    private static void AssertImage(byte[]? png, (int W, int H) size, (byte R, byte G, byte B) colour, string what)
    {
        Assert(png is not null, $"{what}: no image");
        Assert(ImageConvert.PngSize(png!) == size, $"{what}: size {ImageConvert.PngSize(png!)?.ToString() ?? "unreadable"}, expected {size}");
        foreach (var (x, y) in new[] { (0, 0), (size.W - 1, size.H - 1), (size.W / 2, size.H / 2) })
        {
            var p = PixelAt(png!, x, y);
            Assert(Math.Abs(p.R - colour.R) <= 2 && Math.Abs(p.G - colour.G) <= 2 && Math.Abs(p.B - colour.B) <= 2 && p.A == 255,
                $"{what}: pixel ({x},{y}) is #{p.R:X2}{p.G:X2}{p.B:X2} alpha {p.A}, expected #{colour.R:X2}{colour.G:X2}{colour.B:X2}");
        }
    }

    /// <summary>Every decoder in the chain on a real Windows runner (managed, GDI+, WIC) plus the raw-keep fallback.</summary>
    private static string DecoderChain()
    {
        var notes = new List<string>();
        (byte R, byte G, byte B) qtColour = (0x11, 0x99, 0xEE);

        var qt = QtBitfieldsDib(9, 7, qtColour.R, qtColour.G, qtColour.B);
        var r = ImageCapture.Decode([new ImageCandidate("CF_DIB", ImageKind.Dib, qt)]);
        Assert(r.Format?.Type == ClipTypes.Png && !r.IsRaw, $"Qt BI_BITFIELDS DIB not decoded ({string.Join("; ", r.Failures)})");
        AssertImage(r.Format!.Data, (9, 7), qtColour, "Qt DIB (managed)");
        notes.Add($"Qt DIB: {r.Decoder}");
        AssertImage(ImageConvert.GdiPlusDibToPng(qt), (9, 7), qtColour, "Qt DIB (GDI+)");
        notes.Add("GDI+ ok");
        if (ImageConvert.WicDibToPng(qt) is { } wicQt) { AssertImage(wicQt, (9, 7), qtColour, "Qt DIB (WIC)"); notes.Add("WIC ok"); }
        else notes.Add("WIC can't read BI_BITFIELDS (GDI+ covers it)");

        var v5 = V5DibWithProfile(6, 5, 0xC0, 0x30, 0x60);
        var r5 = ImageCapture.Decode([new ImageCandidate("CF_DIBV5", ImageKind.Dib, v5)]);
        AssertImage(r5.Format?.Data, (6, 5), (0xC0, 0x30, 0x60), "V5 + profile");
        if (ImageConvert.GdiPlusDibToPng(v5) is { } gdiV5) { AssertImage(gdiV5, (6, 5), (0xC0, 0x30, 0x60), "V5 + profile (GDI+)"); notes.Add("GDI+ V5 ok"); }
        else notes.Add("GDI+ declined V5 + profile (managed decoder covers it)");

        // 8-bit palette, bottom-up, width 3 (padded rows): every pixel uses palette entry 7.
        var pal = new byte[40 + 256 * 4 + 4 * 2];
        BitConverter.TryWriteBytes(pal.AsSpan(0), 40u);
        BitConverter.TryWriteBytes(pal.AsSpan(4), 3);
        BitConverter.TryWriteBytes(pal.AsSpan(8), 2);
        BitConverter.TryWriteBytes(pal.AsSpan(12), (ushort)1);
        BitConverter.TryWriteBytes(pal.AsSpan(14), (ushort)8);
        pal[40 + 7 * 4] = 0x22; pal[40 + 7 * 4 + 1] = 0x44; pal[40 + 7 * 4 + 2] = 0x88;
        for (int row = 0; row < 2; row++) for (int x = 0; x < 3; x++) pal[40 + 1024 + row * 4 + x] = 7;
        AssertImage(ImageCapture.Decode([new ImageCandidate("CF_DIB", ImageKind.Dib, pal)]).Format?.Data, (3, 2), (0x88, 0x44, 0x22), "8-bit palette");

        // 16-bit 565 BI_BITFIELDS (masks after the header): pure green.
        var d565 = new byte[40 + 12 + 4 * 2];
        BitConverter.TryWriteBytes(d565.AsSpan(0), 40u);
        BitConverter.TryWriteBytes(d565.AsSpan(4), 2);
        BitConverter.TryWriteBytes(d565.AsSpan(8), 2);
        BitConverter.TryWriteBytes(d565.AsSpan(12), (ushort)1);
        BitConverter.TryWriteBytes(d565.AsSpan(14), (ushort)16);
        BitConverter.TryWriteBytes(d565.AsSpan(16), 3u);
        BitConverter.TryWriteBytes(d565.AsSpan(40), 0xF800u);
        BitConverter.TryWriteBytes(d565.AsSpan(44), 0x07E0u);
        BitConverter.TryWriteBytes(d565.AsSpan(48), 0x001Fu);
        for (int i = 52; i < d565.Length; i += 2) BitConverter.TryWriteBytes(d565.AsSpan(i), (ushort)0x07E0);
        AssertImage(ImageCapture.Decode([new ImageCandidate("CF_DIB", ImageKind.Dib, d565)]).Format?.Data, (2, 2), (0, 0xFF, 0), "16-bit 565");

        // RLE8 (the managed decoder leaves it to GDI+ / WIC): 4 × 2, every pixel palette entry 1.
        var rle = new List<byte>();
        var head = new byte[40 + 256 * 4];
        BitConverter.TryWriteBytes(head.AsSpan(0), 40u);
        BitConverter.TryWriteBytes(head.AsSpan(4), 4);
        BitConverter.TryWriteBytes(head.AsSpan(8), 2);
        BitConverter.TryWriteBytes(head.AsSpan(12), (ushort)1);
        BitConverter.TryWriteBytes(head.AsSpan(14), (ushort)8);
        BitConverter.TryWriteBytes(head.AsSpan(16), 1u);       // BI_RLE8
        BitConverter.TryWriteBytes(head.AsSpan(20), 8u);       // biSizeImage (required for RLE)
        head[40 + 4] = 0x10; head[40 + 5] = 0x70; head[40 + 6] = 0xD0;
        rle.AddRange(head);
        rle.AddRange(new byte[] { 4, 1, 0, 0, 4, 1, 0, 1 });   // run, end of line, run, end of bitmap
        var rr = ImageCapture.Decode([new ImageCandidate("CF_DIB", ImageKind.Dib, rle.ToArray())]);
        AssertImage(rr.Format?.Data, (4, 2), (0xD0, 0x70, 0x10), "RLE8");
        notes.Add($"RLE8: {rr.Decoder}");

        // Nothing can decode it (BI_JPEG with garbage): the raw CF_DIB is kept, sized from the header.
        var junk = new byte[40 + 64];
        BitConverter.TryWriteBytes(junk.AsSpan(0), 40u);
        BitConverter.TryWriteBytes(junk.AsSpan(4), 33);
        BitConverter.TryWriteBytes(junk.AsSpan(8), 22);
        BitConverter.TryWriteBytes(junk.AsSpan(12), (ushort)1);
        BitConverter.TryWriteBytes(junk.AsSpan(16), 4u);       // BI_JPEG
        for (int i = 40; i < junk.Length; i++) junk[i] = 0x5A;
        var rj = ImageCapture.Decode([new ImageCandidate("CF_DIB", ImageKind.Dib, junk)]);
        Assert(rj.IsRaw && rj.Format?.Type == ClipTypes.RawDib && rj.Size == (33, 22), $"undecodable DIB not kept raw ({rj.Decoder})");
        Assert(ClipboardMonitor.Describe(null, null, rj.Size, 100) == "Image (33 × 22)", "raw image description");
        notes.Add("raw keep ok");

        // A padded PNG (GlobalSize / IStream rounding) is trimmed, not rejected.
        var png = TestPng(4, 4, 1, 2, 3);
        var rp = ImageCapture.Decode([new ImageCandidate("PNG", ImageKind.Png, png.Concat(new byte[100]).ToArray())]);
        Assert(rp.Format is not null && rp.Format.Data.Length == png.Length, "padded PNG not trimmed");
        return string.Join("; ", notes);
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
            foreach (var f in new[] { ClipFormats.Png, ClipFormats.Rtf, ClipFormats.Html })
                Assert(f >= 0xC000 && ClipFormats.IsHGlobalFormat(f), $"registered format {ClipFormats.Name(f)} not treated as HGLOBAL");
            return "text, HTML Format, PNG + DIB, marker and exclusion formats ok";
        }
        finally
        {
            ClipboardIO.Restore(hwnd, backup);
        }
    }

    // ------------------------------------------------------------------ end-to-end capture

    /// <summary>Pumps this (STA, UI) thread's dispatcher until <paramref name="done"/> or the timeout.</summary>
    private static bool PumpUntil(Func<bool> done, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed > timeout) return false;
            var frame = new DispatcherFrame();
            var t = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(20) };
            t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
            t.Start();
            Dispatcher.PushFrame(frame);
        }
        return true;
    }

    private static T Wait<T>(Task<T> task, string what)
    {
        if (!PumpUntil(() => task.IsCompleted, TimeSpan.FromSeconds(15))) throw new TimeoutException($"{what} timed out");
        return task.GetAwaiter().GetResult();
    }

    /// <summary>Plain Win32 clipboard write (EmptyClipboard + SetClipboardData per format) from the calling thread.</summary>
    private static bool RawWrite(IntPtr hwnd, params (uint Format, byte[] Data)[] items)
    {
        if (!ClipboardIO.TryOpen(hwnd)) return false;
        try
        {
            if (!Native.EmptyClipboard()) return false;
            foreach (var (format, data) in items)
            {
                var h = ClipboardIO.ToHGlobal(data);
                if (h == IntPtr.Zero) return false;
                if (Native.SetClipboardData(format, h) == IntPtr.Zero) { Native.GlobalFree(h); return false; }
            }
            return true;
        }
        finally { Native.CloseClipboard(); }
    }

    private static byte[] Dword(uint v) => BitConverter.GetBytes(v);

    /// <summary>OLE data object that renders its text only when asked (delayed rendering through OleSetClipboard).</summary>
    private sealed class LazyTextDataObject(string text) : System.Windows.IDataObject
    {
        public int Renders;
        private static bool IsText(string f) => f == System.Windows.DataFormats.UnicodeText;
        public object? GetData(string format) => GetData(format, true);
        public object? GetData(Type format) => null;
        public object? GetData(string format, bool autoConvert)
        {
            if (!IsText(format)) return null;
            Interlocked.Increment(ref Renders);
            return text;
        }
        public bool GetDataPresent(string format) => IsText(format);
        public bool GetDataPresent(Type format) => false;
        public bool GetDataPresent(string format, bool autoConvert) => IsText(format);
        public string[] GetFormats() => [System.Windows.DataFormats.UnicodeText];
        public string[] GetFormats(bool autoConvert) => GetFormats();
        public void SetData(object data) => throw new NotSupportedException();
        public void SetData(string format, object data) => throw new NotSupportedException();
        public void SetData(Type format, object data) => throw new NotSupportedException();
        public void SetData(string format, object data, bool autoConvert) => throw new NotSupportedException();
    }

    /// <summary>
    /// A Qt-style OLE data object (what Lightshot's Copy hands to OleSetClipboard): every format is rendered only when a
    /// reader asks (delayed rendering). CF_DIB / CF_DIBV5 come as TYMED_HGLOBAL; "PNG" only as TYMED_ISTREAM.
    /// </summary>
    [ComVisible(true)]
    public sealed class QtStyleDataObject : ComTypes.IDataObject
    {
        private const int DV_E_FORMATETC = unchecked((int)0x80040064), DV_E_TYMED = unchecked((int)0x80040069),
            OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003), DATA_S_SAMEFORMATETC = 0x00040130, S_OK = 0;
        private readonly List<(short Cf, ComTypes.TYMED Tymed, byte[] Data)> _formats = new();
        public int Renders;

        public QtStyleDataObject Add(uint format, ComTypes.TYMED tymed, byte[] data)
        {
            _formats.Add((unchecked((short)format), tymed, data));
            return this;
        }

        public void GetData(ref ComTypes.FORMATETC format, out ComTypes.STGMEDIUM medium)
        {
            medium = default;
            foreach (var f in _formats)
            {
                if (f.Cf != format.cfFormat) continue;
                if ((format.tymed & f.Tymed) == 0) throw new COMException("unsupported medium", DV_E_TYMED);
                Interlocked.Increment(ref Renders);
                if (f.Tymed == ComTypes.TYMED.TYMED_HGLOBAL)
                {
                    medium.tymed = ComTypes.TYMED.TYMED_HGLOBAL;
                    medium.unionmember = ClipboardIO.ToHGlobal(f.Data);
                    return;
                }
                // A stream over an HGLOBAL (its size is GlobalSize, so the PNG may be followed by zero padding, as
                // with real apps); the reader releases it through ReleaseStgMedium.
                var hg = ClipboardIO.ToHGlobal(f.Data);
                int hr = Native.CreateStreamOnHGlobal(hg, true, out var stream);
                if (hr != 0) { Native.GlobalFree(hg); Marshal.ThrowExceptionForHR(hr); }
                medium.tymed = ComTypes.TYMED.TYMED_ISTREAM;
                medium.unionmember = stream;
                return;
            }
            throw new COMException("unsupported format", DV_E_FORMATETC);
        }

        public void GetDataHere(ref ComTypes.FORMATETC format, ref ComTypes.STGMEDIUM medium) => throw new NotImplementedException();

        public int QueryGetData(ref ComTypes.FORMATETC format)
        {
            foreach (var f in _formats)
                if (f.Cf == format.cfFormat) return (format.tymed & f.Tymed) != 0 ? S_OK : DV_E_TYMED;
            return DV_E_FORMATETC;
        }

        public int GetCanonicalFormatEtc(ref ComTypes.FORMATETC formatIn, out ComTypes.FORMATETC formatOut)
        {
            formatOut = formatIn;
            formatOut.ptd = IntPtr.Zero;
            return DATA_S_SAMEFORMATETC;
        }

        public void SetData(ref ComTypes.FORMATETC formatIn, ref ComTypes.STGMEDIUM medium, bool release) => throw new NotImplementedException();

        public ComTypes.IEnumFORMATETC EnumFormatEtc(ComTypes.DATADIR direction)
        {
            if (direction != ComTypes.DATADIR.DATADIR_GET) throw new NotImplementedException();
            return new FormatEnumerator(_formats.Select(f => new ComTypes.FORMATETC
            {
                cfFormat = f.Cf, dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = f.Tymed,
            }).ToArray());
        }

        public int DAdvise(ref ComTypes.FORMATETC pFormatetc, ComTypes.ADVF advf, ComTypes.IAdviseSink adviseSink, out int connection)
        {
            connection = 0;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        public void DUnadvise(int connection) => throw new COMException("no advise", OLE_E_ADVISENOTSUPPORTED);

        public int EnumDAdvise(out ComTypes.IEnumSTATDATA? enumAdvise)
        {
            enumAdvise = null;
            return OLE_E_ADVISENOTSUPPORTED;
        }
    }

    [ComVisible(true)]
    public sealed class FormatEnumerator : ComTypes.IEnumFORMATETC
    {
        private readonly ComTypes.FORMATETC[] _items;
        private int _pos;

        public FormatEnumerator(ComTypes.FORMATETC[] items, int pos = 0) { _items = items; _pos = pos; }

        public int Next(int celt, ComTypes.FORMATETC[] rgelt, int[]? pceltFetched)
        {
            int n = 0;
            while (n < celt && _pos < _items.Length) rgelt[n++] = _items[_pos++];
            if (pceltFetched is { Length: > 0 }) pceltFetched[0] = n;
            return n == celt ? 0 : 1;
        }

        public int Skip(int celt)
        {
            _pos = Math.Min(_items.Length, _pos + celt);
            return _pos < _items.Length ? 0 : 1;
        }

        public int Reset() { _pos = 0; return 0; }

        public void Clone(out ComTypes.IEnumFORMATETC newEnum) => newEnum = new FormatEnumerator(_items, _pos);
    }

    /// <summary>
    /// A second clipboard listener in this process, simulating another clipboard manager: on every WM_CLIPBOARDUPDATE (while active) it opens
    /// the clipboard, holds it for <see cref="HoldMs"/> and then reads <see cref="ReadFormat"/> (forcing delayed rendering
    /// while it still holds the clipboard), on its own STA thread.
    /// </summary>
    private sealed class FakeClipboardManager : IDisposable
    {
        private readonly StaWorker _thread = new("ClipFox self-test fake clipboard manager");
        private readonly MessageWindow _window;
        public volatile bool Active;
        public volatile int HoldMs;
        public uint ReadFormat;
        public int Holds;

        public FakeClipboardManager()
        {
            _window = Wait(_thread.Run(() =>
            {
                var w = new MessageWindow("ClipFoxSelfTestFakeClipboardManager");
                w.Subscribe(OnMessage);
                if (!Native.AddClipboardFormatListener(w.Handle)) throw new Exception("fake clipboard manager: AddClipboardFormatListener failed");
                return w;
            }), "fake clipboard manager start");
        }

        private bool OnMessage(int msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg != Native.WM_CLIPBOARDUPDATE || !Active) return false;
            if (!Native.OpenClipboard(_window.Handle)) return true;
            try
            {
                Interlocked.Increment(ref Holds);
                Thread.Sleep(HoldMs);
                if (ReadFormat != 0)
                {
                    var h = Native.GetClipboardData(ReadFormat);
                    if (h != IntPtr.Zero) _ = Native.GlobalSize(h);
                }
            }
            finally { Native.CloseClipboard(); }
            return true;
        }

        public void Dispose()
        {
            Active = false;
            try
            {
                Wait(_thread.Run(() => { Native.RemoveClipboardFormatListener(_window.Handle); _window.Dispose(); return true; }), "fake clipboard manager stop");
            }
            catch { }
            _thread.Dispose();
        }
    }

    /// <summary>OleSetClipboard from the calling STA thread (retried while the clipboard is busy).</summary>
    private static bool OleSet(ComTypes.IDataObject data)
    {
        Native.OleInitialize(IntPtr.Zero);
        for (int i = 0; i < 20; i++)
        {
            if (Native.OleSetClipboard(data) == 0) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>
    /// The user-facing capture path, end to end on a real desktop: the monitor is created exactly as App.OnStartup
    /// does (new MessageWindow, new ClipboardMonitor, ApplySettings with default settings) on this STA thread, while a
    /// separate STA thread writes the clipboard the way other apps do. Each case must be stored (or skipped for the
    /// right reason) within 3 s, and the stored clips must be returned by the Quick Paste window's own query.
    /// </summary>
    private static string CaptureEndToEnd(string dir)
    {
        var (oldStore, oldSettings, oldUi) = (AppServices.Store, AppServices.Settings, AppServices.Ui);
        using var writer = new StaWorker("ClipFox self-test writer");
        var backup = Wait(writer.Run(() => ClipboardIO.Backup(writer.Hwnd)), "clipboard backup");
        if (backup is null) throw new SkipException("clipboard is held by another process");

        var store = new ClipStore(Path.Combine(dir, "capture.db"));
        AppServices.Store = store;
        AppServices.Settings = new AppSettings();
        AppServices.Ui = new UiSettings();
        CaptureDiagnostics.Clear();
        MessageWindow? window = null;
        ClipboardMonitor? monitor = null;
        var report = new List<string>();
        try
        {
            window = new MessageWindow();
            monitor = new ClipboardMonitor(window);
            monitor.ApplySettings();
            Assert(monitor.IsListening, "the monitor did not start");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            PumpUntil(() => false, TimeSpan.FromMilliseconds(300));

            int Count() => store.Clips(new ClipFilter { Limit = 0 }).Count;

            var storedIds = new List<long>();
            void Case(string name, Func<bool> write, string? expectStoredText = null, (int W, int H)? expectImage = null, string? expectSkip = null,
                (byte R, byte G, byte B)? expectColour = null, int timeoutSeconds = 3)
            {
                int before = Count();
                long decisions = CaptureDiagnostics.Total;
                Assert(Wait(writer.Run(write), name), $"{name}: writing the clipboard failed");
                bool decided = PumpUntil(() => CaptureDiagnostics.Total > decisions
                        && (expectSkip is not null ? CaptureDiagnostics.Latest()?.Decision.StartsWith("skipped", StringComparison.Ordinal) == true : Count() > before),
                    TimeSpan.FromSeconds(timeoutSeconds));
                var lastEntry = CaptureDiagnostics.Latest();
                var last = lastEntry?.Decision ?? "(none)";
                var details = lastEntry is { Details.Count: > 0 } ? " [" + string.Join(" | ", lastEntry.Details) + "]" : "";
                if (expectSkip is not null)
                {
                    Assert(decided, $"{name}: no skip decision within {timeoutSeconds} s; last \"{last}\"{details} (listener {CaptureDiagnostics.ListenerEvents}, poll {CaptureDiagnostics.PollEvents})");
                    Assert(last.Contains(expectSkip, StringComparison.Ordinal), $"{name}: expected a skip ({expectSkip}), got \"{last}\"");
                    Assert(Count() == before, $"{name}: content was stored but must be skipped");
                    report.Add($"{name}: skipped");
                    return;
                }
                Assert(decided, $"{name}: not stored within {timeoutSeconds} s; last decision \"{last}\"{details} (listener {CaptureDiagnostics.ListenerEvents}, poll {CaptureDiagnostics.PollEvents})");
                // Let a re-queued or duplicate capture of the same change settle before counting.
                PumpUntil(() => false, TimeSpan.FromMilliseconds(150));
                Assert(Count() == before + 1, $"{name}: expected one new clip, store has {Count() - before}");
                var clip = store.Clips(new ClipFilter { Limit = 1 })[0];
                storedIds.Add(clip.Id);
                if (expectStoredText is not null)
                {
                    var data = store.Data(clip.Id, ClipTypes.PlainText);
                    Assert(data is not null && Encoding.UTF8.GetString(data) == expectStoredText, $"{name}: stored text differs");
                }
                if (expectImage is { } size)
                {
                    var png = store.Data(clip.Id, ClipTypes.Png);
                    Assert(png is not null && ImageConvert.PngSize(png) == size, $"{name}: stored image missing or wrong size; decision \"{last}\"{details}");
                    if (expectColour is { } colour) AssertImage(png, size, colour, name);
                    Assert(clip.Text == $"Image ({size.W} × {size.H})", $"{name}: description \"{clip.Text}\"");
                }
                var how = last.IndexOf(" from ", StringComparison.Ordinal) is int k and >= 0 ? last[(k + 6)..].TrimEnd(')') : "";
                report.Add($"{name}: stored{(how.Length > 0 ? $" ({how})" : "")}");
            }

            const string plain = "ClipFox capture test: plain Unicode text ✓";
            const string forms = "ClipFox capture test: WinForms Clipboard.SetText";
            const string noCloud = "ClipFox capture test: CanUploadToCloudClipboard = 0";
            const string delayed = "ClipFox capture test: OLE delayed rendering";
            var hwnd = writer.Hwnd;

            Case("(a) Unicode text", () => RawWrite(hwnd, (Native.CF_UNICODETEXT, ClipboardIO.Utf16Z(plain))), expectStoredText: plain);
            Case("(a2) WinForms SetText", () =>
            {
                for (int i = 0; ; i++)
                {
                    try { System.Windows.Forms.Clipboard.SetText(forms); return true; }
                    catch (ExternalException) when (i < 10) { Thread.Sleep(50); }
                }
            }, expectStoredText: forms);
            Case("(b) text + CanUploadToCloudClipboard=0", () => RawWrite(hwnd,
                (Native.CF_UNICODETEXT, ClipboardIO.Utf16Z(noCloud)), (ClipFormats.CanUploadToCloud, Dword(0))), expectStoredText: noCloud);

            var shot = TestPng(5, 4);
            var (shotDib, _) = ImageConvert.ToDibs(shot);
            Assert(shotDib is not null, "test DIB");
            Case("(c) PNG + CF_DIB (Snipping Tool style)", () => RawWrite(hwnd,
                (ClipFormats.Png, shot), (Native.CF_DIB, shotDib!), (ClipFormats.CanUploadToCloud, Dword(0))), expectImage: (5, 4), expectColour: (0xF0, 0x80, 0x20));

            byte[]? directDib = null;
            Case("(d) CF_BITMAP only", () =>
            {
                var bits = new byte[6 * 3 * 4];
                for (int i = 0; i < bits.Length; i += 4) { bits[i] = 0x40; bits[i + 1] = 0xC0; bits[i + 2] = 0x10; }
                var hbmp = Native.CreateBitmap(6, 3, 1, 32, bits);
                if (hbmp == IntPtr.Zero || !ClipboardIO.TryOpen(hwnd)) return false;
                try
                {
                    if (!Native.EmptyClipboard()) return false;
                    if (Native.SetClipboardData(Native.CF_BITMAP, hbmp) == IntPtr.Zero) { Native.DeleteObject(hbmp); return false; }
                    // Also exercise the GetDIBits fallback directly (Windows may synthesize CF_DIB for the monitor).
                    directDib = ClipboardIO.ReadBitmapAsDib(ClipboardIO.MaxFormatBytes, new ClipboardSnapshot());
                    return true;
                }
                finally { Native.CloseClipboard(); }
            }, expectImage: (6, 3), expectColour: (0x10, 0xC0, 0x40));
            Assert(directDib is not null && ImageConvert.DibToPng(directDib) is { } dp && ImageConvert.PngSize(dp) == (6, 3), "CF_BITMAP → DIB (GetDIBits) failed");

            var lazy = new LazyTextDataObject(delayed);
            Case("(e) OLE data object, delayed rendering", () =>
            {
                for (int i = 0; ; i++)
                {
                    try { System.Windows.Clipboard.SetDataObject(lazy, copy: false); return true; }
                    catch (ExternalException) when (i < 10) { Thread.Sleep(50); }
                }
            }, expectStoredText: delayed);
            Assert(lazy.Renders > 0, "(e) the data object was never asked to render");

            // (f) / (iv) Same as other clipboard managers: "don't show in clipboard history" alone is recorded by default...
            const string noHistory = "ClipFox capture test: CanIncludeInClipboardHistory = 0 is recorded, as other clipboard managers do";
            Case("(f) CanIncludeInClipboardHistory=0 ⇒ stored (as other clipboard managers do)", () => RawWrite(hwnd,
                (Native.CF_UNICODETEXT, ClipboardIO.Utf16Z(noHistory)), (ClipFormats.CanIncludeInHistory, Dword(0))), expectStoredText: noHistory);
            // ...and skipped only with the stricter setting.
            AppServices.Ui.SkipNoHistoryCopies = true;
            try
            {
                Case("(f2) CanIncludeInClipboardHistory=0 with the strict setting ⇒ skipped", () => RawWrite(hwnd,
                    (Native.CF_UNICODETEXT, ClipboardIO.Utf16Z("strict: must not be stored")), (ClipFormats.CanIncludeInHistory, Dword(0))),
                    expectSkip: "CanIncludeInClipboardHistory=0");
            }
            finally { AppServices.Ui.SkipNoHistoryCopies = false; }
            Case("(g) ClipFox's own marker", () => ClipboardIO.Write(hwnd, new ClipboardPayload { Text = "own write: must not be stored" }),
                expectSkip: "own write");
            Case("(h) / (v) ExcludeClipboardContentFromMonitorProcessing ⇒ skipped", () => RawWrite(hwnd,
                (Native.CF_UNICODETEXT, ClipboardIO.Utf16Z("excluded: must not be stored")), (ClipFormats.ExcludeFromMonitor, Dword(1))),
                expectSkip: "ExcludeClipboardContentFromMonitorProcessing");
            Case("(h2) Clipboard Viewer Ignore ⇒ skipped", () => RawWrite(hwnd,
                (Native.CF_UNICODETEXT, ClipboardIO.Utf16Z("viewer ignore: must not be stored")), (ClipFormats.ViewerIgnore, Dword(1))),
                expectSkip: "Clipboard Viewer Ignore");

            // (i) The user's case: Lightshot (Qt) Copy → OleSetClipboard with a delayed-rendering IDataObject offering
            // CF_DIB (BI_BITFIELDS, masks after a 40-byte header), CF_DIBV5 (+ profile) and "PNG" as TYMED_ISTREAM.
            (byte R, byte G, byte B) qtColour = (0x11, 0x99, 0xEE);
            QtStyleDataObject QtObject(int w, int h, (byte R, byte G, byte B) c) => new QtStyleDataObject()
                .Add(Native.CF_DIB, ComTypes.TYMED.TYMED_HGLOBAL, QtBitfieldsDib(w, h, c.R, c.G, c.B))
                .Add(Native.CF_DIBV5, ComTypes.TYMED.TYMED_HGLOBAL, V5DibWithProfile(w, h, c.R, c.G, c.B))
                .Add(ClipFormats.Png, ComTypes.TYMED.TYMED_ISTREAM, TestPng(w, h, c.R, c.G, c.B));
            var qt = QtObject(23, 17, qtColour);
            Case("(i) Qt-style image (OLE delayed rendering: CF_DIB BI_BITFIELDS, CF_DIBV5, PNG as IStream)", () => OleSet(qt),
                expectImage: (23, 17), expectColour: qtColour, timeoutSeconds: 8);
            Assert(qt.Renders > 0, "(i) the Qt-style data object was never asked to render");

            using var otherManager = new FakeClipboardManager();
            // (ii) The same while a second clipboard manager opens the clipboard on the change, holds it for
            // 800 ms and then reads CF_DIB. Before 2.0.2 ClipFox gave up after ~0.4 s: "clipboard busy", copy lost.
            (byte R, byte G, byte B) otherManagerColour = (0xE0, 0x40, 0x90);
            var qt2 = QtObject(31, 13, otherManagerColour);
            otherManager.HoldMs = 800; otherManager.ReadFormat = Native.CF_DIB; otherManager.Active = true;
            int holdsBefore = otherManager.Holds;
            try
            {
                Case("(ii) Qt-style image while another clipboard manager holds the clipboard for 800 ms", () => OleSet(qt2),
                    expectImage: (31, 13), expectColour: otherManagerColour, timeoutSeconds: 12);
            }
            finally { otherManager.Active = false; }
            Assert(otherManager.Holds > holdsBefore, "(ii) the simulated clipboard manager never opened the clipboard");
            var waited2 = CaptureDiagnostics.Recent().FirstOrDefault()?.Details.FirstOrDefault(d => d.StartsWith("clipboard was held", StringComparison.Ordinal));
            report.Add(waited2 is not null ? $"(ii) contention reproduced: {waited2}" : "(ii) note: ClipFox opened the clipboard before the simulated manager");

            // (iii) CF_BITMAP only, while another thread holds the clipboard for 1.5 s.
            otherManager.HoldMs = 1500; otherManager.ReadFormat = 0; otherManager.Active = true;
            holdsBefore = otherManager.Holds;
            try
            {
                Case("(iii) CF_BITMAP-only image while the clipboard is held for 1.5 s", () =>
                {
                    var bits = new byte[12 * 9 * 4];
                    for (int i = 0; i < bits.Length; i += 4) { bits[i] = 0x33; bits[i + 1] = 0x66; bits[i + 2] = 0xCC; }
                    var hbmp = Native.CreateBitmap(12, 9, 1, 32, bits);
                    if (hbmp == IntPtr.Zero || !ClipboardIO.TryOpen(hwnd)) return false;
                    try
                    {
                        if (!Native.EmptyClipboard()) return false;
                        if (Native.SetClipboardData(Native.CF_BITMAP, hbmp) == IntPtr.Zero) { Native.DeleteObject(hbmp); return false; }
                        return true;
                    }
                    finally { Native.CloseClipboard(); }
                }, expectImage: (12, 9), expectColour: (0xCC, 0x66, 0x33), timeoutSeconds: 12);
            }
            finally { otherManager.Active = false; }
            Assert(otherManager.Holds > holdsBefore, "(iii) the clipboard was never held by the other thread");
            var waited3 = CaptureDiagnostics.Recent().FirstOrDefault()?.Details.FirstOrDefault(d => d.StartsWith("clipboard was held", StringComparison.Ordinal));
            if (waited3 is not null) report.Add($"(iii) contention reproduced: {waited3}");

            // Exactly the expected clips, and the Quick Paste window's query (after Show) returns them newest first.
            Assert(Count() == storedIds.Count, $"store has {Count()} clips, expected {storedIds.Count}");
            var shown = store.Clips(QuickPasteQuery.Build(null, "", AppServices.Ui, AppServices.Settings));
            Assert(shown.Count == storedIds.Count, $"Quick Paste query returns {shown.Count} clips, expected {storedIds.Count}");
            Assert(shown.Select(c => c.Id).SequenceEqual(Enumerable.Reverse(storedIds)), "Quick Paste order is not newest first");
            Assert(shown.Any(c => c.Text == noCloud) && shown.Any(c => c.Text == forms) && shown.Any(c => c.Text == delayed)
                   && shown.Any(c => c.Text == noHistory) && shown.Any(c => c.Text == plain), "Quick Paste query misses a clip");
            return $"{string.Join("; ", report)}; {storedIds.Count} clips; Quick Paste query ok; listener events {CaptureDiagnostics.ListenerEvents}, " +
                   $"poll events {CaptureDiagnostics.PollEvents}, listener registered {monitor.ListenerRegistered}";
        }
        finally
        {
            monitor?.Dispose();
            window?.Dispose();
            try { Wait(writer.Run(() => { ClipboardIO.Restore(writer.Hwnd, backup); return true; }), "clipboard restore"); } catch { }
            AppServices.Store = oldStore;
            AppServices.Settings = oldSettings;
            AppServices.Ui = oldUi;
            store.Dispose();
            CaptureDiagnostics.Clear();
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
