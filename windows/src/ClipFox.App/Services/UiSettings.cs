using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipFox.App.Infrastructure;

namespace ClipFox.App.Services;

/// <summary>
/// Windows-app state that is not part of the shared <c>AppSettings</c> contract (which lives in ClipFox.Core and
/// can't be extended from this assembly): popup behaviour, vault/sync preferences, sticky-note windows, counters.
/// Stored as JSON in %APPDATA%\ClipFox\app-settings.json; unknown keys are preserved.
/// </summary>
public sealed class UiSettings
{
    // first run
    public bool FirstRunDone { get; set; }
    public bool HistoryImportOffered { get; set; }

    // capture
    public string IncludeApps { get; set; } = "";
    public int CaptureDebounceMs { get; set; } = 120;
    public bool KeepRichFormats { get; set; } = true;
    /// <summary>
    /// Also skip copies marked "CanIncludeInClipboardHistory" = 0 (don't show in Windows clipboard history). Off by
    /// default (ClipFox records these copies; Win+V and some other clipboard managers skip them): password managers also
    /// set ExcludeClipboardContentFromMonitorProcessing, which is always honoured, while many ordinary apps set only this flag.
    /// </summary>
    public bool SkipNoHistoryCopies { get; set; }

    // diagnostics
    /// <summary>G7 R6: write the diagnostic log and crash reports to %LOCALAPPDATA%\ClipFox\logs. Off by default.</summary>
    public bool DiagnosticLogging { get; set; }

    // quick paste
    public string PopupPosition { get; set; } = "Caret"; // Caret | Cursor | Previous
    public int? PopupX { get; set; }
    public int? PopupY { get; set; }
    public bool ShowGroupsSidebar { get; set; }
    public bool AlwaysOnTop { get; set; }
    public bool PromptWhenDeleting { get; set; } = true;
    public bool SendPaste { get; set; } = true;
    public bool HideOnHotkeyIfShown { get; set; } = true;
    public bool SaveMultiPaste { get; set; }
    public bool SearchFullText { get; set; }
    public bool SearchQuickPasteText { get; set; } = true;
    public bool ShowGroupsInMainList { get; set; }
    public bool ShowAllClipsInMainList { get; set; } = true;
    public bool RevertToHistoryOnClose { get; set; } = true;
    public List<string> SearchHistory { get; set; } = new();

    // appearance (Theme / Accent / FontSize / LinesPerRow live in AppSettings)
    public string Density { get; set; } = "Comfortable"; // Compact | Comfortable | Spacious
    public string Backdrop { get; set; } = "None";       // None | Mica | Acrylic (Windows 11 22H2+, else solid)
    public bool ShowRelativeTimestamps { get; set; } = true;
    public bool ShowSourceAppIcon { get; set; } = true;
    public bool ShowFormatBadges { get; set; } = true;

    // vault
    public string VaultMethod { get; set; } = "";        // "" (not set up) | windows | password
    public int VaultAutoLockMinutes { get; set; } = 5;
    public bool VaultLockOnSessionLock { get; set; } = true;

    // sync
    public bool SyncEnabled { get; set; }
    public string SyncFolder { get; set; } = "";
    public int SyncIntervalMinutes { get; set; } = 15;
    public DateTimeOffset? LastSync { get; set; }
    public string LastSyncStatus { get; set; } = "";
    public string SyncDeviceId { get; set; } = "";
    public bool SyncIncludeImages { get; set; } = true;
    public bool SyncIncludeRichFormats { get; set; } = true;
    /// <summary>
    /// Shows the "Account sync (preview)" demo in Settings › Sync. Default false; only set by hand in app-settings.json.
    /// The demo runs on an in-memory simulated relay (no server, nothing leaves this PC).
    /// </summary>
    public bool AccountSyncPreview { get; set; }
    /// Preview carrier: "demo" (in-memory, default) | "folder" (a folder the user picks; ciphertext files only).
    public string AccountSyncTransport { get; set; } = "demo";
    /// The folder chosen for the folder carrier (the user's own path; ClipFox adds "ClipFox Account Sync" inside it).
    public string AccountSyncFolder { get; set; } = "";
    public int AccountSyncSizeCapMb { get; set; } = 250;
    public int AccountSyncItemCap { get; set; } = 2000;

