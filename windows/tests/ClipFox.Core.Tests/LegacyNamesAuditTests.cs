using System.Text.RegularExpressions;
using Xunit.Abstractions;

namespace ClipFox.Core.Tests;

/// CF-D02B goal 4 (policy B7): repeatable source-TEXT audits over the tracked tree. These are text pins, not executions:
///  - the 12 Swift LegacyNames literals are present exactly (the Swift code itself runs only on the macOS CI job);
///  - every string literal containing "ditto" in product sources is listed in docs/kb/legacy-compat.md, and "ditto"
///    occurs outside string literals only in comments;
///  - distinctive upstream code names (search terms only) occur nowhere;
///  - every source file that refers to the upstream product's behaviour or files is registered in docs/kb/b7-provenance.md;
///  - every covering test named in legacy-compat.md exists.
/// What a text audit cannot prove (renamed / translated code, assets) is stated in docs/kb/b7-provenance.md.
public class LegacyNamesAuditTests(ITestOutputHelper output)
{
    private bool HaveRepo()
    {
        if (RepoSource.Root is not null) return true;
        output.WriteLine(RepoSource.NotFound);
        return false;
    }

    private static readonly string[] TextExtensions =
        [".cs", ".swift", ".md", ".json", ".xml", ".xaml", ".csproj", ".slnx", ".props", ".ps1", ".sh", ".yml", ".yaml", ".txt", ".plist", ".iss", ".toml", ".kt", ".kts"];

    private const string ThisFile = "windows/tests/ClipFox.Core.Tests/LegacyNamesAuditTests.cs";

