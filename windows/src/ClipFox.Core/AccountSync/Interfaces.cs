// Seams of the account-sync engine (design SYNC_ARCHITECTURE.md §13.1). Production would implement ISyncTransport with an
// HTTPS client and IIdentityProvider with a real sign-in provider: both are BLOCKED (B1, B2) and do not exist in this repo.
// The only implementations here are the in-process test/demo adapters in AccountSync/InMemory (no sockets, no network types).
namespace ClipFox.Core.AccountSync;

public interface ISyncClock { DateTimeOffset UtcNow { get; } }

public sealed class SystemSyncClock : ISyncClock
{
    public static readonly SystemSyncClock Instance = new();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public sealed record AccountSession(string AccountId, string DeviceToken, bool EmailVerified);

/// Replaces the real sign-in (blocker B1).
public interface IIdentityProvider
{
    Task<AccountSession> SignInAsync(string email, CancellationToken ct = default);
}

public sealed record DevicePublicKeys(byte[] Dik, byte[] Dek);

/// Device keys + local key blobs (replaces Secure Enclave / Android Keystore / CNG + Credential Manager).
public interface IDeviceKeyStore
{
    bool Has(string deviceId);
    DevicePublicKeys GetOrCreate(string deviceId);
    byte[] Sign(string deviceId, ReadOnlySpan<byte> data);
    /// HPKE single-shot open with the device's DEK (the private key never leaves the store).
    byte[] OpenHpke(string deviceId, ReadOnlySpan<byte> enc, ReadOnlySpan<byte> ct, ReadOnlySpan<byte> info, ReadOnlySpan<byte> aad);
    void PutSecret(string deviceId, string name, byte[] value);
    byte[]? GetSecret(string deviceId, string name);
    IReadOnlyList<string> SecretNames(string deviceId);
    /// Deletes every key and secret of the device (lost device / "Leave sync").
    void Destroy(string deviceId);
}

public sealed class RelayException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed record StoredItem(long Seq, Guid ItemId, byte[] Envelope, string DedupeTag, DateTimeOffset ExpiresAt);
public sealed record ItemPage(IReadOnlyList<StoredItem> Items, string Cursor, bool More);

public sealed record PutItemResult(bool Accepted, bool Duplicate, int TrimmedOldest)
{
    /// User-visible message code (design §8: "Sync storage full, oldest items removed").
    public string? MessageCode => TrimmedOldest > 0 ? AccountSyncMessages.StorageFullOldestRemoved : null;
}

/// Relay API (design §13.1). The relay is blind: it stores ciphertext, signed roster entries and wraps it cannot forge.
public interface ISyncTransport
{
    /// Binds the session token to this device id (sessions of revoked devices are dropped).
    Task RegisterDeviceAsync(AccountSession s, string deviceId, CancellationToken ct = default);
    Task<IReadOnlyList<SignedRosterEntry>> GetRosterAsync(AccountSession s, long afterSeq, CancellationToken ct = default);
    /// The relay checks prevHash == its head only (throws RelayException("ROSTER_CONFLICT")).
    Task AppendRosterAsync(AccountSession s, SignedRosterEntry e, CancellationToken ct = default);
    Task PostJoinRequestAsync(AccountSession s, SignedJoinRequest r, CancellationToken ct = default);
    Task<IReadOnlyList<SignedJoinRequest>> PendingJoinsAsync(AccountSession s, CancellationToken ct = default);
    Task DenyJoinAsync(AccountSession s, string deviceId, CancellationToken ct = default);
    Task RemoveJoinAsync(AccountSession s, string deviceId, CancellationToken ct = default);
    Task PutWrapAsync(AccountSession s, string toDeviceId, KeyWrap w, CancellationToken ct = default);
    /// Wraps addressed to the session's own device.
    Task<IReadOnlyList<KeyWrap>> GetWrapsAsync(AccountSession s, CancellationToken ct = default);
    Task DeleteWrapsForAsync(AccountSession s, string deviceId, CancellationToken ct = default);
    Task<PutItemResult> PutItemAsync(AccountSession s, byte[] envelope, Guid itemId, string dedupeTag, DateTimeOffset expiresAt, bool replace, CancellationToken ct = default);
    Task<ItemPage> GetItemsAsync(AccountSession s, string? cursor, CancellationToken ct = default);
    Task DeleteItemAsync(AccountSession s, Guid itemId, CancellationToken ct = default);
    Task PutRecoveryAsync(AccountSession s, RecoveryRecord r, CancellationToken ct = default);
    Task<RecoveryRecord?> GetRecoveryAsync(AccountSession s, CancellationToken ct = default);
}

/// Opaque "poke" (design §7 T12): carries the account id only, never content.
public interface IPushChannel
{
    event Action<string>? Poked;
}

/// User-visible message codes (the UI maps them to text; logs contain codes only).
public static class AccountSyncMessages
{
    public const string StorageFullOldestRemoved = "SYNC_STORAGE_FULL_OLDEST_REMOVED";
    public const string ItemTooLarge = "ITEM_TOO_LARGE";
    public const string DeviceLimit = "DEVICE_LIMIT";
    public const string PossibleTampering = "POSSIBLE_TAMPERING";
    public const string RemovedFromSync = "REMOVED_FROM_SYNC";
    public const string JoinExpired = "JOIN_EXPIRED";
    public const string SafetyCodeMismatch = "SAFETY_CODE_MISMATCH";
    public const string QrMismatch = "QR_MISMATCH";
    public const string EmailNotVerified = "EMAIL_NOT_VERIFIED";
    public const string RecoveryKeyWrong = "RECOVERY_KEY_WRONG";
    public const string SensitiveNeedsConfirmation = "SENSITIVE_NEEDS_CONFIRMATION";
}

/// Client sync log (design §9): event codes and numbers only — never content, previews, hashes, keys, tokens or email.
public sealed class AccountSyncLog
{
    private const int MaxLines = 2000;
    private readonly object _lock = new();
    private readonly List<string> _lines = [];

    public void Event(string code, long? value = null)
    {
        var line = value is { } v ? $"{code}({v.ToString(System.Globalization.CultureInfo.InvariantCulture)})" : code;
        lock (_lock)
        {
            if (_lines.Count >= MaxLines) _lines.RemoveRange(0, MaxLines / 4);
            _lines.Add(line);
        }
    }

    public IReadOnlyList<string> Lines { get { lock (_lock) return [.. _lines]; } }
}
