// Windows clipboard snapshot model, shared by the app (real Win32 clipboard) and the tests (in-memory fake source).
// Format ids and names: https://learn.microsoft.com/windows/win32/dataxchg/standard-clipboard-formats
namespace ClipFox.Core;

/// <summary>Standard clipboard format ids and the registered format names ClipFox reads or writes.</summary>
public static class ClipboardFormatIds
{
    public const uint CF_TEXT = 1, CF_BITMAP = 2, CF_METAFILEPICT = 3, CF_TIFF = 6, CF_OEMTEXT = 7, CF_DIB = 8,
        CF_PALETTE = 9, CF_UNICODETEXT = 13, CF_ENHMETAFILE = 14, CF_HDROP = 15, CF_LOCALE = 16, CF_DIBV5 = 17;

    public const string Rtf = "Rich Text Format", Html = "HTML Format", Png = "PNG", PngMime = "image/png",
        Jfif = "JFIF", JpegMime = "image/jpeg", Gif = "GIF", GifMime = "image/gif", Tiff = "TIFF", TiffMime = "image/tiff",
        InternalMarker = "ClipFoxInternal",
        // RichEdit names (richedit.h CF_RTFNOOBJS / CF_RETEXTOBJ): RTF documents some apps offer instead of "Rich Text Format".
        RtfNoObjects = "Rich Text Format Without Objects", RtfTextAndObjects = "RichEdit Text and Objects",
        // Shell clipboard formats (https://learn.microsoft.com/windows/win32/shell/clipboard).
        PreferredDropEffect = "Preferred DropEffect", FileGroupDescriptorW = "FileGroupDescriptorW",
        FileContents = "FileContents", ShellIdList = "Shell IDList Array",
        ExcludeFromMonitor = "ExcludeClipboardContentFromMonitorProcessing", ViewerIgnore = "Clipboard Viewer Ignore",
        CanIncludeInHistory = "CanIncludeInClipboardHistory", CanUploadToCloud = "CanUploadToCloudClipboard";
}

/// <summary>Png / Jpeg / Dib as named; Encoded = another image file format (GIF, TIFF) the system decoders read.</summary>
public enum ImageKind { Png, Jpeg, Dib, Encoded }

/// <summary>One image representation read from the clipboard (raw bytes; decoded later, after the clipboard is closed).</summary>
public sealed record ImageCandidate(string Source, ImageKind Kind, byte[] Data);

/// <summary>
/// A clipboard that is open for reading. The app implements it over Win32 (OpenClipboard / GetClipboardData); tests
/// implement it in memory with synthetic data, so the read logic is testable without the system clipboard.
/// </summary>
public interface IClipboardSource
{
    /// <summary>GetClipboardSequenceNumber while the clipboard is open.</summary>
    uint Sequence { get; }
    /// <summary>GetClipboardOwner (opaque window handle; diagnostics and source-app lookup only).</summary>
    IntPtr Owner { get; }
    /// <summary>Formats in the order the clipboard lists them (EnumClipboardFormats).</summary>
    IEnumerable<uint> EnumFormats();
    /// <summary>RegisterClipboardFormat: the id of a registered format name (idempotent).</summary>
    uint RegisterFormat(string name);
    /// <summary>
    /// The bytes of an HGLOBAL-backed format, or null when it is not available, not an HGLOBAL, or larger than
    /// <paramref name="cap"/> (then <paramref name="oversize"/> is true). <paramref name="retry"/>: a delayed-rendered
    /// format may come back empty while its owner is still rendering; try once more after a short wait.
    /// </summary>
    byte[]? ReadBytes(uint format, long cap, bool retry, out bool oversize);
    /// <summary>CF_BITMAP (+ CF_PALETTE) as a decodable candidate (GDI; the in-memory fake returns null).</summary>
    ImageCandidate? ReadBitmap(long cap, ClipboardSnapshot snap, Action<string>? note);

    /// <summary>GetClipboardFormatName of a registered format (id 0xC000–0xFFFF), or null.</summary>
    string? FormatName(uint format) => null;

    /// <summary>
    /// CF_ENHMETAFILE as EMF bytes (GetEnhMetaFileBits). Windows synthesizes CF_ENHMETAFILE from CF_METAFILEPICT, so this
    /// also covers Windows metafiles. Null when absent; <paramref name="oversize"/> when larger than <paramref name="cap"/>.
    /// </summary>
    byte[]? ReadEnhMetafile(long cap, out bool oversize) { oversize = false; return null; }

    /// <summary>File-system path of an absolute ITEMIDLIST (SHGetPathFromIDList), or null when it has none.</summary>
    string? ResolveIdList(byte[] absolutePidl) => null;
}

/// <summary>Options of one read (see <see cref="ClipboardSnapshotReader"/>).</summary>
public class ClipboardReadOptions
{
    public long MaxTotalBytes;
    public bool ReadRich = true;
    /// <summary>The monitor never copies ignored content into memory; explicit user actions (text-only paste) may.</summary>
    public bool StopAtIgnoreMarkers = true;
    /// <summary>Also treat "CanIncludeInClipboardHistory" = 0 as a skip marker (stricter than other clipboard managers; off by default).</summary>
    public bool SkipNoHistory;
    /// <summary>System ANSI code page, for fWide = 0 CF_HDROP lists (null = Windows-1252).</summary>
    public System.Text.Encoding? AnsiEncoding;
    /// <summary>Receives retry / decoder notes for diagnostics (format names and timings only, never contents).</summary>
    public Action<string>? Note;

