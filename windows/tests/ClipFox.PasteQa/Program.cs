// CF-QA1b R2: synthetic same-app copy/paste through the app's own PasteService (-> PasteBuilder / ClipboardIO.Write).
// Flow per case:  [another app] writes synthetic formats  ->  ClipFox capture path (ClipboardIO.Read + ClipboardMonitor.Convert)
//   ->  ClipStore  ->  PasteService.PasteClipsAsync(Original)  ->  read the clipboard back like a target app would.
// Same file runs on v2.0.2 and on the candidate (internal types are reached by reflection). No Ctrl+V keystroke is sent
// (PasteService is called with no target window); a consuming app is simulated by reading the clipboard.
// SAFETY: touches the real clipboard, so it only runs on a GitHub Actions Windows runner.
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using ClipFox.Core;

namespace ClipFox.PasteQa;

internal sealed record Check(string Name, bool Pass, string Detail);

internal sealed class CaseResult
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Result { get; set; } = "";               // PASS / FAIL / ERROR
    public string? Error { get; set; }
    public List<string> StoredTypes { get; set; } = new();
    public bool PasteReturned { get; set; }
    public List<string> ClipboardAfterPaste { get; set; } = new();
    public List<Check> Checks { get; set; } = new();
    public List<Check> ConsumerChecks { get; set; } = new();   // read through System.Windows.Clipboard (a WPF "target app")
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string label = "unlabelled", outPath = "paste-results.json";
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--label") label = args[i + 1];
            else if (args[i] == "--out") outPath = args[i + 1];
        }
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" || Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows")
        {
            Console.Error.WriteLine("REFUSING TO RUN: this harness overwrites the system clipboard and only runs on a GitHub Actions Windows runner.");
            return 3;
        }

        var app = typeof(ClipFox.Core.ClipStore).Assembly.GetName().Version;
        var appAsm = AppAsm();
        var results = new List<CaseResult>();
        string fatal = "";
        try
        {
            using var h = new Harness(appAsm);
            foreach (var c in Cases.All())
                results.Add(h.Run(c));
        }
        catch (Exception ex) { fatal = ex.ToString(); Console.Error.WriteLine(fatal); }

        var doc = new
        {
            label,
            runner = "GitHub Windows runner, synthetic, one OS image; not a physical-device matrix",
            os = Environment.OSVersion.ToString(),
            appAssembly = appAsm.GetName().Name + " " + appAsm.GetName().Version,
            sha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            fatal,
            results,
        };
        File.WriteAllText(outPath, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var r in results)
        {
            Console.WriteLine($"[{label}] {r.Id,-9} {r.Result,-5} {r.Title}");
            foreach (var c in r.Checks) Console.WriteLine($"      {(c.Pass ? "ok  " : "FAIL")} {c.Name}: {c.Detail}");
            foreach (var c in r.ConsumerChecks) Console.WriteLine($"      {(c.Pass ? "ok  " : "FAIL")} (consumer) {c.Name}: {c.Detail}");
            if (r.Error is not null) Console.WriteLine("      ERROR " + r.Error);
        }
        Console.WriteLine($"[{label}] cases={results.Count} pass={results.Count(r => r.Result == "PASS")} fail={results.Count(r => r.Result == "FAIL")} error={results.Count(r => r.Result == "ERROR")}");
        return fatal.Length > 0 ? 2 : 0;   // per-case failures are data: the compare step decides what is a regression
    }

    internal static System.Reflection.Assembly AppAsm()
    {
        // ClipFox.exe (assembly name "ClipFox") is referenced through the ClipFox.App project.
        return System.Reflection.Assembly.Load("ClipFox");
    }
}

internal sealed record Case(string Id, string Title, Func<(List<(uint Id, byte[] Data)> Source, bool KeepAll)> Build, Action<Verify> Expect);

