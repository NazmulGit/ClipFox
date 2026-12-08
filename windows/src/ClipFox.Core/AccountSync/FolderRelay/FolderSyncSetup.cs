// Non-visual logic behind Settings › Sync › "Account sync (preview)" (CF-I2). The WPF page in ClipFox.App only renders
// what this returns, so the texts, choices, validation and button rules are unit-tested here without launching the app.
// Nothing in this file touches the file system except ValidateFolder (existence / link checks on the path the user chose).
namespace ClipFox.Core.AccountSync.FolderRelay;

public enum AccountSyncTransportKind { Demo, Folder }

/// One line of the device list and the buttons it gets.
public sealed record DeviceRow(string DeviceId, string Title, string Description, bool CanRevoke);

/// One pending join request: Approve requires the safety code typed from the other device's screen.
public sealed record PendingRow(string DeviceId, string Title, string Description, bool CanApprove, bool CanDeny);

public static class FolderSyncSetup
{
    public const string DemoLabel = "Demo (in-memory, nothing leaves this PC)";
    public const string FolderLabel = "My own folder (Google Drive, OneDrive, Dropbox, iCloud Drive or a LAN/NAS share) – ciphertext only";

    public static readonly IReadOnlyList<(string Label, AccountSyncTransportKind Value)> TransportChoices =
        [(DemoLabel, AccountSyncTransportKind.Demo), (FolderLabel, AccountSyncTransportKind.Folder)];

    /// Stored value in app-settings.json ("demo" | "folder"); anything else means Demo.
    public static AccountSyncTransportKind ParseTransport(string? value) =>
        string.Equals(value?.Trim(), "folder", StringComparison.OrdinalIgnoreCase) ? AccountSyncTransportKind.Folder : AccountSyncTransportKind.Demo;

    public static string TransportValue(AccountSyncTransportKind kind) => kind == AccountSyncTransportKind.Folder ? "folder" : "demo";

    public const string OffBanner = "Sync is OFF. Nothing is written to any folder until you choose a folder, read the text below and press Turn on.";

    /// The banner is shown whenever this device is not actively syncing.
    public static string? Banner(AccountSyncStatus status) => status switch
    {
        AccountSyncStatus.Active => null,
        AccountSyncStatus.PossibleTampering => "Sync is STOPPED: the device list in the folder does not verify (possible tampering). Nothing is sent or applied.",
        AccountSyncStatus.RemovedFromSync => "Sync is OFF: this device was removed from sync.",
        AccountSyncStatus.AwaitingApproval => "Sync is OFF until another device approves this one.",
        AccountSyncStatus.AwaitingRecoveryConfirmation => "Sync is OFF until you confirm the recovery key.",
        _ => OffBanner,
    };

    /// Consent text (design 4.2) adapted to the carrier. For the folder it names the folder and the provider that syncs it.
    public static IReadOnlyList<string> ConsentLines(AccountSyncTransportKind kind, string? folderDisplay)
    {
        var carrier = kind == AccountSyncTransportKind.Folder
            ? $"the folder you chose ({(string.IsNullOrWhiteSpace(folderDisplay) ? "no folder chosen yet" : folderDisplay)}), which your cloud app or network share copies to your other devices"
            : "a simulated relay inside this ClipFox process (demo: nothing leaves this PC)";
        return
        [
            $"Account sync is off. Turning it on writes encrypted copies of the clips you choose to {carrier}. Only devices you approve here can read them. "
            + "The folder's provider (Google, Microsoft, Dropbox, Apple, or whoever runs the share) sees only encrypted files, their sizes, times and the number of devices.",
            "What is synced by default: text and links from now on (no back-fill). Images, rich text and older history are separate opt-ins.",
            "What is never synced: locked notes, clips from password managers, clips marked \"don't upload\" by the source app, clips that look like card numbers, keys or tokens. Copy buffers. Files.",
            "Retention: each device deletes its own items from the folder after 30 days (changeable), when you delete them, or when the size cap is reached (oldest first).",
            "Anyone who can write to the folder can delete or damage the files (sync then stops or misses items), but cannot read or forge clips.",
            "Recovery: \"If you lose every approved device and your recovery key, your synced clips cannot be recovered. We cannot reset this for you.\"",
            "On phones: \"iPhone and Android do not let apps watch the clipboard. Use Paste or Share to add clips; tap a clip to copy it.\" ClipFox has no phone app yet.",
        ];
    }

