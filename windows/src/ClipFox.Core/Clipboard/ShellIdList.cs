// "Shell IDList Array" (CFSTR_SHELLIDLIST): a CIDA structure (https://learn.microsoft.com/windows/win32/api/shlobj_core/ns-shlobj_core-cida).
// cidl, aoffset[cidl + 1]; aoffset[0] → the parent folder's absolute ITEMIDLIST, aoffset[1..] → child ITEMIDLISTs relative
// to it. An ITEMIDLIST is a run of SHITEMID { USHORT cb; BYTE abID[cb - 2]; } ended by cb = 0
// (https://learn.microsoft.com/windows/win32/api/shtypes/ns-shtypes-itemidlist). The bytes are opaque to ClipFox: the
// app turns each absolute list into a path with SHGetPathFromIDListEx; tests pass a fake resolver.
namespace ClipFox.Core;

public static class ShellIdList
{
    public const int MaxBytes = 4 * 1024 * 1024;
    public const int MaxItems = 1000;
    private const int MaxIdListBytes = 64 * 1024;
    private const int MaxIdsPerList = 256;

    public sealed record Result(List<string> Paths, int Total, int Unresolved);

    /// <summary>
    /// Parses the CIDA and resolves up to <see cref="MaxItems"/> children (parent + child). Only fully qualified paths
    /// count. Malformed input (bad counts, offsets or item lengths) gives an empty result; never throws.
    /// </summary>
    public static Result Resolve(byte[] cida, Func<byte[], string?> resolve)
    {
        var paths = new List<string>();
        if (cida is null || cida.Length < 8) return new(paths, 0, 0);
        uint cidl = BitConverter.ToUInt32(cida, 0);
        if (cidl == 0 || cidl > (uint)(cida.Length / 4)) return new(paths, 0, 0);
        long headerEnd = 4 + 4L * (cidl + 1);
        if (headerEnd > cida.Length) return new(paths, 0, 0);
        var parent = IdList(cida, BitConverter.ToUInt32(cida, 4), headerEnd);
        if (parent is null) return new(paths, 0, 0);
        int total = (int)cidl, unresolved = 0;
        int count = Math.Min(total, MaxItems);
        for (int i = 1; i <= count; i++)
        {
            var child = IdList(cida, BitConverter.ToUInt32(cida, 4 + 4 * i), headerEnd);
            if (child is null) { unresolved++; continue; }
            var abs = new byte[parent.Length + child.Length + 2];
            parent.CopyTo(abs, 0);
            child.CopyTo(abs, parent.Length);
            string? p = null;
            try { p = resolve(abs); } catch { p = null; }
            if (!string.IsNullOrEmpty(p) && IsFullyQualified(p)) paths.Add(p);
            else unresolved++;
        }
        unresolved += total - count;
        return new(paths, total, unresolved);
    }

    /// <summary>The SHITEMIDs of the ITEMIDLIST at <paramref name="offset"/> (terminator excluded), or null when malformed.</summary>
    private static byte[]? IdList(byte[] d, uint offset, long headerEnd)
    {
        if (offset < headerEnd || offset >= d.Length) return null;
        int start = (int)offset, pos = start, ids = 0;
        while (true)
        {
            if (pos + 2 > d.Length) return null;
            int cb = BitConverter.ToUInt16(d, pos);
            if (cb == 0) break;
            if (cb < 2 || pos + cb > d.Length || ++ids > MaxIdsPerList || pos + cb - start > MaxIdListBytes) return null;
            pos += cb;
        }
        return d[start..pos];
    }

    private static bool IsFullyQualified(string p) =>
        (p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] is '\\' or '/') || p.StartsWith(@"\\", StringComparison.Ordinal);
}
