using System.Globalization;
using System.Text.RegularExpressions;
using JobRadar.Core.Locations;

namespace JobRadar.Core.Facts;

/// <summary>
/// Reads pay ranges, and the places they apply to, from a job description. Conservative: text it cannot read
/// cleanly yields no range, or a range with no places, never a guess.
/// </summary>
public static partial class PayTextExtractor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);
    private const int TimeoutMs = 100;
    private const RegexOptions Opts = RegexOptions.CultureInvariant;
    private const RegexOptions OptsI = Opts | RegexOptions.IgnoreCase;

    private const string Currency = @"US\$|CA\$|C\$|USD|CAD|EUR|GBP|AUD|\$|€|£";
    private const string Number = @"\d{1,3}(?:,\d{3})+(?:\.\d{1,2})?|\d+(?:\.\d+)?";

    // Ranges (rule 2). A number right after a tier or level word is never an amount.
    [GeneratedRegex(
        @"(?<![\w.,$€£])(?<!(?i:\b(?:tier|zone|level|grade|band|L|IC)) ?)"
        + $@"(?<c1>{Currency})? ?(?<n1>{Number})(?![,.]?\d)(?<k1>[kK])?"
        + @"(?: *- *| +(?i:to) +)"
        + $@"(?<c2>{Currency})? ?(?<n2>{Number})(?![,.]?\d)(?<k2>[kK])?(?!\w)"
        + @"(?: ?(?<code>USD|CAD|EUR|GBP|AUD)\b)?",
        Opts, TimeoutMs)]
    private static partial Regex Range { get; }
    [GeneratedRegex(@"\G ?(?:MM|M|B|(?i:million|billion))\b", Opts, TimeoutMs)]
    private static partial Regex Disqualifier { get; }
    [GeneratedRegex(@"\G[ ,]*(?:per hour|an hour|hourly|/ ?hr\b|/ ?hour\b)", OptsI, TimeoutMs)]
    private static partial Regex HourFollows { get; }

    // Pay candidate gate (rule 3).
    [GeneratedRegex(
        @"\b(?:salary|salaries|pay|compensation|base|wages?|range|hourly|annual|per year|per hour|ote|on-target)\b|/ ?yr\b|/ ?hr\b",
        OptsI, TimeoutMs)]
    private static partial Regex PayWord { get; }
    [GeneratedRegex(
        @"\b(?:bonus\w*|sign-on|signing|equity|stock|rsus?|stipends?|budgets?|revenue|deals?|arr|funding|raised|reimburs\w*|relocation|allowances?|401|tuition)\b",
        OptsI, TimeoutMs)]
    private static partial Regex NonBaseWord { get; }
    [GeneratedRegex(@"\b(?:salary|salaries|base|pay|wages?|compensation)\b", OptsI, TimeoutMs)]
    private static partial Regex BasePayWord { get; }
    [GeneratedRegex(@"\btotal (?:compensation|rewards)\b", OptsI, TimeoutMs)]
    private static partial Regex TotalComp { get; }

    // Currency and period (rules 4 and 5).
    [GeneratedRegex(@"\b(?:canada|canadian|CAD)\b", OptsI, TimeoutMs)]
    private static partial Regex Canada { get; }
    [GeneratedRegex(@"\bper hour\b|/ ?hr\b|\ban hour\b|(?<!non-)\bhourly\b", OptsI, TimeoutMs)]
    private static partial Regex HourPeriod { get; }
    [GeneratedRegex(@"\b(?:month|monthly|week|weekly|day|daily|bi-weekly)\b|/ ?mo\b", OptsI, TimeoutMs)]
    private static partial Regex OtherPeriod { get; }
    // Explicit rates only: "12-month contract" or "first day" never make an amount monthly or daily.
    [GeneratedRegex(@"\bbi-?weekly\b|\bsemi-?monthly\b|\bevery (?:two|2) weeks\b", OptsI, TimeoutMs)]
    private static partial Regex BiWeekly { get; }
    [GeneratedRegex(@"\b(?:per|a|an|each|every) month\b|/ ?(?:mo|month)\b|\bmonthly\b", OptsI, TimeoutMs)]
    private static partial Regex MonthRate { get; }
    [GeneratedRegex(@"\b(?:per|a|each|every) week\b|/ ?(?:wk|week)\b|\bweekly\b", OptsI, TimeoutMs)]
    private static partial Regex WeekRate { get; }
    [GeneratedRegex(@"\b(?:per|a|each|every) day\b|/ ?day\b|\bdaily\b", OptsI, TimeoutMs)]
    private static partial Regex DayRate { get; }

    // Single figures: a currency-marked amount, and the words that make it a minimum or a maximum (from BandParser).
    [GeneratedRegex(
        @"(?<![\w.,$€£])(?<!(?i:\b(?:tier|zone|level|grade|band|L|IC)) ?)"
        + $@"(?<c>{Currency}) ?(?<n>{Number})(?![,.]?\d)(?<k>[kK])?(?!\w)",
        Opts, TimeoutMs)]
    private static partial Regex Single { get; }
    // A minimum or maximum word anywhere before the figure in its sentence ("The maximum salary is $X").
    [GeneratedRegex(@"\b(?:from|starting|starts|start|minimum|min|at least)\b", OptsI, TimeoutMs)]
    private static partial Regex MinWord { get; }
    [GeneratedRegex(@"\b(?:up to|maximum|max)\b", OptsI, TimeoutMs)]
    private static partial Regex MaxWord { get; }
    [GeneratedRegex(@"\G(?: ?/ ?(?:yr|year|hr|hour))?(?:\+|\s+(?:and (?:up|above)|or (?:more|above|higher))\b)", OptsI, TimeoutMs)]
    private static partial Regex AtLeastAfter { get; }
    // A pay noun bound to the figure: the noun (perhaps "for this role"), a connector, then the figure ...
    [GeneratedRegex(
        @"\b(?:base salary|base pay|salary|pay rate|compensation|wages?)(?: (?:for|of|in) (?:this|the) (?:role|position|job))?"
        + @"\s*(?:is|of|:|=|starts at|starting at|starts from|from|up to|is up to|of up to|ranges from|will be|is from)\s*(?:approximately |about |~ ?)?$"
        // A rate with its period ("a maximum monthly rate of ~$X"); a bare "rate" never counts.
        + @"|\b(?:hourly|weekly|monthly|annual|yearly|daily|pay|salary) rate(?: (?:is|of|:|=|up to|of up to))\s*(?:approximately |about |~ ?)?$",
        OptsI, TimeoutMs)]
    private static partial Regex PayNounBefore { get; }
    // ... or the figure followed by "salary" or "base salary" ("$135,000 base salary").
    [GeneratedRegex(@"\G(?:\s*(?:per year|a year|annually|/ ?(?:yr|year)))?\s+(?:annual\s+)?(?:base salary|base pay|salary)\b", OptsI, TimeoutMs)]
    private static partial Regex SalaryAfter { get; }
    // Money that is not the hire's pay, anywhere in a single figure's sentence (or a board summary).
    [GeneratedRegex(
        @"\b(?:bonus\w*|sign-on|signing|equity|stock|rsus?|stipends?|budgets?|revenue|deals?|arr|funding|raised|reimburs\w*|relocation"
        + @"|allowances?|401|tuition|benefits?|referrals?|quotas?|claims?|debts?|spends?|spending|spent|customers?|clients?)\b",
        OptsI, TimeoutMs)]
    private static partial Regex SingleNonBase { get; }

    // Pay extras, read only on a kept range's line and the next line.
    [GeneratedRegex(@"\b(?:sign[- ]on|signing|hiring) bonus(?:es)?\b", OptsI, TimeoutMs)]
    private static partial Regex SigningBonus { get; }
    [GeneratedRegex(@"\bbonus(?:es)?\b(?! points?\b)", OptsI, TimeoutMs)]
    private static partial Regex BonusWord { get; }
    [GeneratedRegex(@"\bcommissions?\b", OptsI, TimeoutMs)]
    private static partial Regex CommissionWord { get; }
    [GeneratedRegex(@"\b(?:equity|rsus?|restricted stock(?: units?)?|stock options?|stock grants?|stock awards?)\b", OptsI, TimeoutMs)]
    private static partial Regex EquityWord { get; }
    [GeneratedRegex(@"(?<p>\d{1,3}(?:\.\d+)?) ?%[^.\n%]{0,30}?\bbonus|\bbonus[^.\n%]{0,40}?(?<p>\d{1,3}(?:\.\d+)?) ?%", OptsI, TimeoutMs)]
    private static partial Regex BonusPercent { get; }
    [GeneratedRegex(@"\bper year\b|/ ?yr\b|\bannual\b|\bannually\b|\bper annum\b", OptsI, TimeoutMs)]
    private static partial Regex YearPeriod { get; }
    [GeneratedRegex(@"\.(?:\s|$)", Opts, TimeoutMs)]
    private static partial Regex SentenceEnd { get; }

    // Kind (rule 7).
    [GeneratedRegex(@"\b(?:OTE|on[- ]target|commission|variable comp)\b", OptsI, TimeoutMs)]
    private static partial Regex OteWord { get; }
    [GeneratedRegex(
        @"\b(?:L\d|IC\d|level|grade|band|senior|staff|principal|junior|associate|lead|(?-i:I{1,3}|IV))\b", OptsI, TimeoutMs)]
    private static partial Regex LevelWord { get; }

    // Places (rules 8 to 10). The first catch-all alternative also takes "all other" so nothing of the phrase is left.
    [GeneratedRegex(
        @"\b(?:(?:all |any )?other (?:us |u\.s\. )?(?:locations|cities|states|markets|areas)\b|all other\b|any other\b|everywhere else\b"
        + @"|rest of (?:the )?(?:us\b|u\.s\.|united states\b|country\b)|remaining\b|nationwide\b|national\b"
        + @"|all (?:us |u\.s\. )?locations\b|any (?:us )?location\b)",
        OptsI, TimeoutMs)]
    private static partial Regex CatchAll { get; }
    [GeneratedRegex(@"\b(?:examples?|e\.g\.|such as|including|like)(?!\w)", OptsI, TimeoutMs)]
    private static partial Regex Examples { get; }
    // Shared with LocalPay, where a place that is only a tier name names nowhere.
    // "Metro", "area", "location", "group" and "market" are tier words only before a number or a single letter
    // ("Metro 1", "Area B", "Location 1", "Geo Group 2", "Market A"; "Metro DC" is a place).
    [GeneratedRegex(
        @"\b(?:(?i:tier|zone|band|region|geo) ?[A-Z0-9]{1,2}|(?i:metro|area|location|geo group|group|market) ?(?:\d{1,2}|[A-Z]))\b",
        Opts, TimeoutMs)]
    internal static partial Regex TierName { get; }
    [GeneratedRegex(
        @"(?<!\w)(?:(?i:pay|salary|base|range|annual|annualized|compensation|target|hiring|expected|starting|new hire|for|this|the|role"
        + @"|position|employees|candidates|usd|us|u\.s\.|united states|any location|located|based)|[Ii]s|[Oo]f|[Oo]ur|[Ii]n|[Aa]t)(?!\w)",
        Opts, TimeoutMs)]
    private static partial Regex Vocabulary { get; }
    [GeneratedRegex(@";| and | or |/", Opts, TimeoutMs)]
    private static partial Regex PlaceSplit { get; }
    [GeneratedRegex(@"\p{L}", Opts, TimeoutMs)]
    private static partial Regex Letter { get; }
    [GeneratedRegex(@"\d", Opts, TimeoutMs)]
    private static partial Regex Digit { get; }
    [GeneratedRegex(@"\s+", Opts, TimeoutMs)]
    private static partial Regex Collapse { get; }
    [GeneratedRegex(@"\G ?\((?<p>[^()\n]{1,120})\)", Opts, TimeoutMs)]
    private static partial Regex TrailingParen { get; }
    // A trailing parenthetical with any of these words is about the pay or the job, not a place list.
    [GeneratedRegex(
        @"\b(?:per|year|yearly|annual\w*|hour\w*|month\w*|week\w*|daily|doe|depend\w*|experience|commensurate|qualifications?"
        + @"|skills|exempt|non-exempt|full[- ]time|part[- ]time|gross|before|taxes|negotiable|estimated|approx\w*|plus|benefits"
        + @"|salary|salaries|base|pay|wages?|compensation|range|ote|bonus\w*|equity|stock|remote|hybrid|on-?site|in-office|office)\b",
        OptsI, TimeoutMs)]
    private static partial Regex NotPlaceParen { get; }
    [GeneratedRegex(
        @"based (?:up)?on (?:the )?(?<place>[^.\n]+?) (?:labor |labour )?market", OptsI, TimeoutMs)]
    private static partial Regex MarketAnchor { get; }

    private static readonly char[] TrimChars = [' ', '\t', '(', ')', '[', ']', '{', '}', ':', ';', ',', '.', '-', '=', '*', '|', '"', '\'', '!', '?', '&', '+'];

    private sealed record Raw(int Start, int End, double Min, double Max, string? Code, string? Marker);

    /// <summary>The pay ranges in <paramref name="description"/>; only pay candidates are returned. May throw <see cref="RegexMatchTimeoutException"/>.</summary>
    public static IReadOnlyList<PayRange> Extract(string description) => Read(description).Ranges;

    /// <summary>
    /// The pay ranges and single figures in <paramref name="description"/> (ranges first, in order), and the bonus,
    /// commission and equity mentions on their lines. May throw <see cref="RegexMatchTimeoutException"/>.
    /// </summary>
    public static (IReadOnlyList<PayRange> Ranges, IReadOnlyList<PayMention> Extras) Read(string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return ([], []);
        var text = DescriptionText.Normalize(description); // rule 1
        var raws = FindRanges(text);

        var lines = text.Split('\n');
        var lineStarts = new int[lines.Length];
        for (int i = 1; i < lines.Length; i++) lineStarts[i] = lineStarts[i - 1] + lines[i - 1].Length + 1;
        var lineHasRange = new bool[lines.Length];
        foreach (var r in raws)
            for (int l = LineOf(lineStarts, r.Start); l < lines.Length && lineStarts[l] < r.End; l++) lineHasRange[l] = true;
        var definitions = new Dictionary<string, string?>(StringComparer.Ordinal);

        var kept = new List<(PayRange Range, string LevelKey, bool Ote, bool NotBase)>();
        var payLines = new SortedSet<int>();
        var lastKept = -1;
        for (int i = 0; i < raws.Count; i++)
        {
            var r = raws[i];
            var line = LineOf(lineStarts, r.Start);
            var lineStart = lineStarts[line];
            var lineEnd = lineStart + lines[line].Length;
            var nextOnLine = i + 1 < raws.Count && raws[i + 1].Start < lineEnd ? raws[i + 1].Start : -1;

            var (label, heading, fromPreviousLine) = LabelFor(text, raws, i, lineStart, lines, lineHasRange, line);
            var match = text[r.Start..r.End];
            var afterLine = text[r.End..(nextOnLine >= 0 ? nextOnLine : lineEnd)];
            var se = SentenceEnd.Match(afterLine);
            var afterSentence = se.Success ? afterLine[..se.Index] : afterLine;

            // Rule 3. Non-base words in the label or match always disqualify. After the match they describe extra
            // pay only when a base-pay word (salary, base, pay, wage, compensation) is on the range's own line before
            // the range; otherwise they disqualify too.
            var head = label + " " + match;
            var sameLineHead = fromPreviousLine ? match : head;
            var gateText = head + " " + afterSentence;
            var notBase = TotalComp.IsMatch(label);
            var tierOnly = IsTierOnly(label, out var tier);
            var levelKey = LevelKey(label);
            var own = ReducePlaces(label);
            // "Level 3: $a - $b Level 4: $c - $d": a level or tier label running on in the same sentence right after a
            // kept pay range takes that range's pay word.
            var runsOn = lastKept >= 0 && lastKept == i - 1 && LineOf(lineStarts, raws[lastKept].Start) == line
                && !SentenceEnd.IsMatch(text[raws[lastKept].End..r.Start])
                && (levelKey.Length > 0 || tierOnly);
            if (!notBase)
            {
                if (NonBaseWord.IsMatch(head)) continue;
                if (!BasePayWord.IsMatch(sameLineHead) && !runsOn && NonBaseWord.IsMatch(afterSentence)) continue;
                // A "Name:" or "Name -" heading without a pay word counts only when it names a place, a tier or a level.
                var isHeading = heading && Letter.IsMatch(label) && (label.TrimEnd().EndsWith(':') || label.TrimEnd().EndsWith('-'))
                    && (own.Places.Count > 0 || own.CatchAll || tierOnly || levelKey.Length > 0);
                if (!PayWord.IsMatch(gateText) && !isHeading && !runsOn) continue;
            }

            // Rule 4.
            var currency = r.Code ?? r.Marker switch
            {
                "US$" or "USD" => "USD",
                "CA$" or "C$" or "CAD" => "CAD",
                "€" or "EUR" => "EUR",
                "£" or "GBP" => "GBP",
                "AUD" => "AUD",
                _ => Canada.IsMatch(label) ? "CAD" : "USD",
            };

            // Rule 5. An explicit year marker wins over other periods; amounts of 1,000 or more are never hourly.
            var period = PeriodOf(label + " " + afterSentence, r.Min, r.Max);

            // Rule 7 (OTE).
            var ote = OteWord.IsMatch(label) || (nextOnLine < 0 && OteWord.IsMatch(afterLine));

            // Rules 8 and 9.
            var (places, catchAll, examples) = own;
            string? definition = null;
            if (tierOnly)
            {
                if (!definitions.TryGetValue(tier, out definition))
                    definitions[tier] = definition = TierDefinition(lines, lineHasRange, tier);
                (places, catchAll, examples) = definition is null ? ([], false, false) : ReducePlaces(definition);
            }
            if (places.Count == 0 && !catchAll)
            {
                // A parenthetical right after the range: a catch-all ("(all other locations)"), or, when the label named
                // no place and it reads only as places ("(New York City)", not "(per year)" or "(DOE)"), the range's places.
                // Those places are weak (marked as examples): they can select a metro or home-state tier but never let a
                // catch-all decide, since "(cash)" or "(Software Engineer)" read the same way. After a tier name they are
                // added to it, so the tier name still blocks the catch-all.
                var paren = TrailingParen.Match(text, r.End);
                if (paren.Success)
                {
                    var inner = paren.Groups["p"].Value;
                    var p = ReducePlaces(inner);
                    if (p.CatchAll) (places, catchAll, examples) = ([], true, p.Examples);
                    else if (p.Places.Count > 0 && !NotPlaceParen.IsMatch(inner) && !Digit.IsMatch(inner))
                        (places, examples) = (tierOnly ? [tier, .. p.Places] : p.Places, true);
                }
            }
            // No definition, or one that reduces to nothing: the tier name itself is the place.
            if (tierOnly && places.Count == 0 && !catchAll) places = [tier];
            // Rule 10.
            if (places.Count == 0 && !catchAll)
            {
                var window = text.Substring(r.End, Math.Min(text.Length - r.End, 300 + 120));
                var a = MarketAnchor.Match(window);
                if (a.Success && a.Index <= 300)
                {
                    var place = a.Groups["place"].Value.Trim(TrimChars);
                    if (Letter.IsMatch(place) && !Digit.IsMatch(place)) places = [place];
                }
            }

            var finalLabel = label.Trim();
            if (finalLabel.Length > 200) finalLabel = finalLabel[^200..];
            var range = new PayRange(r.Min, r.Max, currency, period, places, catchAll, examples, PayKind.Base, finalLabel);
            kept.Add((range, levelKey, ote, notBase));
            if (!notBase) payLines.Add(line);
            lastKept = i;
        }

        // Rule 7 (levels): only when at least two ranges carry different level labels.
        var levelKeys = kept.Where(k => k.LevelKey.Length > 0).Select(k => k.LevelKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var result = new List<PayRange>(kept.Count);
        foreach (var k in kept)
        {
            var kind = k.Ote ? PayKind.Ote
                : levelKeys >= 2 && k.LevelKey.Length > 0 ? PayKind.Level
                : k.NotBase ? PayKind.NotBase
                : PayKind.Base;
            result.Add(k.Range with { Kind = kind });
        }
        foreach (var (single, line) in Singles(lines, lineStarts, raws))
        {
            result.Add(single);
            payLines.Add(line);
        }
        return (result, Extras(lines, lineHasRange, payLines));
    }

    // Rule 5: the period of an amount from the words around it. An explicit year marker wins over other periods; amounts
    // of 1,000 or more are never hourly. A month or week needs an explicit rate ("per month", "/mo", "weekly") and an
    // amount that fits it; a day is read as a day (never converted); other period words stay OTHER.
    private static string PeriodOf(string text, double min, double max)
    {
        if (max < 1000 && HourPeriod.IsMatch(text)) return "HOUR";
        if (YearPeriod.IsMatch(text)) return "YEAR";
        if (BiWeekly.IsMatch(text)) return "OTHER";
        if (MonthRate.IsMatch(text)) return max < 50_000 ? "MONTH" : "OTHER";
        if (WeekRate.IsMatch(text)) return max < 15_000 ? "WEEK" : "OTHER";
        if (DayRate.IsMatch(text)) return "DAY";
        if (OtherPeriod.IsMatch(text)) return "OTHER";
        return min < 500 && max < 500 ? "HOUR" : "YEAR";
    }

    /// <summary>
    /// Single figures (rule 11): a currency-marked amount of four or more digits (or with a k), alone in its sentence, on a
    /// line with no range and at most 50 figures, with a pay noun bound to it ("salary is", "base pay up to", "compensation:",
    /// or "$X base salary"; bare "pay" or "base" never), no word for other money and no "total compensation" in the
    /// sentence, that reads as a plausible yearly amount. A minimum word ("starting", "from", "minimum") or maximum word
    /// ("up to", "maximum") anywhere before it in the sentence makes it a minimum or maximum (the later one wins); else "+",
    /// "and up" after it make it a minimum; otherwise it is the pay. Never placed. Each comes with its line.
    /// </summary>
    private static List<(PayRange Range, int Line)> Singles(string[] lines, int[] lineStarts, List<Raw> raws)
    {
        var found = new List<(PayRange, int)>();
        for (int l = 0; l < lines.Length; l++)
        {
            var line = lines[l];
            var matches = FirstMatches(line);
            if (matches is null || matches.Count == 0) continue;
            // The ranges on this line, in line positions: a sentence that holds one is left to the range.
            var lineStart = lineStarts[l];
            var ranges = raws.Where(r => r.End > lineStart && r.Start < lineStart + line.Length)
                .Select(r => (Start: r.Start - lineStart, End: r.End - lineStart)).ToList();
            // Each sentence of the line once, and the figures in it; a sentence with more than one figure is skipped.
            foreach (var (start, end) in Sentences(line))
            {
                if (ranges.Any(r => r.Start < end && r.End > start)) continue;
                var inSentence = matches.Where(m => m.Index >= start && m.Index < end).ToList();
                if (inSentence.Count != 1) continue;
                if (ReadSingle(line, start, end, inSentence[0]) is { } single) found.Add((single, l));
            }
        }
        return found;
    }

    // At most MaxFiguresPerLine figures; null for a line with more (a table or a list of numbers, never one salary).
    private const int MaxFiguresPerLine = 50;

    private static List<Match>? FirstMatches(string line)
    {
        var list = new List<Match>();
        for (var m = Single.Match(line); m.Success; m = m.NextMatch())
        {
            if (list.Count == MaxFiguresPerLine) return null;
            list.Add(m);
        }
        return list;
    }

    // The sentences of a line, in one pass: a ". " ends one unless it closes a short capitalised abbreviation (D.C., St.).
    // Also ". ", "! " or "? ", and a period run straight into a capital ("$135,000.Benefits"), as pasted text often has.
    private static List<(int Start, int End)> Sentences(string line)
    {
        var list = new List<(int, int)>();
        var start = 0;
        for (var i = 0; i < line.Length - 1; i++)
        {
            var c = line[i];
            var next = line[i + 1];
            var ends = (c is '.' or '!' or '?' && next == ' ') || (c == '.' && char.IsUpper(next) && i > 0 && !char.IsLetter(line[i - 1]));
            if (!ends || (c == '.' && next == ' ' && IsAbbreviationPeriod(line, i))) continue;
            list.Add((start, i + 1));
            start = next == ' ' ? i + 2 : i + 1;
        }
        if (start < line.Length) list.Add((start, line.Length));
        return list;
    }

    // One figure in its sentence, when a pay noun is bound to it and nothing in the sentence says it is other money.
    private static PayRange? ReadSingle(string line, int start, int end, Match m)
    {
        var sentence = line[start..end];
        var n = m.Groups["n"].Value;
        var k = m.Groups["k"].Success;
        if (!k && IntegerDigits(n) < 4) return null;
        if (IsYear(n, k) || Disqualifier.IsMatch(line, m.Index + m.Length)) return null;
        if (SingleNonBase.IsMatch(sentence) || TotalComp.IsMatch(sentence)) return null;
        var before = line[start..m.Index];
        if (!PayNounBefore.IsMatch(before) && !SalaryAfter.IsMatch(line, m.Index + m.Length)) return null;
        var v = Parse(n) * (k ? 1000 : 1);
        var period = PeriodOf(sentence, v, v);
        var factor = period switch { "YEAR" => 1d, "MONTH" => 12d, "WEEK" => 52d, _ => 0d };
        if (factor == 0 || v * factor < Salary.BandParser.MinPlausibleAnnual || v * factor > Salary.BandParser.MaxPlausibleAnnual) return null;
        var currency = m.Groups["c"].Value switch
        {
            "US$" or "USD" => "USD",
            "CA$" or "C$" or "CAD" => "CAD",
            "€" or "EUR" => "EUR",
            "£" or "GBP" => "GBP",
            "AUD" => "AUD",
            _ => Canada.IsMatch(sentence) ? "CAD" : "USD",
        };
        var label = sentence.Trim();
        if (label.Length > 200) label = label[..200];
        var kind = OteWord.IsMatch(sentence) ? PayKind.Ote : PayKind.Base;
        return new PayRange(v, v, currency, period, [], false, false, kind, label) { Bound = BoundOf(before, line, m.Index + m.Length) };
    }

    // The last minimum or maximum word before the figure ("The maximum salary is", "starting at") decides; else "+",
    // "and up" or "or more" after it make it a minimum; else it is the pay.
    private static Pay.PayBound BoundOf(string before, string line, int after)
    {
        var min = MinWord.Matches(before).LastOrDefault();
        var max = MaxWord.Matches(before).LastOrDefault();
        if (min is not null || max is not null)
            return (min?.Index ?? -1) > (max?.Index ?? -1) ? Pay.PayBound.Minimum : Pay.PayBound.Maximum;
        return AtLeastAfter.IsMatch(line, after) ? Pay.PayBound.Minimum : Pay.PayBound.Exact;
    }

    /// <summary>
    /// A board's salary summary, read as pay (it is pay by definition, so no pay word is needed): its one range, or its one
    /// figure (a minimum or maximum by the words before it), with the period its words give. Null when it holds no figure,
    /// more than one range or figure, or a word for other pay anywhere (bonus, equity, stipend and the like). May throw
    /// <see cref="RegexMatchTimeoutException"/>.
    /// </summary>
    public static PayRange? ReadSummary(string summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return null;
        var text = Collapse.Replace(DescriptionText.Normalize(summary), " ").Trim();
        if (text.Length > 300 || SingleNonBase.IsMatch(text) || TotalComp.IsMatch(text)) return null;
        var raws = FindRanges(text);
        string? currency;
        if (raws.Count > 1) return null;
        if (raws.Count == 1)
        {
            var r = raws[0];
            currency = r.Code ?? CurrencyOf(r.Marker, text);
            var label = text.Length > 200 ? text[..200] : text;
            return new PayRange(r.Min, r.Max, currency, PeriodOf(text, r.Min, r.Max), [], false, false, PayKind.Base, label);
        }
        var matches = FirstMatches(text);
        if (matches is not { Count: 1 }) return null;
        var m = matches[0];
        var n = m.Groups["n"].Value;
        var k = m.Groups["k"].Success;
        if (IsYear(n, k) || Disqualifier.IsMatch(text, m.Index + m.Length)) return null;
        var v = Parse(n) * (k ? 1000 : 1);
        if (v <= 0) return null;
        currency = CurrencyOf(m.Groups["c"].Value, text);
        var period = PeriodOf(text, v, v);
        return new PayRange(v, v, currency, period, [], false, false, PayKind.Base, text.Length > 200 ? text[..200] : text)
        {
            Bound = BoundOf(text[..m.Index], text, m.Index + m.Length),
        };
    }

    private static string CurrencyOf(string? marker, string text) => marker switch
    {
        "US$" or "USD" => "USD",
        "CA$" or "C$" or "CAD" => "CAD",
        "€" or "EUR" => "EUR",
        "£" or "GBP" => "GBP",
        "AUD" => "AUD",
        _ => Canada.IsMatch(text) ? "CAD" : "USD",
    };

    /// <summary>
    /// The pay extras on the lines that hold kept pay (and the next non-empty line, when it holds no range): a sign-on
    /// bonus, another bonus (an annual bonus, with its percent when stated; "bonus points" is not one), a commission and
    /// equity (equity, RSUs, stock options or grants). Presence only; never the whole posting.
    /// </summary>
    private static List<PayMention> Extras(string[] lines, bool[] lineHasRange, SortedSet<int> payLines)
    {
        var window = new List<string>();
        foreach (var l in payLines)
        {
            window.Add(lines[l]);
            for (var next = l + 1; next < lines.Length; next++)
            {
                if (lines[next].Trim().Length == 0) continue;
                if (!lineHasRange[next] && !payLines.Contains(next)) window.Add(lines[next]);
                break;
            }
        }
        var text = string.Join("\n", window);
        var found = new List<PayMention>();
        if (text.Length == 0) return found;
        if (SigningBonus.IsMatch(text)) found.Add(new PayMention(Pay.PayExtra.SigningBonus, null));
        var rest = SigningBonus.Replace(text, " ");
        if (BonusWord.IsMatch(rest))
        {
            var p = BonusPercent.Match(rest);
            double? percent = p.Success && double.TryParse(p.Groups["p"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v is > 0 and <= 100
                ? v : null;
            found.Add(new PayMention(Pay.PayExtra.AnnualBonus, percent));
        }
        if (CommissionWord.IsMatch(text)) found.Add(new PayMention(Pay.PayExtra.Commission, null));
        if (EquityWord.IsMatch(text)) found.Add(new PayMention(Pay.PayExtra.Equity, null));
        return found;
    }

    // A line with more currency marks than this is a table or a list of numbers, never a pay statement: it is not read,
    // which also keeps the reading linear on a long line of figures.
    private const int MaxCurrencyMarksPerLine = 200;

    // Ranges never span lines, so each line is searched on its own.
    private static List<Raw> FindRanges(string text)
    {
        var raws = new List<Raw>();
        var lineStart = 0;
        while (lineStart <= text.Length)
        {
            var nl = text.IndexOf('\n', lineStart);
            var lineEnd = nl < 0 ? text.Length : nl;
            if (lineEnd > lineStart && CurrencyMarks(text, lineStart, lineEnd) <= MaxCurrencyMarksPerLine)
            {
                // The line is searched as its own string from an offset, so a retry inside a figure ("$164,382 - $162,150"
                // after the first try is rejected) still sees the digits before it and cannot start mid-number.
                var line = text[lineStart..lineEnd];
                var pos = 0;
                while (pos < line.Length)
                {
                    var m = Range.Match(line, pos);
                    if (!m.Success) break;
                    var raw = Read(text, m, lineStart);
                    if (raw is null) { pos = m.Index + 1; continue; }
                    raws.Add(raw);
                    pos = m.Index + m.Length;
                }
            }
            if (nl < 0) break;
            lineStart = nl + 1;
        }
        return raws;
    }

    private static int CurrencyMarks(string text, int start, int end)
    {
        var n = 0;
        for (var i = start; i < end; i++)
            if (text[i] is '$' or '€' or '£') n++;
        return n;
    }

    // Rule 2: same magnitude on both sides, a currency marker, no millions.
    // m was matched on the line starting at offset in text; the checks after the range read the whole text.
    private static Raw? Read(string text, Match m, int offset)
    {
        var c1 = m.Groups["c1"]; var c2 = m.Groups["c2"];
        if (!c1.Success && !c2.Success) return null;

        var n1 = m.Groups["n1"].Value; var n2 = m.Groups["n2"].Value;
        var k1 = m.Groups["k1"].Success; var k2 = m.Groups["k2"].Success;
        if (IsYear(n1, k1) || IsYear(n2, k2)) return null;

        var amountEnd = offset + (k2 ? m.Groups["k2"].Index + 1 : m.Groups["n2"].Index + n2.Length);
        if (Disqualifier.IsMatch(text, amountEnd)) return null;

        var v1 = Parse(n1); var v2 = Parse(n2);
        // A k on one side applies to the other when the other is under 1,000.
        if (k2 && !k1 && v1 < 1000 && !n1.Contains(',')) k1 = true;
        else if (k1 && !k2 && v2 < 1000 && !n2.Contains(',')) k2 = true;
        if (k1) v1 *= 1000;
        if (k2) v2 *= 1000;
        var big1 = k1 || IntegerDigits(n1) >= 4;
        var big2 = k2 || IntegerDigits(n2) >= 4;
        if (!(big1 && big2))
        {
            var smallHourly = !k1 && !k2 && v1 < 500 && v2 < 500 && HourFollows.IsMatch(text, offset + m.Index + m.Length);
            if (!smallHourly) return null;
        }
        if (v1 <= 0 || v2 <= 0) return null;
        // A range written high to low ("$164,382 - $162,150") is the same range.
        if (v1 > v2) (v1, v2) = (v2, v1);

        var code = m.Groups["code"].Success ? m.Groups["code"].Value : null;
        var marker = c1.Success ? c1.Value : c2.Value;
        return new Raw(offset + m.Index, offset + m.Index + m.Length, v1, v2, code, marker);
    }

    private static bool IsYear(string n, bool k) =>
        !k && n.Length == 4 && n.All(char.IsAsciiDigit) && int.Parse(n, CultureInfo.InvariantCulture) is >= 1990 and <= 2099;

    private static double Parse(string n) => double.Parse(n.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static int IntegerDigits(string n)
    {
        var dot = n.IndexOf('.');
        var whole = dot >= 0 ? n[..dot] : n;
        return whole.Count(char.IsAsciiDigit);
    }

    private static int LineOf(int[] lineStarts, int index)
    {
        var i = Array.BinarySearch(lineStarts, index);
        return i >= 0 ? i : ~i - 1;
    }

    // Rule 6. "heading" says the label is the whole line or sentence before the range (not cut, not after another range);
    // "fromPreviousLine" says it was inherited from a heading line above the range.
    private static (string Label, bool Heading, bool FromPreviousLine) LabelFor(string text, List<Raw> raws, int i, int lineStart, string[] lines, bool[] lineHasRange, int line)
    {
        var r = raws[i];
        var segStart = lineStart;
        var afterRange = false;
        if (i > 0 && raws[i - 1].End > lineStart) { segStart = raws[i - 1].End; afterRange = true; }
        var seg = text[segStart..r.Start];
        var se = LastSentenceEnd(seg);
        if (se >= 0) { seg = seg[(se + 2)..]; afterRange = false; }
        var heading = !afterRange;
        if (seg.Length > 80) { seg = seg[^80..]; heading = false; }

        if (seg.Trim(TrimChars).Length > 0 && (Letter.IsMatch(seg) || Digit.IsMatch(seg))) return (seg, heading, false);
        if (afterRange) return ("", false, false);

        // Empty or punctuation only: the previous non-empty line, unless it holds a range itself.
        for (int l = line - 1; l >= 0; l--)
        {
            var prev = lines[l].Trim();
            if (prev.Length == 0) continue;
            if (lineHasRange[l]) return ("", false, false);
            if (prev.Length > 200) prev = prev[^200..];
            return (prev, prev.EndsWith(':'), true);
        }
        return ("", false, false);
    }

    // The index of the last ". " that ends a sentence; a period closing a one- or two-letter capitalized
    // abbreviation token (D.C., St., Ft., U.S.) does not.
    private static int LastSentenceEnd(string seg)
    {
        var at = seg.Length;
        while (at > 0)
        {
            var dot = seg.LastIndexOf(". ", at - 1, StringComparison.Ordinal);
            if (dot < 0) return -1;
            if (!IsAbbreviationPeriod(seg, dot)) return dot;
            at = dot;
        }
        return -1;
    }

    private static bool IsAbbreviationPeriod(string s, int dot)
    {
        var start = dot;
        while (start > 0 && char.IsLetter(s[start - 1])) start--;
        var len = dot - start;
        if (len is < 1 or > 2 || !char.IsUpper(s[start])) return false;
        return start == 0 || s[start - 1] is ' ' or '.' or '(' or ',';
    }

    private static bool IsTierOnly(string label, out string tier)
    {
        tier = "";
        var m = TierName.Match(label);
        if (!m.Success) return false;
        var rest = Vocabulary.Replace(label.Remove(m.Index, m.Length), " ");
        if (rest.Trim(TrimChars).Trim().Length > 0) return false;
        tier = m.Value;
        return true;
    }

    // Rule 9: a line holding no range that starts with exactly this tier name and then -, :, = or "includes".
    private static string? TierDefinition(string[] lines, bool[] lineHasRange, string tier)
    {
        var def = new Regex(@"^" + Regex.Escape(tier) + @" ?(?:-|:|=|includes\b) ?(?<rest>.*)$", Opts, Timeout);
        for (int l = 0; l < lines.Length; l++)
        {
            if (lineHasRange[l] || !lines[l].StartsWith(tier, StringComparison.Ordinal)) continue;
            var m = def.Match(lines[l]);
            if (m.Success) return m.Groups["rest"].Value;
        }
        return null;
    }

    // Rule 8.
    internal static (IReadOnlyList<string> Places, bool CatchAll, bool Examples) ReducePlaces(string label)
    {
        var catchAll = CatchAll.IsMatch(label);
        var examples = Examples.IsMatch(label);
        var s = CatchAll.Replace(label, " ");
        s = Examples.Replace(s, " ");
        s = TierName.Replace(s, " ");
        s = OteWord.Replace(s, " ");
        s = LevelWord.Replace(s, " ");
        s = Vocabulary.Replace(s, " ");

        var places = new List<string>();
        foreach (var part in PlaceSplit.Split(s))
        {
            var merged = new List<string>();
            foreach (var piece in part.Split(','))
            {
                var t = Collapse.Replace(piece, " ").Trim(TrimChars).Trim();
                if (t.Length == 0) continue;
                if (merged.Count > 0 && (UsStates.TryParseCode(t, out _) || UsStates.TryParseName(t, out _)))
                    merged[^1] = merged[^1] + ", " + t;
                else
                    merged.Add(t);
            }
            foreach (var p in merged)
                if (Letter.IsMatch(p) && !Digit.IsMatch(p) && NamesAPlace(p) && !places.Contains(p, StringComparer.Ordinal)) places.Add(p);
        }
        return (places, catchAll, examples);
    }

    // Place hygiene: a place needs a capitalised word, a state or a tier name; junk lower-case words are not places.
    private static bool NamesAPlace(string p)
    {
        var t = p.Trim();
        return t.Split(' ').Any(w => w.Length > 0 && char.IsUpper(w[0]))
               || UsStates.TryParseCode(t, out _) || UsStates.TryParseName(t, out _) || TierName.IsMatch(t);
    }

    // The label without pay vocabulary and punctuation, when it is short and names a level; "" otherwise.
    private static string LevelKey(string label)
    {
        var s = Collapse.Replace(Vocabulary.Replace(label, " "), " ");
        s = string.Join(' ', s.Split(' ').Select(w => w.Trim(TrimChars)).Where(w => w.Length > 0));
        if (s.Length == 0 || s.Split(' ').Length > 4 || !LevelWord.IsMatch(s)) return "";
        return s;
    }
}
