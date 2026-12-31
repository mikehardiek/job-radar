using System.Text.RegularExpressions;

namespace JobRadar.Core.Screening;

/// <summary>Checks that a model quote really appears in the posting text.</summary>
public static class QuoteCheck
{
    private const int RoleMinWords = 3;
    private const int ShortTermMaxLength = 3;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex PunctuationOrSymbol = new(@"[\p{P}\p{S}]", RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant, Timeout);

    public static string Normalize(string s) =>
        Whitespace.Replace(PunctuationOrSymbol.Replace(s.ToLowerInvariant(), " "), " ").Trim();

    /// <summary>
    /// True when the quote has at least three words and, normalized, appears in the normalized evidence on word
    /// boundaries (both are padded with one space, so "art of selling" never matches inside "part of selling"). A regex
    /// timeout counts as not verified, so the job is kept and flagged rather than the paid answer being lost.
    /// </summary>
    public static bool Verifies(string? quote, string evidence) => Verifies(quote, evidence, RoleMinWords, Normalize);

    /// <summary><see cref="Verifies(string?, string)"/> with the minimum number of words after normalization supplied.</summary>
    public static bool Verifies(string? quote, string evidence, int minWords) => Verifies(quote, evidence, minWords, Normalize);

    /// <summary><see cref="Verifies(string?, string)"/> with the normalizer supplied, so a test can make it time out.</summary>
    internal static bool Verifies(string? quote, string evidence, Func<string, string> normalize) =>
        Verifies(quote, evidence, RoleMinWords, normalize);

    private static bool Verifies(string? quote, string evidence, int minWords, Func<string, string> normalize)
    {
        if (string.IsNullOrWhiteSpace(quote)) return false;
        try
        {
            var q = normalize(quote);
            if (q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < minWords) return false;
            return $" {normalize(evidence)} ".Contains($" {q} ", StringComparison.Ordinal);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Every occurrence of the quote in the evidence as a range of the original evidence, found the way
    /// <see cref="Verifies(string?, string)"/> finds it (normalized, on word boundaries) through an index map built while
    /// normalizing. No word minimum is applied here. A blank or empty-after-normalizing quote, or a regex timeout, gives
    /// no occurrence.
    /// </summary>
    public static IReadOnlyList<(int Start, int Length)> Find(string? quote, string evidence)
    {
        if (string.IsNullOrWhiteSpace(quote)) return [];
        try
        {
            var q = Normalize(quote);
            if (q.Length == 0) return [];
            var (text, map) = NormalizeWithMap(evidence);
            var padded = $" {text} ";
            var needle = $" {q} ";
            var found = new List<(int, int)>();
            for (var at = padded.IndexOf(needle, StringComparison.Ordinal); at >= 0;
                 at = padded.IndexOf(needle, at + 1, StringComparison.Ordinal))
            {
                // padded index p is text index p - 1; the quote itself runs from text index `at` for q.Length characters.
                var first = map[at];
                var last = map[at + q.Length - 1];
                found.Add((first, last - first + 1));
            }
            return found;
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }

    /// <summary>
    /// True when some occurrence of <paramref name="a"/> and some occurrence of <paramref name="b"/> (each found as
    /// <see cref="Find"/> finds it) overlap, or have no line break and no sentence end (<c>. </c>, <c>! </c>, <c>? </c>)
    /// between them. A missing, blank or not found quote is never the same span.
    /// </summary>
    public static bool SameSpan(string? a, string? b, string evidence)
    {
        var first = Find(a, evidence);
        if (first.Count == 0) return false;
        var second = Find(b, evidence);
        foreach (var x in first)
        {
            foreach (var y in second)
            {
                var (early, late) = x.Start <= y.Start ? (x, y) : (y, x);
                var gapStart = early.Start + early.Length;
                if (late.Start <= gapStart) return true;
                var gap = evidence.AsSpan(gapStart, late.Start - gapStart);
                if (gap.IndexOfAny(LineBreaks) < 0 && !HasSentenceEnd(gap)) return true;
            }
        }
        return false;
    }

    private static readonly char[] LineBreaks = [(char)10, (char)13];

    private static bool HasSentenceEnd(ReadOnlySpan<char> gap)
    {
        for (var i = 0; i + 1 < gap.Length; i++)
            if (gap[i] is '.' or '!' or '?' && gap[i + 1] == ' ') return true;
        return false;
    }

    /// <summary>
    /// The same text as <see cref="Normalize"/> (lower-cased, each punctuation or symbol character and each whitespace
    /// character a space, runs collapsed, ends trimmed) with, for every character of the result, the index of the original
    /// character it came from.
    /// </summary>
    private static (string Text, int[] Map) NormalizeWithMap(string s)
    {
        var lower = s.ToLowerInvariant();
        var sb = new System.Text.StringBuilder(lower.Length);
        var map = new List<int>(lower.Length);
        for (var i = 0; i < lower.Length; i++)
        {
            var c = lower[i];
            if (IsSeparator(c))
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                    map.Add(i);
                }
            }
            else
            {
                sb.Append(c);
                map.Add(i);
            }
        }
        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
            map.RemoveAt(map.Count - 1);
        }
        return (sb.ToString(), map.ToArray());
    }