    /// Repo-relative paths (forward slashes) of the text files below the given roots; build output skipped.
    private static IEnumerable<string> Files(params string[] roots)
    {
        foreach (var root in roots)
        {
            var full = Path.Combine(RepoSource.Root!, root.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full)) { yield return root; continue; }
            if (!Directory.Exists(full)) continue;
            foreach (var f in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(RepoSource.Root!, f).Replace('\\', '/');
                if (Regex.IsMatch(rel, @"(^|/)(bin|obj|\.build|build|\.gradle|node_modules)/")) continue;
                if (!TextExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)) continue;
                yield return rel;
            }
        }
    }

    // ---- Swift LegacyNames: text pin of the 12 former identifiers

    public static TheoryData<string, string> SwiftLiterals => new()
    {
        { "preferencesDomain", "io.github.dittomac.DittoMac" },
        { "supportFolderName", "DittoMac" },
        { "databaseFileName", "Ditto.db" },
        { "keychainService", "io.github.dittomac" },
        { "vaultKeychainService", "io.github.dittomac.vault" },
        { "syncFolderName", "DittoMac Sync" },
        { "vaultWrapLabel", "DittoMac vault wrap v1" },
        { "vaultVerifierLabel", "DittoMac vault verifier v1" },
        { "stickyNoteSourceApp", "io.github.dittomac.note" },
        { "themeFormatID", "dittomac-theme" },
        { "darkerThemeName", "DarkerDitto" },
        { "migrationFlagKey", "migratedFromDittoMac" },
    };

    [Theory]
    [MemberData(nameof(SwiftLiterals))]
    public void SwiftLegacyName_IsPresentExactly_TextPinNotAMacOsRun(string name, string literal)
    {
        if (!HaveRepo()) return;
        var swift = RepoSource.Read("Sources/ClipFoxCore/LegacyNames.swift");
        var m = Regex.Matches(swift, @"static\s+let\s+" + Regex.Escape(name) + @"\s*=\s*""([^""]*)""");
        Assert.Single(m);
        Assert.Equal(literal, m[0].Groups[1].Value);
        Assert.Contains(literal, RepoSource.Read("docs/kb/legacy-compat.md"), StringComparison.Ordinal);   // listed in the policy
    }

    [Fact]
    public void SwiftLegacyNames_HasExactlyTheTwelveLiterals()
    {
        if (!HaveRepo()) return;
        var swift = RepoSource.Read("Sources/ClipFoxCore/LegacyNames.swift");
        Assert.Equal(12, Regex.Matches(swift, @"static\s+let\s+\w+\s*=\s*""").Count);
    }

    // ---- every "ditto" string literal in product sources is listed in legacy-compat.md

    private static readonly Regex StringLiteral = new(@"@?""(?:[^""\\\r\n]|\\.)*""", RegexOptions.Compiled);

    [Fact]
    public void DittoLiterals_InProductSources_AreAllListedInLegacyCompat()
    {
        if (!HaveRepo()) return;
        var policy = RepoSource.Read("docs/kb/legacy-compat.md");
        var unlisted = new List<string>();
        var identifiers = new List<string>();
        int literals = 0, comments = 0;
        foreach (var rel in Files("windows/src", "Sources").Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".swift", StringComparison.Ordinal)))
        {
            var lines = RepoSource.Read(rel).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.IndexOf("ditto", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var code = line;
                var comment = code.IndexOf("//", StringComparison.Ordinal);
                foreach (Match lit in StringLiteral.Matches(line))
                {
                    if (comment >= 0 && lit.Index > comment) continue;   // a quote inside a comment
                    var value = lit.Value.TrimStart('@').Trim('"');
                    if (value.Contains("ditto", StringComparison.OrdinalIgnoreCase))
                    {
                        literals++;
                        if (!policy.Contains(value, StringComparison.Ordinal)) unlisted.Add($"{rel}:{i + 1}: {value}");
                    }
                    code = code.Replace(lit.Value, "\"\"", StringComparison.Ordinal);
                }
                comment = code.IndexOf("//", StringComparison.Ordinal);
                var codePart = comment >= 0 ? code[..comment] : code;
                if (codePart.Contains("ditto", StringComparison.OrdinalIgnoreCase)) identifiers.Add($"{rel}:{i + 1}");
                else if (comment >= 0) comments++;
            }
        }
        output.WriteLine($"ditto string literals in product sources: {literals}; comment-only lines: {comments}");
        Assert.True(literals >= 22, $"expected at least the 22 known literals, found {literals}");   // the audit really ran
        Assert.True(unlisted.Count == 0, "not listed in docs/kb/legacy-compat.md: " + string.Join("; ", unlisted));
        Assert.True(identifiers.Count == 0, "\"ditto\" in code outside string literals: " + string.Join("; ", identifiers));
    }

    // ---- distinctive upstream code names: search terms only, never present

    /// Class / function names of the other product's code base. Used ONLY as search terms; nothing is looked up.
    private static readonly string[] UpstreamCodeNames =
    [
        "GetFormatID", "GetFormatName", "CreateDB", "ValidDB", "CClip", "CClipFormat", "CopyThread", "DittoAddin",
        "CProcessCopy", "CGetSetOptions", "CP_Main", "CopyProperties", "ProcessPaste", "QPasteWnd", "CQPasteWnd",
        "OleClipSource", "CDittoPopupWindow",
    ];

    [Fact]
    public void DistinctiveUpstreamCodeNames_OccurNowhere()
    {
        if (!HaveRepo()) return;
        var hits = new List<string>();
        int scanned = 0;
        foreach (var rel in Files("windows", "Sources", "Tests", "scripts", "docs", "android", "ios", "Package.swift", "README.md", "CHANGELOG.md").Where(f => f != ThisFile))
        {
            scanned++;
            var text = RepoSource.Read(rel);
            foreach (var term in UpstreamCodeNames)
                if (Regex.IsMatch(text, @"\b" + Regex.Escape(term) + @"\b")) hits.Add($"{rel}: {term}");
        }
        output.WriteLine($"files scanned: {scanned}");
        Assert.True(scanned > 200, $"only {scanned} files scanned");
        Assert.True(hits.Count == 0, string.Join("; ", hits));
    }

    // ---- references to the upstream product's behaviour / files are registered in b7-provenance.md

    [Fact]
    public void UpstreamReferences_InSources_AreRegisteredInTheProvenanceStatement()
    {
        if (!HaveRepo()) return;
        var register = RepoSource.Read("docs/kb/b7-provenance.md");
        var unregistered = new List<string>();
        int found = 0;
        foreach (var rel in Files("windows/src", "windows/tests", "Sources", "Tests").Where(f => f != ThisFile))
        {
            var lines = RepoSource.Read(rel).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (!Regex.IsMatch(lines[i], @"\bupstream\b|\b\w+\.cpp\b", RegexOptions.IgnoreCase)) continue;
                found++;
                if (!register.Contains($"`{rel}:{i + 1}`", StringComparison.Ordinal)) unregistered.Add($"{rel}:{i + 1}");
            }
        }
        output.WriteLine($"upstream references found: {found}");
        Assert.True(unregistered.Count == 0, "not registered in docs/kb/b7-provenance.md: " + string.Join("; ", unregistered));
    }

    // ---- covering tests named in legacy-compat.md exist

    [Fact]
    public void CoveringTests_NamedInLegacyCompat_Exist()
    {
        if (!HaveRepo()) return;
        var policy = RepoSource.Read("docs/kb/legacy-compat.md");
        var cs = string.Join("\n", Files("windows/tests").Where(f => f.EndsWith(".cs", StringComparison.Ordinal)).Select(RepoSource.Read));
        var swift = string.Join("\n", Files("Tests").Where(f => f.EndsWith(".swift", StringComparison.Ordinal)).Select(RepoSource.Read));
        var missing = new List<string>();
        int checkedCount = 0;
        foreach (Match m in Regex.Matches(policy, @"`(\w+Tests)\.(\w+)"))
        {
            var (cls, member) = (m.Groups[1].Value, m.Groups[2].Value);
            if (member == "cs") continue;   // a file name (e.g. HistoryImportHardeningTests.cs), not a test
            checkedCount++;
            bool inCs = Regex.IsMatch(cs, @"class\s+" + cls + @"\b") && Regex.IsMatch(cs, @"\b" + member + @"\s*\(");
            bool inSwift = Regex.IsMatch(swift, @"(class|struct)\s+" + cls + @"\b") && Regex.IsMatch(swift, @"func\s+" + member + @"\s*\(");
            if (!inCs && !inSwift) missing.Add(cls + "." + member);
        }
        output.WriteLine($"covering tests checked: {checkedCount}");
        Assert.True(checkedCount >= 10, $"only {checkedCount} test references found");
        Assert.True(missing.Count == 0, "named in legacy-compat.md but not found: " + string.Join("; ", missing));
    }
}
