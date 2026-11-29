// Copy rules (ignore / sticky / never-auto-delete / strip / regex replace / move to group). Port of CopyRules.swift.
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ClipFox.Core;

public sealed class CopyRule
{
    public enum ActionKind { Ignore, MakeTopSticky, MakeLastSticky, ReplaceTopSticky, NeverAutoDelete, StripToPlainText, ReplaceRegex, MoveToGroup }

    [JsonPropertyName("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("appPattern")] public string AppPattern { get; set; } = "*";
    [JsonPropertyName("textRegex")] public string TextRegex { get; set; } = "";
    [JsonPropertyName("action")] public ActionKind Action { get; set; } = ActionKind.Ignore;
    [JsonPropertyName("replacement")] public string Replacement { get; set; } = "";
    [JsonPropertyName("groupName")] public string GroupName { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    public static string Encode(IReadOnlyList<CopyRule> rules) => JsonSerializer.Serialize(rules, Json);
    public static List<CopyRule>? Decode(string json)
    {
        try { return JsonSerializer.Deserialize<List<CopyRule>>(json, Json); } catch (JsonException) { return null; }
    }
}

public sealed class CopyRuleOutcome
{
    public bool Ignore, StripToPlain, MakeTopSticky, MakeLastSticky, ReplaceTopSticky, NeverAutoDelete;
    public string? Text;
    public string? GroupName;
}

public static class CopyRuleEngine
{
    public const int MaxRegexInput = 100_000;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public static CopyRuleOutcome Evaluate(IEnumerable<CopyRule> rules, string? text, string processName, string appName)
    {
        var outcome = new CopyRuleOutcome();
        var current = text;
        foreach (var rule in rules)
        {
            if (!rule.Enabled || !AppMatches(rule.AppPattern, processName, appName)) continue;
            Regex? regex = null;
            if (!string.IsNullOrEmpty(rule.TextRegex))
            {
                if (string.IsNullOrEmpty(current)) continue;
                try { regex = new Regex(rule.TextRegex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout); }
                catch (ArgumentException) { continue; }
                try { if (!regex.IsMatch(Head(current))) continue; }
                catch (RegexMatchTimeoutException) { continue; }
            }
            switch (rule.Action)
            {
                case CopyRule.ActionKind.Ignore:
                    outcome.Ignore = true;
                    outcome.Text = current;
                    return outcome;
                case CopyRule.ActionKind.MakeTopSticky: outcome.MakeTopSticky = true; break;
                case CopyRule.ActionKind.MakeLastSticky: outcome.MakeLastSticky = true; break;
                case CopyRule.ActionKind.ReplaceTopSticky: outcome.ReplaceTopSticky = true; break;
                case CopyRule.ActionKind.NeverAutoDelete: outcome.NeverAutoDelete = true; break;
                case CopyRule.ActionKind.StripToPlainText: outcome.StripToPlain = true; break;
                case CopyRule.ActionKind.MoveToGroup: if (!string.IsNullOrEmpty(rule.GroupName)) outcome.GroupName = rule.GroupName; break;
                case CopyRule.ActionKind.ReplaceRegex:
                    if (current is null || regex is null) break;
                    var n = Math.Min(current.Length, MaxRegexInput);
                    try { current = regex.Replace(current[..n], ConvertTemplate(rule.Replacement)) + current[n..]; }
                    catch (RegexMatchTimeoutException) { }
                    break;
            }
        }
        outcome.Text = current;
        return outcome;
    }

    private static string Head(string s) => s.Length > MaxRegexInput ? s[..MaxRegexInput] : s;

    /// NSRegularExpression templates use `$1` and `\$` like .NET; `\\` → `\`. .NET needs `$$` for a literal `$`.
    private static string ConvertTemplate(string t)
    {
        var sb = new System.Text.StringBuilder(t.Length);
        for (var i = 0; i < t.Length; i++)
        {
            if (t[i] == '\\' && i + 1 < t.Length) { var c = t[++i]; sb.Append(c == '$' ? "$$" : c.ToString()); continue; }
            sb.Append(t[i]);
        }
        return sb.ToString();
    }

    private static bool AppMatches(string pattern, string processName, string appName)
    {
        var p = (pattern ?? "").Trim();
        if (p.Length == 0 || p == "*") return true;
        foreach (var part in p.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pat = part.Trim();
            if (pat.Length == 0) continue;
            if (WildcardMatch(pat, processName) || WildcardMatch(pat, appName)) return true;
        }
        return false;
    }

    /// Case-insensitive glob match. Supports `;`-separated alternatives, `*` and `?`. Empty or "*" matches anything.
    public static bool WildcardMatch(string pattern, string s)
    {
        var p = (pattern ?? "").Trim();
        if (p.Length == 0 || p == "*") return true;
        var str = (s ?? "").ToLowerInvariant();
        foreach (var alt in p.Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (GlobMatch(alt.Trim().ToLowerInvariant(), str)) return true;
        return false;
    }

    private static bool GlobMatch(string p, string s)
    {
        int pi = 0, si = 0, star = -1, mark = 0;
        while (si < s.Length)
        {
            if (pi < p.Length && (p[pi] == '?' || p[pi] == s[si]) && p[pi] != '*') { pi++; si++; }
            else if (pi < p.Length && p[pi] == '*') { star = pi; mark = si; pi++; }
            else if (star >= 0) { pi = star + 1; mark++; si = mark; }
            else return false;
        }
        while (pi < p.Length && p[pi] == '*') pi++;
        return pi == p.Length;
    }
}
