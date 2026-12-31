using System.Text.RegularExpressions;
using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

/// <summary>
/// The alternatives checks: does the text around a quote offer a way out ("Python or similar", "a major
/// cloud such as ExampleCloud")? The text read is the quote plus 80 characters before and after it. The result is only a flag,
/// so an error is safe. A regex timeout throws <see cref="RegexMatchTimeoutException"/>; the caller fails safe.
/// </summary>
public static class Alternatives
{
    private const int WindowChars = 80;

    private const string Before = @"(?<![\p{L}\p{N}])";
    private const string After = @"(?![\p{L}\p{N}])";
    private const string LanguageWords = @"or|and/or|similar|equivalent|comparable|such\s+as|like|e\.g";
    private const string ListWords = LanguageWords + @"|other|any|etc|a\s+major";

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly Regex LanguageWordPattern = new(Before + "(?:" + LanguageWords + ")" + After, Options, Timeout);
    private static readonly Regex ListWordPattern = new(Before + "(?:" + ListWords + ")" + After, Options, Timeout);

    /// <summary>A fixed, generic list of common programming languages, used only to spot a second language near a quote.</summary>
    public static IReadOnlyList<string> Languages { get; } =
        ["Java", "Python", "C#", "C++", "Go", "Rust", "Ruby", "PHP", "JavaScript", "TypeScript", "Kotlin", "Scala", "Swift"];

