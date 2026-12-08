// Mobile clipboard rules at engine level (design §14.2 T-P1, PLATFORM_LIMITS.md §3–5). There is NO mobile app in this repo
// (blocker B6); this models the rules a future Android / iOS app must follow so they can be asserted on fakes:
//  * the clipboard is read only on a user action (Paste button / "Add from clipboard"), never by sync;
//  * Share target input never reads the clipboard;
//  * a received item is written to the clipboard only on a tap, with EXTRA_IS_REMOTE_DEVICE (Android) and, for sensitive
//    items, EXTRA_IS_SENSITIVE (Android) / localOnly + expirationDate (iOS UIPasteboard).
namespace ClipFox.Core.AccountSync;

[Flags]
public enum ClipboardWriteFlags
{
    None = 0,
    /// Android ClipDescription.EXTRA_IS_REMOTE_DEVICE.
    IsRemoteDevice = 1,
    /// Android ClipDescription.EXTRA_IS_SENSITIVE.
    IsSensitive = 2,
    /// iOS UIPasteboard localOnly (no Universal Clipboard hand-off).
    LocalOnly = 4,
    /// iOS UIPasteboard expirationDate set.
    Expires = 8,
}

/// The platform clipboard as a mobile app sees it (fake in tests).
public interface IMobileClipboard
{
    string? ReadText();
    void WriteText(string text, ClipboardWriteFlags flags, TimeSpan? expiresAfter);
}

/// A user gesture created by a UI control handler. Sync code has no way to make one.
public readonly record struct UserGesture
{
    public string Kind { get; }
    private UserGesture(string kind) => Kind = kind;
    public static UserGesture PasteButton() => new("paste-button");
    public static UserGesture Tap() => new("tap");
    public bool IsValid => Kind is "paste-button" or "tap";
}

public sealed class MobileClipboardBridge(ClipStore store, IMobileClipboard clipboard, AccountSyncEngine engine)
{
    public static readonly TimeSpan SensitiveExpiry = TimeSpan.FromMinutes(2);
    public const string PasteSource = "mobile.paste", ShareSource = "mobile.share";

    /// "Add from clipboard" / UIPasteControl: reads only with a paste-button gesture.
    public long? AddFromClipboard(UserGesture gesture)
    {
        if (!gesture.IsValid || gesture.Kind != "paste-button") return null;
        var text = clipboard.ReadText();
        return string.IsNullOrEmpty(text) ? null : Add(text, PasteSource);
    }

    /// Share → ClipFox (ACTION_SEND / Share extension): the shared text arrives directly; the clipboard is not read.
    public long? AddFromShare(string text) => string.IsNullOrEmpty(text) ? null : Add(text, ShareSource);

    private long? Add(string text, string source)
    {
        var r = store.AddClip([new ClipFormat(ClipTypes.PlainText, System.Text.Encoding.UTF8.GetBytes(text))], text.Length > 500 ? text[..500] : text, source);
        return r.Kind == AddResultKind.Rejected ? null : r.Id;
    }

    /// Tap on a clip: writes it to the clipboard (foreground, user action) with the platform flags.
    public bool TapToCopy(long clipId, UserGesture gesture)
    {
        if (!gesture.IsValid || gesture.Kind != "tap") return false;
        if (store.Data(clipId, ClipTypes.PlainText) is not { } data) return false;
        var meta = store.SyncMeta(clipId);
        var flags = ClipboardWriteFlags.None;
        TimeSpan? expiry = null;
        if (meta?.State == ClipSyncState.Received) flags |= ClipboardWriteFlags.IsRemoteDevice;
        if (engine.IsSensitiveReceived(clipId) || meta?.NoCloud == true)
        {
            flags |= ClipboardWriteFlags.IsSensitive | ClipboardWriteFlags.LocalOnly | ClipboardWriteFlags.Expires;
            expiry = SensitiveExpiry;
        }
        clipboard.WriteText(System.Text.Encoding.UTF8.GetString(data), flags, expiry);
        return true;
    }
}
