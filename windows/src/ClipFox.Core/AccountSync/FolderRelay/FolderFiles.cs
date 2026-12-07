// File layer of the folder relay: on-disk names, the small binary container used for every non-item file, atomic writes and
// capped, link-refusing reads. Nothing here knows about the protocol; FolderRelayTransport builds on it.
//
// On-disk layout (inside the folder the user picked; see docs/kb/account-sync.md "Folder relay"):
//
//   ClipFox Account Sync/
//     account.cfa                                   random account id (first device creates it, create-exclusive)
//     roster/<seq:10>-<entryhash:64>.cfre            one immutable signed roster entry per file (create-exclusive)
//     devices/<DEVICE-ID>/                           written ONLY by that device
//       items/<seq:10>-<itemid:32>-<expiry:11>.cfit  CFIT v1 envelope, byte for byte (ciphertext)
//       wraps/<TO-DEVICE-ID>-<epoch:10>-<rand:32>.cfkw  signed HPKE key wrap addressed to another device
//       deletes/<itemid:32>.cfdl                     "please delete your item" request (owner honours it)
//       denies/<DEVICE-ID>.cfdn                      join request denied by this device
//       join.cfjr                                    this device's signed join request (deleted once approved)
//       recovery.cfrr                                this device's copy of the recovery record
//       head.cfhd                                    this device's last item sequence number
//     .tmp-<DEVICE-ID>-<guid>                        in-flight temp files (any directory; readers ignore them)
//
// Every name is a fixed pattern of public ids, sequence numbers or random hex: no device name, app name, clip text, content
// hash or email ever appears in a name or a readable header.
using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace ClipFox.Core.AccountSync.FolderRelay;

public static class FolderNames
{
    /// Sub-folder of the user-chosen folder. Never "ClipFox Sync" (that one belongs to the .dmsync folder sync).
    public const string DirectoryName = "ClipFox Account Sync";
    public const string AccountFile = "account.cfa";
    public const string RosterDir = "roster";
    public const string DevicesDir = "devices";
    public const string ItemsDir = "items", WrapsDir = "wraps", DeletesDir = "deletes", DeniesDir = "denies";
    public const string JoinFile = "join.cfjr", RecoveryFile = "recovery.cfrr", HeadFile = "head.cfhd";
    public const string TempPrefix = ".tmp-";

    private const string GuidUpper = "[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}";
    public static readonly Regex DeviceDir = new("^" + GuidUpper + "$", RegexOptions.CultureInvariant);
    public static readonly Regex RosterFile = new("^([0-9]{10})-([0-9a-f]{64})\\.cfre$", RegexOptions.CultureInvariant);
    public static readonly Regex ItemFile = new("^([0-9]{10})-([0-9a-f]{32})-([0-9]{11})\\.cfit$", RegexOptions.CultureInvariant);
    public static readonly Regex WrapFile = new("^(" + GuidUpper + ")-([0-9]{10})-([0-9a-f]{32})\\.cfkw$", RegexOptions.CultureInvariant);
    public static readonly Regex DeleteFile = new("^([0-9a-f]{32})\\.cfdl$", RegexOptions.CultureInvariant);
    public static readonly Regex DenyFile = new("^(" + GuidUpper + ")\\.cfdn$", RegexOptions.CultureInvariant);
    public static readonly Regex AccountId = new("^fr-[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    public static string Roster(long seq, string hash) => $"{seq:D10}-{hash}.cfre";
    public static string Item(long seq, Guid itemId, long expiresUnixSeconds) => $"{seq:D10}-{itemId:N}-{expiresUnixSeconds:D11}.cfit";
    public static string Wrap(string toDeviceId, uint epoch) => $"{toDeviceId}-{epoch:D10}-{Guid.NewGuid():N}.cfkw";
    public static string Delete(Guid itemId) => $"{itemId:N}.cfdl";
    public static string Deny(string deviceId) => deviceId + ".cfdn";
    public static string Temp(string deviceId) => TempPrefix + deviceId + "-" + Guid.NewGuid().ToString("N");

    public static bool IsDeviceId(string? s) => s is not null && DeviceDir.IsMatch(s);

    /// Every name a reader accepts, for the leak / layout scans in tests and for "is this file one of ours".
    public static bool IsKnownName(string relativeDir, string name) => relativeDir switch
    {
        "" => name == AccountFile,
        RosterDir => RosterFile.IsMatch(name),
        _ when relativeDir.EndsWith("/" + ItemsDir, StringComparison.Ordinal) => ItemFile.IsMatch(name),
        _ when relativeDir.EndsWith("/" + WrapsDir, StringComparison.Ordinal) => WrapFile.IsMatch(name),
        _ when relativeDir.EndsWith("/" + DeletesDir, StringComparison.Ordinal) => DeleteFile.IsMatch(name),
        _ when relativeDir.EndsWith("/" + DeniesDir, StringComparison.Ordinal) => DenyFile.IsMatch(name),
        _ when relativeDir.StartsWith(DevicesDir + "/", StringComparison.Ordinal) => name is JoinFile or RecoveryFile or HeadFile,
        _ => false,
    };
}

/// Tiny length-prefixed binary container: magic[4] || version[1] || partCount[1] || (u32 BE length || bytes)*.
/// Used for roster entries (CFRE), key wraps (CFKW), join requests (CFJR), recovery records (CFRR), the head (CFHD), delete
/// and deny markers (CFDL / CFDN) and the account file (CFAC). Items are stored as raw CFIT envelopes instead.
public static class FolderContainer
{
    public const byte Version = 1;
    public const int MaxParts = 1 + 1 + 2 * 512;

