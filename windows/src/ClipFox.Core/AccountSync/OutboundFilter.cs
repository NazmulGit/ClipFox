// Outbound filter (design §6): the device decides what may leave it; the relay cannot. Stages in order:
//   1. hard exclusions (no setting turns them off): locked clips / locked groups, copy buffers, NoCloud
//      (CanUploadToCloudClipboard = 0), clips received from another device, file references / internal markers;
//      Windows-only local formats (com.clipfox.win.* / com.clipfox.winmeta.*) are dropped from every clip
//   2. mode (Off: nothing; Manual only: only "Send to my devices")
//   3. selective sync for automatic sync: types, never/only source apps, groups
//   4. sensitive-pattern detector: automatic sync skips matches; a manual send needs the user's confirmation
// Decisions carry codes only (never content).
using System.Text;

namespace ClipFox.Core.AccountSync;

public static class FilterCodes
{
    public const string Allowed = "ALLOWED";
    public const string NotAClip = "NOT_A_CLIP";
    public const string HardLocked = "HARD_LOCKED", HardCopyBuffer = "HARD_COPY_BUFFER", HardNoCloud = "HARD_NO_CLOUD",
        HardReceived = "HARD_RECEIVED", HardFileReference = "HARD_FILE_REFERENCE";
    public const string ModeOff = "MODE_OFF", ModeManualOnly = "MODE_MANUAL_ONLY";
    public const string TypeExcluded = "TYPE_EXCLUDED", AppExcluded = "APP_EXCLUDED", AppNotIncluded = "APP_NOT_INCLUDED", GroupNotSynced = "GROUP_NOT_SYNCED";
    public const string Sensitive = "SENSITIVE", NeedsConfirmation = "SENSITIVE_NEEDS_CONFIRMATION";
    public const string AlreadySent = "ALREADY_SENT";
}

public sealed record OutboundDecision(bool Allowed, string Code, SensitiveKind Sensitive, IReadOnlyList<ClipFormat> Formats, string? GroupName)
{
    public bool IsHardExclusion => Code.StartsWith("HARD_", StringComparison.Ordinal);
    public static OutboundDecision No(string code, SensitiveKind k = SensitiveKind.None) => new(false, code, k, [], null);
}

