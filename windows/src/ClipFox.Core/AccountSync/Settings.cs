// Account sync (preview) settings, consent state machine and retention / size limits (design §4.2, §6.3, §8).
// Stored in its own file (account-sync-settings.json) so that settings.json / app-settings.json of 2.0.x load unchanged.
// Default: Off. No key is created and no relay call is made while Off.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core.AccountSync;

public enum AccountSyncMode { Off, ManualOnly, Automatic }

/// Limits from design §8. "Hard" values cannot be exceeded by any setting.
public static class AccountSyncLimits
{
    public static readonly int[] RetentionChoices = [1, 7, 30, 90];
    public const int DefaultRetentionDays = 30, HardMaxRetentionDays = 90;
    public const int DefaultMaxItems = 2_000, HardMaxItems = 5_000;
    public const int DefaultTextItemBytes = 1 << 20, DefaultImageItemBytes = 8 << 20, HardItemBytes = 16 << 20;
    public const long DefaultAccountBytes = 250L << 20;
    public const int DefaultMaxDevices = 10, HardMaxDevices = RosterVerifier.HardMaxDevices;
    public static readonly int[] BackfillChoices = [0, 50, 200, 1000];
    public const int TrashDays = 7;
    public const int TombstoneDays = 90;
    public const int MaxPendingJoins = 3;
    public static readonly TimeSpan PendingJoinTtl = TimeSpan.FromMinutes(15);

    public static int ClampRetention(int days) => RetentionChoices.Contains(days) ? days : days <= 0 ? DefaultRetentionDays : Math.Min(days, HardMaxRetentionDays) switch
    {
        <= 1 => 1, <= 7 => 7, <= 30 => 30, _ => 90,
    };
}

public sealed class SensitiveOptions
{
    public bool PaymentCards { get; set; } = true;
    public bool Ibans { get; set; } = true;
    public bool PrivateKeys { get; set; } = true;
    public bool ApiTokens { get; set; } = true;
    public bool OneTimeCodes { get; set; } = true;
    /// Off by default (false positives), design §6.2.
    public bool HighEntropy { get; set; }
}

/// Record of the consent screen (design §4.2): which text version was accepted and when.
public sealed class ConsentRecord
{
    public int Version { get; set; }
    public DateTimeOffset AcceptedAt { get; set; }
}

public sealed class AccountSyncSettings
{
    public const string FileName = "account-sync-settings.json";
    /// Bump when the consent text (design §4.2) changes; users then see the consent screen again.
    public const int CurrentConsentVersion = 1;
    /// Default "Never sync from" list: terminals, password managers, banking apps (process-name wildcards).
    public const string DefaultNeverSyncApps =
        "cmd.exe;powershell.exe;pwsh.exe;windowsterminal.exe;wt.exe;*terminal*;*keepass*;*1password*;*bitwarden*;*lastpass*;*dashlane*;*bank*";

    public int SchemaVersion { get; set; } = 1;
    public AccountSyncMode Mode { get; set; } = AccountSyncMode.Off;
    public ConsentRecord? Consent { get; set; }
    public DateTimeOffset? RecoveryKeySavedAt { get; set; }
    public string DeviceName { get; set; } = "";

    // what to sync
    public bool SyncText { get; set; } = true;
    public bool SyncLinks { get; set; } = true;
    public bool SyncRichText { get; set; }
    public bool SyncImages { get; set; }
    public bool ImagesOnMobileData { get; set; }
    public int BackfillCount { get; set; }
    public string NeverSyncApps { get; set; } = DefaultNeverSyncApps;
    public string OnlySyncApps { get; set; } = "";
    /// Names of top-level groups whose clips are synced (default: none; clips outside groups are synced).
    public List<string> SyncedGroups { get; set; } = [];
    public SensitiveOptions Sensitive { get; set; } = new();

