// Virtual files: FILEGROUPDESCRIPTORW + FileContents (https://learn.microsoft.com/windows/win32/shell/clipboard#cfstr_filedescriptor,
// https://learn.microsoft.com/windows/win32/api/shlobj_core/ns-shlobj_core-filedescriptorw). Copies of mail attachments or of
// items inside a zip folder carry no CF_HDROP: the files exist only as streams in the source app. With the opt-in setting,
// ClipFox copies them into its own capped cache folder and records them as ordinary files.
using System.Text;

namespace ClipFox.Core;

/// <summary>One FILEDESCRIPTORW entry (name as offered by the source app, unsanitised).</summary>
public sealed record VirtualFileEntry(int Index, string Name, bool IsDirectory, long? Size);

public static class FileGroupDescriptor
{
    public const int MaxDescriptorBytes = 4 * 1024 * 1024;
    public const int MaxEntries = 4096;
    private const int EntryBytes = 592, NameOffset = 72, NameChars = 260;
    private const uint FD_ATTRIBUTES = 0x4, FD_FILESIZE = 0x40, FILE_ATTRIBUTE_DIRECTORY = 0x10;

    /// <summary>Parses FILEGROUPDESCRIPTORW. A count that does not fit the buffer rejects the whole descriptor.</summary>
    public static List<VirtualFileEntry> Parse(byte[] data, Action<string>? note = null)
    {
        var list = new List<VirtualFileEntry>();
        if (data is null || data.Length < 4) return list;
        uint count = BitConverter.ToUInt32(data, 0);
        if (count == 0) return list;
        if (count > MaxEntries || 4 + (long)count * EntryBytes > data.Length)
        {
            note?.Invoke($"FileGroupDescriptorW: {count} entries do not fit in {data.Length} bytes; ignored");
            return list;
        }
        for (int i = 0; i < count; i++)
        {
            int o = 4 + EntryBytes * i;
            uint flags = BitConverter.ToUInt32(data, o);
            uint attrs = BitConverter.ToUInt32(data, o + 36);
            bool dir = (flags & FD_ATTRIBUTES) != 0 && (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
            long? size = (flags & FD_FILESIZE) != 0 ? ((long)BitConverter.ToUInt32(data, o + 64) << 32) | BitConverter.ToUInt32(data, o + 68) : null;
            var name = Encoding.Unicode.GetString(data, o + NameOffset, NameChars * 2);
            int nul = name.IndexOf('\0');
            list.Add(new VirtualFileEntry(i, nul >= 0 ? name[..nul] : name, dir, size));
        }
        return list;
    }
}

/// <summary>Reads FileContents for one descriptor index (the app: OLE IDataObject.GetData with lindex; tests: a fake).</summary>
public interface IVirtualFileContents
{
    /// <summary>At most <paramref name="cap"/> bytes of item <paramref name="index"/>; null with <paramref name="oversize"/> when larger.</summary>
    byte[]? Read(int index, long cap, out bool oversize);
}

public sealed class VirtualFileLimits
{
    public int MaxFiles = 64;
    public long PerFileBytes = 64L * 1024 * 1024;
    public long PerClipBytes = 256L * 1024 * 1024;
    public long CacheBytes = 1024L * 1024 * 1024;
}

/// <summary>Turns a descriptor name (relative path from another app) into safe path segments.</summary>
public static class VirtualFileNames
{
    public const int MaxSegmentChars = 120, MaxDepth = 8;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// Relative path segments: "." / ".." / empty segments dropped (no traversal), drive colons and characters Windows
    /// forbids removed, trailing dots / spaces trimmed, device names prefixed with "_", segments shortened to
    /// <see cref="MaxSegmentChars"/> (extension kept), at most <see cref="MaxDepth"/> levels. Null when nothing is left.
    /// </summary>
    public static List<string>? Sanitize(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var list = new List<string>();
        foreach (var part in raw.Split('\\', '/'))
        {
            var sb = new StringBuilder(part.Length);
            foreach (var c in part)
                if (c >= 0x20 && c is not ('<' or '>' or ':' or '"' or '|' or '?' or '*')) sb.Append(c);
            var s = sb.ToString().Trim().TrimEnd('.', ' ');
            if (s.Length == 0) continue;
            int dot = s.IndexOf('.');
            var stem = (dot >= 0 ? s[..dot] : s).TrimEnd();
            if (Reserved.Contains(stem)) s = "_" + s;
            if (s.Length > MaxSegmentChars)
            {
                var ext = Path.GetExtension(s);
                if (ext.Length > 16) ext = "";
                int cut = MaxSegmentChars - ext.Length;
                if (char.IsHighSurrogate(s[cut - 1])) cut--;
                s = s[..cut].TrimEnd('.', ' ') + ext;
            }
            list.Add(s);
        }
        if (list.Count == 0) return null;
        if (list.Count > MaxDepth) list = [.. list.Take(MaxDepth - 1), list[^1]];
        return list;
    }
}

/// <summary>
/// ClipFox-owned cache of materialised virtual files (%LOCALAPPDATA%\ClipFox\VirtualFiles in the app): one folder per
/// clip, named by a random id that the clip carries in its type name (ClipTypes.VirtualFileCachePrefix + id). Bounded by
/// <see cref="VirtualFileLimits"/>; folders of deleted / expired clips are removed by <see cref="Sweep(ClipStore, DateTimeOffset, int)"/>.
/// </summary>
public sealed class VirtualFileCache(string root)
{
    /// <summary>Full, canonical path (so the recorded files equal what a CF_HDROP / file-URL round trip gives back).</summary>
    public string Root { get; } = Path.GetFullPath(root);
    /// <summary>A folder younger than this is never swept (its capture may still be on the way to the store).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
    private const int MaxEnumerated = 200_000;