    /// <summary>"Keep all formats" (opt-in): also keep custom / registered formats byte for byte (see <see cref="WinFormats"/>).</summary>
    public bool KeepAllFormats;
    /// <summary>User's excluded format names (exact names or * ? wildcards, case-insensitive); never kept.</summary>
    public IReadOnlyList<string>? ExcludedFormats;
    /// <summary>Virtual files (opt-in): parse FileGroupDescriptorW so the app can copy FileContents into its cache.</summary>
    public bool ReadVirtualFiles;
    /// <summary>Metafile-only copies (CF_ENHMETAFILE / CF_METAFILEPICT): read the EMF so it can be rendered to PNG.</summary>
    public bool ReadMetafiles = true;
    /// <summary>"Shell IDList Array"-only copies: record the items that have a file-system path.</summary>
    public bool ResolveShellIdList = true;
}

/// <summary>What was read from the clipboard (raw, before conversion). Built while the clipboard is open.</summary>
public sealed class ClipboardSnapshot
{
    public HashSet<uint> Formats { get; } = new();
    /// <summary>Formats in the order the clipboard listed them (for diagnostics).</summary>
    public List<uint> FormatOrder { get; } = new();
    public string? Text;
    public byte[]? Rtf;
    /// <summary>Clipboard format the RTF came from ("Rich Text Format" or one of the RichEdit names).</summary>
    public string? RtfSource;
    public byte[]? HtmlCf;          // raw "HTML Format" bytes (UTF-8, CF_HTML header)
    /// <summary>"Preferred DropEffect" next to a file list (DROPEFFECT_COPY 1, MOVE 2, LINK 4), when listed.</summary>
    public uint? DropEffect;
    /// <summary>Virtual files: parsed FileGroupDescriptorW (contents are read after the clipboard is closed).</summary>
    public List<VirtualFileEntry>? VirtualFiles;
    /// <summary>Cache folder id of materialised virtual files (set by <see cref="VirtualFileCapture"/>).</summary>
    public string? VirtualFileFolder;
    /// <summary>EMF bytes of a metafile-only copy (rendered to PNG after the clipboard is closed).</summary>
    public byte[]? EnhMetafile;
    /// <summary>Custom / registered formats kept with "Keep all formats": registered name, id, raw bytes.</summary>
    public List<(string Name, uint Id, byte[] Data)> CustomFormats { get; } = new();
    /// <summary>Why a "Shell IDList Array"-only copy was not recorded (no item has a file-system path).</summary>
    public string? ShellIdListSkip;
    /// <summary>Why a metafile-only copy (CF_ENHMETAFILE / CF_METAFILEPICT) was not recorded (MetafileSkipReasons), else null.</summary>
    public string? MetafileSkip;
    /// <summary>Image representations in decoder-chain order (PNG, CF_DIBV5, CF_DIB, JPEG, GIF / TIFF, CF_BITMAP).</summary>
    public List<ImageCandidate> Images { get; } = new();
    public List<string>? Files;
    public IntPtr Owner;
    public string? IgnoreReason;    // set when the content must not be recorded
    public bool HasMarker;
    /// <summary>"CanIncludeInClipboardHistory" = 0 was present (recorded by default, like other clipboard managers).</summary>
    public bool NoHistory;
    /// <summary>"CanUploadToCloudClipboard" = 0 was present: recorded as usual, and the clip is stored with NoCloud = 1 so
    /// account sync (preview) never uploads it. Folder sync is unchanged.</summary>
    public bool NoCloud;
    public long TotalBytes;
    public bool SkippedOversize;
    /// <summary>GetClipboardSequenceNumber while the clipboard was open: the exact change this snapshot shows.</summary>
    public uint Sequence;
    /// <summary>How many times the whole read was repeated because delayed-rendered data wasn't ready.</summary>
    public int ReadAttempts = 1;
    /// <summary>An image format ClipFox decodes is listed (set by the reader).</summary>
    public bool ImageListed;
    /// <summary>A text / file / image format is listed (set by the reader).</summary>
    public bool ContentListed;
    /// <summary>RTF or HTML is listed (set by the reader).</summary>
    public bool RichListed;

    /// <summary>
    /// Why the read looks unfinished (the source app still rendering delayed formats), or null when it is complete:
    /// formats are listed but every content read came back empty, or images are listed but none could be read.
    /// </summary>
    public string? IncompleteReason(bool readRich)
    {
        if (SkippedOversize || IgnoreReason is not null) return null;
        if (!ContentListed && !(readRich && RichListed)) return null;
        bool anyContent = Text is not null || Rtf is not null || HtmlCf is not null || Files is not null || Images.Count > 0
            || VirtualFiles is { Count: > 0 } || EnhMetafile is not null || CustomFormats.Count > 0;
        if (!anyContent) return "formats are listed but every read returned nothing (delayed rendering not ready)";
        if (ImageListed && Images.Count == 0) return "image formats are listed but no image data was returned yet";
        return null;
    }
}

/// <summary>Fixed, content-free reasons a metafile-only copy was not recorded (capture diagnostics). docs/kb/rich-formats.md F15.</summary>
public static class MetafileSkipReasons
{
    /// <summary>Only CF_METAFILEPICT was listed and Windows returned no synthesized CF_ENHMETAFILE for it. The old-style
    /// metafile handle is never read directly (platform-limited: ClipFox keeps metafiles as EMF only).</summary>
    public const string PictWithoutEmf = "CF_METAFILEPICT: Windows supplied no enhanced metafile for it; old-style metafile handles are not read directly";
    public const string NoEmfData = "CF_ENHMETAFILE: listed but no data was returned";
    public const string TooLarge = "CF_ENHMETAFILE: larger than the metafile limit";
    public const string InvalidEmf = "CF_ENHMETAFILE: no valid EMF header";
}