    // retention
    public int RetentionDays { get; set; } = AccountSyncLimits.DefaultRetentionDays;
    public int MaxItems { get; set; } = AccountSyncLimits.DefaultMaxItems;
    public int MaxDevices { get; set; } = AccountSyncLimits.DefaultMaxDevices;
    public int TextItemMaxBytes { get; set; } = AccountSyncLimits.DefaultTextItemBytes;
    public int ImageItemMaxBytes { get; set; } = AccountSyncLimits.DefaultImageItemBytes;

    /// Keys this version doesn't know; written back unchanged.
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore] public bool IsOn => Mode != AccountSyncMode.Off && HasValidConsent;
    [JsonIgnore] public bool HasValidConsent => Consent is { } c && c.Version == CurrentConsentVersion;

    /// The "Turn on" button: records consent (design §4.2) and the chosen mode. Nothing else happens here.
    public void TurnOn(AccountSyncMode mode, DateTimeOffset now)
    {
        if (mode == AccountSyncMode.Off) throw new ArgumentException("Choose Manual only or Automatic.", nameof(mode));
        Consent = new ConsentRecord { Version = CurrentConsentVersion, AcceptedAt = now };
        Mode = mode;
    }

    /// Switches between Manual only and Automatic (needs consent); Off is always allowed.
    public bool SetMode(AccountSyncMode mode)
    {
        if (mode != AccountSyncMode.Off && !HasValidConsent) return false;
        Mode = mode;
        return true;
    }

    /// Turns sync off. Consent stays recorded (history), the mode goes back to Off.
    public void TurnOff() => Mode = AccountSyncMode.Off;

    public void Normalize()
    {
        if (!Enum.IsDefined(Mode)) Mode = AccountSyncMode.Off;
        if (Mode != AccountSyncMode.Off && !HasValidConsent) Mode = AccountSyncMode.Off;
        RetentionDays = AccountSyncLimits.ClampRetention(RetentionDays);
        MaxItems = Math.Clamp(MaxItems <= 0 ? AccountSyncLimits.DefaultMaxItems : MaxItems, 1, AccountSyncLimits.HardMaxItems);
        MaxDevices = Math.Clamp(MaxDevices <= 0 ? AccountSyncLimits.DefaultMaxDevices : MaxDevices, 2, AccountSyncLimits.HardMaxDevices);
        TextItemMaxBytes = Math.Clamp(TextItemMaxBytes <= 0 ? AccountSyncLimits.DefaultTextItemBytes : TextItemMaxBytes, 1024, AccountSyncLimits.HardItemBytes);
        ImageItemMaxBytes = Math.Clamp(ImageItemMaxBytes <= 0 ? AccountSyncLimits.DefaultImageItemBytes : ImageItemMaxBytes, 1024, AccountSyncLimits.HardItemBytes);
        if (!AccountSyncLimits.BackfillChoices.Contains(BackfillCount))
            BackfillCount = AccountSyncLimits.BackfillChoices.LastOrDefault(c => c <= BackfillCount);
        NeverSyncApps ??= "";
        OnlySyncApps ??= "";
        SyncedGroups ??= [];
        Sensitive ??= new SensitiveOptions();
        DeviceName = Protocol.CleanLabel(DeviceName, SyncLimits.MaxDeviceNameChars);
    }

    public static AccountSyncSettings Load(string path)
    {
        AccountSyncSettings? s = null;
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= 1024 * 1024)
                s = JsonSerializer.Deserialize<AccountSyncSettings>(File.ReadAllBytes(path), AppSettings.JsonOptions);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { s = null; }
        s ??= new AccountSyncSettings();
        s.Normalize();
        return s;
    }

    public void Save(string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        if (!Directory.Exists(dir)) ClipStore.CreatePrivateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(full) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, AppSettings.JsonOptions));
            ClipStore.RestrictToUser(tmp, false);
            File.Move(tmp, full, overwrite: true);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
    }

    public AccountSyncSettings Clone() =>
        JsonSerializer.Deserialize<AccountSyncSettings>(JsonSerializer.SerializeToUtf8Bytes(this, AppSettings.JsonOptions), AppSettings.JsonOptions)!;
}