internal sealed class Verify
{
    public required List<(string Name, uint Id, byte[] Data)> Clip;
    public required List<Check> Checks;
    public required Func<string, uint> Reg;
    public byte[]? Get(string name) { var f = Clip.FirstOrDefault(x => x.Name == name); return f.Name is null ? null : f.Data; }
    public byte[]? Get(uint id) { var f = Clip.FirstOrDefault(x => x.Id == id); return f.Name is null ? null : f.Data; }
    public void Add(string n, bool ok, string d) => Checks.Add(new Check(n, ok, d));
}

internal static class Cases
{
    public const uint CF_UNICODETEXT = 13, CF_HDROP = 15, CF_DIB = 8, CF_DIBV5 = 17;

    public static byte[] U16(string s) => Encoding.Unicode.GetBytes(s + "\0");
    public static string FromU16(byte[]? b)
    {
        if (b is null) return "<missing>";
        var s = Encoding.Unicode.GetString(b);
        int n = s.IndexOf('\0');
        return n >= 0 ? s[..n] : s;
    }
    public static string Sha(byte[]? b) => b is null ? "<missing>" : Convert.ToHexString(SHA256.HashData(b))[..12];
    public static byte[] TrimNul(byte[] b) { int n = b.Length; while (n > 0 && b[n - 1] == 0) n--; return b[..n]; }

