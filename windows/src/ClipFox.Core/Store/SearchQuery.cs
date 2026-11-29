using System.Text;

namespace ClipFox.Core;

/// Parses the Quick Paste search box into a SQL WHERE fragment with `?` placeholders. Port of SearchQuery.swift.
///
/// Wildcard mode (upstream semantics):
/// - whitespace-separated terms are ANDed; `OR` / `AND` (upper case) change the connector before the next term;
/// - `NOT term` or `!term` negates a term; `"double quoted phrases"` are one term (`!"…"` works too);
/// - `*` is a wildcard (→ `%`); user `%`, `_` and `\` are escaped so they match literally;
/// - every term matches as a substring in any enabled scope (description, full text, quick-paste text).
/// Contains mode: the whole string is one literal substring. Regex mode: `col REGEXP ?` (function registered by ClipStore).
/// Prefixes: `/q ` or `\q ` → quick-paste text only; `/f ` or `\f ` → full text only.
///
/// Column names are fixed constants; user text only ever travels in the returned binds.
public sealed class SearchQuery
{
    public enum Mode { Wildcard, Contains, Regex }

    public string Raw;
    public Mode QueryMode;
    public bool SearchDescription = true, SearchFullText, SearchQuickPaste, CaseInsensitive = true;

    public SearchQuery(string raw, Mode mode = Mode.Wildcard)
    {
        Raw = raw ?? "";
        QueryMode = mode;
    }

    internal const string DescriptionColumn = "Main.mText";
    internal const string QuickPasteColumn = "Main.QuickPasteText";
    internal const string FullTextColumn = "COALESCE(CAST(ft.ooData AS TEXT), '')";

    internal enum Scope { Description, FullText, QuickPaste }

    internal (string Body, List<Scope> Scopes) Resolved
    {
        get
        {
            var body = Raw.TrimStart();
            var lower = body.ToLowerInvariant();
            foreach (var (prefix, scope) in new[] { ("/q ", Scope.QuickPaste), ("\\q ", Scope.QuickPaste), ("/f ", Scope.FullText), ("\\f ", Scope.FullText) })
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal)) return (body[prefix.Length..], [scope]);
            }
            var scopes = new List<Scope>();
            if (SearchDescription) scopes.Add(Scope.Description);
            if (SearchFullText) scopes.Add(Scope.FullText);
            if (SearchQuickPaste) scopes.Add(Scope.QuickPaste);
            if (scopes.Count == 0) scopes.Add(Scope.Description);
            return (body, scopes);
        }
    }

    /// True when the query matches everything (blank input).
    public bool IsEmpty => string.IsNullOrWhiteSpace(Resolved.Body);

    /// True when the query needs the full-text join.
    internal bool UsesFullText => !IsEmpty && Resolved.Scopes.Contains(Scope.FullText);

    internal enum Connector { And, Or }

    internal readonly record struct Term(string Text, bool Negated, Connector Connector, bool Quoted);

    /// Tokenises a wildcard-mode query into terms with operators applied.
    internal static List<Term> ParseTerms(string input)
    {
        var chars = input;
        var i = 0;
        var terms = new List<Term>();
        var pendingConnector = Connector.And;
        var pendingNot = false;
        while (i < chars.Length)
        {
            if (char.IsWhiteSpace(chars[i])) { i++; continue; }
            var negated = false;
            if (chars[i] == '!')
            {
                negated = true;
                i++;
                if (i >= chars.Length || char.IsWhiteSpace(chars[i])) continue;   // bare "!" is ignored
            }
            var text = new StringBuilder();
            var quoted = false;
            if (chars[i] == '"')
            {
                quoted = true;
                i++;
                while (i < chars.Length && chars[i] != '"') { text.Append(chars[i]); i++; }
                if (i < chars.Length) i++;   // closing quote (unterminated → to end)
            }
            else
            {
                while (i < chars.Length && !char.IsWhiteSpace(chars[i])) { text.Append(chars[i]); i++; }
            }
            var t = text.ToString();
            if (!quoted && !negated)
            {
                switch (t)
                {
                    case "OR": pendingConnector = Connector.Or; continue;
                    case "AND": pendingConnector = Connector.And; continue;
                    case "NOT": pendingNot = !pendingNot; continue;
                }
            }
            if (t.Length == 0) { pendingNot = false; continue; }
            terms.Add(new Term(t, negated != pendingNot, pendingConnector, quoted));
            pendingConnector = Connector.And;
            pendingNot = false;
        }
        return terms;
    }

    /// Escapes LIKE metacharacters for use with ESCAPE '\'.
    public static string EscapeLike(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            if (c is '\\' or '%' or '_') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// Escapes GLOB metacharacters (`*`, `?`, `[`) by bracketing them.
    public static string EscapeGlob(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            switch (c)
            {
                case '*': sb.Append("[*]"); break;
                case '?': sb.Append("[?]"); break;
                case '[': sb.Append("[[]"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    internal string Pattern(string text, bool wildcards)
    {
        if (CaseInsensitive)
        {
            var p = EscapeLike(text);
            if (wildcards) p = p.Replace("*", "%");
            return "%" + p + "%";
        }
        var g = wildcards ? string.Join("*", text.Split('*').Select(EscapeGlob)) : EscapeGlob(text);
        return "*" + g + "*";
    }

    private static string Column(Scope s) => s switch
    {
        Scope.Description => DescriptionColumn,
        Scope.FullText => FullTextColumn,
        _ => QuickPasteColumn,
    };

    /// SQL WHERE fragment (constant text with `?` placeholders) and its bound values, in order.
    public (string Sql, List<string> Binds) SqlWhere()
    {
        var (body, scopes) = Resolved;
        var trimmed = body.Trim();
        if (trimmed.Length == 0) return ("1", []);
        var columns = scopes.Select(Column).ToList();
        var op = CaseInsensitive ? "LIKE ? ESCAPE '\\'" : "GLOB ?";

        (string, List<string>) TermSql(string pattern, bool regex)
        {
            var parts = columns.Select(c => regex ? c + " REGEXP ?" : c + " " + op);
            return ("(" + string.Join(" OR ", parts) + ")", Enumerable.Repeat(pattern, columns.Count).ToList());
        }

        switch (QueryMode)
        {
            case Mode.Regex:
            {
                var p = CaseInsensitive ? "(?i)" + trimmed : trimmed;
                var (sql, binds) = TermSql(p, true);
                return ("(" + sql + ")", binds);
            }
            case Mode.Contains:
            {
                var (sql, binds) = TermSql(Pattern(trimmed, false), false);
                return ("(" + sql + ")", binds);
            }
            default:
            {
                var terms = ParseTerms(body);
                if (terms.Count == 0) return ("1", []);
                var sql = new StringBuilder();
                var binds = new List<string>();
                for (var n = 0; n < terms.Count; n++)
                {
                    var t = terms[n];
                    if (n > 0) sql.Append(t.Connector == Connector.Or ? " OR " : " AND ");
                    var (s, b) = TermSql(Pattern(t.Text, true), false);
                    sql.Append(t.Negated ? "NOT " + s : s);
                    binds.AddRange(b);
                }
                return ("(" + sql + ")", binds);
            }
        }
    }
}
