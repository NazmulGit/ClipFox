// Snapshot model, limits and errors of the .dmsync sync format. Port of SyncEngine.swift (macOS); field names, JSON
// keys and limits are identical so Mac and Windows devices share one sync folder.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace ClipFox.Core;

public static class SyncLimits
{
    public static readonly byte[] Magic = Encoding.UTF8.GetBytes("DMSYNC1");
    public const byte Version = 1;
    public const int HeaderLength = 7 + 1 + 4 + 16 + 12;            // 40
    public const int TagLength = 16;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 2_000_000;
    public const int DefaultIterations = 600_000;
    public const int MaxCiphertextBytes = 256 * 1024 * 1024;
    public const int MaxDecompressedBytes = 256 * 1024 * 1024;
    public const int MaxClips = 20_000;                              // hard read-side cap
    public const int MaxGroups = 5_000;
    public const int MaxFormatsPerClip = 32;
    public const int MaxFormatBytes = 16 * 1024 * 1024;
    public const int MaxTextChars = 100_000;
    public const int MaxNameChars = 256;
    public const int MaxDeviceNameChars = 64;
    public const int MaxTypeChars = 128;
    public const int MaxGroupDepth = 32;
    public const int MinPassphraseLength = 12;
    public const double TombstoneTtlSeconds = 90 * 86_400;
    /// Dates before this (1990-01-01) are not plausible clipboard history.
    internal const double EarliestDate = 631_152_000;
}

public sealed class SyncException : Exception
{
    public enum Reason { NotASnapshot, UnsupportedVersion, BadIterations, TooLarge, WrongPassphraseOrCorrupt, Malformed, PassphraseTooShort, FolderMissing, Io }
    public Reason Kind { get; }
    public SyncException(Reason kind, string? detail = null) : base(Describe(kind, detail)) { Kind = kind; }

    private static string Describe(Reason kind, string? detail) => kind switch
    {
        Reason.NotASnapshot => "Not a ClipFox sync file.",
        Reason.UnsupportedVersion => $"Unsupported sync file version {detail}.",
        Reason.BadIterations => "The sync file asks for an unsafe key-derivation setting and was rejected.",
        Reason.TooLarge => "The sync file is larger than the allowed limit.",
        Reason.WrongPassphraseOrCorrupt => "Wrong sync passphrase, or the file is damaged.",
        Reason.Malformed => $"The sync file is malformed ({detail}).",
        Reason.PassphraseTooShort => $"The sync passphrase must be at least {SyncLimits.MinPassphraseLength} characters.",
        Reason.FolderMissing => $"The sync folder is not available: {detail}",
        _ => detail ?? "Sync failed.",
    };
}

/// What this device pushes, plus its identity and local state location.
public sealed class SyncOptions
{
    public bool IncludeImages = true;
    public bool IncludeRichFormats = true;
    public int MaxTotalBytes = 150 * 1024 * 1024;
    public int PerFormatBytes = 16 * 1024 * 1024;
    public int MaxClips = 5000;

    /// Stable per-installation UUID (persist it in settings). Defaults to a fresh one.
    public string DeviceId = Guid.NewGuid().ToString("D").ToUpperInvariant();
    public string DeviceName = Environment.MachineName;
    /// Folder for sync-index.json / sync-tombstones.json (e.g. %APPDATA%\ClipFox). null = in memory only.
    public string? StateDirectory;
    public int Iterations = SyncLimits.DefaultIterations;
    /// Daily backups to keep in the sync folder; null = backups off.
    public int? BackupKeep;
    /// Cap on clips imported per run (use the history limit); null = no cap.
    public int? MaxNewClips;
    public SyncPullMode Pull = SyncPullMode.ChangedOnly;
    public bool Push = true;

    internal string Digest() => string.Create(CultureInfo.InvariantCulture,
        $"v1|{(IncludeImages ? "true" : "false")}|{(IncludeRichFormats ? "true" : "false")}|{MaxTotalBytes}|{PerFormatBytes}|{MaxClips}");
}

public enum SyncPullMode { None, ChangedOnly, All }

public sealed class SyncFormat
{
    [JsonPropertyName("type"), JsonRequired] public string Type { get; set; } = "";
    /// JSON key "base64" (standard, padded base64 — the same as Swift's JSONEncoder Data encoding).
    [JsonPropertyName("base64"), JsonRequired] public byte[] Data { get; set; } = [];

    public SyncFormat() { }
    public SyncFormat(string type, byte[] data) { Type = type; Data = data; }
}

