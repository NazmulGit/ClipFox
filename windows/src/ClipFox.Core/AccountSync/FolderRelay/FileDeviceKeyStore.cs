// Device keys and local key blobs (SRKs) kept in ONE file in a PRIVATE local directory (CF-I2). Never in the shared folder:
// the constructor refuses a path inside the relay root.
//
// The file is protected by an ISecretProtector:
//  * the Windows app passes a DPAPI (CurrentUser) protector from ClipFox.App (System.Security.Cryptography.ProtectedData,
//    part of the Windows Desktop runtime the app already uses for the vault). The file lives in the app's LocalAppData data
//    folder;
//  * the two-process tests use NoProtection inside each simulated device's private temp directory (synthetic keys only).
// This is NOT hardware-backed (no TPM / CNG key isolation, no Secure Enclave): production blocker, see OPEN_ISSUES.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core.AccountSync.FolderRelay;

public interface ISecretProtector
{
    string Label { get; }
    byte[] Protect(byte[] plaintext);
    /// Throws CryptographicException when the blob cannot be opened (other user, other machine, damaged).
    byte[] Unprotect(byte[] blob);
}

/// TEST ONLY: stores the key file unencrypted (synthetic keys in a private temp directory).
public sealed class NoProtection : ISecretProtector
{
    public static readonly NoProtection Instance = new();
    public string Label => "none (test only)";
    public byte[] Protect(byte[] plaintext) => (byte[])plaintext.Clone();
    public byte[] Unprotect(byte[] blob) => (byte[])blob.Clone();
}

public sealed class FileDeviceKeyStore : IDeviceKeyStore, IDisposable
{
    public const string FileName = "account-sync-keys.bin";
    private const long MaxFileBytes = 4 << 20;

    private sealed class Entry
    {
        public ECDsa? Dik;
        public ECDiffieHellman? Dek;
        public readonly Dictionary<string, byte[]> Secrets = new(StringComparer.Ordinal);
    }

