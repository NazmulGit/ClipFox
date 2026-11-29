// The sync folder inside a cloud folder: device files, atomic writes, capped reads. Port of SyncFolder (macOS).
using System.Text.RegularExpressions;

namespace ClipFox.Core;

public sealed record SyncDeviceFile(string Name, string DeviceId, string FullPath, long Size, DateTimeOffset Modified);

public sealed class SyncFolder
{
    /// Sub-folder created inside the chosen cloud folder.
    public const string DirectoryName = "ClipFox Sync";
    /// Sub-folder name used before the rename (LegacyNames.SyncFolderName). Open renames it once to DirectoryName.
    public const string LegacyDirectoryName = LegacyNames.SyncFolderName;
    public const string FileExtension = "dmsync";

    /// The folder ClipFox reads and writes.
    public string Path { get; }

    public SyncFolder(string directory) { Path = directory; }

    /// The sub-folder of `baseFolder` that sync uses right now: the base itself when it already is a sync folder,
    /// "ClipFox Sync" when it exists, a real (non-link) legacy-named folder when only that exists (Open renames it to
    /// "ClipFox Sync"), otherwise "ClipFox Sync". Pure path logic; nothing is created or renamed.
    public static string SyncDirectory(string baseFolder)
    {
        var trimmed = baseFolder.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0) trimmed = baseFolder;
        var name = System.IO.Path.GetFileName(trimmed);
        if (name is DirectoryName or LegacyDirectoryName) return trimmed;
        var current = System.IO.Path.Combine(trimmed, DirectoryName);
        if (Directory.Exists(current) || File.Exists(current)) return current;
        var legacy = System.IO.Path.Combine(trimmed, LegacyDirectoryName);
        return IsRealDirectory(legacy) ? legacy : current;
    }

    /// One-time rename of a legacy-named sync folder inside `baseFolder` to "ClipFox Sync". Does nothing when
    /// "ClipFox Sync" already exists (then the legacy folder is left alone and ignored) or there is no real legacy
    /// folder. Returns the folder to use: the renamed one, or the legacy one if the rename failed (e.g. a cloud client
    /// holds it open), so sync keeps working and the rename is retried next time.
    internal static string MigrateLegacyDirectory(string baseFolder)
    {
        var dir = SyncDirectory(baseFolder);
        if (System.IO.Path.GetFileName(dir) != LegacyDirectoryName) return dir;
        var parent = System.IO.Path.GetDirectoryName(dir);
        // The user picked the legacy folder itself (SyncDirectory returned the base): use it as is.
        if (parent is null || dir == baseFolder.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar))
            return dir;
        var target = System.IO.Path.Combine(parent, DirectoryName);
        try
        {
            Directory.Move(dir, target);
            return target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return dir; }
    }

    /// True for an existing directory that is not a symbolic link / junction.
    internal static bool IsRealDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Exists && info.LinkTarget is null && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// `baseFolder` is the folder the user picked (it must exist). The sync sub-folder is created when missing.
    public static SyncFolder Open(string baseFolder, bool create = true)
    {
        if (string.IsNullOrWhiteSpace(baseFolder) || !Directory.Exists(baseFolder)) throw new SyncException(SyncException.Reason.FolderMissing, baseFolder);
        var dir = MigrateLegacyDirectory(baseFolder);
        var dirName = System.IO.Path.GetFileName(dir);
        var info = new DirectoryInfo(dir);
        // Never follow a link planted as the sync folder (it could redirect our writes outside the cloud folder).
        if (info.Exists && (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new SyncException(SyncException.Reason.Io, $"\"{dirName}\" is a symbolic link; ClipFox only uses a real folder.");
        if (!info.Exists)
        {
            if (File.Exists(dir)) throw new SyncException(SyncException.Reason.Io, $"A file named \"{dirName}\" is in the way.");
            if (!create) throw new SyncException(SyncException.Reason.FolderMissing, dir);
            try { ClipStore.CreatePrivateDirectory(dir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { throw new SyncException(SyncException.Reason.Io, $"Could not create the {dirName} folder: {e.Message}"); }
        }
        return new SyncFolder(dir);
    }

    private static readonly Regex DeviceFilePattern = new(
        "^device-([0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})\\.dmsync$", RegexOptions.CultureInvariant);

    public static string DeviceFileName(string deviceId) => "device-" + deviceId.ToUpperInvariant() + ".dmsync";

    public IReadOnlyList<SyncDeviceFile> DeviceFiles()
    {
        var list = new List<SyncDeviceFile>();
        try
        {
            foreach (var f in new DirectoryInfo(Path).EnumerateFiles())
            {
                var name = f.Name;
                if (name.StartsWith('.') || f.Attributes.HasFlag(FileAttributes.Hidden)) continue;
                var m = DeviceFilePattern.Match(name);
                if (!m.Success || f.LinkTarget is not null || f.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                list.Add(new SyncDeviceFile(name, m.Groups[1].Value.ToUpperInvariant(), f.FullName, f.Length, f.LastWriteTimeUtc));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return []; }
        list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return list;
    }

    /// Atomic write: temp file in the same folder (user-only), flushed to disk, then renamed over the destination.
    public void Write(byte[] data, string name)
    {
        if (name.Contains('/') || name.Contains('\\') || name.StartsWith('.') || !name.EndsWith("." + FileExtension, StringComparison.Ordinal))
            throw new SyncException(SyncException.Reason.Io, "Bad file name.");
        var dest = System.IO.Path.Combine(Path, name);
        var tmp = System.IO.Path.Combine(Path, ".tmp-" + Guid.NewGuid().ToString("D").ToUpperInvariant());
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
            ClipStore.RestrictToUser(tmp, false);
            File.Move(tmp, dest, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw new SyncException(SyncException.Reason.Io, "Could not write to the sync folder (" + e.GetType().Name + ").");
        }
    }

    /// Reads a file with a size cap; refuses links and non-regular files. The read itself is capped too, so a file
    /// that grows after the check can't make us read past the limit.
    public static byte[] ReadLimited(string filePath)
    {
        const long cap = (long)SyncLimits.MaxCiphertextBytes + SyncLimits.HeaderLength + SyncLimits.TagLength;
        FileInfo info;
        try { info = new FileInfo(filePath); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or UnauthorizedAccessException) { throw new SyncException(SyncException.Reason.Io, "Could not read the file."); }
        if (!info.Exists) throw new SyncException(SyncException.Reason.Io, "Could not read the file.");
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Attributes.HasFlag(FileAttributes.Directory))
            throw new SyncException(SyncException.Reason.Io, "Not a regular file.");
        if (info.Length > cap) throw new SyncException(SyncException.Reason.TooLarge);
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream((int)Math.Min(info.Length, cap));
            var buf = new byte[1 << 20];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                if (ms.Length + n > cap) throw new SyncException(SyncException.Reason.TooLarge);
                ms.Write(buf, 0, n);
            }
            return ms.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SyncException(SyncException.Reason.Io, "Could not read the file."); }
    }
}