public sealed class SyncGroup
{
    [JsonPropertyName("uid"), JsonRequired] public string Uid { get; set; } = "";
    [JsonPropertyName("name"), JsonRequired] public string Name { get; set; } = "";
    [JsonPropertyName("parentUID"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ParentUid { get; set; }

    public SyncGroup() { }
    public SyncGroup(string uid, string name, string? parentUid = null) { Uid = uid; Name = name; ParentUid = parentUid; }
}

public sealed class SyncClip
{
    [JsonPropertyName("contentHash"), JsonRequired] public string ContentHash { get; set; } = "";
    /// Unix seconds (may have a fraction).
    [JsonPropertyName("date"), JsonRequired] public double Date { get; set; }
    [JsonPropertyName("lastPasteDate"), JsonRequired] public double LastPasteDate { get; set; }
    [JsonPropertyName("description"), JsonRequired] public string Description { get; set; } = "";
    [JsonPropertyName("quickPasteText"), JsonRequired] public string QuickPasteText { get; set; } = "";
    [JsonPropertyName("neverAutoDelete"), JsonRequired] public bool NeverAutoDelete { get; set; }
    [JsonPropertyName("stickyTop"), JsonRequired] public bool StickyTop { get; set; }
    [JsonPropertyName("stickyLast"), JsonRequired] public bool StickyLast { get; set; }
    [JsonPropertyName("groupUID"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? GroupUid { get; set; }
    [JsonPropertyName("formats"), JsonRequired] public List<SyncFormat> Formats { get; set; } = [];
}

public sealed class SyncSnapshot
{
    [JsonPropertyName("deviceID"), JsonRequired] public string DeviceId { get; set; } = "";
    [JsonPropertyName("deviceName"), JsonRequired] public string DeviceName { get; set; } = "";
    [JsonPropertyName("createdAt"), JsonRequired] public double CreatedAt { get; set; }
    [JsonPropertyName("groups"), JsonRequired] public List<SyncGroup> Groups { get; set; } = [];
    [JsonPropertyName("clips"), JsonRequired] public List<SyncClip> Clips { get; set; } = [];
}

internal static class SyncUtil
{
    public static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    public static byte[] Random(int n) => RandomNumberGenerator.GetBytes(n);

    public static bool IsHash(string s)
    {
        if (s.Length != 64) return false;
        foreach (var c in s) if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    /// Removes control characters (incl. NUL); truncates to `max` Unicode scalars.
    public static string CleanText(string s, int max, bool keepNewlines = true)
    {
        var sb = new StringBuilder(Math.Min(s.Length, max));
        var n = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (n >= max) break;
            if (r.Value < 0x20)
            {
                if (keepNewlines && r.Value is '\n' or '\t' or '\r') { sb.Append((char)r.Value); n++; }
                continue;
            }
            if (r.Value == 0x7F) continue;
            sb.Append(r.ToString());
            n++;
        }
        return sb.ToString();
    }

    /// Swift `String.count` (extended grapheme clusters).
    public static int CharacterCount(string s) => new StringInfo(s).LengthInTextElements;
}

public static class SyncUti
{
    /// `[A-Za-z0-9.+_-]`, 1…128 characters.
    public static bool IsValid(string t)
    {
        if (t is null || t.Length < 1 || t.Length > SyncLimits.MaxTypeChars) return false;
        foreach (var c in t)
            if (!(c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '.' or '+' or '_' or '-')) return false;
        return true;
    }
}

public static class SyncHash
{
    /// SHA-256 hex over the clip's formats: each format is digested as SHA256(type | 0x00 | data); the hex digests are
    /// sorted and hashed again, so the result is independent of format order and of the local database ids.
    public static string ContentHash(IEnumerable<ClipFormat> formats) => ContentHash(formats.Select(f => (f.Type, f.Data)));

    public static string ContentHash(IEnumerable<(string Type, byte[] Data)> formats)
    {
        var digests = new List<string>();
        foreach (var (t, d) in formats)
        {
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            h.AppendData(Encoding.UTF8.GetBytes(t));
            h.AppendData([0]);
            h.AppendData(d);
            digests.Add(SyncUtil.Hex(h.GetHashAndReset()));
        }
        digests.Sort(StringComparer.Ordinal);
        using var outer = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var d in digests) outer.AppendData(Encoding.UTF8.GetBytes(d));
        return SyncUtil.Hex(outer.GetHashAndReset());
    }
}

public sealed class MergeSummary
{
    public int Imported, AlreadyPresent, Tombstoned, Limited, GroupsCreated;
}

public sealed class SyncDeviceInfo
{
    public enum DeviceStatus { Ok, ThisDevice, WrongPassphrase, Unreadable }
    public string FileName = "";
    public string DeviceId = "";
    public string? DeviceName;
    public DateTimeOffset Modified;
    public long SizeBytes;
    public int? ClipCount;
    public DeviceStatus Status;
    public bool IsThisDevice => Status == DeviceStatus.ThisDevice;
    internal SyncDeviceInfo Copy() => (SyncDeviceInfo)MemberwiseClone();
}

/// Result of one sync pass. Never contains secrets.
public sealed class SyncResult
{
    public bool Pushed;
    public bool PushSkippedUnchanged;
    public MergeSummary Merge = new();
    public List<SyncDeviceInfo> Devices = [];
    public string? BackupFile;
    /// Set when the run could not do its job (folder missing, write failed).
    public string? HardError;
    public List<string> Warnings = [];
    public bool Ok => HardError is null;
}
