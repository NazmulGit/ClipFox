// Persisted engine state (CF-I2, additive, used by the folder relay; the in-memory path passes no store and keeps the old
// in-memory-only behaviour). It lets a device process restart and resume WITHOUT re-importing items and WITHOUT accepting a
// rolled-back roster: the highest (seq, hash) it has verified and the pinned genesis are restored before the first refresh.
//
// What is stored (design §10 "account-sync-state.json: roster head, epochs, cursors; no keys"): account id, device id,
// status, tamper flag, pinned genesis hash, roster head seq + hash (public roster data), the relay cursor, the clip-id
// watermark, processed / sensitive / accepted item ids (random GUIDs). NO keys, NO clip content, NO names, NO content hashes.
// The Trash (which holds clip content) is not persisted: it is lost on restart in this preview.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core.AccountSync;

public sealed class AccountSyncPersistedState
{
    public const int MaxIds = 50_000;

    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("account")] public string AccountId { get; set; } = "";
    [JsonPropertyName("device")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("status")] public AccountSyncStatus Status { get; set; }
    [JsonPropertyName("tamper")] public bool Tamper { get; set; }
    [JsonPropertyName("genesis")] public string? PinnedGenesis { get; set; }
    [JsonPropertyName("headSeq")] public long HeadSeq { get; set; }
    [JsonPropertyName("headHash")] public string HeadHash { get; set; } = SignedRosterEntry.GenesisPrevHash;
    [JsonPropertyName("cursor")] public string? Cursor { get; set; }
    [JsonPropertyName("watermark")] public long Watermark { get; set; }
    [JsonPropertyName("processed")] public List<string> Processed { get; set; } = [];
    [JsonPropertyName("sensitive")] public List<string> Sensitive { get; set; } = [];
    [JsonPropertyName("accepted")] public Dictionary<string, List<string>> AcceptedFrom { get; set; } = new(StringComparer.Ordinal);
}

public interface IAccountSyncStateStore
{
    AccountSyncPersistedState? Load();
    void Save(AccountSyncPersistedState state);
    void Clear();
}

/// JSON file in a private local directory (user-only permissions, atomic replace). Never in the shared folder.
public sealed class FileAccountSyncStateStore(string path) : IAccountSyncStateStore
{
    public const string FileName = "account-sync-state.json";
    private const long MaxBytes = 64L << 20;
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public AccountSyncPersistedState? Load()
    {
        try
        {
            var f = new FileInfo(Path);
            if (!f.Exists || f.Length > MaxBytes || f.LinkTarget is not null) return null;
            var s = JsonSerializer.Deserialize<AccountSyncPersistedState>(File.ReadAllBytes(Path), Json);
            if (s is null || s.V != 1) return null;
            s.Processed ??= [];
            s.Sensitive ??= [];
            s.AcceptedFrom ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
            return s;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }

    public void Save(AccountSyncPersistedState state)
    {
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        if (!Directory.Exists(dir)) ClipStore.CreatePrivateDirectory(dir);
        var tmp = System.IO.Path.Combine(dir, "." + System.IO.Path.GetFileName(Path) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(JsonSerializer.SerializeToUtf8Bytes(state, Json));
                fs.Flush(flushToDisk: true);
            }
            ClipStore.RestrictToUser(tmp, false);
            File.Move(tmp, Path, overwrite: true);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
    }

    public void Clear()
    {
        try { if (File.Exists(Path)) File.Delete(Path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
