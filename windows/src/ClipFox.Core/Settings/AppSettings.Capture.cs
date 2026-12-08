// Windows capture options added after 2.0.2. All default OFF; a settings.json without these keys loads with the defaults,
// and older versions keep them untouched in their unknown-key bag (AppSettings.Extra / [JsonExtensionData]).
using System.Text.Json.Serialization;

namespace ClipFox.Core;

public sealed partial class AppSettings
{
    /// "Keep all formats": also store custom / registered clipboard formats byte for byte (Windows only, local only:
    /// never synced or exported) and write them back on Original paste. Off by default.
    public bool KeepAllFormats { get; set; }

    /// ";"- or newline-separated clipboard format names (wildcards * and ?) never kept by "Keep all formats".
    public string ExcludedFormats { get; set; } = "";

    /// Virtual files (attachments, items inside a zip folder): copy FileContents into ClipFox's capped cache and record
    /// them as files. Off by default (see docs/kb/rich-formats.md, "Virtual files").
    public bool CaptureVirtualFiles { get; set; }

    /// For a copy of a few small files, also store their contents (text files as text, images as PNG). Off by default.
    public bool CopyFileContents { get; set; }

    /// ExcludedFormats as a list (trimmed, empty entries dropped). Not serialised.
    [JsonIgnore] public IReadOnlyList<string> ExcludedFormatList =>
        (ExcludedFormats ?? "").Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