    /// <summary>
    /// Language check, for the required <paramref name="language"/>: within the quote's own sentence or bullet, the
    /// language is offered with a way out right beside it ("Ruby or Python", "Python (or equivalent)", "Java, or a
    /// comparable language", "languages such as Ruby", "Java/Kotlin"), or the line asks for any language ("one or more
    /// languages") without naming it. An "or" elsewhere in the line ("Postgres or a similar database") or a second language named beside it
    /// ("Rails, React with TypeScript") is no way out. When the language is not named in that sentence, any alternative
    /// word in it counts.
    /// </summary>
    public static bool LanguageNear(string evidence, int start, int length, string language)
    {
        var window = Sentence(evidence, start, length);
        var name = language.Trim();
        var named = name.Length == 0 ? null : new Regex(Before + Regex.Escape(name) + After, Options, Timeout).Matches(window);
        // "Python and one or more additional languages" still requires Python: "any language" counts only without the name.
        if (named is null || named.Count == 0) return AnyLanguagePattern.IsMatch(window) || LanguageWordPattern.IsMatch(window);
        foreach (Match m in named)
        {
            if (WayOutAfter.IsMatch(window[(m.Index + m.Length)..])) return true;
            if (WayOutBefore.IsMatch(window[..m.Index])) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the options a requirement line offers leave the person a way in: with no <see cref="LanguageLists.Known"/>
    /// set, any option does; otherwise the line names a language the person knows ("Python or TypeScript") or is open-ended
    /// ("Go, or a similar language", "languages such as Java or Go", "at least one modern language"). A closed list of
    /// languages the person does not know ("Go or Python", "Java, Scala, C++ or Rust") is no way in.
    /// </summary>
    public static bool OptionsFit(string text, LanguageLists languages, string language = "")
    {
        ArgumentNullException.ThrowIfNull(languages);
        if (languages.Known.Count == 0) return true;
        var t = text ?? "";
        if (languages.Known.Any(k => new[] { k.Name }.Concat(k.Aliases).Any(term => NamesTerm(t, term)))) return true;
        if (AnyLanguagePattern.IsMatch(t)) return true;
        // Examples ("such as Go, Python") open the list only when they lead into the language; "or similar" only after it.
        // "Python and libraries such as TensorFlow" offers no other language.
        var at = LanguageParts(language).Select(p => FirstIndex(t, p)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        if (at < 0) return OpenEnded.IsMatch(t) || Examples.IsMatch(t);
        return OpenEnded.IsMatch(t[at..]) || Examples.Matches(t[..at]).Count > 0;
    }

    private static IEnumerable<string> LanguageParts(string language) =>
        string.IsNullOrWhiteSpace(language) ? [] : LanguageLists.Parts(language);

    private static int FirstIndex(string text, string term)
    {
        var m = Regex.Match(text, NameBefore + Regex.Escape(term.Trim()) + @"(?![\p{L}\p{N}#+])", Options, Timeout);
        return m.Success ? m.Index : -1;
    }

    private static bool NamesTerm(string text, string term) =>
        term.Trim().Length > 0
        && Regex.IsMatch(text, NameBefore + Regex.Escape(term.Trim()) + @"(?![\p{L}\p{N}#+])", Options, Timeout);

    // A name stands on its own: no letter or digit before it, and not the dotted end of another name ("JS" in "Node.js").
    private const string NameBefore = @"(?<![\p{L}\p{N}]|[\p{L}\p{N}]\.)";

    /// <summary>
    /// How many different languages <paramref name="text"/> names: the generic <see cref="Languages"/> plus every language on
    /// the profile's lists (required, primary, flagged and known), each counted once by its own name or an alias.
    /// </summary>
    public static int LanguagesNamed(string text, LanguageLists languages)
    {
        ArgumentNullException.ThrowIfNull(languages);
        var t = text ?? "";
        var items = Languages.Select(l => new StackItem(l, []))
            .Concat(languages.Required).Concat(languages.Primary).Concat(languages.FlagPrimary).Concat(languages.Known);
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (new[] { item.Name }.Concat(item.Aliases).Any(term => NamesTerm(t, term))) named.Add(item.Name.Trim());
        }
        return named.Count;
    }

    // An open-ended option: "or similar", "(or equivalent)", "or another major language", "any backend stack".
    private static readonly Regex OpenEnded = new(
        Before + @"(?:or\s+(?:an?\s+|any\s+|another\s+|other\s+)?(?:similar|equivalent|comparable|related|other|another)"
        + @"|(?:any|another)\s+(?:[\p{L}-]+\s+){0,3}?(?:languages?|stacks?))" + After,
        Options, Timeout);

    // Examples: "such as", "e.g.", "for example", "like".
    private static readonly Regex Examples = new(Before + @"(?:such\s+as|e\.g\.?|for\s+example|like)" + After, Options, Timeout);

    // After the language: up to three words of its own ("on Rails", "experience"; not "and Shell"), then or, and/or or a slash and an
    // alternative (similar, equivalent, another language, a capitalized name).
    private static readonly Regex WayOutAfter = new(
        @"^(?:\s+(?!(?:and|with|plus|as|in|for|including)\b)[\p{L}\p{N}#+.]+){0,3}?\s*[(,]?\s*(?:or|and/or|/)\s*(?:an?\s+|another\s+|other\s+|any\s+)?"
        + @"(?:similar|equivalent|comparable|related|other|\p{Lu}[\p{L}\p{N}#+.]*)",
        Options & ~RegexOptions.IgnoreCase, Timeout);

    // Before the language: "such as", "like", "e.g.", or another language joined by or or a slash ("Python or Ruby").
    private static readonly Regex WayOutBefore = new(
        @"(?:(?<![\p{L}\p{N}])(?i:such\s+as|like|e\.g\.?)|\p{Lu}[\p{L}\p{N}#+.]*\s*(?:or|and/or)|[\p{L}\p{N}#+]/)\s*$",
        Options & ~RegexOptions.IgnoreCase, Timeout);

    private static readonly Regex AnyLanguagePattern = new(
        Before + @"(?:any|one\s+or\s+more|at\s+least\s+one|one\s+of\s+(?:the\s+)?following)\s+(?:[\p{L}-]+\s+){0,2}?languages?" + After,
        Options, Timeout);

    // The quote's sentence or bullet, at most 80 characters either side: cut at a line break, a semicolon or a sentence end.
    private static readonly Regex SentenceEnd = new(@"[\r\n;]|(?<!\b(?:e\.g|i\.e|etc|vs))\.\s", Options, Timeout);

    private static string Sentence(string evidence, int start, int length)
    {
        var window = Window(evidence, start, length, out var quote);
        var qStart = Math.Clamp(start - Math.Max(0, start - WindowChars), 0, window.Length);
        var qEnd = Math.Min(window.Length, qStart + quote.Length);
        var from = 0;
        foreach (Match m in SentenceEnd.Matches(window[..qStart])) from = m.Index + m.Length;
        var after = SentenceEnd.Match(window, qEnd);
        var to = after.Success ? after.Index : window.Length;
        return window[from..to];
    }

    /// <summary>Cloud and platform check: the language words (anywhere in 80 characters) plus <c>other</c>, <c>any</c>, <c>etc</c> and <c>a major</c>; no language list.</summary>
    public static bool ListNear(string evidence, int start, int length) =>
        ListWordPattern.IsMatch(Window(evidence, start, length, out _));

    private static string Window(string evidence, int start, int length, out string quote)
    {
        start = Math.Clamp(start, 0, evidence.Length);
        var end = Math.Clamp(start + length, start, evidence.Length);
        quote = evidence.Substring(start, end - start);
        var from = Math.Max(0, start - WindowChars);
        var to = Math.Min(evidence.Length, end + WindowChars);
        return evidence.Substring(from, to - from);
    }
}
