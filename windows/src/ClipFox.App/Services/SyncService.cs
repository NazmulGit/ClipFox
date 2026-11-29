using System.IO;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>
/// End-to-end encrypted folder sync (Core SyncEngine, .dmsync files compatible with the Mac app). The passphrase lives
/// in Credential Manager ("ClipFox/sync"); the folder and interval in app-settings.json. Locked notes are never synced
/// (the engine skips them; we additionally lock-check before every run).
/// </summary>
internal sealed class SyncService : IDisposable
{
    public const string PassphraseSecret = "sync";
    private readonly DispatcherTimer _timer;
    private bool _running;

    public event Action? StatusChanged;

    public SyncService()
    {
        _timer = new DispatcherTimer();
        _timer.Tick += async (_, _) => await SyncNowAsync(manual: false);
        ApplySettings();
    }

    private static UiSettings Ui => AppServices.Ui;

    public bool IsRunning => _running;
    public bool HasPassphrase => !string.IsNullOrEmpty(AppServices.Secrets.Get(PassphraseSecret));

    public string StatusText
    {
        get
        {
            if (_running) return "Syncing…";
            if (!Ui.SyncEnabled) return "Sync is off";
            if (string.IsNullOrWhiteSpace(Ui.SyncFolder)) return "Choose a folder to start syncing";
            if (!HasPassphrase) return "Set a passphrase to start syncing";
            var last = Ui.LastSync is { } t ? $"Last sync {t.ToLocalTime():g}" : "Not synced yet";
            return string.IsNullOrEmpty(Ui.LastSyncStatus) ? last : $"{last} · {Ui.LastSyncStatus}";
        }
    }

    public void ApplySettings()
    {
        _timer.Stop();
        if (!Ui.SyncEnabled) return;
        _timer.Interval = TimeSpan.FromMinutes(Math.Max(1, Ui.SyncIntervalMinutes));
        _timer.Start();
    }

    /// <summary>Saves the passphrase (≥ 12 characters) in Credential Manager. Returns an error message or null.</summary>
    public static string? SetPassphrase(string passphrase)
    {
        if (passphrase.Length < SyncLimits.MinPassphraseLength)
            return $"Use at least {SyncLimits.MinPassphraseLength} characters.";
        return AppServices.Secrets.Set(PassphraseSecret, passphrase) ? null : "Windows Credential Manager refused to save the passphrase.";
    }

    public static void ClearPassphrase() => AppServices.Secrets.Delete(PassphraseSecret);

    public async Task SyncNowAsync(bool manual)
    {
        if (_running) return;
        if (!Ui.SyncEnabled && !manual) return;
        var folder = Ui.SyncFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            SetStatus("Folder not found");
            if (manual) AppServices.ShowMessage("Sync: choose an existing folder in Settings › Sync");
            return;
        }
        var pass = AppServices.Secrets.Get(PassphraseSecret);
        if (string.IsNullOrEmpty(pass))
        {
            SetStatus("No passphrase");
            if (manual) AppServices.ShowMessage("Sync: set a passphrase in Settings › Sync");
            return;
        }
        if (string.IsNullOrEmpty(Ui.SyncDeviceId))
        {
            Ui.SyncDeviceId = Guid.NewGuid().ToString("D").ToUpperInvariant();
            AppServices.SaveUiSoon();
        }

        var options = new SyncOptions
        {
            IncludeImages = Ui.SyncIncludeImages,
            IncludeRichFormats = Ui.SyncIncludeRichFormats,
            DeviceId = Ui.SyncDeviceId,
            DeviceName = Environment.MachineName,
            StateDirectory = Paths.DataDir,
            MaxNewClips = AppServices.Settings.CheckForMaxEntries ? AppServices.Settings.MaxEntries : null,
        };
        _running = true;
        StatusChanged?.Invoke();
        try
        {
            var store = AppServices.Store;
            var summary = await Task.Run(() => Describe(new SyncEngine(store, options).SyncNow(folder, pass)));
            Ui.LastSync = DateTimeOffset.Now;
            Ui.LastSyncStatus = summary;
            AppServices.SaveUiSoon();
            Log.Info("Sync finished");
            if (manual) AppServices.ShowMessage("Sync finished · " + summary);
        }
        catch (SyncException ex)
        {
            Log.Warn($"Sync failed: {ex.Kind}");
            SetStatus(ex.Message);
            if (manual) AppServices.ShowMessage("Sync failed: " + ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error("Sync failed", ex);
            SetStatus("Sync failed");
            if (manual) AppServices.ShowMessage("Sync failed. See the log for details.");
        }
        finally
        {
            pass = null;
            _running = false;
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Short status line; throws when the engine reported a hard error so the caller shows it.</summary>
    private static string Describe(SyncResult r)
    {
        if (!r.Ok) throw new SyncException(SyncException.Reason.Io, r.HardError);
        var parts = new List<string>();
        parts.Add(r.Merge.Imported == 1 ? "1 clip received" : $"{r.Merge.Imported} clips received");
        if (r.Pushed) parts.Add("uploaded");
        else if (r.PushSkippedUnchanged) parts.Add("nothing new to upload");
        int others = r.Devices.Count(d => !d.IsThisDevice);
        int wrong = r.Devices.Count(d => d.Status == SyncDeviceInfo.DeviceStatus.WrongPassphrase);
        parts.Add(others == 1 ? "1 other device" : $"{others} other devices");
        if (wrong > 0) parts.Add($"{wrong} with a different passphrase");
        if (r.Warnings.Count > 0) parts.Add($"{r.Warnings.Count} warning{(r.Warnings.Count == 1 ? "" : "s")}");
        return string.Join(" · ", parts);
    }

    private void SetStatus(string s)
    {
        Ui.LastSyncStatus = s;
        AppServices.SaveUiSoon();
        StatusChanged?.Invoke();
    }

    public void Dispose() => _timer.Stop();
}