    /// <summary>
    /// Copies <see cref="ClipboardSnapshot.VirtualFiles"/> into a new cache folder through <paramref name="reader"/> (every
    /// read capped), then sets <see cref="ClipboardSnapshot.Files"/> to the top-level items and
    /// <see cref="ClipboardSnapshot.VirtualFileFolder"/>. False (and no folder left behind) when nothing was copied.
    /// </summary>
    public bool Materialize(ClipboardSnapshot snap, IVirtualFileContents reader, VirtualFileLimits limits, Action<string>? note = null)
    {
        if (snap.VirtualFiles is not { Count: > 0 } entries) return false;
        long room = limits.CacheBytes - CurrentBytes();
        if (room <= 0) { note?.Invoke("virtual files: the cache is full; not copied (delete clips or raise the limit)"); return false; }
        var id = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(Root, id);
        Directory.CreateDirectory(folder);
        var folderFull = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tops = new List<string>();
        void Top(string first)
        {
            var p = Path.Combine(folder, first);
            if (!tops.Contains(p, StringComparer.OrdinalIgnoreCase)) tops.Add(p);
        }
        long clipBytes = 0;
        int attempts = 0;
        try
        {
            foreach (var e in entries)
            {
                var segs = VirtualFileNames.Sanitize(e.Name) ?? [$"file-{e.Index + 1}"];
                if (e.IsDirectory)
                {
                    var dirFull = Path.GetFullPath(Path.Combine(folder, Path.Combine([.. segs])));
                    if (!dirFull.StartsWith(folderFull, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(dirFull);
                    used.Add(string.Join('\\', segs));
                    Top(segs[0]);
                    continue;
                }
                if (attempts >= limits.MaxFiles) { note?.Invoke($"virtual files: more than {limits.MaxFiles} files; the rest are not copied"); break; }
                attempts++;
                long cap = Math.Min(limits.PerFileBytes, Math.Min(limits.PerClipBytes - clipBytes, room - clipBytes));
                if (cap <= 0) { note?.Invoke("virtual files: size limit reached; the rest are not copied"); break; }
                if (e.Size is { } declared && declared > cap) { note?.Invoke($"virtual file {e.Index + 1}: {declared} bytes, over the limit; not copied"); continue; }
                segs = Dedupe(segs, used);
                var full = Path.GetFullPath(Path.Combine(folder, Path.Combine([.. segs])));
                if (!full.StartsWith(folderFull, StringComparison.OrdinalIgnoreCase)) { note?.Invoke($"virtual file {e.Index + 1}: unsafe name; not copied"); continue; }
                byte[]? data;
                bool oversize;
                try { data = reader.Read(e.Index, cap, out oversize); }
                catch (Exception ex) { note?.Invoke($"virtual file {e.Index + 1}: read failed ({ex.GetType().Name})"); continue; }
                if (oversize) { note?.Invoke($"virtual file {e.Index + 1}: over the limit; not copied"); continue; }
                if (data is null) { note?.Invoke($"virtual file {e.Index + 1}: no data"); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                using (var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None)) fs.Write(data);
                used.Add(string.Join('\\', segs));
                clipBytes += data.Length;
                Top(segs[0]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            note?.Invoke($"virtual files: cache write failed ({ex.GetType().Name})");
        }
        if (tops.Count == 0)
        {
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return false;
        }
        snap.Files = tops;
        snap.VirtualFileFolder = id;
        note?.Invoke($"virtual files: {tops.Count} item(s), {clipBytes} bytes copied to the cache");
        return true;
    }

    /// <summary>"name.ext" → "name (2).ext" … while the relative path is taken (case-insensitive).</summary>
    private static List<string> Dedupe(List<string> segs, HashSet<string> used)
    {
        if (!used.Contains(string.Join('\\', segs))) return segs;
        var last = segs[^1];
        var ext = Path.GetExtension(last);
        var stem = last[..^ext.Length];
        for (int n = 2; n < 10_000; n++)
        {
            var candidate = new List<string>(segs) { [^1] = $"{stem} ({n}){ext}" };
            if (!used.Contains(string.Join('\\', candidate))) return candidate;
        }
        return [.. segs.Take(segs.Count - 1), Guid.NewGuid().ToString("N") + ext];
    }

    /// <summary>Bytes currently in the cache (bounded enumeration; 0 when it does not exist).</summary>
    public long CurrentBytes()
    {
        if (!Directory.Exists(Root)) return 0;
        long total = 0;
        try
        {
            foreach (var f in new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Take(MaxEnumerated))
                total += f.Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return total;
    }

    /// <summary>
    /// Deletes up to <paramref name="maxDeletes"/> cache folders that no clip references and that are older than
    /// <see cref="Grace"/>. Loose files and anything outside <see cref="Root"/> are never touched.
    /// </summary>
    public int Sweep(IReadOnlyCollection<string> referencedFolders, DateTimeOffset now, int maxDeletes = 256)
    {
        if (!Directory.Exists(Root)) return 0;
        var referenced = referencedFolders as ISet<string> ?? new HashSet<string>(referencedFolders, StringComparer.OrdinalIgnoreCase);
        int deleted = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(Root).Take(4096).ToList())
            {
                if (deleted >= maxDeletes) break;
                if (referenced.Contains(Path.GetFileName(dir))) continue;
                if (now.UtcDateTime - Directory.GetCreationTimeUtc(dir) < Grace) continue;
                try { Directory.Delete(dir, true); deleted++; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return deleted;
    }

    /// <summary><see cref="Sweep(IReadOnlyCollection{string}, DateTimeOffset, int)"/> with the folders the store's clips reference
    /// (including locked clips: type names are stored in plaintext).</summary>
    public int Sweep(ClipStore store, DateTimeOffset now, int maxDeletes = 256)
    {
        var refs = store.TypesWithPrefix(ClipTypes.VirtualFileCachePrefix)
            .Select(t => t[ClipTypes.VirtualFileCachePrefix.Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Sweep(refs, now, maxDeletes);
    }
}
