using System.Text;
using System.Text.RegularExpressions;
using JobRadar.Core.Locations;

namespace JobRadar.Core.Facts;

public static partial class RemoteScopeParser
{
    // Source-generated regexes: no first-use compile cost inside the match timeout.
    private const RegexOptions Opts = RegexOptions.CultureInvariant;
    private const RegexOptions OptsI = Opts | RegexOptions.IgnoreCase;
    private const int TimeoutMs = 100;

    // Applicant tracking systems also label remote locations "Work at Home - Texas", "Telecommuter - Ohio" and
    // "Offsite - Utah"; "Off-Site" is joined to "offsite" first so the hyphen does not split it.
    [GeneratedRegex(@"\b(remote|work from home|work at home|wfh|telecommuter|offsite)\b", OptsI, TimeoutMs)]
    private static partial Regex RemoteTerm { get; }
    [GeneratedRegex(@"\boff-site\b", OptsI, TimeoutMs)]
    private static partial Regex OffSite { get; }
    [GeneratedRegex(@"[-–(),:/&]|\s+(?:and|or)\s+", Opts, TimeoutMs)]
    private static partial Regex Separators { get; }
    private static readonly string[] UsWords = ["US", "USA", "U.S.", "U.S.A.", "United States", "United States of America"];

    /// <summary>
    /// The states a remote listing is limited to, read from the location and its labels; null when the text cannot tell.
    /// </summary>
    public static RemoteScope? FromLocations(string? location, IReadOnlyList<string> labels)
    {
        try
        {
            var entries = new List<string>();
            if (!string.IsNullOrWhiteSpace(location)) entries.Add(location.Trim());
            entries.AddRange(labels.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()));

            var any = false;
            var anyUs = false;
            var states = new SortedSet<string>(StringComparer.Ordinal);
            var evidence = new List<string>();
            foreach (var entry in entries.Distinct(StringComparer.Ordinal))
            {
                var joined = OffSite.Replace(entry, "offsite");
                if (!RemoteTerm.IsMatch(joined)) continue;
                any = true;
                var r = ParseEntry(joined);
                if (r is null) return null;
                if (r.Value.AnyUs) anyUs = true;
                else foreach (var s in r.Value.States) states.Add(s);
                evidence.Add(entry);
            }
            if (!any) return null;
            var text = string.Join("; ", evidence);
            text = Truncate(text);
            return anyUs
                ? new RemoteScope(true, [], [], text)
                : new RemoteScope(false, [.. states], [], text);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }


    // Description text. Conservative: a sentence it cannot read cleanly adds nothing, never a guess.

    // Full names, matched case-insensitively ("Washington DC" first so it wins over "Washington"); codes only in
    // upper case, so "in" and "or" are never states. A test checks that every UsStates name and code is here.
    private const string StateNames =
        "Washington +DC|District +of +Columbia|Alabama|Alaska|Arizona|Arkansas|California|Colorado|Connecticut|Delaware" // privacy:allow
        + "|Florida|Georgia|Hawaii|Idaho|Illinois|Indiana|Iowa|Kansas|Kentucky|Louisiana|Maine|Maryland|Massachusetts" // privacy:allow
        + "|Michigan|Minnesota|Mississippi|Missouri|Montana|Nebraska|Nevada|New +Hampshire|New +Jersey|New +Mexico" // privacy:allow
        + "|New +York|North +Carolina|North +Dakota|Ohio|Oklahoma|Oregon|Pennsylvania|Rhode +Island|South +Carolina" // privacy:allow
        + "|South +Dakota|Tennessee|Texas|Utah|Vermont|Virginia|Washington|West +Virginia|Wisconsin|Wyoming"; // privacy:allow
    private const string StateCodes =
        "AK|AL|AR|AZ|CA|CO|CT|DC|DE|FL|GA|HI|IA|ID|IL|IN|KS|KY|LA|MA|MD|ME|MI|MN|MO|MS|MT|NC|ND|NE|NH|NJ|NM|NV|NY|OH|OK" // privacy:allow
        + "|OR|PA|RI|SC|SD|TN|TX|UT|VA|VT|WA|WI|WV|WY"; // privacy:allow
    private const string State = $@"(?:\b(?:{StateNames})\b|(?-i:\b(?:{StateCodes})\b))";
    private const string StateList =
        $@"(?<st>{State})(?:[ \t]*(?:[,;][ \t]*(?:(?-i:and|or)\b)?|(?-i:\band\b|\bor\b)|\n-?)\s*(?<st>{State}))*";
    private const string NegationWords = @"\bnot\b|\bno longer\b|unable|cannot|can['’]t|\b\w+n['’]t\b";