    public static byte[] SyntheticPng(out int w, out int h, out byte[] bgra)
    {
        w = 4; h = 3;
        bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bgra[o] = (byte)(40 + x * 50); bgra[o + 1] = (byte)(200 - y * 60); bgra[o + 2] = (byte)(30 + x * 20 + y * 40); bgra[o + 3] = 255;
            }
        var src = BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, bgra, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public static (int W, int H, byte[] Bgra)? DecodeBgra(byte[] png)
    {
        try
        {
            var dec = new PngBitmapDecoder(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var f = new FormatConvertedBitmap(dec.Frames[0], System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var px = new byte[f.PixelWidth * f.PixelHeight * 4];
            f.CopyPixels(px, f.PixelWidth * 4, 0);
            return (f.PixelWidth, f.PixelHeight, px);
        }
        catch { return null; }
    }

    public static byte[] DropFilesWide(IReadOnlyList<string> files)
    {
        var body = Encoding.Unicode.GetBytes(string.Join("\0", files) + "\0\0");
        var b = new byte[20 + body.Length];
        BitConverter.GetBytes(20u).CopyTo(b, 0);   // pFiles
        BitConverter.GetBytes(1u).CopyTo(b, 16);   // fWide
        body.CopyTo(b, 20);
        return b;
    }

    public static List<string>? ParseDropFiles(byte[]? b)
    {
        if (b is null || b.Length < 22) return null;
        uint off = BitConverter.ToUInt32(b, 0), wide = BitConverter.ToUInt32(b, 16);
        if (off < 20 || off >= b.Length) return null;
        var enc = wide != 0 ? Encoding.Unicode : Encoding.Latin1;
        var s = enc.GetString(b, (int)off, b.Length - (int)off);
        var list = s.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
        return list;
    }

    public static IEnumerable<Case> All()
    {
        const string plain = "ClipFox QA plain text 0123 - synthetic";
        yield return new Case("text", "Plain text (CF_UNICODETEXT)",
            () => (new() { (CF_UNICODETEXT, U16(plain)) }, false),
            v => v.Add("CF_UNICODETEXT equals source", FromU16(v.Get(CF_UNICODETEXT)) == plain, $"got '{FromU16(v.Get(CF_UNICODETEXT))}'"));

        const string uni = "\u00dc\u00f1\u00ed\u00e7\u00f8d\u00e9 \u2713 \u20ac \u65e5\u672c\u8a9e \ud55c\uad6d\uc5b4 \U0001F600 \u05e2\u05d1\u05e8\u05d9\u05ea";
        yield return new Case("unicode", "Unicode text (accents, CJK, emoji surrogate pair, RTL)",
            () => (new() { (CF_UNICODETEXT, U16(uni)) }, false),
            v => v.Add("CF_UNICODETEXT equals source (code-unit exact)", FromU16(v.Get(CF_UNICODETEXT)) == uni, $"got length {FromU16(v.Get(CF_UNICODETEXT)).Length}, want {uni.Length}"));

        const string frag = "<p><b>ClipFox</b> QA <a href=\"https://example.invalid/qa\">link</a> \u2713</p>";
        yield return new Case("html", "HTML (CF_HTML fragment) + text",
            () => (new() { (CF_UNICODETEXT, U16("ClipFox QA link")), (Native.Reg("HTML Format"), ClipFox.Core.CfHtml.WrapBytes(frag)) }, false),
            v =>
            {
                var cf = v.Get("HTML Format");
                var got = cf is null ? null : ClipFox.Core.CfHtml.ExtractFragment(TrimNul(cf));
                v.Add("HTML Format present and fragment equals source", got == frag, $"fragment {(got is null ? "<missing>" : $"len {got.Length}")}");
                v.Add("CF_UNICODETEXT present", v.Get(CF_UNICODETEXT) is not null, FromU16(v.Get(CF_UNICODETEXT)));
            });

        var rtf = Encoding.ASCII.GetBytes("{\\rtf1\\ansi\\deff0{\\fonttbl{\\f0 Arial;}}{\\b Synthetic RTF}\\par second paragraph\\par}");
        yield return new Case("rtf", "Rich Text Format + text",
            () => (new() { (CF_UNICODETEXT, U16("Synthetic RTF second paragraph")), (Native.Reg("Rich Text Format"), [.. rtf, 0]) }, false),
            v =>
            {
                var got = v.Get("Rich Text Format");
                v.Add("RTF present and bytes equal source (trailing NULs ignored)", got is not null && TrimNul(got).AsSpan().SequenceEqual(rtf), $"sha {Sha(got is null ? null : TrimNul(got))} want {Sha(rtf)}");
            });

        var png = SyntheticPng(out int pw, out int ph, out var bgra);
        yield return new Case("png", "PNG image (registered \"PNG\" format)",
            () => (new() { (Native.Reg("PNG"), png) }, false),
            v =>
            {
                var got = v.Get("PNG");
                var dec = got is null ? null : DecodeBgra(got);
                v.Add("PNG present and decodable", dec is not null, got is null ? "<missing>" : $"{got.Length} bytes");
                v.Add("PNG size equals source", dec is { } d && d.W == pw && d.H == ph, dec is { } d2 ? $"{d2.W}x{d2.H}" : "<none>");
                v.Add("PNG pixels equal source (BGRA32)", dec is { } d3 && d3.Bgra.AsSpan().SequenceEqual(bgra), "pixel compare");
                v.Add("CF_DIB offered for apps without PNG support", v.Get(CF_DIB) is not null, v.Get(CF_DIB) is null ? "<missing>" : "present");
            });

        var files = new List<string> { @"C:\SYNTHETIC-QA\a.txt", "C:\\SYNTHETIC-QA\\sub dir\\b \u00fc.txt" };
        yield return new Case("filelist", "File list (CF_HDROP) + Preferred DropEffect copy",
            () => (new() { (CF_HDROP, DropFilesWide(files)), (Native.Reg("Preferred DropEffect"), BitConverter.GetBytes(1u)) }, false),
            v =>
            {
                var got = ParseDropFiles(v.Get(CF_HDROP));
                v.Add("CF_HDROP present, same paths in the same order", got is not null && got.SequenceEqual(files), got is null ? "<missing>" : string.Join(" | ", got));
                var de = v.Get("Preferred DropEffect");
                v.Add("Preferred DropEffect = copy (1)", de is { Length: >= 4 } && BitConverter.ToUInt32(de, 0) == 1, de is null ? "<missing>" : BitConverter.ToUInt32(de, 0).ToString());
            });

        var custom = Enumerable.Range(0, 300).Select(i => (byte)(i * 7 + 3)).ToArray();
        const string cname = "QaSyntheticFmt.Custom.v1";
        yield return new Case("custom", "Custom registered format (opt-in \"Keep all formats\" capture) + text",
            () => (new() { (CF_UNICODETEXT, U16("custom format carrier")), (Native.Reg(cname), custom) }, true),
            v =>
            {
                var got = v.Get(cname);
                v.Add("custom format present and bytes equal source", got is not null && got.AsSpan().SequenceEqual(custom), $"sha {Sha(got)} want {Sha(custom)}");
            });
    }
}

internal static class Native
{
    [DllImport("user32.dll", SetLastError = true)] public static extern bool OpenClipboard(IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] public static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetClipboardData(uint f, IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr GetClipboardData(uint f);
    [DllImport("user32.dll")] public static extern uint EnumClipboardFormats(uint f);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern int GetClipboardFormatName(uint f, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern UIntPtr GlobalSize(IntPtr h);

    public static uint Reg(string name) => RegisterClipboardFormat(name);

    private static readonly Dictionary<uint, string> Std = new()
    {
        [1] = "CF_TEXT", [2] = "CF_BITMAP", [3] = "CF_METAFILEPICT", [7] = "CF_OEMTEXT", [8] = "CF_DIB", [9] = "CF_PALETTE",
        [13] = "CF_UNICODETEXT", [14] = "CF_ENHMETAFILE", [15] = "CF_HDROP", [16] = "CF_LOCALE", [17] = "CF_DIBV5",
    };

    public static string NameOf(uint f)
    {
        if (Std.TryGetValue(f, out var n)) return n;
        var sb = new StringBuilder(256);
        return GetClipboardFormatName(f, sb, 256) > 0 ? sb.ToString() : $"#{f}";
    }

    public static bool Open(int tries = 40)
    {
        for (int i = 0; i < tries; i++) { if (OpenClipboard(IntPtr.Zero)) return true; Thread.Sleep(50); }
        return false;
    }

    /// <summary>Another application (not ClipFox) puts these formats on the clipboard.</summary>
    public static void SourceWrite(IntPtr owner, List<(uint Id, byte[] Data)> items)
    {
        for (int i = 0; ; i++)
        {
            if (OpenClipboard(owner)) break;
            if (i > 40) throw new InvalidOperationException("source could not open the clipboard");
            Thread.Sleep(50);
        }
        try
        {
            if (!EmptyClipboard()) throw new InvalidOperationException("EmptyClipboard failed " + Marshal.GetLastWin32Error());
            foreach (var (id, data) in items)
            {
                var h = GlobalAlloc(0x0002 | 0x0040, (UIntPtr)Math.Max(1, data.Length));
                var p = GlobalLock(h);
                Marshal.Copy(data, 0, p, data.Length);
                GlobalUnlock(h);
                if (SetClipboardData(id, h) == IntPtr.Zero) throw new InvalidOperationException($"SetClipboardData {NameOf(id)} failed " + Marshal.GetLastWin32Error());
            }
        }
        finally { CloseClipboard(); }
    }

    public static List<(string Name, uint Id, byte[] Data)> ReadAll()
    {
        var list = new List<(string, uint, byte[])>();
        if (!Open()) throw new InvalidOperationException("could not open the clipboard to read");
        try
        {
            uint f = 0; int guard = 0;
            while ((f = EnumClipboardFormats(f)) != 0 && guard++ < 512)
            {
                var name = NameOf(f);
                if (f is 2 or 3 or 9 or 14) { list.Add((name, f, [])); continue; }   // GDI handles: listed, not read
                var h = GetClipboardData(f);
                if (h == IntPtr.Zero) { list.Add((name, f, [])); continue; }
                var size = (long)GlobalSize(h);
                if (size <= 0 || size > 64 * 1024 * 1024) { list.Add((name, f, [])); continue; }
                var p = GlobalLock(h);
                var b = new byte[size];
                Marshal.Copy(p, b, 0, (int)size);
                GlobalUnlock(h);
                list.Add((name, f, b));
            }
        }
        finally { CloseClipboard(); }
        return list;
    }
}

internal sealed class Harness : IDisposable
{
    private readonly System.Reflection.Assembly _app;
    private readonly Type _tMsgWindow, _tClipboardIO, _tReadOptions, _tMonitor, _tPasteService, _tServices;
    private readonly object _sourceWindow, _pasteWindow;

    public Harness(System.Reflection.Assembly app)
    {
        _app = app;
        _tMsgWindow = app.GetType("ClipFox.App.Interop.MessageWindow", true)!;
        _tClipboardIO = app.GetType("ClipFox.App.Services.ClipboardIO", true)!;
        _tReadOptions = app.GetType("ClipFox.App.Services.ReadOptions", true)!;
        _tMonitor = app.GetType("ClipFox.App.Services.ClipboardMonitor", true)!;
        _tPasteService = app.GetType("ClipFox.App.Services.PasteService", true)!;
        _tServices = app.GetType("ClipFox.App.Services.AppServices", true)!;
        _sourceWindow = Activator.CreateInstance(_tMsgWindow, "QaSourceApp")!;      // "another app"
        _pasteWindow = Activator.CreateInstance(_tMsgWindow, "QaClipFoxOwner")!;    // ClipFox's clipboard owner window
    }

    private static IntPtr Hwnd(object w) => (IntPtr)w.GetType().GetProperty("Handle")!.GetValue(w)!;

    public void Dispose()
    {
        (_sourceWindow as IDisposable)?.Dispose();
        (_pasteWindow as IDisposable)?.Dispose();
    }

    private static object? Member(object o, string name)
    {
        var t = o.GetType();
        return t.GetField(name)?.GetValue(o) ?? t.GetProperty(name)?.GetValue(o);
    }

    private static void SetMember(object o, string name, object value)
    {
        var t = o.GetType();
        if (t.GetField(name) is { } f) { f.SetValue(o, value); return; }
        if (t.GetProperty(name) is { } p) { p.SetValue(o, value); return; }
        throw new MissingMemberException(t.FullName, name);
    }

    public CaseResult Run(Case c)
    {
        var r = new CaseResult { Id = c.Id, Title = c.Title };
        try
        {
            var (source, keepAll) = c.Build();

            // 1. another app copies
            Native.SourceWrite(Hwnd(_sourceWindow), source);

            // 2. ClipFox capture path: ClipboardIO.Read -> ClipboardMonitor.Convert (what ClipboardMonitor.Run does), then the store
            var ro = Activator.CreateInstance(_tReadOptions)!;
            SetMember(ro, "MaxTotalBytes", 0L);
            SetMember(ro, "ReadRich", true);
            SetMember(ro, "StopAtIgnoreMarkers", true);
            if (keepAll)
            {
                try { SetMember(ro, "KeepAllFormats", true); }
                catch (MissingMemberException) { r.Checks.Add(new Check("capture option 'Keep all formats' exists in this version", false, "KeepAllFormats not present (feature absent)")); }
            }
            var read = _tClipboardIO.GetMethod("Read", BindingFlags.Public | BindingFlags.Static, null, [typeof(IntPtr), _tReadOptions], null)
                       ?? throw new MissingMethodException("ClipboardIO.Read(IntPtr, ReadOptions)");
            var snap = read.Invoke(null, [IntPtr.Zero, ro]);
            if (snap is null) throw new InvalidOperationException("capture read returned null");
            var convert = _tMonitor.GetMethod("Convert", BindingFlags.NonPublic | BindingFlags.Static)
                          ?? throw new MissingMethodException("ClipboardMonitor.Convert");
            var built = convert.Invoke(null, [snap, 200, null])!;
            var formats = (List<ClipFormat>)Member(built, "Formats")!;
            var desc = (string)(Member(built, "Description") ?? "");
            r.StoredTypes = formats.Select(f => f.Type).ToList();

            using var store = ClipStore.InMemory();
            _tServices.GetProperty("Store")!.SetValue(null, store);
            var add = store.AddClip(formats, desc, "qa-source-app");
            long id = add.Id;
            r.Checks.Add(new Check("capture stored a clip", id > 0 && formats.Count > 0, $"stored types: {string.Join(", ", r.StoredTypes)}"));

            // 3. paste: the app's PasteService with the Original format (no target window: no Ctrl+V keystroke)
            Native.SourceWrite(Hwnd(_sourceWindow), [(Cases.CF_UNICODETEXT, Cases.U16("OVERWRITTEN-BY-OTHER-APP"))]);   // clipboard no longer holds the copy
            var svc = Activator.CreateInstance(_tPasteService, Hwnd(_pasteWindow))!;
            var tPasteFormat = typeof(ClipFox.Core.PasteFormat);
            var paste = _tPasteService.GetMethod("PasteClipsAsync")!;
            var task = (Task<bool>)paste.Invoke(svc, [new List<long> { id }, (ClipFox.Core.PasteFormat?)ClipFox.Core.PasteFormat.Original, null, IntPtr.Zero])!;
            r.PasteReturned = task.GetAwaiter().GetResult();
            r.Checks.Add(new Check("PasteService.PasteClipsAsync(Original) returned true", r.PasteReturned, r.PasteReturned.ToString()));

            // 4. a target app reads the clipboard
            var clip = Native.ReadAll();
            r.ClipboardAfterPaste = clip.Select(x => $"{x.Name}({x.Data.Length})").ToList();
            var v = new Verify { Clip = clip, Checks = r.Checks, Reg = Native.Reg };
            c.Expect(v);
            r.ConsumerChecks.AddRange(Consumer(c.Id, source));
            Thread.Sleep(300);   // let PasteService's background MarkPasted finish before the in-memory store is disposed
        }
        catch (Exception ex) { r.Error = (ex is TargetInvocationException { InnerException: { } ie } ? ie : ex).ToString(); }
        r.Result = r.Error is not null ? "ERROR" : r.Checks.All(x => x.Pass) ? "PASS" : "FAIL";
        return r;
    }

    // A WPF application reading the same clipboard through System.Windows.Clipboard.
    private static List<Check> Consumer(string id, List<(uint Id, byte[] Data)> source)
    {
        var list = new List<Check>();
        T? Try<T>(Func<T> f) { for (int i = 0; i < 20; i++) { try { return f(); } catch (COMException) { Thread.Sleep(50); } } return default; }
        try
        {
            switch (id)
            {
                case "text": list.Add(new Check("Clipboard.GetText", Try(System.Windows.Clipboard.GetText) == Cases.FromU16(source[0].Data), "")); break;
                case "unicode": list.Add(new Check("Clipboard.GetText", Try(System.Windows.Clipboard.GetText) == Cases.FromU16(source[0].Data), "")); break;
                case "html": list.Add(new Check("Clipboard.GetData(Html) contains the fragment", (Try(() => System.Windows.Clipboard.GetData(System.Windows.DataFormats.Html)) as string)?.Contains("example.invalid/qa") == true, "")); break;
                case "rtf": list.Add(new Check("Clipboard.GetData(Rtf) contains the text", (Try(() => System.Windows.Clipboard.GetData(System.Windows.DataFormats.Rtf)) as string)?.Contains("Synthetic RTF") == true, "")); break;
                case "png": { var bs = Try(System.Windows.Clipboard.GetImage); list.Add(new Check("Clipboard.GetImage is 4x3", bs is { PixelWidth: 4, PixelHeight: 3 }, bs is null ? "<none>" : $"{bs.PixelWidth}x{bs.PixelHeight}")); break; }
                case "filelist": { var fl = Try(System.Windows.Clipboard.GetFileDropList); list.Add(new Check("Clipboard.GetFileDropList has 2 entries", fl is { Count: 2 }, fl is null ? "<none>" : $"{fl.Count}")); break; }
                case "custom": { var d = Try(() => System.Windows.Clipboard.GetData("QaSyntheticFmt.Custom.v1")); var len = d switch { MemoryStream ms => (int)ms.Length, byte[] b => b.Length, _ => -1 }; list.Add(new Check("Clipboard.GetData(custom) has 300 bytes", len == 300, len.ToString())); break; }
            }
        }
        catch (Exception ex) { list.Add(new Check("consumer read", false, ex.GetType().Name + ": " + ex.Message)); }
        return list;
    }
}
