// CF_HDROP payload: a DROPFILES header followed by a double-NUL-terminated list of paths.
// https://learn.microsoft.com/windows/win32/api/shlobj_core/ns-shlobj_core-dropfiles
// https://learn.microsoft.com/windows/win32/shell/clipboard#cf_hdrop
using System.Text;

namespace ClipFox.Core;

public static class DropFiles
{
    /// <summary>Parses a DROPFILES block (offset + wide/ANSI double-null-terminated list). Defensive against bad offsets.</summary>
    public static List<string>? Parse(byte[] b)
    {
        if (b.Length < 20) return null;
        uint offset = BitConverter.ToUInt32(b, 0);
        bool wide = BitConverter.ToInt32(b, 16) != 0;
        if (offset < 20 || offset >= b.Length) return null;
        string all = wide
            ? Encoding.Unicode.GetString(b, (int)offset, (b.Length - (int)offset) & ~1)
            : Encoding.Default.GetString(b, (int)offset, b.Length - (int)offset);
        var list = new List<string>();
        foreach (var part in all.Split('\0'))
        {
            if (part.Length == 0) break;
            list.Add(part);
            if (list.Count >= 10_000) break;
        }
        return list.Count > 0 ? list : null;
    }

    /// <summary>DROPFILES header (20 bytes, fWide = 1) + UTF-16 paths, each NUL-terminated, list double-NUL-terminated.</summary>
    public static byte[] Build(IReadOnlyList<string> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files) sb.Append(f).Append('\0');
        sb.Append('\0');
        var names = Encoding.Unicode.GetBytes(sb.ToString());
        var b = new byte[20 + names.Length];
        BitConverter.GetBytes(20u).CopyTo(b, 0);   // pFiles
        BitConverter.GetBytes(1).CopyTo(b, 16);    // fWide
        Buffer.BlockCopy(names, 0, b, 20, names.Length);
        return b;
    }
}