    // sticky notes
    public bool RestoreDesktopNotes { get; set; } = true;
    public Dictionary<long, string> NoteColors { get; set; } = new();
    public Dictionary<long, NoteFrame> NoteFrames { get; set; } = new();
    public List<long> OpenNoteIds { get; set; } = new();
    public List<long> NotesNotTopmost { get; set; } = new();

    // statistics
    public long CopyCount { get; set; }
    public long PasteCount { get; set; }
    public DateTimeOffset StatsSince { get; set; } = DateTimeOffset.Now;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore] public string FilePath { get; private set; } = "";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static UiSettings Load(string path)
    {
        UiSettings s;
        try
        {
            s = File.Exists(path)
                ? JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(path), Json) ?? new UiSettings()
                : new UiSettings();
        }
        catch (Exception ex)
        {
            Log.Warn($"app-settings.json unreadable ({ex.GetType().Name}); using defaults");
            try { if (File.Exists(path)) File.Copy(path, path + ".bad", overwrite: true); } catch { }
            s = new UiSettings();
        }
        s.FilePath = path;
        s.Normalize();
        return s;
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(FilePath)) return;
        try { Paths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(this, Json)); }
        catch (Exception ex) { Log.Error("Saving app-settings.json failed", ex); }
    }

    /// <summary>Clamps values that come from a hand-edited or older file.</summary>
    public void Normalize()
    {
        CaptureDebounceMs = Math.Clamp(CaptureDebounceMs, 20, 2000);
        VaultAutoLockMinutes = Math.Clamp(VaultAutoLockMinutes, 0, 24 * 60);
        SyncIntervalMinutes = Math.Clamp(SyncIntervalMinutes, 1, 24 * 60);
        if (SearchHistory.Count > 10) SearchHistory = SearchHistory.Take(10).ToList();
        if (OpenNoteIds.Count > 50) OpenNoteIds = OpenNoteIds.Take(50).ToList();
        if (Density is not ("Compact" or "Comfortable" or "Spacious")) Density = "Comfortable";
        if (Backdrop is not ("None" or "Mica" or "Acrylic")) Backdrop = "None";
        if (PopupPosition is not ("Caret" or "Cursor" or "Previous")) PopupPosition = "Caret";
        if (VaultMethod is not ("" or "windows" or "password")) VaultMethod = "";
        // Older builds stored the import-offered flag under a legacy key (kept in Extra): carry it over once.
        if (ClipFox.Core.LegacySettings.TakeImportOffered(Extra)) HistoryImportOffered = true;
        NoteColors ??= new(); NoteFrames ??= new(); OpenNoteIds ??= new(); NotesNotTopmost ??= new(); SearchHistory ??= new();
    }

    /// <summary>Restores UI defaults but keeps vault, sync, notes, first-run flags and counters.</summary>
    public void ResetPreferences()
    {
        var d = new UiSettings();
        IncludeApps = d.IncludeApps; CaptureDebounceMs = d.CaptureDebounceMs; KeepRichFormats = d.KeepRichFormats;
        SkipNoHistoryCopies = d.SkipNoHistoryCopies;
        PopupPosition = d.PopupPosition; ShowGroupsSidebar = d.ShowGroupsSidebar; AlwaysOnTop = d.AlwaysOnTop;
        PromptWhenDeleting = d.PromptWhenDeleting; SendPaste = d.SendPaste; HideOnHotkeyIfShown = d.HideOnHotkeyIfShown;
        SaveMultiPaste = d.SaveMultiPaste; SearchFullText = d.SearchFullText; SearchQuickPasteText = d.SearchQuickPasteText;
        ShowGroupsInMainList = d.ShowGroupsInMainList; ShowAllClipsInMainList = d.ShowAllClipsInMainList;
        RevertToHistoryOnClose = d.RevertToHistoryOnClose; Density = d.Density; Backdrop = d.Backdrop;
        ShowRelativeTimestamps = d.ShowRelativeTimestamps; ShowSourceAppIcon = d.ShowSourceAppIcon; ShowFormatBadges = d.ShowFormatBadges;
        RestoreDesktopNotes = d.RestoreDesktopNotes;
    }
}

public sealed class NoteFrame
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; } = 260;
    public double Height { get; set; } = 220;
}
