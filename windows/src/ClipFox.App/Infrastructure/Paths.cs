using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ClipFox.App.Infrastructure;

/// <summary>Well-known locations. Data in %APPDATA%\ClipFox (user-only ACL); logs and temp files in %LOCALAPPDATA%\ClipFox.</summary>
internal static class Paths
{
    public static string DataDir { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipFox");

    public static string LocalDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipFox");

    public static string DatabasePath => Path.Combine(DataDir, "ClipFox.db");
    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    /// <summary>Windows-only UI state that AppSettings (shared contract) doesn't carry.</summary>
    public static string UiSettingsPath => Path.Combine(DataDir, "app-settings.json");
    public static string VaultPath => Path.Combine(DataDir, "vault.json");
    public static string BackupDir => Path.Combine(DataDir, "Backups");
    public static string LogDir => Path.Combine(LocalDir, "logs");
    public static string DragTempDir => Path.Combine(LocalDir, "drag");
    /// <summary>Cache of virtual files (mail attachments, zip items) copied by the opt-in "Copy virtual files" setting.</summary>
    public static string VirtualFilesDir => Path.Combine(LocalDir, "VirtualFiles");
    /// <summary>Default location of the history database that Settings › General › Import can read.</summary>
    public static string ImportDatabasePath => ClipFox.Core.LegacyNames.ImportDatabaseDefaultPath;

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ClipFox.exe");

    /// <summary>Creates the data folder and restricts it to the current user (inheritance removed).</summary>
    public static void EnsureDataDir()
    {
        Directory.CreateDirectory(DataDir);
        RestrictToCurrentUser(DataDir);
        Directory.CreateDirectory(LogDir);
    }

    /// <summary>Owner-only ACL: current user full control, inherited by children; inherited ACEs removed.</summary>
    public static void RestrictToCurrentUser(string dir)
    {
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user is null) return;
            var info = new DirectoryInfo(dir);
            var sec = new DirectorySecurity();
            sec.SetOwner(user);
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
            info.SetAccessControl(sec);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not restrict data folder ACL: {ex.GetType().Name}");
        }
    }

    /// <summary>Writes a file atomically (temp + replace) so a crash never leaves a half-written settings file.</summary>
    public static void WriteAllTextAtomic(string path, string text)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(tmp, text);
        try
        {
            if (File.Exists(path)) File.Replace(tmp, path, null, ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
