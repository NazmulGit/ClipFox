// UploadService.cs — consent gate (one-shot token), upload history (uploads.json, user-only ACL) and the high-level
// upload service the App calls. Port of the macOS ImageUploader minus the UI: the App shows the consent dialog and
// passes the token it got from Confirm(); UploadAsync refuses to send without a remembered host or a fresh token.
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core.Upload;

// ───────────────────────────── Consent ─────────────────────────────

/// <summary>Where "Don't ask again for this host" choices are kept (AppSettings.UploadConsentHosts in the App).</summary>
public interface IUploadConsentStore
{
    bool IsRemembered(string host);
    void Remember(string host);
    void Reset();
}

public sealed class InMemoryConsentStore : IUploadConsentStore
{
    readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);
    readonly object _lock = new();
    public bool IsRemembered(string host) { lock (_lock) return _hosts.Contains(host.Trim()); }
    public void Remember(string host) { lock (_lock) _hosts.Add(host.Trim().ToLowerInvariant()); }
    public void Reset() { lock (_lock) _hosts.Clear(); }
}

/// <summary>Proof that the user confirmed the notice for <see cref="Host"/>. Valid for exactly one upload, and only
/// while it is the most recent confirmation.</summary>
public sealed class ConsentToken
{
    internal ConsentToken(string host) { Host = host; }
    public string Host { get; }
    public bool IsUsed { get; internal set; }
}

public sealed class UploadConsentGate
{
    readonly IUploadConsentStore _store;
    readonly object _lock = new();
    ConsentToken? _pending;

    public UploadConsentGate(IUploadConsentStore store) { _store = store; }

    static string Norm(string host) => (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>True when the notice must be shown before uploading to <paramref name="host"/>.</summary>
    public bool NeedsPrompt(string host) => !_store.IsRemembered(Norm(host));

    /// <summary>The user pressed Continue in the notice. With <paramref name="remember"/> the host is stored for good.</summary>
    public ConsentToken Confirm(string host, bool remember)
    {
        var h = Norm(host);
        if (remember && h.Length > 0) _store.Remember(h);
        var t = new ConsentToken(h);
        lock (_lock) _pending = t;
        return t;
    }

    /// <summary>The user pressed Cancel: any outstanding token is void.</summary>
    public void Decline() { lock (_lock) _pending = null; }

    /// <summary>Called by the uploader right before sending. Consumes the token (one upload per confirmation).
    /// A token for another host (e.g. the provider changed between notice and upload) is refused.</summary>
    public bool TryConsume(string host, ConsentToken? token)
    {
        var h = Norm(host);
        lock (_lock)
        {
            var ok = false;
            if (token is not null && ReferenceEquals(token, _pending) && !token.IsUsed && token.Host == h && h.Length > 0)
            {
                token.IsUsed = true;
                ok = true;
            }
            if (token is not null && ReferenceEquals(token, _pending)) _pending = null;
            return ok || (h.Length > 0 && _store.IsRemembered(h));
        }
    }

    public void ResetRemembered() => _store.Reset();
}

// ───────────────────────────── History ─────────────────────────────

public sealed record UploadedImage
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Url { get; init; } = "";
    /// <summary>Display name of the provider ("Catbox", "Imgur", "Custom (host)").</summary>
    public string Provider { get; init; } = "";
    /// <summary>Raw provider kind (<see cref="UploadProviders.RawValue"/>).</summary>
    public string ProviderKind { get; init; } = "";
    public DateTimeOffset Date { get; init; } = DateTimeOffset.Now;
    /// <summary>Imgur delete hash (a capability: the history file is private).</summary>
    public string? DeleteToken { get; init; }
}