    /// Picker suggestions from CloudFolders.Detect(): label "Google Drive — G:\My Drive", value = path.
    public static IReadOnlyList<(string Label, string Path)> Suggestions(IEnumerable<(string Name, string Path)> detected) =>
        detected.Where(d => !string.IsNullOrWhiteSpace(d.Path))
            .GroupBy(d => d.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Select(d => ($"{d.Name} — {d.Path}", d.Path)).ToList();

    // ---------------------------------------------------------------- folder validation (codes only)

    public const string FolderOk = "FOLDER_OK";
    public const string FolderEmpty = "FOLDER_EMPTY";
    public const string FolderNotAbsolute = "FOLDER_NOT_ABSOLUTE";
    public const string FolderNotFound = "FOLDER_NOT_FOUND";
    public const string FolderIsLink = "FOLDER_IS_LINK";
    public const string FolderInsideAppData = "FOLDER_INSIDE_APP_DATA";

    /// Checks the folder the user picked. The private data directory (keys, state, clip history) must never be the shared
    /// folder or inside it, and vice versa.
    public static string ValidateFolder(string? path, string privateDataDir, Func<string, bool>? directoryExists = null, Func<string, bool>? isLink = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return FolderEmpty;
        var p = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(p)) return FolderNotAbsolute;
        string full, priv;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)); priv = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateDataDir)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return FolderNotAbsolute; }
        if (Inside(full, priv) || Inside(priv, full)) return FolderInsideAppData;
        if (!(directoryExists ?? Directory.Exists)(full)) return FolderNotFound;
        if ((isLink ?? (d => new DirectoryInfo(d).LinkTarget is not null))(full)) return FolderIsLink;
        return FolderOk;
    }

    private static bool Inside(string child, string parent) =>
        string.Equals(child, parent, StringComparison.OrdinalIgnoreCase) ||
        child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        child.StartsWith(parent + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static string FolderMessage(string code) => code switch
    {
        FolderOk => "",
        FolderEmpty => "Choose a folder first.",
        FolderNotAbsolute => "Use a full path, for example G:\\My Drive or \\\\nas\\share.",
        FolderNotFound => "That folder does not exist or is not reachable right now.",
        FolderIsLink => "That folder is a link. Choose the real folder.",
        FolderInsideAppData => "That folder is ClipFox's own data folder (or inside it). Choose a folder your cloud app or share syncs.",
        _ => code,
    };

    // ---------------------------------------------------------------- caps and retention

    public static readonly int[] SizeCapChoicesMb = [25, 50, 100, 250];
    public static readonly int[] ItemCapChoices = [500, 1000, 2000, 5000];

    public static int ClampSizeCapMb(int mb) => SizeCapChoicesMb.Contains(mb) ? mb : mb <= 0 ? 250 : SizeCapChoicesMb.Where(c => c <= mb).DefaultIfEmpty(SizeCapChoicesMb[0]).Max();
    public static int ClampItemCap(int n) => ItemCapChoices.Contains(n) ? n : n <= 0 ? AccountSyncLimits.DefaultMaxItems : ItemCapChoices.Where(c => c <= n).DefaultIfEmpty(ItemCapChoices[0]).Max();

    public static FolderRelayOptions Options(int sizeCapMb, int itemCap, string privateStateDirectory) => new FolderRelayOptions
    {
        MaxAccountBytes = (long)ClampSizeCapMb(sizeCapMb) << 20,
        MaxItems = ClampItemCap(itemCap),
        PrivateStateDirectory = privateStateDirectory,
    }.Normalized();

    /// Exclusions the user cannot turn off (shown read-only under the sensitive toggles).
    public static readonly IReadOnlyList<string> HardExclusions =
    [
        "Locked notes and locked groups", "Copy buffers", "Clips the source app marked \"don't upload\" (CanUploadToCloudClipboard = 0)",
        "Clips received from another device", "Files and file links",
    ];

    // ---------------------------------------------------------------- status, devices, pending

    public static string StatusText(AccountSyncStatus s) => s switch
    {
        AccountSyncStatus.Off => "Off",
        AccountSyncStatus.AwaitingRecoveryConfirmation => "Waiting for you to confirm the recovery key",
        AccountSyncStatus.AwaitingApproval => "Waiting for approval from another device",
        AccountSyncStatus.Active => "On",
        AccountSyncStatus.PossibleTampering => "Stopped: possible tampering detected",
        AccountSyncStatus.RemovedFromSync => "This device was removed from sync",
        _ => s.ToString(),
    };

    /// "On · last message: X · sent 1, received 2, dropped 0 · folder: ROSTER_FORK=1, ITEM_NOT_READY=2" (codes and counts only).
    public static string StatusLine(AccountSyncStatus status, string? lastMessageCode, int sent, int received, int dropped, IReadOnlyDictionary<string, int>? transportCounters)
    {
        var s = StatusText(status) + (lastMessageCode is { Length: > 0 } c ? $" · last message: {c}" : "") + $" · sent {sent}, received {received}, dropped {dropped}";
        if (transportCounters is { Count: > 0 })
            s += " · folder: " + string.Join(", ", transportCounters.Where(kv => kv.Value > 0).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
        return s;
    }

    public static IReadOnlyList<DeviceRow> DeviceRows(IEnumerable<DeviceInfo> devices, AccountSyncStatus status) =>
        devices.Select(d => new DeviceRow(d.DeviceId,
            d.Name + (d.ThisDevice ? " (this device)" : ""),
            $"{d.Platform} · added {d.AddedAt:yyyy-MM-dd HH:mm} UTC" + (d.ViaRecoveryKey ? " · via recovery key" : "") + (d.Active ? "" : " · removed"),
            CanRevoke: status == AccountSyncStatus.Active && d.Active && !d.ThisDevice)).ToList();

    public static IReadOnlyList<PendingRow> PendingRows(IEnumerable<PendingJoin> pending, AccountSyncStatus status, DateTimeOffset now, bool expiryByTransport)
    {
        var active = status == AccountSyncStatus.Active;
        return pending.Select(j => new PendingRow(j.DeviceId,
            $"\"{j.Name}\" ({j.Platform}) wants to join",
            $"Safety code here: {j.SafetyCode}\nType the code shown on that device. Approve only if both codes are the same." +
            (expiryByTransport ? " The request expires 15 minutes after this device first saw it." : $" Expires {(j.CreatedAt + AccountSyncLimits.PendingJoinTtl - now).TotalMinutes:0} min from now."),
            CanApprove: active, CanDeny: active)).ToList();
    }

    // ---------------------------------------------------------------- local device identity (private dir, never shared)

    public const string DeviceFileName = "device.json";

    private sealed class DeviceRecord
    {
        public string DeviceId { get; set; } = "";
        public string Name { get; set; } = "";
    }

    /// Stable random device id + name for this installation, kept in the PRIVATE directory (user-only ACL). Refuses a
    /// private directory inside the shared relay root.
    public static (string DeviceId, string Name) LoadOrCreateDevice(string privateDir, string defaultName, string relayRoot)
    {
        var dir = Path.GetFullPath(privateDir);
        if (Inside(Path.TrimEndingDirectorySeparator(dir), Path.TrimEndingDirectorySeparator(Path.GetFullPath(relayRoot))))
            throw new InvalidOperationException("PRIVATE_DIR_IN_SHARED_FOLDER");
        if (!Directory.Exists(dir)) ClipStore.CreatePrivateDirectory(dir);
        var path = Path.Combine(dir, DeviceFileName);
        try
        {
            var f = new FileInfo(path);
            if (f.Exists && f.Length < 4096 && f.LinkTarget is null &&
                System.Text.Json.JsonSerializer.Deserialize<DeviceRecord>(File.ReadAllBytes(path)) is { } d &&
                Guid.TryParseExact(d.DeviceId, "D", out var g) && d.DeviceId == g.ToString("D").ToUpperInvariant())
                return (d.DeviceId, string.IsNullOrWhiteSpace(d.Name) ? defaultName : d.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        var rec = new DeviceRecord { DeviceId = Guid.NewGuid().ToString("D").ToUpperInvariant(), Name = defaultName };
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(tmp, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(rec));
        ClipStore.RestrictToUser(tmp, false);
        File.Move(tmp, path, overwrite: true);
        return (rec.DeviceId, rec.Name);
    }

    /// Approve is enabled only for a typed code with the safety-code shape (6 groups of 4 digits; spaces optional).
    public static bool LooksLikeSafetyCode(string? typed)
    {
        if (typed is null) return false;
        var digits = typed.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray();
        return digits.Length == 24 && digits.All(char.IsAsciiDigit);
    }
}
