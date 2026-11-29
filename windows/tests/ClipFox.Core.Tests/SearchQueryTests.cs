using ClipFox.Core;

namespace ClipFox.Core.Tests;

public class SearchQueryTests
{
    private const string Like = "Main.mText LIKE ? ESCAPE '\\'";

    [Fact]
    public void TermsAreAndedByDefault()
    {
        var w = new SearchQuery("foo bar").SqlWhere();
        Assert.Equal("((" + Like + ") AND (" + Like + "))", w.Sql);
        Assert.Equal(["%foo%", "%bar%"], w.Binds);
    }

    [Fact]
    public void OrAndNotOperators()
    {
        var terms = SearchQuery.ParseTerms("a OR b AND c NOT d !e");
        Assert.Equal(["a", "b", "c", "d", "e"], terms.Select(t => t.Text));
        Assert.Equal([SearchQuery.Connector.And, SearchQuery.Connector.Or, SearchQuery.Connector.And, SearchQuery.Connector.And, SearchQuery.Connector.And],
            terms.Select(t => t.Connector));
        Assert.Equal([false, false, false, true, true], terms.Select(t => t.Negated));
        Assert.Equal("((" + Like + ") OR (" + Like + "))", new SearchQuery("foo OR bar").SqlWhere().Sql);
        var n = new SearchQuery("!foo").SqlWhere();
        Assert.Equal("(NOT (" + Like + "))", n.Sql);
        Assert.Equal(["%foo%"], n.Binds);
        Assert.Equal(["this", "or", "that"], SearchQuery.ParseTerms("this or that").Select(t => t.Text));
        Assert.Equal(["foo"], SearchQuery.ParseTerms("OR foo NOT").Select(t => t.Text));
        Assert.Equal([false], SearchQuery.ParseTerms("! foo").Select(t => t.Negated));
    }

    [Fact]
    public void QuotedPhrases()
    {
        var terms = SearchQuery.ParseTerms("\"hello world\" x !\"not this\" \"OR\" \"unterminated phrase");
        Assert.Equal(["hello world", "x", "not this", "OR", "unterminated phrase"], terms.Select(t => t.Text));
        Assert.Equal([false, false, true, false, false], terms.Select(t => t.Negated));
        Assert.Equal(["%hello world%"], new SearchQuery("\"hello world\"").SqlWhere().Binds);
    }

    [Fact]
    public void EscapingOfLikeMetacharacters()
    {
        Assert.Equal(["%100\\%\\_a\\\\b%"], new SearchQuery("100%_a\\b").SqlWhere().Binds);
        Assert.Equal(["%a%b%"], new SearchQuery("a*b").SqlWhere().Binds);
        var w = new SearchQuery("it's \"x'y\" ';DROP").SqlWhere();
        Assert.Equal(["%it's%", "%x'y%", "%';DROP%"], w.Binds);
        Assert.DoesNotContain("DROP", w.Sql);
        Assert.DoesNotContain("it's", w.Sql);
    }

    [Fact]
    public void PrefixesForceScope()
    {
        var q = new SearchQuery("/q key") { SearchFullText = true };
        var w = q.SqlWhere();
        Assert.Equal("((Main.QuickPasteText LIKE ? ESCAPE '\\'))", w.Sql);
        Assert.Equal(["%key%"], w.Binds);
        var f = new SearchQuery("\\f body").SqlWhere();
        Assert.Contains(SearchQuery.FullTextColumn, f.Sql);
        Assert.DoesNotContain("Main.mText", f.Sql);
        Assert.True(new SearchQuery("\\f body").UsesFullText);
        Assert.Contains("QuickPasteText", new SearchQuery("\\Q key").SqlWhere().Sql);
        Assert.DoesNotContain("QuickPasteText", new SearchQuery("/qkey").SqlWhere().Sql);
    }

    [Fact]
    public void MultipleScopesOrTogether()
    {
        var w = new SearchQuery("x") { SearchFullText = true, SearchQuickPaste = true }.SqlWhere();
        Assert.Equal("((Main.mText LIKE ? ESCAPE '\\' OR " + SearchQuery.FullTextColumn + " LIKE ? ESCAPE '\\' OR Main.QuickPasteText LIKE ? ESCAPE '\\'))", w.Sql);
        Assert.Equal(["%x%", "%x%", "%x%"], w.Binds);
        Assert.Contains("Main.mText", new SearchQuery("x") { SearchDescription = false }.SqlWhere().Sql);
    }

    [Fact]
    public void ContainsAndRegexModes()
    {
        var c = new SearchQuery("foo OR *bar", SearchQuery.Mode.Contains).SqlWhere();
        Assert.Equal("((" + Like + "))", c.Sql);
        Assert.Equal(["%foo OR *bar%"], c.Binds);
        var r = new SearchQuery("^a.*b$", SearchQuery.Mode.Regex).SqlWhere();
        Assert.Equal("((Main.mText REGEXP ?))", r.Sql);
        Assert.Equal(["(?i)^a.*b$"], r.Binds);
        Assert.Equal(["^A"], new SearchQuery("^A", SearchQuery.Mode.Regex) { CaseInsensitive = false }.SqlWhere().Binds);
    }

    [Fact]
    public void CaseSensitiveUsesEscapedGlob()
    {
        var w = new SearchQuery("a*b?[c") { CaseInsensitive = false }.SqlWhere();
        Assert.Equal("((Main.mText GLOB ?))", w.Sql);
        Assert.Equal(["*a*b[?][[]c*"], w.Binds);
    }

    [Fact]
    public void EmptyQueryMatchesAll()
    {
        Assert.Equal("1", new SearchQuery("   ").SqlWhere().Sql);
        Assert.Empty(new SearchQuery("/q ").SqlWhere().Binds);
        Assert.Equal("1", new SearchQuery("NOT OR").SqlWhere().Sql);
        Assert.True(new SearchQuery("").IsEmpty);
    }

    [Fact]
    public void RegexFunctionIsBounded()
    {
        var cache = new RegexCache();
        Assert.True(cache.Matches("b+", "abbbc"));
        Assert.False(cache.Matches("(", "("));
        Assert.False(cache.Matches("Z", new string('a', RegexCache.MaxInputChars) + "Z"));
        for (var i = 0; i < 100; i++) cache.Matches("p" + i, "x");   // eviction path
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(cache.Matches("^(a+)+$", new string('a', 5000) + "!"));   // timeout → false
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }
}
