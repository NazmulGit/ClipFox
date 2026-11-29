using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.UI;

/// <summary>
/// Shortcut recorder: click (or focus + Enter) to record, press the combination, Esc cancels, Backspace/Delete
/// clears. Global hotkeys need at least one modifier unless the key is a function key, PrintScreen, Pause, etc.
/// </summary>
internal sealed class HotkeyRecorder : Button
{
    private Hotkey _value;
    private bool _recording;

    public event Action<Hotkey>? Changed;

    public bool RequireModifier { get; set; } = true;

    public Hotkey Value
    {
        get => _value;
        set { _value = value; UpdateText(); }
    }

    public HotkeyRecorder()
    {
        MinWidth = 170;
        HorizontalContentAlignment = HorizontalAlignment.Left;
        Click += (_, _) => StartRecording();
        LostKeyboardFocus += (_, _) => StopRecording();
        UpdateText();
    }

    public bool IsRecording => _recording;

    private void StartRecording()
    {
        // Global hotkeys are swallowed by RegisterHotKey before they reach us: release them while recording.
        if (!_recording) App.Current?.SuspendHotkeys();
        _recording = true;
        Content = "Press a shortcut… (Esc cancels)";
        Focus();
    }

    private void StopRecording()
    {
        if (!_recording) return;
        _recording = false;
        UpdateText();
        App.Current?.ResumeHotkeys();
    }

    private void Finish(Hotkey value)
    {
        _recording = false;
        _value = value;
        UpdateText();
        App.Current?.ResumeHotkeys();
        Changed?.Invoke(_value);
    }

    private void UpdateText() => Content = _value.VirtualKey == 0 ? "Not set" : HotkeyService.Format(_value);

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!_recording) { base.OnPreviewKeyDown(e); return; }
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.ImeProcessed) key = e.ImeProcessedKey;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            Content = ModText(Keyboard.Modifiers) + "…";
            return;
        }
        var mods = Keyboard.Modifiers;
        if (key == Key.Escape && mods == ModifierKeys.None) { StopRecording(); return; }
        if (key is Key.Back or Key.Delete && mods == ModifierKeys.None)
        {
            Finish(Hotkey.None);
            return;
        }
        var hk = FromKey(key, mods);
        if (hk is not { } h) return;
        bool standalone = h.VirtualKey is >= 0x70 and <= 0x87 or 0x2C or 0x13 or 0x91;
        if (RequireModifier && h.Modifiers == HotkeyModifiers.None && !standalone)
        {
            Content = "Add Ctrl, Alt, Shift or Win…";
            return;
        }
        Finish(h);
    }

    private static string ModText(ModifierKeys m)
    {
        var parts = new List<string>();
        if (m.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (m.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (m.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (m.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        return string.Join("+", parts);
    }

    public static Hotkey? FromKey(Key key, ModifierKeys mods)
    {
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0 || vk > 0xFE) return null;
        var m = HotkeyModifiers.None;
        if (mods.HasFlag(ModifierKeys.Control)) m |= HotkeyModifiers.Ctrl;
        if (mods.HasFlag(ModifierKeys.Alt)) m |= HotkeyModifiers.Alt;
        if (mods.HasFlag(ModifierKeys.Shift)) m |= HotkeyModifiers.Shift;
        if (mods.HasFlag(ModifierKeys.Windows)) m |= HotkeyModifiers.Win;
        return new Hotkey(m, vk);
    }
}