    [GeneratedRegex(@"(?<![\w.])(?:U\.S\.A\.|U\.S\.|D\.C\.|St\.|e\.g\.|i\.e\.|Inc\.)", OptsI, TimeoutMs)]
    private static partial Regex Abbreviation { get; }
    [GeneratedRegex(@"^(?:[-*•·▪◦‣]+|\d{1,2}[.)])\s*", Opts, TimeoutMs)]
    private static partial Regex Bullet { get; }
    [GeneratedRegex(@"(?<=[.!?])\s+", Opts, TimeoutMs)]
    private static partial Regex SentenceSplit { get; }
    [GeneratedRegex(@"salary|pay|range|compensation|disclos|transparen|pto|benefit|bonus|equity", OptsI, TimeoutMs)]
    private static partial Regex PayOrBenefit { get; }
    [GeneratedRegex(
        @"remote[^.\n]{0,60}\b(?:anywhere in|across|throughout|within) the (?:us|u\.s\.|usa|united states)(?!\w)"
        + @"|\b(?:us|u\.s\.|united states)[- ]based remote\b"
        + @"|remote \((?:us|usa|united states)\)"
        + @"|open to candidates (?:located )?anywhere in the (?:us|u\.s\.|united states)(?!\w)",
        OptsI, TimeoutMs)]
    private static partial Regex AnyUsPhrase { get; }
    [GeneratedRegex(
        @"\b(?<verb>hire|hiring|employ|employing|reside|residing|located|live|living|based)\b(?:\s+\w+){0,3}?\s+in\s+"
        + @"(?:(?<fs>(?:one of\s+)?the following(?:\s+us)?\s+states)\s*:?\s*|the states? of\s+)?"
        + $@"(?<list>{StateList})",
        OptsI, TimeoutMs)]
    private static partial Regex VerbList { get; }
    [GeneratedRegex(
        @"\b(?:excluding|except|other than|with the exception of)\s+(?:for\s+)?(?:(?<fs>the following(?:\s+us)?\s+states)\s*:?\s*)?"
        + $@"(?<list>{StateList})",
        OptsI, TimeoutMs)]
    private static partial Regex ExclusionList { get; }
    [GeneratedRegex(@"remote|hire|hiring|employ|reside|located|eligible", OptsI, TimeoutMs)]
    private static partial Regex ExclusionContext { get; }
    // A restrictive cue or a negation counts only when chained directly to the verb, with at most three filler
    // words between ("must be located", "can currently only hire", "do not currently hire", "are unable to employ").
    // Both are matched against the text before the verb, so they end at its end.
    [GeneratedRegex(
        @"\b(?:must|only|required to|requires? (?:that )?(?:(?:you|candidates|employees) )?to|need to|needs to)"
        + @"(?:\s+(?:be|currently|presently|legally|physically|permanently|able to)){0,3}\s+\z",
        OptsI, TimeoutMs)]
    private static partial Regex RestrictiveChain { get; }
    [GeneratedRegex(
        @"(?:\bnot|\b\w+n['’]t|\bcannot|\bunable to|\bno longer)(?:\s+(?:currently|presently|able to|be|legally)){0,3}\s+\z",
        OptsI, TimeoutMs)]
    private static partial Regex NegationChain { get; }
    [GeneratedRegex(NegationWords + @"|\bexcept\b|excluding|outside of|other than|with the exception of", OptsI, TimeoutMs)]
    private static partial Regex NegationCue { get; }
    // "Based", "located" and "live" limit hiring only when the sentence is about people, not the company.
    [GeneratedRegex(@"\b(?:employees?|candidates?|applicants?|you|team members?|hires|individuals|people|residents|staff|workers?)\b", OptsI, TimeoutMs)]
    private static partial Regex PersonWord { get; }
    [GeneratedRegex($@"\G[\s,;:&/+]*(?:(?:and|or)\s+)?{State}", OptsI, TimeoutMs)]
    private static partial Regex StateAhead { get; }
    // A state name followed by a capitalized word starts a place name ("New York City"), not a state.
    [GeneratedRegex(@"\G[ \t]+\p{Lu}", Opts, TimeoutMs)]
    private static partial Regex CapitalAfter { get; }
    // "or"/"and" right after a list that took no further state ("Texas or willing to relocate") leaves it open, and
    // so do "etc.", "and more", "and others", "and other states", "among others" and "and so on".
    [GeneratedRegex(@"\G\s*,?\s*(?:etc\b\.?|among others\b|and (?:more|others|other states|so on)\b|or\b|and\b)", OptsI, TimeoutMs)]
    private static partial Regex OpenEnded { get; }
    // A negation anywhere after one of these is conditional or relative ("even when you are not", "who, at the
    // time of hire, are not"), so it is searched over the whole sentence before the negation.
    [GeneratedRegex(@"\b(?:if|when|whenever|in case|even|who|whom|whose|where|that|whether|unless|although|though)\b", OptsI, TimeoutMs)]
    private static partial Regex ConditionalWord { get; }
    // A limiter under a negation ("don't hire only in Texas", "don't hire in Texas only") widens the scope, so a negated
    // list with one between the verb and the list, or directly after the list, cannot be read.
    [GeneratedRegex(@"\b(?:only|exclusively|solely|just|purely|strictly)\b", OptsI, TimeoutMs)]
    private static partial Regex Limiter { get; }
    [GeneratedRegex(@"\G[\s,]*(?:only|exclusively|solely|just|purely|strictly)\b", OptsI, TimeoutMs)]
    private static partial Regex LimiterAfter { get; }
    // A chained negation excludes only when a named subject stands directly before it: the company ("we do not
    // currently", "this role is unable to") or the reader under a prohibition ("you must not", "candidates cannot").
    // Matched against the text before the verb, so it ends at its end.
    [GeneratedRegex(
        @"\b(?:(?:we|we['’]re|we are|this role|this position|this job|the company|our company)"
        + @"(?:\s+(?:do|does|are|is|can|will|currently|presently|legally|able to|be)){0,3}"
        + @"\s+(?:not|cannot|\w+n['’]t|unable to|no longer)"
        + @"|(?:you|candidates|applicants|employees)\s+(?:must not|cannot|can['’]t|may not))"
        + @"(?:\s+(?:currently|presently|able to|be|legally)){0,3}\s+\z",
        OptsI, TimeoutMs)]
    private static partial Regex SubjectNegation { get; }