    public static byte[] Encode(string magic, params byte[][] parts)
    {
        if (magic.Length != 4 || parts.Length > MaxParts) throw new ArgumentException("bad container");
        var len = 6 + parts.Sum(p => 4L + p.Length);
        var output = new byte[len];
        for (var i = 0; i < 4; i++) output[i] = (byte)magic[i];
        output[4] = Version;
        output[5] = (byte)Math.Min(parts.Length, 255);   // >= 255 parts: the count byte saturates; the reader walks to the end
        var o = 6;
        foreach (var p in parts)
        {
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(o), (uint)p.Length);
            p.CopyTo(output, o + 4);
            o += 4 + p.Length;
        }
        return output;
    }

    /// Returns the parts, or null when the bytes are not a complete container of this kind (half-synced, truncated, garbage).
    public static List<byte[]>? Decode(ReadOnlySpan<byte> data, string magic, int maxPartBytes)
    {
        if (data.Length < 6) return null;
        for (var i = 0; i < 4; i++) if (data[i] != (byte)magic[i]) return null;
        if (data[4] != Version) return null;
        var parts = new List<byte[]>();
        var o = 6;
        while (o < data.Length)
        {
            if (parts.Count >= MaxParts || data.Length - o < 4) return null;
            var n = BinaryPrimitives.ReadUInt32BigEndian(data[o..]);
            if (n > (uint)maxPartBytes || n > (uint)(data.Length - o - 4)) return null;
            parts.Add(data.Slice(o + 4, (int)n).ToArray());
            o += 4 + (int)n;
        }
        var declared = data[5];
        if (declared < 255 && parts.Count != declared) return null;
        return parts;
    }
}

/// Atomic writes and safe reads inside the relay root. Never follows links, never leaves the root, never reads past a cap.
internal static class FolderIo
{
    public static bool IsLink(FileSystemInfo i)
    {
        try { return i.LinkTarget is not null || i.Attributes.HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    /// Lists the direct entries of `dir` (never recursive), at most `cap` of them; `capped` tells whether there were more.
    /// Returns nothing for a missing directory, a link, or an access error.
    public static List<FileSystemInfo> List(string dir, int cap, out bool capped)
    {
        capped = false;
        var list = new List<FileSystemInfo>();
        try
        {
            var di = new DirectoryInfo(dir);
            if (!di.Exists || IsLink(di)) return list;
            foreach (var e in di.EnumerateFileSystemInfos())
            {
                if (list.Count >= cap) { capped = true; break; }
                list.Add(e);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return list;
    }

    /// Regular, non-hidden, non-temp, non-empty file that is not a link.
    public static bool IsCandidateFile(FileSystemInfo e, out FileInfo file)
    {
        file = null!;
        if (e is not FileInfo f) return false;
        if (f.Name.StartsWith('.') || IsLink(f)) return false;
        try { if (f.Attributes.HasFlag(FileAttributes.Directory)) return false; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return false; }
        file = f;
        return true;
    }

    /// Reads at most `cap` bytes; returns null for links, non-regular files, files over the cap or read errors. The read itself
    /// is bounded, so a file that grows after the size check cannot make us read past the cap.
    public static byte[]? ReadCapped(FileInfo f, long cap)
    {
        try
        {
            f.Refresh();
            if (!f.Exists || IsLink(f) || f.Length > cap) return null;
            using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[(int)Math.Min(f.Length, cap)];
            var read = 0;
            while (read < buf.Length)
            {
                var n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (fs.ReadByte() >= 0) return null;   // grew past what we sized: treat as not ready
            return read == buf.Length ? buf : buf[..read];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// Creates `dir` (user-only) when missing; refuses a link in its place.
    public static void EnsureDir(string dir)
    {
        var di = new DirectoryInfo(dir);
        if (di.Exists)
        {
            if (IsLink(di)) throw new RelayException("FOLDER_IS_LINK");
            return;
        }
        if (File.Exists(dir)) throw new RelayException("FOLDER_BLOCKED_BY_FILE");
        try { ClipStore.CreatePrivateDirectory(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RelayException("FOLDER_WRITE_FAILED"); }
    }

    /// Temp file in the same directory (hidden name with the writer's device id), flushed to disk, then renamed. With
    /// `overwrite: false` the rename is create-exclusive: returns false when the destination already exists.
    public static bool AtomicWrite(string dir, string name, byte[] data, string writerDeviceId, bool overwrite, Action<string>? beforeRename = null)
    {
        EnsureDir(dir);
        var dest = Path.Combine(dir, name);
        var tmp = Path.Combine(dir, FolderNames.Temp(writerDeviceId));
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
            ClipStore.RestrictToUser(tmp, false);
            beforeRename?.Invoke(tmp);
            if (!overwrite && File.Exists(dest)) { TryDelete(tmp); return false; }
            File.Move(tmp, dest, overwrite);
            return true;
        }
        catch (IOException) when (!overwrite && File.Exists(dest)) { TryDelete(tmp); return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            throw new RelayException("FOLDER_WRITE_FAILED");
        }
    }

    public static bool TryDelete(string path)
    {
        try
        {
            var f = new FileInfo(path);
            if (!f.Exists) return false;
            if (IsLink(f)) return false;
            f.Delete();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// True when `path` (after normalisation) is strictly inside `root`.
    public static bool IsInside(string root, string path)
    {
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }
}