    private sealed class FileModel
    {
        [JsonPropertyName("v")] public int V { get; set; } = 1;
        [JsonPropertyName("devices")] public Dictionary<string, DeviceModel> Devices { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class DeviceModel
    {
        [JsonPropertyName("dik")] public byte[]? Dik { get; set; }
        [JsonPropertyName("dek")] public byte[]? Dek { get; set; }
        [JsonPropertyName("secrets")] public Dictionary<string, byte[]> Secrets { get; set; } = new(StringComparer.Ordinal);
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _devices = new(StringComparer.Ordinal);
    private readonly ISecretProtector _protector;

    public string Path { get; }
    public string ProtectionLabel => _protector.Label;
    /// True when an existing key file could not be opened (then the store starts empty; the device must rejoin).
    public bool LoadFailed { get; private set; }

    /// `privateDirectory` must be a local, user-only directory. `forbiddenRoot` (the relay root) is refused as a location.
    public FileDeviceKeyStore(string privateDirectory, ISecretProtector protector, string? forbiddenRoot = null)
    {
        Path = System.IO.Path.GetFullPath(System.IO.Path.Combine(privateDirectory, FileName));
        if (forbiddenRoot is { Length: > 0 } && (FolderIo.IsInside(forbiddenRoot, Path) ||
            string.Equals(System.IO.Path.GetFullPath(forbiddenRoot).TrimEnd('\\', '/'), System.IO.Path.GetFullPath(privateDirectory).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Device keys never go into the shared sync folder.", nameof(privateDirectory));
        _protector = protector;
        Load();
    }

    private void Load()
    {
        try
        {
            var f = new FileInfo(Path);
            if (!f.Exists) return;
            if (f.Length > MaxFileBytes || FolderIo.IsLink(f)) { LoadFailed = true; return; }
            var model = JsonSerializer.Deserialize<FileModel>(_protector.Unprotect(File.ReadAllBytes(Path)));
            if (model?.Devices is null) return;
            foreach (var (id, d) in model.Devices)
            {
                var e = new Entry();
                if (d.Dik is { } dik) { e.Dik = ECDsa.Create(); e.Dik.ImportPkcs8PrivateKey(dik, out _); }
                if (d.Dek is { } dek) { e.Dek = ECDiffieHellman.Create(); e.Dek.ImportPkcs8PrivateKey(dek, out _); }
                foreach (var (n, v) in d.Secrets ?? []) e.Secrets[n] = v;
                _devices[id] = e;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or CryptographicException or NotSupportedException)
        {
            LoadFailed = true;
            _devices.Clear();
        }
    }

    private void Save()
    {
        var model = new FileModel();
        foreach (var (id, e) in _devices)
            model.Devices[id] = new DeviceModel
            {
                Dik = e.Dik?.ExportPkcs8PrivateKey(), Dek = e.Dek?.ExportPkcs8PrivateKey(),
                Secrets = new Dictionary<string, byte[]>(e.Secrets, StringComparer.Ordinal),
            };
        var plain = JsonSerializer.SerializeToUtf8Bytes(model);
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        try
        {
            if (!Directory.Exists(dir)) ClipStore.CreatePrivateDirectory(dir);
            var tmp = System.IO.Path.Combine(dir, "." + FileName + ".tmp-" + Guid.NewGuid().ToString("N"));
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(_protector.Protect(plain));
                fs.Flush(flushToDisk: true);
            }
            ClipStore.RestrictToUser(tmp, false);
            File.Move(tmp, Path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new AccountSyncException("KEY_STORE_WRITE_FAILED"); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private Entry Get(string id) => _devices.TryGetValue(id, out var e) ? e : _devices[id] = new Entry();

    public bool Has(string deviceId) { lock (_lock) return _devices.TryGetValue(deviceId, out var e) && e.Dik is not null; }

    public DevicePublicKeys GetOrCreate(string deviceId)
    {
        lock (_lock)
        {
            var e = Get(deviceId);
            var changed = false;
            if (e.Dik is null) { e.Dik = ECDsa.Create(ECCurve.NamedCurves.nistP256); changed = true; }
            if (e.Dek is null) { e.Dek = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256); changed = true; }
            if (changed) Save();
            return new DevicePublicKeys(P256.PublicKey(e.Dik), P256.PublicKey(e.Dek));
        }
    }

    public byte[] Sign(string deviceId, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var e) || e.Dik is null) throw new AccountSyncException("NO_DEVICE_KEY");
            return P256.Sign(e.Dik, data);
        }
    }

    public byte[] OpenHpke(string deviceId, ReadOnlySpan<byte> enc, ReadOnlySpan<byte> ct, ReadOnlySpan<byte> info, ReadOnlySpan<byte> aad)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var e) || e.Dek is null) throw new AccountSyncException("NO_DEVICE_KEY");
            return Hpke.ClipFox.Open(enc, e.Dek, info, aad, ct);
        }
    }

    public void PutSecret(string deviceId, string name, byte[] value)
    {
        lock (_lock)
        {
            Get(deviceId).Secrets[name] = (byte[])value.Clone();
            Save();
        }
    }

    public byte[]? GetSecret(string deviceId, string name)
    {
        lock (_lock) return _devices.TryGetValue(deviceId, out var e) && e.Secrets.TryGetValue(name, out var v) ? (byte[])v.Clone() : null;
    }

    public IReadOnlyList<string> SecretNames(string deviceId) { lock (_lock) return _devices.TryGetValue(deviceId, out var e) ? [.. e.Secrets.Keys] : []; }

    public void Destroy(string deviceId)
    {
        lock (_lock)
        {
            if (!_devices.Remove(deviceId, out var e)) return;
            e.Dik?.Dispose();
            e.Dek?.Dispose();
            foreach (var v in e.Secrets.Values) CryptographicOperations.ZeroMemory(v);
            if (_devices.Count == 0) { try { File.Delete(Path); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { } }
            else Save();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var e in _devices.Values) { e.Dik?.Dispose(); e.Dek?.Dispose(); }
            _devices.Clear();
        }
    }
}
