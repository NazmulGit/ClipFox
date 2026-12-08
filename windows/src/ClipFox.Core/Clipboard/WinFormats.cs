// Custom / registered clipboard formats kept with the opt-in "Keep all formats" setting.
// Format names: RegisterClipboardFormat / GetClipboardFormatName / EnumClipboardFormats
// (https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats).
namespace ClipFox.Core;

public static class WinFormats
{
    public const int MaxCustomFormats = 32;
    public const long MaxCustomFormatBytes = 16L * 1024 * 1024;
    public const long MaxCustomTotalBytes = 32L * 1024 * 1024;

    public static HashSet<uint> HandledIds(IClipboardSource src) => [];
    public static string? StandardName(uint id) => null;
    public static uint? StandardId(string name) => null;
    public static string? Exclusion(string name, IReadOnlyList<string>? userExcluded) => "not implemented";
    public static string? TypeFor(string name) => null;
    public static string? NameFromType(string type) => null;
}
