using System.Text.RegularExpressions;

namespace JobRadar.Core.Screening;

/// <summary>
/// Which section of the posting a quote sits in, read from the headings above it, and whether the quote's
/// own line or sentence says it is preferred. The lists are deliberately asymmetric: a miss errs toward <c>preferred</c>.
/// A regex timeout throws <see cref="RegexMatchTimeoutException"/>; the caller (<see cref="FactChecks"/>) fails safe.
/// </summary>
public static class PostingSections
{
    public const string Required = "required";
    public const string Preferred = "preferred";
    public const string Neutral = "neutral";
    public const string Unknown = "unknown";
    public const string Skipped = "skipped";

    private const int ColonMax = 60;
    private const int PreferredColonMax = 160;
    private const int BareMax = 40;
    private const int LongLineMax = 300;

    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);

    private const string Before = @"(?<![\p{L}\p{N}])";
    private const string After = @"(?![\p{L}\p{N}])";

    /// <summary>Start-of-word patterns that may run on ("nice to haves", "preferred", "desirable").</summary>
    private static readonly Regex PreferredPattern = new(
        Before + "(?:prefer|nice to have|bonus|plus|desir|extra credit|good to have|great if|even better|ideally|stand out"
        + "|sets you apart|optional|not required|additional qualifications|would be nice|would be great|would love|we'd love"
        + @"|brownie points)[\p{L}\p{N}]*",
        Options, Timeout);

    private static readonly Regex RequiredPattern = new(
        Before + "(?:required|requirements|qualifications|must have|what you'll need|what you need|what you'll bring"
        + "|what you bring|you have|minimum|basic qualifications)" + After,
        Options, Timeout);

    private static readonly Regex NeutralPattern = new(
        Before + "(?:responsibilities|what you'll do|about|benefits|perks|the role|compensation|who we are)" + After,
        Options, Timeout);

    private static readonly Regex MarkdownHeading = new(@"^#{1,6}\s+(?<t>.*?)\s*#*$", Options, Timeout);
    private static readonly Regex BoldLine = new(@"^(?:\*\*(?<t>(?:(?!\*\*).)+)\*\*|__(?<t>(?:(?!__).)+)__)\s*:?$", Options, Timeout);
    private static readonly Regex Whitespace = new(@"\s+", Options, Timeout);
    private static readonly Regex NonLetters = new(@"[^\p{L}]+", Options, Timeout);
    private static readonly Regex ListItem = new(@"^(?:[-*+•]|\d+[.)])", Options, Timeout);

    private static readonly HashSet<string> BareFillerWords = new(["a", "to", "have", "is", "are"], StringComparer.Ordinal);

    /// <summary>The section of the nearest recognized heading above <paramref name="index"/>: required, preferred, neutral or unknown.</summary>
    public static string At(string evidence, int index)
    {
        index = Math.Clamp(index, 0, evidence.Length);
        var pos = index == 0 ? 0 : evidence.LastIndexOf('\n', index - 1) + 1;   // start of the quote's own line
        while (pos > 0)
        {
            var prevEnd = pos - 1;                                              // the '\n' that ends the previous line
            var prevStart = prevEnd == 0 ? 0 : evidence.LastIndexOf('\n', prevEnd - 1) + 1;
            var heading = Classify(evidence.Substring(prevStart, prevEnd - prevStart));
            if (heading is { Class: not Skipped }) return heading.Value.Class;
            pos = prevStart;
        }
        return Unknown;
    }

    /// <summary>
    /// Every heading line of the evidence in order, with its class (required, preferred, neutral or skipped), plus every
    /// plain short line (<see cref="IsPlainShort"/>) that matches no pattern, as skipped, so an audit can see the lines a
    /// heading rule might have missed.
    /// </summary>
    public static IReadOnlyList<(string Text, string Class)> Headings(string evidence)
    {
        var list = new List<(string, string)>();
        foreach (var line in evidence.Split('\n'))
        {
            if (Classify(line) is { } h) list.Add(h);
            else if (line.Trim() is var t && IsPlainShort(t) && MatchesNothing(NormalizeForMatch(t))) list.Add((t, Skipped));
        }
        return list;
    }

    /// <summary>
    /// True when the quote's own sentence (within its line) has a preferred pattern ("preferred", "preferably", "a plus",
    /// "nice to have" and the rest): "7+ years of Python. Go is a plus." does not make the Python years preferred.
    /// </summary>
    public static bool PreferenceNear(string evidence, int start, int length)
    {
        start = Math.Clamp(start, 0, evidence.Length);
        var end = Math.Clamp(start + length, start, evidence.Length);
        var lineStart = start == 0 ? 0 : evidence.LastIndexOf('\n', start - 1) + 1;
        var lineEnd = end >= evidence.Length ? evidence.Length : evidence.IndexOf('\n', end);
        if (lineEnd < 0) lineEnd = evidence.Length;
        var from = SentenceStart(evidence, start, lineStart);
        var to = SentenceEnd(evidence, end, lineEnd);
        return PreferredPattern.IsMatch(NormalizeForMatch(WithoutNamedAsides(evidence.Substring(from, to - from))));
    }

    /// <summary>
    /// The text without asides in parentheses or brackets that name something besides preference words: "(Spring Boot
    /// preferred)" goes, "(preferred)" and "(a plus)" stay. A preference in such an aside is about what it names.
    /// </summary>
    public static string WithoutNamedAsides(string text) =>
        Aside.Replace(text, m => PreferredPattern.Replace(m.Value[1..^1], "").Any(char.IsLetter) && !OnlyFiller(m.Value) ? " " : m.Value);

    private static readonly Regex Aside = new(@"[(\[][^()\[\]]*[)\]]", RegexOptions.CultureInvariant, Timeout);

    // An aside of filler words around a preference ("(strongly preferred)", "(is a plus)", "(3+ years preferred)") still applies to the sentence.
    private static bool OnlyFiller(string aside) =>
        Regex.IsMatch(PreferredPattern.Replace(aside[1..^1], ""),
            @"^[\s\p{P}+]*(?:(?:is|are|a|an|very|highly|strongly|big|huge|but|not|required|to|have|of|or|more|experience|years?|yrs|\d+)(?![\p{L}\p{N}])[\s\p{P}+]*)*$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout);

    /// <summary>
    /// True when the sentence around the occurrence (bounded by line breaks and <c>. </c>, <c>! </c>, <c>? </c>; the dots of
    /// "e.g." and "i.e." do not end it) has any of <paramref name="words"/> as whole words, ignoring case. A regex timeout
    /// throws <see cref="System.Text.RegularExpressions.RegexMatchTimeoutException"/>; the caller fails safe.
    /// </summary>
    public static bool SentenceHasAny(string evidence, int start, int length, IEnumerable<string> words)
    {
        start = Math.Clamp(start, 0, evidence.Length);
        var end = Math.Clamp(start + length, start, evidence.Length);
        var from = start == 0 ? 0 : evidence.LastIndexOf('\n', start - 1) + 1;
        var to = end >= evidence.Length ? evidence.Length : evidence.IndexOf('\n', end);
        if (to < 0) to = evidence.Length;
        for (var i = start - 1; i >= from; i--)
            if (IsSentenceEnd(evidence, i) && !IsAbbreviation(evidence, i)) { from = i + 1; break; }
        for (var i = end; i < to; i++)
            if (IsSentenceEnd(evidence, i) && !IsAbbreviation(evidence, i)) { to = i + 1; break; }
        var sentence = evidence.Substring(from, to - from);
        return words.Any(w => System.Text.RegularExpressions.Regex.IsMatch(sentence,
            @"(?<![\p{L}\p{N}])" + System.Text.RegularExpressions.Regex.Escape(w).Replace(@"\ ", @"\s+") + @"(?![\p{L}\p{N}])",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout));
    }

    private static bool IsAbbreviation(string text, int dot) =>
        text[dot] == '.' && dot >= 3 && (string.Compare(text, dot - 3, "e.g", 0, 3, StringComparison.OrdinalIgnoreCase) == 0
            || string.Compare(text, dot - 3, "i.e", 0, 3, StringComparison.OrdinalIgnoreCase) == 0);

    private static int SentenceStart(string text, int start, int floor)
    {
        for (var i = start - 1; i >= floor; i--)
            if (IsSentenceEnd(text, i)) return i + 1;
        return floor;
    }

    private static int SentenceEnd(string text, int end, int ceiling)
    {
        for (var i = end; i < ceiling; i++)
            if (IsSentenceEnd(text, i)) return i + 1;
        return ceiling;
    }

    private static bool IsSentenceEnd(string text, int i) =>
        text[i] is '.' or '!' or '?' && (i + 1 >= text.Length || char.IsWhiteSpace(text[i + 1]));

    /// <summary>The heading text and class when the line is a heading line, otherwise null.</summary>
    private static (string Text, string Class)? Classify(string rawLine)
    {
        var line = rawLine.Trim();
        if (line.Length == 0) return null;
        string? text = null;
        var md = MarkdownHeading.Match(line);
        if (md.Success) text = md.Groups["t"].Value;
        var bold = BoldLine.Match(line);
        if (text is null && bold.Success) text = bold.Groups["t"].Value;
        var endsInColon = line.EndsWith(':');
        if (text is null && endsInColon && line.Length <= ColonMax) text = line;
        if (text is null && endsInColon && line.Length <= PreferredColonMax && PreferredPattern.IsMatch(NoAddingPlus(NormalizeForMatch(line)))) text = line;
        if (text is null && line.Length <= BareMax && IsBarePreferred(NormalizeForMatch(line))) text = line;
        if (text is null && IsPlainShort(line) && PreferredPattern.IsMatch(NormalizeForMatch(line))) text = line;
        if (text is null) return null;

        var shown = text.Replace("*", "", StringComparison.Ordinal).Trim().TrimEnd(':').Trim();
        var match = NoAddingPlus(NormalizeForMatch(text));
        var cls = PreferredPattern.IsMatch(match) ? Preferred
            : RequiredPattern.IsMatch(match) ? Required
            : NeutralPattern.IsMatch(match) ? Neutral
            : Skipped;
        return (shown, cls);
    }

    /// <summary>
    /// A plain line of at most 60 characters ("Preferred Qualifications", "Bonus Points"): not a Markdown heading, not bold,
    /// not a list item (<c>-</c>, <c>*</c>, <c>+</c>, a bullet, or a number with <c>.</c> or <c>)</c>), and not ending in a
    /// colon or in <c>.</c>, <c>!</c> or <c>?</c>. Only a preferred pattern makes such a line a heading; required and
    /// neutral headings keep the strict forms.
    /// </summary>
    private static bool IsPlainShort(string line) =>
        line.Length is > 0 and <= ColonMax
        && line[^1] is not (':' or '.' or '!' or '?')
        && !ListItem.IsMatch(line)
        && !MarkdownHeading.IsMatch(line)
        && !BoldLine.IsMatch(line);

    private static bool MatchesNothing(string normalized) =>
        !PreferredPattern.IsMatch(normalized) && !RequiredPattern.IsMatch(normalized) && !NeutralPattern.IsMatch(normalized);

    /// <summary>A short line that is a preferred pattern and nothing else but a few filler words ("Nice to Have").</summary>
    private static bool IsBarePreferred(string normalized)
    {
        if (!PreferredPattern.IsMatch(normalized)) return false;
        var rest = PreferredPattern.Replace(normalized, " ");
        return NonLetters.Split(rest).All(w => w.Length == 0 || BareFillerWords.Contains(w));
    }

    /// <summary>
    /// Lower-case, apostrophes (both kinds) as <c>'</c>, hyphens as spaces, Markdown marks removed, whitespace collapsed,
    /// so "What you’ll bring:" and "Nice-to-haves" match the lists.
    /// </summary>
    // "...you should have 4+ years of experience, plus:" uses "plus" for "and also"; "a plus:" or "pluses" stays preferred.
    private static readonly Regex AddingPlus = new(@"(?<!\b(?:a|big|huge|major|bonus)\s)(?<=[,;]\s?|\s)plus$", Options, Timeout);

    private static string NoAddingPlus(string normalized) => AddingPlus.Replace(normalized, "");

    private static string NormalizeForMatch(string s)
    {
        var t = s.ToLowerInvariant()
            .Replace('’', '\'').Replace('‘', '\'')
            .Replace('-', ' ').Replace('*', ' ').Replace('_', ' ').Replace('`', ' ').Replace('#', ' ');
        return Whitespace.Replace(t, " ").Trim().TrimEnd(':').Trim();
    }
}
