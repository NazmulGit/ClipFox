// Data model shared with the macOS app (Sources/ClipFoxCore/Models.swift). Type strings are identical so that
// sync (.dmsync) and exports interoperate between the Mac and Windows editions.
namespace ClipFox.Core;

/// Well-known format type strings (macOS UTIs; the Windows app maps clipboard formats onto them).
public static class ClipTypes
{
    public const string PlainText = "public.utf8-plain-text", Rtf = "public.rtf", Html = "public.html",
        Png = "public.png", Jpeg = "public.jpeg", Gif = "com.compuserve.gif", FileUrl = "public.file-url"; // file-url = "\n"-joined file:/// URLs

    public const string Tiff = "public.tiff", Heic = "public.heic", Pdf = "com.adobe.pdf", WebArchive = "com.apple.webarchive",
        FlatRtfd = "com.apple.flat-rtfd", Rtfd = "public.rtfd", Url = "public.url", UrlName = "public.url-name",
        Utf16PlainText = "public.utf16-plain-text";

    /// Marker type ClipFox adds to its own clipboard writes (never stored, exported or synced).
    public const string InternalMarker = "org.clipfox.internal";
    public static bool IsInternalMarker(string type) => type == InternalMarker;

    /// Windows only: the raw CF_DIB bytes of a clipboard image that no decoder could convert to PNG. Kept so the copy
    /// is not lost (it is listed as "Image (W × H)") and pasting writes CF_DIB back unchanged.
    public const string RawDib = "com.clipfox.dib";

    /// Image formats, in display / export preference order.
    public static readonly IReadOnlyList<string> ImageTypes = [Png, Tiff, Jpeg, Gif, Heic];
    /// Formats that carry styled text.
    public static readonly IReadOnlyList<string> RichTextTypes = [Rtf, FlatRtfd, Rtfd, Html, WebArchive];

    /// Human-readable name for a stored format type (unknown types are returned unchanged).
    public static string DisplayName(string type) => type switch
    {
        PlainText or Utf16PlainText => "Plain Text",
        Rtf => "Rich Text (RTF)",
        FlatRtfd or Rtfd => "Rich Text with Attachments (RTFD)",
        Html => "HTML",
        WebArchive or "Apple Web Archive pasteboard type" => "Web Archive",
        Png => "PNG Image",
        RawDib => "Image (DIB)",
        Tiff => "TIFF Image",
        Jpeg => "JPEG Image",
        Gif => "GIF Image",
        Heic => "HEIC Image",
        Pdf => "PDF",
        FileUrl => "File References",
        Url => "Link",
        UrlName => "Link Title",
        _ => type,
    };
}

public sealed record ClipFormat(long Id, string Type, byte[] Data)
{
    public ClipFormat(string type, byte[] data) : this(0, type, data) { }
}

public sealed class Clip
{
    public long Id;
    public DateTimeOffset Date = ClipStore.Now();
    public string Text = "";
    public int Shortcut;
    public bool GlobalShortcut;
    public bool DontAutoDelete;
    public int Crc;
    public bool IsGroup;
    public long ParentId = ClipConstants.TopLevelParent;
    public string QuickPasteText = "";
    public double ClipOrder, ClipGroupOrder;
    public DateTimeOffset LastPasteDate;
    public double StickyClipOrder = ClipConstants.StickySentinel, StickyClipGroupOrder = ClipConstants.StickySentinel;
    public int MoveToGroupShortcut;
    public bool GlobalMoveToGroupShortcut;
    public string SourceApp = "";
    /// Locked clips are encrypted at rest, hidden until the vault is unlocked, and can't be deleted by accident.
    public bool IsLocked;

    public Clip() { LastPasteDate = Date; }

    /// True when either sticky column holds a real value.
    public bool IsSticky => StickyClipOrder != ClipConstants.StickySentinel || StickyClipGroupOrder != ClipConstants.StickySentinel;

    /// Pasted at least once after capture.
    public bool WasPasted => (LastPasteDate - Date).TotalSeconds > 1;

    public Clip Clone() => (Clip)MemberwiseClone();
}

/// Source-app value stored on clips created as sticky notes (same value as the macOS app).
public static class StickyNoteMarker
{
    public const string SourceApp = "io.github.clipfox.note";
}

public static class ClipConstants
{
    /// Value of stickyClipOrder / stickyClipGroupOrder meaning "not sticky".
    public const double StickySentinel = -2147483647;
    /// lParentID of a clip / group that lives at top level.
    public const long TopLevelParent = -1;
}

public sealed class ClipFilter
{
    /// null = history (top level); value = inside that group.
    public long? ParentId;
    /// History includes clips that live in groups.
    public bool ShowAllClipsInMainList = true;
    public bool ShowGroupsInMainList;
    public SearchQuery? Search;
    /// &lt;= 0 means no limit.
    public int Limit = 500;
    public int Offset;
}

public enum AddResultKind { Inserted, DuplicateBumped, Rejected }

public readonly record struct AddResult(AddResultKind Kind, long Id)
{
    public static AddResult Rejected => new(AddResultKind.Rejected, 0);
}

public sealed class AddOptions
{
    public bool AllowDuplicates, AllowBackToBackDuplicates, MakeTopSticky, MakeLastSticky, ReplaceTopSticky;
}

/// Account-sync state of a clip (Main.SyncState, additive column).
public enum ClipSyncState { Local = 0, Sent = 1, Received = 2, Excluded = 3 }

/// Account-sync metadata of a clip: NoCloud = captured with CanUploadToCloudClipboard = 0 (never leaves this device).
public sealed record ClipSyncMeta(bool NoCloud, ClipSyncState State, string? ItemId);

/// Thrown by vault operations on ClipStore.
public sealed class ClipStoreException : Exception
{
    public enum Reason { Locked, DecryptionFailed }
    public Reason Kind { get; }
    public ClipStoreException(Reason kind) : base(kind == Reason.Locked
        ? "Unlock your locked notes first."
        : "A locked note couldn't be decrypted with the current vault key.") { Kind = kind; }
}