    /// <summary>Whitespace (as the regex <c>\s</c>) or punctuation or symbol (as <c>[\p{P}\p{S}]</c>).</summary>
    private static bool IsSeparator(char c)
    {
        if (c is '\f' or '\n' or '\r' or '\t' or '\v' or '\u0085') return true;
        switch (char.GetUnicodeCategory(c))
        {
            case System.Globalization.UnicodeCategory.SpaceSeparator:
            case System.Globalization.UnicodeCategory.LineSeparator:
            case System.Globalization.UnicodeCategory.ParagraphSeparator:
            case System.Globalization.UnicodeCategory.ConnectorPunctuation:
            case System.Globalization.UnicodeCategory.DashPunctuation:
            case System.Globalization.UnicodeCategory.OpenPunctuation:
            case System.Globalization.UnicodeCategory.ClosePunctuation:
            case System.Globalization.UnicodeCategory.InitialQuotePunctuation:
            case System.Globalization.UnicodeCategory.FinalQuotePunctuation:
            case System.Globalization.UnicodeCategory.OtherPunctuation:
            case System.Globalization.UnicodeCategory.MathSymbol:
            case System.Globalization.UnicodeCategory.CurrencySymbol:
            case System.Globalization.UnicodeCategory.ModifierSymbol:
            case System.Globalization.UnicodeCategory.OtherSymbol:
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// True when <paramref name="quote"/> names <paramref name="term"/>. Both sides have whitespace runs collapsed to one
    /// space and keep their punctuation. The term must start where the character before is not a letter or digit, and
    /// end where the character after is not a letter, a digit, <c>+</c> or <c>#</c>, so "F" never matches "F#",
    /// "Notepad" never matches "Notepad++" and "Node.js" never matches "node js". A term made only of letters and at most
    /// three characters long ("Go", "R") is a short term: it is matched case-sensitively, exactly as written in the
    /// profile, and an occurrence followed (ignoring case) by <c>-to-</c> or <c> to market</c> does not count, so "Go"
    /// never matches "go to market", "Go-To-Market" or "Go to market". Every other term is matched lower-cased invariant.
    /// A blank term never matches. A regex timeout counts as no match.
    /// Known limit: a short term that starts a sentence for another reason ("Go above and beyond") still matches.
    /// </summary>
    public static bool ContainsTerm(string quote, string term)
    {
        try
        {
            return ContainsTermOrThrow(quote, term);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary><see cref="ContainsTerm"/> that lets a regex timeout through, for a caller that must fail safe on one.</summary>
    internal static bool ContainsTermOrThrow(string quote, string term)
    {
        if (string.IsNullOrWhiteSpace(term)) return false;
        var t = Whitespace.Replace(term.Trim(), " ");
        var q = Whitespace.Replace(quote, " ");
        var shortTerm = IsShortTerm(t);
        if (!shortTerm)
        {
            t = t.ToLowerInvariant();
            q = q.ToLowerInvariant();
        }
        return OccursAtEdges(q, t, shortTerm);
    }

    /// <summary>
    /// The stack-hit quote check: true when the quote, with whitespace runs collapsed to one space, occurs in the
    /// evidence collapsed the same way by ordinal comparison, so case and punctuation are kept and the quote is exactly
    /// the posting's own text. It has at least <paramref name="minWords"/> words and the same edges as
    /// <see cref="ContainsTerm"/> (no letter or digit just before; no letter, digit, <c>+</c> or <c>#</c> just after),
    /// so "Go" never verifies inside "Google". A quote that is a short term (such as "Go") also does not verify where the
    /// posting goes on with <c>-to-</c> or <c> to market</c> (ignoring case), as in "Go-To-Market Engineer". A regex timeout
    /// counts as not verified.
    /// </summary>
    public static bool VerifiesVerbatim(string? quote, string evidence, int minWords)
    {
        if (string.IsNullOrWhiteSpace(quote)) return false;
        try
        {
            var q = Whitespace.Replace(quote, " ").Trim();
            if (q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < minWords) return false;
            return OccursAtEdges(Whitespace.Replace(evidence, " "), q, IsShortTerm(q));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>Made only of letters and at most <see cref="ShortTermMaxLength"/> characters long, like "Go" or "R".</summary>
    private static bool IsShortTerm(string t) => t.Length is > 0 and <= ShortTermMaxLength && t.All(char.IsLetter);

    /// <summary>What may follow a short term that is really the start of "go to market" in any of its spellings.</summary>
    private static readonly string[] GoToMarketTails = ["-to-", " to market"];

    private static bool OccursAtEdges(string text, string part, bool shortTerm)
    {
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + 1, StringComparison.Ordinal))
        {
            var end = at + part.Length;
            var startOk = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
            var endOk = end == text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] is '+' or '#');
            if (shortTerm && endOk && GoToMarketTails.Any(tail => text.AsSpan(end).StartsWith(tail, StringComparison.OrdinalIgnoreCase)))
                endOk = false;
            if (startOk && endOk) return true;
        }
        return false;
    }
}