[JsonSerializable(typeof(List<UploadedImage>))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class UploadJsonContext : JsonSerializerContext;

/// <summary>Last-N upload history (newest first) in a private JSON file, written atomically.</summary>
public sealed class UploadHistory
{
    readonly object _lock = new();
    List<UploadedImage> _items;
    public string Path { get; }
    public int Limit { get; }

    public UploadHistory(string path, int limit = UploadLimits.MaxHistory)
    {
        Path = path;
        Limit = Math.Max(1, limit);
        _items = Load(path, Limit);
    }

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "ClipFox", "uploads.json");

    public event EventHandler? Changed;

    public IReadOnlyList<UploadedImage> Items { get { lock (_lock) return _items.ToList(); } }

    public void Add(UploadedImage entry)
    {
        lock (_lock)
        {
            _items.Insert(0, entry);
            if (_items.Count > Limit) _items.RemoveRange(Limit, _items.Count - Limit);
            Save(_items, Path, Limit);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool Remove(Guid id)
    {
        bool removed;
        lock (_lock)
        {
            removed = _items.RemoveAll(e => e.Id == id) > 0;
            if (removed) Save(_items, Path, Limit);
        }
        if (removed) Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    public void Clear()
    {
        lock (_lock) { _items = []; Save(_items, Path, Limit); }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static List<UploadedImage> Load(string path, int limit = UploadLimits.MaxHistory)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length > 8 * 1024 * 1024) return [];
            var bytes = File.ReadAllBytes(path);
            var list = JsonSerializer.Deserialize(bytes, UploadJsonContext.Default.ListUploadedImage) ?? [];
            // Drop entries whose link is no longer considered safe (the file is user-writable).
            return list.Where(e => e is not null && UploadUrlRules.ValidateLink(e.Url) is not null)
                       .Select(e => UploadPlanner.IsSafeDeleteToken(e.DeleteToken) ? e : e with { DeleteToken = null })
                       .Take(limit).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return [];
        }
    }

    public static bool Save(IReadOnlyList<UploadedImage> items, string path, int limit = UploadLimits.MaxHistory)
    {
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(items.Take(limit).ToList(), UploadJsonContext.Default.ListUploadedImage);
            PrivateFile.WriteAllBytesAtomic(path, json);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>Files readable only by the current user: Windows ACL (owner full control, inheritance off), Unix 0600/0700.</summary>
public static class PrivateFile
{
    public static void EnsurePrivateDirectory(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            var di = new DirectoryInfo(dir);
            if (!di.Exists) di.Create(DirectoryAcl());
        }
        else
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Writes to a temp file in the same folder (created private), then renames over <paramref name="path"/>.</summary>
    public static void WriteAllBytesAtomic(string path, byte[] data)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? ".";
        EnsurePrivateDirectory(dir);
        var tmp = System.IO.Path.Combine(dir, "." + System.IO.Path.GetFileName(path) + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var fs = new FileInfo(tmp).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, FileAcl());
                fs.Write(data);
                fs.Flush(true);
            }
            else
            {
                var opts = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                };
                using var fs = new FileStream(tmp, opts);
                fs.Write(data);
                fs.Flush(true);
            }
            File.Move(tmp, path, overwrite: true);
            if (OperatingSystem.IsWindows()) TryRestrict(path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [SupportedOSPlatform("windows")]
    static void TryRestrict(string path)
    {
        try { new FileInfo(path).SetAccessControl(FileAcl()); } catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }
    }

    [SupportedOSPlatform("windows")]
    static FileSecurity FileAcl()
    {
        var sec = new FileSecurity();
        var me = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No current user SID.");
        sec.SetAccessRuleProtection(true, false);
        sec.SetOwner(me);
        sec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        return sec;
    }

    [SupportedOSPlatform("windows")]
    static DirectorySecurity DirectoryAcl()
    {
        var sec = new DirectorySecurity();
        var me = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No current user SID.");
        sec.SetAccessRuleProtection(true, false);
        sec.SetOwner(me);
        sec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return sec;
    }
}

// ───────────────────────────── Service ─────────────────────────────

/// <summary>Upload orchestration: current plan, consent enforcement, history. UI-free and unit-tested.</summary>
public sealed class ImageUploadService
{
    readonly Func<UploadConfig?> _config;
    readonly UploadEngine _engine;

    /// <param name="config">Current configuration including secrets, or null when uploading is turned off.</param>
    public ImageUploadService(Func<UploadConfig?> config, IUploadConsentStore consentStore, UploadHistory history, UploadEngine? engine = null)
    {
        _config = config;
        Consent = new UploadConsentGate(consentStore);
        History = history;
        _engine = engine ?? new UploadEngine();
    }

    public UploadConsentGate Consent { get; }
    public UploadHistory History { get; }

    /// <summary>The plan for the current settings; throws <see cref="UploadException"/> (NotConfigured when off).</summary>
    public UploadPlan CurrentPlan()
    {
        var c = _config() ?? throw new UploadException(UploadFailureKind.NotConfigured);
        return UploadPlanner.Plan(c);
    }

    public UploadPlan? TryCurrentPlan(out UploadException? error)
    {
        try { error = null; return CurrentPlan(); }
        catch (UploadException e) { error = e; return null; }
    }

    /// <summary>Body of the per-host notice.</summary>
    public static string ConsentText(UploadPlan plan, string? litterboxTime = null)
    {
        var t = $"Uploading sends this image to {plan.Host}. Anyone with the link can view it.";
        t += plan.Kind switch
        {
            UploadProviderKind.Catbox => " Catbox keeps files permanently and ClipFox can't delete them for you.",
            UploadProviderKind.Litterbox => $" Litterbox deletes the file after {LitterboxDuration.Title(litterboxTime ?? LitterboxDuration.Default)}.",
            UploadProviderKind.ZeroX0 => " 0x0.st deletes files after a while (larger files sooner).",
            _ => "",
        };
        t += $" ClipFox is not affiliated with {plan.OperatorName}.";
        return t;
    }

    /// <summary>Uploads after checking consent: the host must be remembered or <paramref name="consent"/> must be the
    /// fresh token from <see cref="UploadConsentGate.Confirm"/> for this host. Records the upload in the history.</summary>
    public async Task<UploadedImage> UploadAsync(byte[] data, string filename, string mimeType, ConsentToken? consent,
                                                 IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var plan = CurrentPlan();
        if (!Consent.TryConsume(plan.Host, consent))
            throw new UploadException(UploadFailureKind.ConsentRequired, $"Upload cancelled: confirm the upload to {plan.Host} first.");
        var outcome = await _engine.UploadAsync(plan, data, filename, mimeType, progress, cancellationToken).ConfigureAwait(false);
        var entry = new UploadedImage
        {
            Url = outcome.Link.AbsoluteUri,
            Provider = plan.DisplayName,
            ProviderKind = UploadProviders.RawValue(plan.Kind),
            Date = DateTimeOffset.Now,
            DeleteToken = outcome.DeleteToken,
        };
        History.Add(entry);
        return entry;
    }

    /// <summary>Remote delete (Imgur only, needs the user's Client-ID). Removes the entry locally on success.</summary>
    public async Task<bool> DeleteAsync(UploadedImage entry, string? imgurClientId, string? userAgent = null, CancellationToken cancellationToken = default)
    {
        if (entry.ProviderKind != UploadProviders.RawValue(UploadProviderKind.Imgur)) return false;
        var url = UploadPlanner.ImgurDeleteUrl(entry.DeleteToken);
        var id = (imgurClientId ?? "").Trim();
        if (url is null || id.Length == 0 || id.Length > 64 || !id.All(char.IsAsciiLetterOrDigit)) return false;
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Client-ID " + id,
            ["User-Agent"] = UploadPlanner.SanitizedUserAgent(userAgent ?? UploadPlanner.DefaultUserAgent),
        };
        var ok = await _engine.DeleteAsync(url, headers, cancellationToken).ConfigureAwait(false);
        if (ok) History.Remove(entry.Id);
        return ok;
    }

    /// <summary>A valid 1×1 transparent PNG for the "Test" button.</summary>
    public static byte[] TestPng { get; } = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
}
