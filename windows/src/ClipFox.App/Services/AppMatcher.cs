using System.Collections.Concurrent;
using System.IO;
using ClipFox.App.Interop;

namespace ClipFox.App.Services;

/// <summary>
/// ";"-separated wildcard lists ("*" and "?") matched against a process name ("chrome.exe", also without ".exe")
/// or the full exe path. Case-insensitive, no regex (so a pattern can't be expensive).
/// </summary>
internal static class AppMatcher
{
    public static bool Matches(string patterns, string? exeNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(patterns) || string.IsNullOrEmpty(exeNameOrPath)) return false;
        var name = Path.GetFileName(exeNameOrPath);
        var bare = Path.GetFileNameWithoutExtension(name);
        foreach (var raw in patterns.Split(';'))
        {
            var p = raw.Trim();
            if (p.Length == 0) continue;
            if (Wildcard(p, name) || Wildcard(p, bare) || Wildcard(p, exeNameOrPath)) return true;
        }
        return false;
    }

    /// <summary>Iterative glob match (O(n·m) worst case, no recursion).</summary>
    public static bool Wildcard(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t]))) { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

/// <summary>Source-app lookup: window → process exe. Remembers exe paths by name so icons can be found later.</summary>
internal static class SourceApps
{
    private static readonly ConcurrentDictionary<string, string> PathsByName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Exe file name ("chrome.exe") of the process owning <paramref name="hwnd"/>, or "".</summary>
    public static string FromWindow(IntPtr hwnd)
    {
        var path = Native.ProcessPathFromWindow(hwnd);
        if (string.IsNullOrEmpty(path)) return "";
        var name = Path.GetFileName(path);
        PathsByName[name] = path;
        return name;
    }

    /// <summary>Full path for a stored source-app name, if seen this session or still running.</summary>
    public static string? PathFor(string sourceApp)
    {
        if (string.IsNullOrEmpty(sourceApp)) return null;
        if (Path.IsPathRooted(sourceApp) && File.Exists(sourceApp)) return sourceApp;
        if (PathsByName.TryGetValue(sourceApp, out var p)) return p;
        if (!sourceApp.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null; // Mac bundle ids etc.
        try
        {
            foreach (var proc in System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(sourceApp)))
            {
                using (proc)
                {
                    var path = Native.ProcessPath((uint)proc.Id);
                    if (path is not null) { PathsByName[sourceApp] = path; return path; }
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>Display name: "chrome.exe" → "chrome"; Mac bundle ids unchanged.</summary>
    public static string DisplayName(string sourceApp) =>
        sourceApp.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? sourceApp[..^4] : sourceApp;
}