    /// <summary>
    /// The states a remote role is open to, or closed to, read from its description; null when the text cannot tell.
    /// An excluded list decides over "anywhere in the US"; allowed and excluded lists together, or "anywhere in the US"
    /// with an allowed list, give null.
    /// </summary>
    public static RemoteScope? FromDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        try
        {
            var text = Abbreviation.Replace(DescriptionText.Normalize(description), m => m.Value.Replace(".", "", StringComparison.Ordinal));
            var allowed = new SortedSet<string>(StringComparer.Ordinal);
            var excluded = new SortedSet<string>(StringComparer.Ordinal);
            List<string> anyUsEvidence = [], allowedEvidence = [], excludedEvidence = [];
            foreach (var sentence in Sentences(text))
            {
                if (PayOrBenefit.IsMatch(sentence)) continue;
                if (ReadSentence(sentence) is not { } r) continue;
                if (r.Excluded.Count > 0) { excluded.UnionWith(r.Excluded); excludedEvidence.Add(sentence); }
                else if (r.Allowed.Count > 0) { allowed.UnionWith(r.Allowed); allowedEvidence.Add(sentence); }
                else if (r.AnyUs) anyUsEvidence.Add(sentence);
            }
            if (excluded.Count > 0 && allowed.Count > 0) return null;
            if (excluded.Count > 0) return new RemoteScope(false, [], [.. excluded], Evidence(excludedEvidence));
            if (allowed.Count > 0)
                return anyUsEvidence.Count > 0 ? null : new RemoteScope(false, [.. allowed], [], Evidence(allowedEvidence));
            return anyUsEvidence.Count > 0 ? new RemoteScope(true, [], [], Evidence(anyUsEvidence)) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    // Sentences split on . ! ? and line breaks. A line starting in lower case after one without an end mark continues
    // a wrapped sentence; a sentence ending in ":" takes the following lines while each is a state name.
    private static IEnumerable<string> Sentences(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = Bullet.Replace(raw, "");
            if (line.Length > 0 && line.Length == raw.Length && char.IsLower(line[0])
                && lines.Count > 0 && lines[^1].Length > 0 && lines[^1][^1] is not ('.' or '!' or '?' or ':'))
                lines[^1] += " " + line;
            else
                lines.Add(line);
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Length == 0) continue;
            var parts = SentenceSplit.Split(lines[i]);
            for (var p = 0; p < parts.Length; p++)
            {
                var sentence = parts[p].Trim();
                if (sentence.Length == 0) continue;
                if (p == parts.Length - 1 && sentence.EndsWith(':'))
                {
                    var sb = new StringBuilder(sentence);
                    while (i + 1 < lines.Count && StateLine(lines[i + 1]) is { } name)
                    {
                        sb.Append('\n').Append(name);
                        i++;
                    }
                    sentence = sb.ToString();
                }
                yield return sentence;
            }
        }
    }

    private static string? StateLine(string line)
    {
        var t = line.Trim().TrimEnd(',', ';', '.').Trim();
        return UsStates.TryParseName(t, out _) ? t : null;
    }

    // Null when the sentence says nothing about where, or cannot be read cleanly.
    // A verb list is excluded when a negation is chained to its verb (only with a named subject right before
    // the negation, no conditional word anywhere before it and no limiter at the list, else the sentence is null),
    // allowed when a restrictive cue is chained to its verb or the list follows "the following states", and ignored
    // otherwise. An exclusion cue right before a list
    // excludes it. Any other negation or exclusion cue in the sentence makes the sentence unreadable.
    private static (bool AnyUs, List<string> Allowed, List<string> Excluded)? ReadSentence(string s)
    {
        var person = PersonWord.IsMatch(s);
        List<string> allowed = [], excluded = [];
        var explained = new List<(int Start, int End)>();
        foreach (Match m in VerbList.Matches(s))
        {
            var verb = m.Groups["verb"].Value.ToLowerInvariant();
            if (verb is "located" or "based" or "live" or "living" && !person) continue;
            var list = m.Groups["list"];
            var before = s[..m.Index];
            var negation = NegationChain.Match(before);
            if (!negation.Success && !m.Groups["fs"].Success && !RestrictiveChain.IsMatch(before)) continue;
            if (negation.Success)
            {
                if (!SubjectNegation.IsMatch(before)) return null;
                if (ConditionalWord.IsMatch(before[..negation.Index])) return null;
                if (Limiter.IsMatch(s[m.Index..list.Index]) || LimiterAfter.IsMatch(s, list.Index + list.Length)) return null;
            }
            var codes = ReadList(s, m);
            if (codes is null) return null;
            if (negation.Success)
            {
                excluded.AddRange(codes);
                explained.Add((negation.Index, list.Index));
            }
            else allowed.AddRange(codes);
        }
        if (ExclusionContext.IsMatch(s))
        {
            foreach (Match m in ExclusionList.Matches(s))
            {
                var codes = ReadList(s, m);
                if (codes is null) return null;
                excluded.AddRange(codes);
                explained.Add((m.Index, m.Groups["list"].Index));
            }
        }
        foreach (Match c in NegationCue.Matches(s))
            if (!explained.Any(e => c.Index >= e.Start && c.Index + c.Length <= e.End)) return null;
        if (allowed.Count > 0 && excluded.Count > 0) return null;
        var anyUs = AnyUsPhrase.IsMatch(s);
        if (!anyUs && allowed.Count == 0 && excluded.Count == 0) return null;
        return (anyUs, allowed, excluded);
    }

    // The codes of a captured list: empty when it is a lone code not after "following states", null when it is a
    // city with its state, a state name starting a place name, or is followed by another state name (a list cut short).
    private static List<string>? ReadList(string s, Match m)
    {
        var entries = new List<(string Code, bool IsCode)>();
        foreach (Capture c in m.Groups["st"].Captures)
        {
            if (CapitalAfter.IsMatch(s, c.Index + c.Length)) return null;
            if (UsStates.TryParseName(c.Value, out var code)) entries.Add((code, false));
            else if (UsStates.TryParseCode(c.Value, out code)) entries.Add((code, true));
            else return null;
        }
        if (entries.Count == 1 && entries[0].IsCode && !m.Groups["fs"].Success) return [];
        for (var i = 0; i + 1 < entries.Count; i++)
        {
            var (name, next) = (entries[i], entries[i + 1]);
            if (!name.IsCode && next.IsCode && (next.Code == name.Code || (name.Code == "WA" && next.Code == "DC"))) return null;
        }
        if (StateAhead.IsMatch(s, m.Index + m.Length) || OpenEnded.IsMatch(s, m.Index + m.Length)) return null;
        return [.. entries.Select(e => e.Code)];
    }

    private static string Evidence(IEnumerable<string> sentences) =>
        Truncate(string.Join(' ', sentences.Distinct(StringComparer.Ordinal)
            .SelectMany(x => x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));

    // At most 200 characters, never splitting a surrogate pair.
    private static string Truncate(string s)
    {
        if (s.Length <= 200) return s;
        var n = char.IsHighSurrogate(s[199]) ? 199 : 200;
        return s[..n];
    }

    private static (bool AnyUs, string[] States)? ParseEntry(string entry)
    {
        var parts = new List<(string Text, bool Fused)>();
        foreach (var raw in Separators.Split(entry))
        {
            var cleaned = RemoteTerm.Replace(raw, " ").Trim();
            if (cleaned.Length == 0) continue;
            var fused = RemoteTerm.IsMatch(raw);
            parts.Add((string.Join(' ', cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), fused));
        }
        if (parts.Count == 0) return null;

        if (parts.All(p => UsWords.Contains(p.Text, StringComparer.OrdinalIgnoreCase)))
            return (true, []);

        // A city with its state ("New York, NY", "Washington, DC") names a place, not a state limit.
        for (var i = 0; i + 1 < parts.Count; i++)
        {
            if (!UsStates.TryParseName(parts[i].Text, out var nameCode)) continue;
            if (UsStates.TryParseCode(parts[i + 1].Text, out var next) && (next == nameCode || (nameCode == "WA" && next == "DC")))
                return null;
        }

        var codes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (text, fused) in parts)
        {
            if (UsStates.TryParseName(text, out var c)) codes.Add(c);
            else if (!fused && UsStates.TryParseCode(text, out c)) codes.Add(c);
            else return null;
        }
        return (false, [.. codes]);
    }
}
