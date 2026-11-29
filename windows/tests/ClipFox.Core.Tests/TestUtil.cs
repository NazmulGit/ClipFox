using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

internal static class TestUtil
{
    public static ClipFormat Text(string s) => new(ClipTypes.PlainText, Encoding.UTF8.GetBytes(s));

    public static long Add(ClipStore store, string s, long parent = -1, AddOptions? options = null)
    {
        var r = store.AddClip([Text(s)], s, "test", parent, options);
        Assert.NotEqual(AddResultKind.Rejected, r.Kind);
        return r.Id;
    }

    public static List<string> Texts(ClipStore store, ClipFilter? filter = null) => store.Clips(filter ?? new ClipFilter()).Select(c => c.Text).ToList();

    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "clipfox-tests-" + Guid.NewGuid().ToString("N"));
        return d;
    }

    /// Directory of the test project's Fixtures folder in the source tree (falls back to the copy next to the binary).
    public static string FixturesDir
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "Fixtures");
                if (File.Exists(Path.Combine(dir.FullName, "ClipFox.Core.Tests.csproj")) && Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            return Path.Combine(AppContext.BaseDirectory, "Fixtures");
        }
    }
}

/// Deterministic SplitMix64 (same generator as the Swift tests use for fuzzing).
internal sealed class SplitMix64(ulong seed)
{
    private ulong _state = seed;
    public ulong Next()
    {
        _state += 0x9E3779B97F4A7C15;
        var z = _state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }
}
