// CF_HDROP payload: a DROPFILES header followed by a double-NUL-terminated list of paths.
// https://learn.microsoft.com/windows/win32/api/shlobj_core/ns-shlobj_core-dropfiles
// https://learn.microsoft.com/windows/win32/shell/clipboard#cf_hdrop
using System.Text;

namespace ClipFox.Core;

public static class DropFiles
{
    /// <summary>Safety bound on entries (the byte cap of the read already bounds the list; this only guards memory).</summary>
    public const int MaxEntries = 1_000_000;

    /// <summary>
    /// Parses a DROPFILES block (offset + wide/ANSI double-null-terminated list). Defensive against bad offsets.
    /// An fWide = 0 list is in the system ANSI code page: pass it as <paramref name="ansi"/> (the app passes GetACP's
    /// encoding); without it Windows-1252 is assumed. Every listed path is returned (no silent truncation below
    /// <see cref="MaxEntries"/>), so a paste gives back exactly the files that were copied.
    /// </summary>
    public static List<string>? Parse(byte[] b, Encoding? ansi = null)
    {
        if (b.Length < 20) return null;
        uint offset = BitConverter.ToUInt32(b, 0);
        bool wide = BitConverter.ToInt32(b, 16) != 0;
        if (offset < 20 || offset >= b.Length) return null;
        string all;
        try
        {
            all = wide
                ? Encoding.Unicode.GetString(b, (int)offset, (b.Length - (int)offset) & ~1)
                : (ansi ?? HtmlToMarkdown.Windows1252).GetString(b, (int)offset, b.Length - (int)offset);
        }
        catch (DecoderFallbackException) { return null; }
        var list = new List<string>();
        int start = 0;
        while (start < all.Length && list.Count < MaxEntries)
        {
            int end = all.IndexOf('\0', start);
            if (end < 0) end = all.Length;                 // unterminated last entry: keep it
            if (end == start) break;                       // empty entry = end of the list
            list.Add(all[start..end]);
            start = end + 1;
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
