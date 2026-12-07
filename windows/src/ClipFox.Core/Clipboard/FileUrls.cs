// Stored file lists: ClipTypes.FileUrl = "\n"-joined file:// URLs (shared with the macOS app and sync).
namespace ClipFox.Core;

public static class FileUrls
{
    /// <summary>Windows path → file URL, or null when it can't be expressed as one.</summary>
    public static string? FromPath(string path)
    {
        try { return new Uri(path).AbsoluteUri; } catch { return null; }
    }

    /// <summary>File URL → Windows path, or null when it is not a file URL.</summary>
    public static string? ToPath(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsFile ? u.LocalPath : null;

    /// <summary>Paths → stored "\n"-joined URLs (paths that can't be converted are left out).</summary>
    public static string Join(IEnumerable<string> paths) =>
        string.Join("\n", paths.Select(FromPath).Where(u => u is not null));

    /// <summary>Stored "\n"-joined URLs → paths.</summary>
    public static List<string> Split(string joined)
    {
        var list = new List<string>();
        foreach (var line in joined.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (ToPath(line) is { } p) list.Add(p);
        return list;
    }
}
