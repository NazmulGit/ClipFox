using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.Interop;
using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>
/// Global hotkeys via RegisterHotKey on the hidden message window (MOD_NOREPEAT). Names are free-form
/// ("activate", "captureArea", "clip.42", …); registering a name again replaces it. Failures are remembered so
/// Settings › Hotkeys can show which combinations another app already owns.
/// </summary>
internal sealed class HotkeyService : IHotkeyService, IDisposable
{
    private sealed record Entry(int Id, Hotkey Key, Action Handler);

    private readonly MessageWindow _window;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, Entry> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _byId = new();
    private readonly Dictionary<string, (Hotkey Key, int Error)> _failures = new(StringComparer.Ordinal);
    private int _nextId = 1;

    public event Action? Changed;

    public HotkeyService(MessageWindow window)
    {
        _window = window;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _window.Subscribe(OnMessage);
    }

    public IReadOnlyDictionary<string, (Hotkey Key, int Error)> Failures => _failures;
    public bool IsRegistered(string name) => _byName.ContainsKey(name);

    public bool Register(string name, Hotkey key, Action handler)
    {
        if (!_dispatcher.CheckAccess()) return _dispatcher.Invoke(() => Register(name, key, handler));
        Unregister(name);
        _failures.Remove(name);
        if (key.VirtualKey <= 0 || key.VirtualKey > 0xFE) return false;

        int id = AllocateId();
        uint mods = ToNativeModifiers(key.Modifiers) | Native.MOD_NOREPEAT;
        if (!Native.RegisterHotKey(_window.Handle, id, mods, (uint)key.VirtualKey))
        {
            int err = Marshal.GetLastWin32Error();
            _failures[name] = (key, err);
            Log.Warn($"Hotkey '{name}' ({Format(key)}) could not be registered (error {err})");
            Changed?.Invoke();
            return false;
        }
        _byName[name] = new Entry(id, key, handler);
        _byId[id] = name;
        Changed?.Invoke();
        return true;
    }

    public void Unregister(string name)
    {
        if (!_dispatcher.CheckAccess()) { _dispatcher.Invoke(() => Unregister(name)); return; }
        _failures.Remove(name);
        if (!_byName.Remove(name, out var e)) return;
        _byId.Remove(e.Id);
        Native.UnregisterHotKey(_window.Handle, e.Id);
        Changed?.Invoke();
    }

    public void UnregisterWhere(Func<string, bool> predicate)
    {
        foreach (var name in _byName.Keys.Where(predicate).ToList()) Unregister(name);
        foreach (var name in _failures.Keys.Where(predicate).ToList()) _failures.Remove(name);
    }

    private int AllocateId()
    {
        // Application hotkey ids must be in 0x0000–0xBFFF.
        for (int i = 0; i < 0xBFFF; i++)
        {
            int id = _nextId;
            _nextId = _nextId >= 0xBFFE ? 1 : _nextId + 1;
            if (!_byId.ContainsKey(id)) return id;
        }
        throw new InvalidOperationException("No free hotkey ids");
    }

    private bool OnMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != Native.WM_HOTKEY) return false;
        int id = (int)(long)wParam;
        if (_byId.TryGetValue(id, out var name) && _byName.TryGetValue(name, out var e))
        {
            // Run after the message returns so a handler that opens windows doesn't run inside the hook.
            _dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                try { e.Handler(); }
                catch (Exception ex) { Log.Error($"Hotkey handler '{name}' failed", ex); }
            });
            return true;
        }
        return false;
    }

    public static uint ToNativeModifiers(HotkeyModifiers m)
    {
        uint r = 0;
        if (m.HasFlag(HotkeyModifiers.Alt)) r |= Native.MOD_ALT;
        if (m.HasFlag(HotkeyModifiers.Ctrl)) r |= Native.MOD_CONTROL;
        if (m.HasFlag(HotkeyModifiers.Shift)) r |= Native.MOD_SHIFT;
        if (m.HasFlag(HotkeyModifiers.Win)) r |= Native.MOD_WIN;
        return r;
    }

    /// <summary>Human-readable "Ctrl+Shift+V" (independent of Core's ToString so key names are Windows-style).</summary>
    public static string Format(Hotkey key)
    {
        if (key.VirtualKey == 0) return "None";
        var parts = new List<string>();
        if (key.Modifiers.HasFlag(HotkeyModifiers.Ctrl)) parts.Add("Ctrl");
        if (key.Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (key.Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (key.Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(KeyName(key.VirtualKey));
        return string.Join("+", parts);
    }

    public static string KeyName(int vk)
    {
        switch (vk)
        {
            case 0xC0: return "`";
            case 0xBD: return "-";
            case 0xBB: return "=";
            case 0xDB: return "[";
            case 0xDD: return "]";
            case 0xDC: return "\\";
            case 0xBA: return ";";
            case 0xDE: return "'";
            case 0xBC: return ",";
            case 0xBE: return ".";
            case 0xBF: return "/";
            case 0x2C: return "PrintScreen";
            case 0x20: return "Space";
            case 0x0D: return "Enter";
            case 0x09: return "Tab";
            case 0x2D: return "Insert";
            case 0x2E: return "Delete";
            case 0x24: return "Home";
            case 0x23: return "End";
            case 0x21: return "PageUp";
            case 0x22: return "PageDown";
            case 0x13: return "Pause";
        }
        if (vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x6F);
        if (vk is >= 0x60 and <= 0x69) return "Num" + (vk - 0x60);
        try
        {
            var k = KeyInterop.KeyFromVirtualKey(vk);
            return k == Key.None ? $"0x{vk:X2}" : k.ToString();
        }
        catch { return $"0x{vk:X2}"; }
    }

    // ------------------------------------------------------------------ per-clip shortcuts (stored encoding)

    /// <summary>
    /// Clip.Shortcut uses the Windows HOTKEYF-style encoding (also used by imported history databases, so their hotkeys
    /// survive the import):
    /// low byte = virtual key, high byte = HOTKEYF flags (Shift 0x01, Ctrl 0x02, Alt 0x04, Ext 0x08) + Win 0x10 (ClipFox).
    /// </summary>
    public static Hotkey? DecodeClipShortcut(int value)
    {
        if (value <= 0) return null;
        int vk = value & 0xFF;
        int f = (value >> 8) & 0xFF;
        if (vk == 0) return null;
        var m = HotkeyModifiers.None;
        if ((f & 0x01) != 0) m |= HotkeyModifiers.Shift;
        if ((f & 0x02) != 0) m |= HotkeyModifiers.Ctrl;
        if ((f & 0x04) != 0) m |= HotkeyModifiers.Alt;
        if ((f & 0x10) != 0) m |= HotkeyModifiers.Win;
        return new Hotkey(m, vk);
    }

    public static int EncodeClipShortcut(Hotkey? key)
    {
        if (key is not { } k || k.VirtualKey == 0) return 0;
        int f = 0;
        if (k.Modifiers.HasFlag(HotkeyModifiers.Shift)) f |= 0x01;
        if (k.Modifiers.HasFlag(HotkeyModifiers.Ctrl)) f |= 0x02;
        if (k.Modifiers.HasFlag(HotkeyModifiers.Alt)) f |= 0x04;
        if (k.Modifiers.HasFlag(HotkeyModifiers.Win)) f |= 0x10;
        return (f << 8) | (k.VirtualKey & 0xFF);
    }

    public void Dispose()
    {
        foreach (var e in _byName.Values) Native.UnregisterHotKey(_window.Handle, e.Id);
        _byName.Clear(); _byId.Clear();
        _window.Unsubscribe(OnMessage);
    }
}
