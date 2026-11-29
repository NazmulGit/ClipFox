// Detects cloud-synced folders on Windows that can hold the sync folder. Only existing folders are returned; nothing
// is created. The parsing logic is pure (environment, file system and registry are injected) so it is unit-testable
// on any OS.
using System.Text.Json;

namespace ClipFox.Core;

/// What CloudFolders needs from the machine. `Default` reads the real environment, file system and registry.
public interface ICloudEnvironment
{
    string? GetEnvironmentVariable(string name);
    bool DirectoryExists(string path);
    string? ReadTextFile(string path);
    IEnumerable<string> LogicalDrives();
    /// A string value under HKEY_CURRENT_USER (null when absent / not on Windows).
    string? ReadUserRegistryValue(string subKey, string valueName);
}

public static class CloudFolders
{
    public static IReadOnlyList<(string Name, string Path)> Detect() => Detect(DefaultCloudEnvironment.Instance);

    public static IReadOnlyList<(string Name, string Path)> Detect(ICloudEnvironment env)
    {
        var list = new List<(string Name, string Path)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (p.Length > 3) p = p.TrimEnd('\\', '/');
            try { if (!env.DirectoryExists(p)) return; } catch { return; }
            if (seen.Add(p)) list.Add((name, p));
        }
        var profile = env.GetEnvironmentVariable("USERPROFILE");
        string? Under(string? root, string child) => string.IsNullOrEmpty(root) ? null : Combine(root, child);

        // Google Drive for desktop: a virtual drive (G:\My Drive) or a mirrored folder (%USERPROFILE%\My Drive).
        foreach (var mount in GoogleDriveMountPoints(env)) Add("Google Drive", Combine(mount, "My Drive"));
        foreach (var drive in SafeDrives(env))
        {
            var myDrive = Combine(drive, "My Drive");
            if (Exists(env, myDrive)) Add("Google Drive", myDrive);
        }
        Add("Google Drive", Under(profile, "My Drive"));
        Add("Google Drive", Under(profile, "Google Drive"));

        // OneDrive (personal and work/school).
        var consumer = env.GetEnvironmentVariable("OneDriveConsumer");
        var commercial = env.GetEnvironmentVariable("OneDriveCommercial");
        Add(commercial is not null && consumer is not null ? "OneDrive (Personal)" : "OneDrive", consumer);
        Add(consumer is not null && commercial is not null ? "OneDrive (Work)" : "OneDrive", commercial);
        Add("OneDrive", env.GetEnvironmentVariable("OneDrive"));

        // Dropbox: info.json names the personal / business folders.
        foreach (var root in new[] { env.GetEnvironmentVariable("LOCALAPPDATA"), env.GetEnvironmentVariable("APPDATA") })
        {
            if (string.IsNullOrEmpty(root)) continue;
            foreach (var (name, path) in ParseDropboxInfo(SafeRead(env, Combine(Combine(root, "Dropbox"), "info.json")))) Add(name, path);
        }
        Add("Dropbox", Under(profile, "Dropbox"));

        // iCloud Drive (iCloud for Windows) and Box Drive.
        Add("iCloud Drive", Under(profile, "iCloudDrive"));
        Add("Box", Under(profile, "Box"));
        return list;
    }

    private static bool Exists(ICloudEnvironment env, string p)
    {
        try { return env.DirectoryExists(p); } catch { return false; }
    }

    private static string? SafeRead(ICloudEnvironment env, string path)
    {
        try { return env.ReadTextFile(path); } catch { return null; }
    }

    private static IEnumerable<string> SafeDrives(ICloudEnvironment env)
    {
        try { return env.LogicalDrives().ToList(); } catch { return []; }
    }

    /// Windows-style join that also works when the tests run on macOS/Linux.
    internal static string Combine(string root, string child)
    {
        if (root.EndsWith('\\') || root.EndsWith('/')) return root + child;
        return root + (root.Contains('\\') || (root.Length >= 2 && root[1] == ':') ? "\\" : System.IO.Path.DirectorySeparatorChar.ToString()) + child;
    }

    /// Mount points from HKCU\Software\Google\DriveFS: "DefaultMountPoint" (a drive letter or path) and the per-account
    /// "mount_point_path" values in "PerAccountPreferences" (JSON).
    internal static IEnumerable<string> GoogleDriveMountPoints(ICloudEnvironment env)
    {
        var output = new List<string>();
        void AddMount(string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return;
            v = v.Trim();
            if (v.Length == 1 && char.IsAsciiLetter(v[0])) v += ":\\";
            else if (v.Length == 2 && v[1] == ':') v += "\\";
            output.Add(v);
        }
        string? Reg(string name) { try { return env.ReadUserRegistryValue(@"Software\Google\DriveFS", name); } catch { return null; } }
        AddMount(Reg("DefaultMountPoint"));
        AddMount(Reg("MountPoint"));
        if (Reg("PerAccountPreferences") is { } json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("per_account_preferences", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    foreach (var e in arr.EnumerateArray())
                        if (e.TryGetProperty("value", out var v) && v.TryGetProperty("mount_point_path", out var m) && m.ValueKind == JsonValueKind.String)
                            AddMount(m.GetString());
            }
            catch (JsonException) { }
        }
        return output;
    }

    /// Dropbox's info.json: {"personal": {"path": "C:\\Users\\me\\Dropbox", …}, "business": {"path": …}}.
    internal static IEnumerable<(string Name, string Path)> ParseDropboxInfo(string? json)
    {
        var output = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(json)) return output;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return output;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object || !p.Value.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String) continue;
                var name = p.Name switch { "personal" => "Dropbox", "business" => "Dropbox (Business)", _ => "Dropbox (" + p.Name + ")" };
                if (path.GetString() is { Length: > 0 } s) output.Add((name, s));
            }
        }
        catch (JsonException) { }
        return output;
    }
}

public sealed class DefaultCloudEnvironment : ICloudEnvironment
{
    public static readonly DefaultCloudEnvironment Instance = new();
    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public string? ReadTextFile(string path) => File.Exists(path) && new FileInfo(path).Length < 1024 * 1024 ? File.ReadAllText(path) : null;
    public IEnumerable<string> LogicalDrives() => OperatingSystem.IsWindows() ? Directory.GetLogicalDrives() : [];

    public string? ReadUserRegistryValue(string subKey, string valueName)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey);
        return key?.GetValue(valueName) as string;
    }
}
