// Special-paste text transforms. Port of TextTransforms.swift (same results on macOS and Windows).
// "Characters" are extended grapheme clusters (text elements), as in Swift.
using System.Globalization;
using System.Text;

namespace ClipFox.Core;

public enum TextTransform
{
    PlainText, UpperCase, LowerCase, Capitalize, SentenceCase, InvertCase, TrimWhiteSpace, CamelCase, AsciiOnly,
    RemoveLineFeeds, AddOneLineFeed, AddTwoLineFeeds, AddCurrentTime, Typoglycemia, Slugify,
}

public static class TextTransforms
{
    public static IReadOnlyList<TextTransform> All { get; } = Enum.GetValues<TextTransform>();

    public static string Title(TextTransform t) => t switch
    {
        TextTransform.PlainText => "Plain Text Only",
        TextTransform.UpperCase => "UPPER CASE",
        TextTransform.LowerCase => "lower case",
        TextTransform.Capitalize => "Capitalize Case",
        TextTransform.SentenceCase => "Sentence case",
        TextTransform.InvertCase => "Invert Case",
        TextTransform.TrimWhiteSpace => "Trim White Space",
        TextTransform.CamelCase => "CamelCase",
        TextTransform.AsciiOnly => "ASCII Text Only",
        TextTransform.RemoveLineFeeds => "Remove Line Feeds",
        TextTransform.AddOneLineFeed => "Paste + One Line Feed",
        TextTransform.AddTwoLineFeeds => "Paste + Two Line Feeds",
        TextTransform.AddCurrentTime => "Paste + Current Time",
        TextTransform.Typoglycemia => "Typoglycemia",
        TextTransform.Slugify => "Slugify",
        _ => t.ToString(),
    };

    public static string Apply(TextTransform t, string s) => Apply(t, s, "-", DateTimeOffset.Now, Random.Shared);

    public static string Apply(TextTransform t, string s, string slugSeparator, DateTimeOffset now, Random rng)
    {
        s ??= "";
        var culture = CultureInfo.CurrentCulture;
        switch (t)
        {
            case TextTransform.PlainText: return s;
            case TextTransform.UpperCase: return s.ToUpper(culture);
            case TextTransform.LowerCase: return s.ToLower(culture);
            case TextTransform.Capitalize: return CapitalizeWords(s.ToLower(culture));
            case TextTransform.SentenceCase: return SentenceCase(s.ToLower(culture));
            case TextTransform.InvertCase:
            {
                var sb = new StringBuilder(s.Length);
                foreach (var ch in Elements(s))
                {
                    var up = ch.ToUpperInvariant();
                    var low = ch.ToLowerInvariant();
                    if (ch == up && ch != low) sb.Append(low);
                    else if (ch == low && ch != up) sb.Append(up);
                    else sb.Append(ch);
                }
                return sb.ToString();
            }
            case TextTransform.TrimWhiteSpace: return s.Trim(' ', '\t', '\r', '\n');
            case TextTransform.CamelCase:
            {
                var sb = new StringBuilder(s.Length);
                var capNext = true;
                foreach (var ch in Elements(s.ToLower(culture)))
                {
                    if (ch == " ") { capNext = true; continue; }
                    if (capNext) { sb.Append(ch.ToUpperInvariant()); capNext = false; } else sb.Append(ch);
                }
                return sb.ToString();
            }
            case TextTransform.AsciiOnly:
            {
                var sb = new StringBuilder(s.Length);
                foreach (var r in s.EnumerateRunes()) if (r.Value <= 0x7F) sb.Append((char)r.Value);
                return sb.ToString();
            }
            case TextTransform.RemoveLineFeeds: return CollapseLineBreaks(s);
            case TextTransform.AddOneLineFeed: return s + "\n";
            case TextTransform.AddTwoLineFeeds: return s + "\n\n";
            case TextTransform.AddCurrentTime:
            {
                var dtf = culture.DateTimeFormat;
                // Medium date + medium time (Swift DateFormatter .medium/.medium), e.g. "Nov 29, 2026 3:04:05 PM".
                var date = now.ToString(MediumDatePattern(dtf), culture);
                var time = now.ToString(dtf.LongTimePattern, culture);
                return s + "\n" + date + " " + time;
            }
            case TextTransform.Typoglycemia: return TypoglycemiaText(s, rng);
            case TextTransform.Slugify: return SlugifyText(s, slugSeparator);
            default: return s;
        }
    }

    private static string MediumDatePattern(DateTimeFormatInfo dtf)
    {
        // Abbreviated month name with day and year, in the culture's order.
        var p = dtf.LongDatePattern.Replace("dddd", "").Replace("MMMM", "MMM").Trim(' ', ',', '.');
        return string.IsNullOrWhiteSpace(p) ? dtf.ShortDatePattern : p;
    }