public static class OutboundFilter
{
    public static bool IsLink(string text)
    {
        var t = text.Trim();
        return t.Length is > 8 and < 4096 && !t.Any(char.IsWhiteSpace) &&
               (t.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
               Uri.TryCreate(t, UriKind.Absolute, out _);
    }

    private static bool IsTextType(string t) => t is ClipTypes.PlainText or ClipTypes.Utf16PlainText;
    private static bool IsLinkType(string t) => t is ClipTypes.Url or ClipTypes.UrlName;
    private static bool IsRichType(string t) => ClipTypes.RichTextTypes.Contains(t) || t == "Apple Web Archive pasteboard type";
    private static bool IsImageType(string t) => ClipTypes.ImageTypes.Contains(t) || t is ClipTypes.Pdf or ClipTypes.RawDib;

    /// Evaluates one clip. `manual` = "Send to my devices"; `confirmSensitive` = the user accepted the warning.
    public static OutboundDecision Evaluate(ClipStore store, long clipId, AccountSyncSettings s, bool manual, bool confirmSensitive = false, bool mobile = false)
    {
        var clip = store.Clip(clipId);
        if (clip is null || clip.IsGroup) return OutboundDecision.No(FilterCodes.NotAClip);
        var meta = store.SyncMeta(clipId) ?? new ClipSyncMeta(false, ClipSyncState.Local, null);

        // 1. hard exclusions
        if (clip.IsLocked) return OutboundDecision.No(FilterCodes.HardLocked);
        string? groupName = null;
        if (clip.ParentId != ClipConstants.TopLevelParent && store.Clip(clip.ParentId) is { } group)
        {
            if (group.IsLocked) return OutboundDecision.No(FilterCodes.HardLocked);
            groupName = group.Text;
        }
        if (clip.SourceApp == "copybuffer") return OutboundDecision.No(FilterCodes.HardCopyBuffer);
        if (meta.NoCloud) return OutboundDecision.No(FilterCodes.HardNoCloud);
        if (meta.State == ClipSyncState.Received) return OutboundDecision.No(FilterCodes.HardReceived);

        // 2. mode
        if (!s.IsOn) return OutboundDecision.No(FilterCodes.ModeOff);
        if (s.Mode == AccountSyncMode.ManualOnly && !manual) return OutboundDecision.No(FilterCodes.ModeManualOnly);

        // formats (re-read atomically with the lock check, like folder sync). Windows-only custom formats and capture
        // metadata (ClipTypes.IsLocalOnly) never leave this PC, as in folder sync (SyncEngine.Includes).
        if (store.UnlockedFormats(clipId) is not { } stored) return OutboundDecision.No(FilterCodes.HardLocked);
        var syncable = stored.Where(f => SyncUti.IsValid(f.Type) && !SyncEngine.FileReferenceTypes.Contains(f.Type) && !ClipTypes.IsInternalMarker(f.Type)
                                         && !ClipTypes.IsLocalOnly(f.Type) && f.Data.Length > 0 && f.Data.Length <= SyncLimits.MaxFormatBytes).ToList();
        if (syncable.Count == 0)
            return OutboundDecision.No(stored.Any(f => SyncEngine.FileReferenceTypes.Contains(f.Type)) ? FilterCodes.HardFileReference : FilterCodes.TypeExcluded);

        var text = syncable.FirstOrDefault(f => f.Type == ClipTypes.PlainText) is { } pt ? Encoding.UTF8.GetString(pt.Data) : null;
        // 3. selective sync (automatic only; a manual send is an explicit choice of this clip)
        if (!manual)
        {
            var isLink = text is not null && IsLink(text);
            syncable = syncable.Where(f =>
                IsTextType(f.Type) ? (isLink ? s.SyncLinks : s.SyncText) :
                IsLinkType(f.Type) ? s.SyncLinks :
                IsRichType(f.Type) ? s.SyncRichText && (isLink ? s.SyncLinks : s.SyncText) :
                IsImageType(f.Type) ? s.SyncImages :
                s.SyncText).ToList();
            if (syncable.Count == 0) return OutboundDecision.No(FilterCodes.TypeExcluded);
            if (!string.IsNullOrWhiteSpace(s.NeverSyncApps) && !string.IsNullOrEmpty(clip.SourceApp) && CopyRuleEngine.WildcardMatch(s.NeverSyncApps, clip.SourceApp))
                return OutboundDecision.No(FilterCodes.AppExcluded);
            if (!string.IsNullOrWhiteSpace(s.OnlySyncApps) && !CopyRuleEngine.WildcardMatch(s.OnlySyncApps, clip.SourceApp ?? ""))
                return OutboundDecision.No(FilterCodes.AppNotIncluded);
            if (groupName is not null && !s.SyncedGroups.Contains(groupName, StringComparer.Ordinal))
                return OutboundDecision.No(FilterCodes.GroupNotSynced);
        }

        // 4. detector (plain text and the description)
        var kind = SensitiveDetector.Detect(text, s.Sensitive, clip.SourceApp, mobile);
        if (kind == SensitiveKind.None && clip.Text != text) kind = SensitiveDetector.Detect(clip.Text, s.Sensitive, clip.SourceApp, mobile);
        if (kind != SensitiveKind.None)
        {
            if (!manual) return OutboundDecision.No(FilterCodes.Sensitive, kind);
            if (!confirmSensitive) return OutboundDecision.No(FilterCodes.NeedsConfirmation, kind);
        }
        return new OutboundDecision(true, FilterCodes.Allowed, kind, syncable, groupName);
    }
}
