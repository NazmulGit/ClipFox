namespace ClipFox.Core.Tests;

/// Finds the repository root (the folder holding windows/ClipFox.slnx) by walking up from the test assembly, so a test
/// can read tracked source files as TEXT. Read-only: nothing is opened for writing, nothing outside the repo is read.
/// xUnit 2.9 has no runtime skip: when the root can't be found (a test binary copied out of its checkout), the tests
/// that need it report that in their output and return without asserting ("soft skip").
internal static class RepoSource
{
    public static readonly string? Root = Find();

    private static string? Find()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
            {
                if (File.Exists(Path.Combine(d.FullName, "windows", "ClipFox.slnx")) && Directory.Exists(Path.Combine(d.FullName, "docs", "kb")))
                    return d.FullName;
            }
        }
        return null;
    }

    public const string NotFound = "SOFT SKIP: repository root (windows/ClipFox.slnx) not found above the test assembly; source-text pin not checked.";

    /// Text of a tracked file given by its repo-relative path with forward slashes.
    public static string Read(string relative) => File.ReadAllText(Path.Combine(Root!, relative.Replace('/', Path.DirectorySeparatorChar)));
}