    /// Enumerates extended grapheme clusters.
    internal static IEnumerable<string> Elements(string s)
    {
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext()) yield return (string)e.Current;
    }

    internal static bool IsWhitespace(string ch) => ch.Length > 0 && Rune.TryGetRuneAt(ch, 0, out var r) && Rune.IsWhiteSpace(r);
    internal static bool IsLetter(string ch) => ch.Length > 0 && Rune.TryGetRuneAt(ch, 0, out var r) && Rune.IsLetter(r);
    internal static bool IsNumber(string ch) => ch.Length > 0 && Rune.TryGetRuneAt(ch, 0, out var r) && Rune.IsNumber(r);

    private static string CapitalizeWords(string s)
    {
        var sb = new StringBuilder(s.Length);
        var atStart = true;
        foreach (var ch in Elements(s))
        {
            if (IsWhitespace(ch)) { atStart = true; sb.Append(ch); continue; }
            if (atStart) { sb.Append(ch.ToUpperInvariant()); atStart = false; } else sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string SentenceCase(string lowered)
    {
        var sb = new StringBuilder(lowered.Length);
        var capNext = true;
        foreach (var ch in Elements(lowered))
        {
            if (ch is "." or "!" or "?") { capNext = true; sb.Append(ch); continue; }
            if (IsWhitespace(ch)) { sb.Append(ch); continue; }
            if (capNext && IsLetter(ch)) { sb.Append(ch.ToUpperInvariant()); capNext = false; }
            else { capNext = false; sb.Append(ch); }
        }
        return sb.ToString();
    }

    private static string CollapseLineBreaks(string s)
    {
        var sb = new StringBuilder(s.Length);
        var prevCr = false;
        foreach (var c in s)
        {
            if (c == '\r') { sb.Append(' '); prevCr = true; continue; }
            if (c == '\n') { if (!prevCr) sb.Append(' '); }
            else sb.Append(c);
            prevCr = false;
        }
        return sb.ToString();
    }

    private static string TypoglycemiaText(string s, Random rng)
    {
        var sb = new StringBuilder(s.Length);
        var word = new List<string>();
        void Flush()
        {
            if (word.Count > 3)
            {
                var interior = word.GetRange(1, word.Count - 2);
                var shuffled = interior.ToList();
                Shuffle(shuffled, rng);
                if (shuffled.SequenceEqual(interior) && interior.Distinct().Count() > 1)
                {
                    for (var k = 0; k < 4; k++)
                    {
                        Shuffle(shuffled, rng);
                        if (!shuffled.SequenceEqual(interior)) break;
                    }
                }
                sb.Append(word[0]);
                foreach (var c in shuffled) sb.Append(c);
                sb.Append(word[^1]);
            }
            else foreach (var c in word) sb.Append(c);
            word.Clear();
        }
        foreach (var ch in Elements(s))
        {
            if (IsLetter(ch)) word.Add(ch); else { Flush(); sb.Append(ch); }
        }
        Flush();
        return sb.ToString();
    }

    private static void Shuffle(List<string> list, Random rng)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    private static string SlugifyText(string s, string separator)
    {
        // Diacritic-, case- and width-insensitive folding (compatibility decomposition, combining marks removed).
        var decomposed = s.Normalize(NormalizationForm.FormKD);
        var folded = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) folded.Append(c);
        var lower = folded.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        var pendingSep = false;
        foreach (var ch in Elements(lower))
        {
            if (IsLetter(ch) || IsNumber(ch))
            {
                if (pendingSep && sb.Length > 0) sb.Append(separator);
                pendingSep = false;
                sb.Append(ch);
            }
            else pendingSep = true;
        }
        return sb.ToString();
    }
}

public static class MultiPaste
{
    /// Joins parts with a separator; "[LF]", "[CR]", "[TAB]" tokens are expanded.
    public static string Join(IEnumerable<string> parts, string separator, bool reverse)
    {
        var sep = Expand(separator);
        var list = parts.ToList();
        if (reverse) list.Reverse();
        return string.Join(sep, list);
    }

    /// The separator setting with "[LF]", "[CR]", "[TAB]" expanded (shared by the text, HTML and RTF merges).
    public static string Expand(string? separator) => (separator ?? "").Replace("[LF]", "\n").Replace("[CR]", "\r").Replace("[TAB]", "\t");
}

public static class RtfTransform
{
    private static readonly System.Text.RegularExpressions.Regex ParRegex =
        new(@"\\par(?![A-Za-z0-9])(?:\r\n|[ \r\n])?", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// Replaces `\par` control words (followed by an optional space/newline) with a single space.
    public static string RemoveLineFeeds(string rtf)
    {
        try { return ParRegex.Replace(rtf, " "); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return rtf; }
    }
}
