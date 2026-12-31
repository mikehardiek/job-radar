using System.Text.RegularExpressions;
using JobRadar.Core.Facts;
using JobRadar.Core.Pay;
using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;

namespace JobRadar.Core.Screening;

/// <summary>
/// One job's candidate for a prune rule: the stored fact that would remove it if a blind second check agrees.
/// <see cref="CandidateKey"/> is the fact key (for example <c>languages_required[1]</c>), <see cref="Quote"/> the normalized
/// deciding quote, <see cref="Subject"/> the item name the second check is asked about (empty for some rules) and
/// <see cref="Branch"/> the language branch (<c>required</c> or <c>primary</c>), else null.
/// </summary>
public sealed record RuleCandidate(string Rule, string Reason, string FactKind, string CandidateKey, string Quote, string Subject, string? Branch);

/// <summary>
/// The per-job inputs of the <c>location</c> and <c>salary</c> rules: the profile's metro and salary limits, and
/// the prefilter's stored <c>Verdicts.GroupLocation</c> and <c>Verdicts.PayBasis</c> (null gives no candidate of the rule
/// that reads it).
/// </summary>
public sealed record RuleContext(MetroSettings Metro, SalaryRules Salary, string? GroupLocation, string? PayBasis)
{
    /// <summary>
    /// The job's board pay and description pay items, so the salary rule can see when the job's full pay (board, text and
    /// AI) comes from the AI though the prefilter decided its group; null when not given.
    /// </summary>
    public IReadOnlyList<PayItem>? BoardPay { get; init; }

    /// <inheritdoc cref="BoardPay"/>
    public IReadOnlyList<PayItem>? TextPay { get; init; }

    /// <summary>The profile's remote location terms, so a remote arrangement's quote can name its states; empty reads no quote.</summary>
    public IReadOnlyList<string> RemoteTerms { get; init; } = [];

    /// <summary>
    /// The prefilter kept the job with no location signal (a <c>cannot tell:</c> flag), and not because a metro place was
    /// named without its state or the metro check timed out. The <c>location_unstated</c> rule reads it.
    /// </summary>
    public bool LocationUnknown { get; init; }
}

/// <summary>
/// Turns stored fact answers and their text checks into prune candidates (pure, no API calls). The same evaluation
/// also yields the near misses the informational flags need, through <see cref="EvaluateA"/> and <see cref="EvaluateB"/>.
/// </summary>
public static class RuleCandidates
{
    public const string RequiredBranch = "required";
    public const string PrimaryBranch = "primary";
    /// <summary>A language not in <c>languages.known</c>, required with a stated number of years.</summary>
    public const string YearsBranch = "years";

    private static readonly Regex YearsInQuote = new(@"\d+\s*\+?\s*(?:-\s*\d+\s*)?(?:years?|yrs)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    /// <summary>The <c>FactKind</c> values: the Screenings kind of the request the fact came from.</summary>
    public const string FactKindA = "screen_a";
    public const string FactKindB = "screen_b";

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static readonly string[] BetweenWords =
        ["including", "using", "with exposure to", "software", "engineering", "development", "backend", "programming", "professional", "industry", "devops"];

    /// <summary>
    /// The candidates of the active rules in <paramref name="prune"/>, in rule order (<see cref="PruneRules.All"/>), at most
    /// one per rule, only from a fact kind that is given (its answer and current checks). The <c>location</c> and
    /// <c>salary</c> rules need <paramref name="context"/> (null gives none of their candidates).
    /// </summary>
    public static IReadOnlyList<RuleCandidate> From(
        ScreenAAnswer? a, CheckedFacts? ca, ScreenBAnswer? b, CheckedFacts? cb, StackSettings stack, PruneSettings prune,
        RuleContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(prune);
        var all = new List<RuleCandidate>();
        if (a is not null && ca is not null) all.AddRange(EvaluateA(a, ca, prune, context).Candidates);
        if (b is not null && cb is not null) all.AddRange(EvaluateB(b, cb, stack, prune).Candidates);
        return [.. all.OrderBy(c => PruneRules.All.ToList().IndexOf(c.Rule))];
    }

    /// <summary>What one fact kind gave: its candidates and the near misses behind the informational flags.</summary>
    internal sealed class Evaluation
    {
        public List<RuleCandidate> Candidates { get; } = [];

        /// <summary>Language names hard-required but not primary, or with something beside them.</summary>
        public List<string> Alongside { get; } = [];

        /// <summary>Language, cloud and platform names that would be a candidate but for the alternatives check.</summary>
        public List<string> AlternativeNearby { get; } = [];

        /// <summary>Primary languages that match <c>languages.flagPrimary</c>.</summary>
        public List<string> Primary { get; } = [];

        /// <summary>A would-be candidate was moved by the section or inline preference check.</summary>
        public bool ListedAsPreferred { get; set; }

        /// <summary>Some work arrangement is on site or hybrid in the home metro (verified quote) and none is eligible.</summary>
        public bool HomeMetro { get; set; }

        /// <summary>Request A lists a base range and none in USD, with the salary rule able to read pay.</summary>
        public bool PayNotUsd { get; set; }

        /// <summary><see cref="LocalPay"/> could not tell which reported range is local.</summary>
        public bool LocalPayUnclear { get; set; }
    }

    private enum Placement { No, Preferred, Placed }

    /// <summary>The kind is not evaluated when truncated or when it has no active rule.</summary>
    internal static Evaluation EvaluateA(ScreenAAnswer a, CheckedFacts ca, PruneSettings prune, RuleContext? context = null)
    {
        var e = new Evaluation();
        if (ca.Truncated) return e;
        Run(e, prune, PruneRules.Clearance, () => Clearance(e, a, ca));
        Run(e, prune, PruneRules.Seniority, () => Seniority(e, a, ca));
        if (context is not null) Run(e, prune, PruneRules.Location, () => Location(e, a, ca, context));
        if (context is not null) Run(e, prune, PruneRules.LocationUnstated, () => LocationUnstated(e, a, context));
        if (context is not null) Run(e, prune, PruneRules.Salary, () => Salary(e, a, ca, context));
        Run(e, prune, PruneRules.Travel, () => Travel(e, a, ca));
        return e;
    }

    internal static Evaluation EvaluateB(ScreenBAnswer b, CheckedFacts cb, StackSettings stack, PruneSettings prune)
    {
        var e = new Evaluation();
        if (cb.Truncated) return e;
        Run(e, prune, PruneRules.Language, () => Language(e, b, cb, stack, prune));
        Run(e, prune, PruneRules.IacYears, () => IacYears(e, b, cb));
        Run(e, prune, PruneRules.Cloud, () => Cloud(e, b, cb, prune));
        Run(e, prune, PruneRules.AgentsProduct, () => AgentsProduct(e, b, cb));
        Run(e, prune, PruneRules.SecurityDomain, () => SecurityDomain(e, b, cb));
        Run(e, prune, PruneRules.EnterprisePlatform, () => EnterprisePlatform(e, b, cb, prune));
        return e;
    }

    /// <summary>Runs an active rule; a regex timeout fails safe (the rule gives nothing).</summary>
    private static void Run(Evaluation e, PruneSettings prune, string rule, Action evaluate)
    {
        if (!prune.Rules.Contains(rule, StringComparer.Ordinal)) return;
        var candidates = e.Candidates.Count;
        var alongside = e.Alongside.Count;
        var alternatives = e.AlternativeNearby.Count;
        var primary = e.Primary.Count;
        var preferred = e.ListedAsPreferred;
        var homeMetro = e.HomeMetro;
        var payNotUsd = e.PayNotUsd;
        var localPayUnclear = e.LocalPayUnclear;
        try
        {
            evaluate();
        }
        catch (RegexMatchTimeoutException)
        {
            e.HomeMetro = homeMetro;
            e.PayNotUsd = payNotUsd;
            e.LocalPayUnclear = localPayUnclear;
            e.Candidates.RemoveRange(candidates, e.Candidates.Count - candidates);
            e.Alongside.RemoveRange(alongside, e.Alongside.Count - alongside);
            e.AlternativeNearby.RemoveRange(alternatives, e.AlternativeNearby.Count - alternatives);
            e.Primary.RemoveRange(primary, e.Primary.Count - primary);
            e.ListedAsPreferred = preferred;
        }
    }

    // ------------------------------------------------------------ shared conditions

    private static bool Verified(CheckedFacts c, string key) => c.QuoteOk.TryGetValue(key, out var ok) && ok;

    /// <summary>
    /// "Placed" and "not preferred": the fact has a section entry, some occurrence of the quote lies in the description
    /// (unless <paramref name="needDescription"/> is false), then <see cref="Placement.Preferred"/> when the section check is
    /// preferred or the inline preference check is true (a missing entry counts as true), else <see cref="Placement.Placed"/>.
    /// </summary>
    private static Placement Place(CheckedFacts c, string key, bool needDescription = true)
    {
        if (!Verified(c, key)) return Placement.No;
        if (!c.Section.TryGetValue(key, out var section)) return Placement.No;
        if (needDescription && !(c.InDescription.TryGetValue(key, out var inDescription) && inDescription)) return Placement.No;
        var preferred = section == PostingSections.Preferred || !c.PreferenceNear.TryGetValue(key, out var near) || near;
        return preferred ? Placement.Preferred : Placement.Placed;
    }

    /// <summary>The stored sentence check found none of the rule's words around the quote (a missing entry is not clear).</summary>
    private static bool SentenceClear(CheckedFacts c, string key) => c.SentenceFlags.TryGetValue(key, out var flag) && !flag;

    private static bool AlternativeNear(CheckedFacts c, string key) => !c.Alternatives.TryGetValue(key, out var alt) || alt;

    /// <summary>
    /// A way out beside a language counts only when its options leave the person a way in (<see cref="Alternatives.OptionsFit"/>):
    /// "Go or Python" is no way out for someone who knows neither.
    /// </summary>
    private static bool WayOut(CheckedFacts c, string key, LanguageRequirement item, PruneSettings prune) =>
        AlternativeNear(c, key) && Alternatives.OptionsFit(item.Quote ?? "", prune.Languages, item.Language);

    /// <summary>
    /// Asked for in the posting's requirements: a required section and either the model's hard requirement or a quote that
    /// is not a soft ask ("willingness to learn", "exposure to", "familiarity with", "is a plus"). The model often reads a
    /// plain "Proficiency in Go" in a "you will bring" list as not hard.
    /// </summary>
    private static bool Asked(LanguageRequirement item, PruneSettings prune) =>
        (item.Section == "required" && (item.HardRequirement || !SoftAsk.IsMatch(WithoutOtherAsides(item.Quote ?? "", item.Language))))
        || DutyList(item, prune);

    /// <summary>
    /// A duty that does the work in a closed list of languages the person does not know ("Build APIs using Go, Python, or
    /// Java"): the responsibilities section, two or more languages named, no soft ask, and no option that leaves a way in
    /// (<see cref="Alternatives.OptionsFit"/>). It needs <c>languages.known</c>, as the way in does. One language in a duty
    /// is not enough.
    /// </summary>
    private static bool DutyList(LanguageRequirement item, PruneSettings prune)
    {
        if (item.Section != "responsibilities" || prune.Languages.Known.Count == 0) return false;
        var quote = item.Quote ?? "";
        return !SoftAsk.IsMatch(WithoutOtherAsides(quote, item.Language))
            && Alternatives.LanguagesNamed(quote, prune.Languages) >= 2
            && !Alternatives.OptionsFit(quote, prune.Languages, item.Language);
    }

    // Asides that do not name the language say nothing of how it is asked for ("Go and/or Python (with familiarity in Bash)").
    private static string WithoutOtherAsides(string quote, string language) =>
        Regex.Replace(quote, @"[(\[][^()\[\]]*[)\]]",
            m => LanguageLists.Parts(language).Any(p => p.Length > 0 && m.Value.Contains(p, StringComparison.OrdinalIgnoreCase)) ? m.Value : " ",
            RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex SoftAsk = new(
        @"(?<![\p{L}\p{N}])(?:willing\w*|open\s+to|exposure|familiar\w*|interest\w*|learn\w*|plus|bonus|nice|prefer\w*|ideal\w*|desir\w*|helpful|optional|appreciated)(?![\p{L}\p{N}])",
        Options, Timeout);

    private static string Norm(string? quote) => QuoteCheck.Normalize(quote ?? "");

    private static bool HasWord(string text, string phrase) =>
        Regex.IsMatch(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(phrase).Replace(@"\ ", @"\s+") + @"(?![\p{L}\p{N}])", Options, Timeout);

    private static bool HasAnyWord(string text, IEnumerable<string> phrases) => phrases.Any(p => HasWord(text, p));

    /// <summary>Records a would-be candidate: a candidate when placed and not preferred, else the preferred near miss.</summary>
    private static bool Decide(Evaluation e, Placement placement)
    {
        if (placement == Placement.Preferred) e.ListedAsPreferred = true;
        return placement == Placement.Placed;
    }

    // ------------------------------------------------------------ language

    private static string LanguageKey(string language, PruneSettings prune) =>
        PruneSettings.Match(prune.Languages.Required, language)?.Name
        ?? PruneSettings.Match(prune.Languages.Primary, language)?.Name
        ?? PruneSettings.Match(prune.Languages.FlagPrimary, language)?.Name
        ?? language.Trim().ToLowerInvariant();

    private static void Language(Evaluation e, ScreenBAnswer b, CheckedFacts cb, StackSettings stack, PruneSettings prune)
    {
        var langs = b.LanguagesRequired;
        var candidateFound = false;
        for (var i = 0; i < langs.Count; i++)
        {
            var item = langs[i];
            var key = $"languages_required[{i}]";
            if (PruneSettings.Match(prune.Languages.FlagPrimary, item.Language) is { } flag && item.IsPrimary && Verified(cb, key)
                && !e.Primary.Contains(flag.Name))
                e.Primary.Add(flag.Name);

            var required = PruneSettings.Match(prune.Languages.Required, item.Language);
            var primary = required is null ? PruneSettings.Match(prune.Languages.Primary, item.Language) : null;
            var matched = required ?? primary;
            if (matched is null)
            {
                if (!candidateFound && YearsCandidate(e, cb, key, item, prune) is { } yc)
                {
                    candidateFound = true;
                    e.Candidates.Add(yc);
                }
                continue;
            }
            if (!Asked(item, prune)) continue;
            // The model's "equivalent accepted" stands only when the text shows a way out beside the language that leaves
            // the person a way in; a plain list ("Java, Spring Boot, Python and React") or a closed list of languages the
            // person does not know ("Go or Python") goes on to the second check, which asks again.
            if (item.EquivalentAccepted && WayOut(cb, key, item, prune)) continue;
            var self = LanguageKey(item.Language, prune);
            var shadowed = langs.Select((o, j) => (o, j)).Where(t => t.j != i && LanguageKey(t.o.Language, prune) == self)
                .Any(t => (t.o.EquivalentAccepted && WayOut(cb, $"languages_required[{t.j}]", t.o, prune)) || t.o.Section == "preferred");
            if (shadowed) continue;

            var placement = Place(cb, key);
            if (placement == Placement.No) continue;
            var branchOk = required is not null || (item.IsPrimary && !Beside(langs, i, self, b, cb, stack, prune));
            var alternative = WayOut(cb, key, item, prune);
            if (placement == Placement.Preferred)
            {
                if (branchOk && !alternative) e.ListedAsPreferred = true;
                continue;
            }
            if (!branchOk)
            {
                if (!e.Alongside.Contains(matched.Name)) e.Alongside.Add(matched.Name);
                continue;
            }
            if (alternative)
            {
                if (!e.AlternativeNearby.Contains(matched.Name)) e.AlternativeNearby.Add(matched.Name);
                continue;
            }
            if (candidateFound) continue;
            candidateFound = true;
            e.Candidates.Add(new RuleCandidate(PruneRules.Language, $"requires {matched.Name}", FactKindB, key,
                Norm(item.Quote), matched.Name, required is not null ? RequiredBranch : PrimaryBranch));
        }
    }

    /// <summary>
    /// A language the person does not know (<c>languages.known</c> set and it is not in it), required in a required section
    /// with no equivalent accepted, a stated number of years the verified quote shows ("5+ years of Swift"), placed in a
    /// required spot with no way out beside it.
    /// </summary>
    private static RuleCandidate? YearsCandidate(Evaluation e, CheckedFacts cb, string key, LanguageRequirement item, PruneSettings prune)
    {
        if (prune.Languages.Known.Count == 0 || prune.Languages.IsKnown(item.Language)) return null;
        if (item.YearsRequired is not > 0 || !Asked(item, prune)) return null;
        if (item.EquivalentAccepted && WayOut(cb, key, item, prune)) return null;
        if (!Verified(cb, key) || !YearsInQuote.IsMatch(item.Quote ?? "")) return null;
        var placement = Place(cb, key);
        if (placement != Placement.Placed) return null;
        var name = item.Language.Trim();
        if (WayOut(cb, key, item, prune))
        {
            if (!e.AlternativeNearby.Contains(name)) e.AlternativeNearby.Add(name);
            return null;
        }
        return new RuleCandidate(PruneRules.Language, $"requires {item.YearsRequired}+ years of {name}", FactKindB, key,
            Norm(item.Quote), name, YearsBranch);
    }

    /// <summary>
    /// Something beside the primary language: another item naming a language that is not in <c>languages.required</c>,
    /// whatever its hardness or quote check, or a verified stack hit that is not preferred and names another language.
    /// </summary>
    private static bool Beside(
        IReadOnlyList<LanguageRequirement> langs, int index, string self, ScreenBAnswer b, CheckedFacts cb, StackSettings stack, PruneSettings prune)
    {
        for (var j = 0; j < langs.Count; j++)
        {
            if (j == index || LanguageKey(langs[j].Language, prune) == self) continue;
            if (PruneSettings.Match(prune.Languages.Required, langs[j].Language) is null) return true;
        }
        for (var h = 0; h < b.StackHits.Count; h++)
        {
            var hit = b.StackHits[h];
            var key = $"stack_hits[{h}]";
            if (!Verified(cb, key) || hit.Section == "preferred") continue;
            if (cb.Section.TryGetValue(key, out var section) && section == PostingSections.Preferred) continue;
            // A missing preference entry (a timed-out check) counts as beside: the job is kept.
            if (cb.PreferenceNear.TryGetValue(key, out var near) && near) continue;
            var item = PruneSettings.Match(stack.Items, hit.Item);
            if (item is null) continue;
            string[] terms = [item.Name, .. item.Aliases];
            if (!terms.Any(t => QuoteCheck.ContainsTermOrThrow(hit.Quote, t))) continue;
            if (LanguageKey(item.Name, prune) == self) continue;
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------ infrastructure as code

    private static void IacYears(Evaluation e, ScreenBAnswer b, CheckedFacts cb)
    {
        var iac = b.IacYearsRequired;
        const string key = "iac_years_required";
        if (iac.Value != "years_required" || iac.Years is null || iac.Section != "required" || iac.Quote is null) return;
        var placement = Place(cb, key);
        if (placement == Placement.No) return;
        if (!SentenceClear(cb, key) || !PassesIacText(iac)) return;
        if (!Decide(e, placement)) return;
        e.Candidates.Add(new RuleCandidate(PruneRules.IacYears, "requires years of infrastructure as code", FactKindB, key,
            Norm(iac.Quote), "", null));
    }

    private static bool PassesIacText(IacFact iac)
    {
        var quote = iac.Quote!;
        var digit = quote.IndexOfAny("0123456789".ToCharArray());
        if (digit < 0) return false;
        foreach (var tool in iac.Tools)
        {
            if (!QuoteCheck.ContainsTermOrThrow(quote, tool)) continue;
            var name = tool.Trim();
            var at = quote.IndexOf(name, digit, StringComparison.OrdinalIgnoreCase);
            // The tool after the number: the text from the number to the tool. The tool before it: from the tool to the number.
            var before = at > digit || digit == 0 ? -1 : quote.LastIndexOf(name, digit - 1, StringComparison.OrdinalIgnoreCase);
            var between = at > digit ? quote[digit..at]
                : before >= 0 && before + name.Length <= digit ? quote[(before + name.Length)..digit]
                : "";
            if (!HasAnyWord(between, BetweenWords)) return true;
        }
        return false;
    }

    // ------------------------------------------------------------ cloud

    private static void Cloud(Evaluation e, ScreenBAnswer b, CheckedFacts cb, PruneSettings prune)
    {
        var cloud = b.Cloud;
        const string key = "cloud";
        if (cloud.Value is not ("aws_only_required" or "specific_clouds") || cloud.Section != "required") return;
        if (cloud.CloudsNamed.Count == 0) return;
        var items = new List<StackItem>();
        foreach (var name in cloud.CloudsNamed)
        {
            if (PruneSettings.Match(prune.CloudsPruneWhenOnly, name) is not { } item) return;
            if (!items.Contains(item)) items.Add(item);
        }
        var placement = Place(cb, key);
        if (placement == Placement.No) return;
        var names = string.Join(" or ", prune.CloudsPruneWhenOnly.Where(items.Contains).Select(i => i.Name));
        var alternative = AlternativeNear(cb, key);
        if (placement == Placement.Preferred)
        {
            if (!alternative) e.ListedAsPreferred = true;
            return;
        }
        if (alternative)
        {
            e.AlternativeNearby.Add(names);
            return;
        }
        e.Candidates.Add(new RuleCandidate(PruneRules.Cloud, $"requires {names}", FactKindB, key, Norm(cloud.Quote), names, null));
    }

    // ------------------------------------------------------------ clearance, security, agents, platform, seniority

    private static void Clearance(Evaluation e, ScreenAAnswer a, CheckedFacts ca)
    {
        var f = a.Clearance;
        const string key = "clearance";
        if (f.Value != "active_required" || f.Section == "preferred" || f.Quote is null) return;
        var placement = Place(ca, key);
        if (placement == Placement.No || !SentenceClear(ca, key)) return;
        if (!Decide(e, placement)) return;
        e.Candidates.Add(new RuleCandidate(PruneRules.Clearance, "requires an active clearance", FactKindA, key,
            Norm(f.Quote), "", null));
    }

    /// <summary>
    /// Heavy travel: request A's <c>travel_heavy</c> is yes with a verified quote, the same condition as the rank's heavy-travel
    /// penalty and flag. The fact has no section entry, so no placement or preference check applies.
    /// </summary>
    private static void Travel(Evaluation e, ScreenAAnswer a, CheckedFacts ca)
    {
        const string key = "travel_heavy";
        var f = a.TravelHeavy;
        if (f.Value != "yes" || f.Quote is null || !Verified(ca, key)) return;
        e.Candidates.Add(new RuleCandidate(PruneRules.Travel, "requires heavy travel", FactKindA, key, Norm(f.Quote), "", null));
    }

    private static void AgentsProduct(Evaluation e, ScreenBAnswer b, CheckedFacts cb)
    {
        const string key = "agent_requirement";
        var product = b.AgentsAreProduct;
        var agent = b.AgentRequirement;
        if (product.Value != "yes" || !Verified(cb, "agents_are_product")) return;
        if (agent.Value != "required" || agent.Section != "required" || agent.Quote is null) return;
        var placement = Place(cb, key);
        if (placement == Placement.No) return;
        var framework = agent.FrameworksNamed.FirstOrDefault(f => QuoteCheck.ContainsTermOrThrow(agent.Quote, f));
        if (framework is null || !Decide(e, placement)) return;
        e.Candidates.Add(new RuleCandidate(PruneRules.AgentsProduct, "agents are the product", FactKindB, key,
            Norm(agent.Quote), framework, null));
    }

    private static void SecurityDomain(Evaluation e, ScreenBAnswer b, CheckedFacts cb)
    {
        const string key = "security_domain_required";
        var f = b.SecurityDomainRequired;
        if (f.Value != "yes" || f.Section != "required") return;
        var placement = Place(cb, key);
        if (placement == Placement.No || !Decide(e, placement)) return;
        e.Candidates.Add(new RuleCandidate(PruneRules.SecurityDomain, "requires security specialist experience", FactKindB, key,
            Norm(f.Quote), "", null));
    }

    private static void EnterprisePlatform(Evaluation e, ScreenBAnswer b, CheckedFacts cb, PruneSettings prune)
    {
        var found = false;
        for (var i = 0; i < b.EnterprisePlatformYearsRequired.Count && !found; i++)
        {
            var p = b.EnterprisePlatformYearsRequired[i];
            var key = $"enterprise_platform_years_required[{i}]";
            // A required listed platform counts with or without a number of years ("Appian 24.1 or newer required").
            if (!p.Required || p.Section != "required" || p.Quote is null) continue;
            // The listed name or alias, or a product of it ("SAP BTP Integration Suite", "Pega Platform"), matched the way
            // the second check matches; a name joining several platforms matches none.
            if ((PruneSettings.Match(prune.Platforms, p.Platform) ?? prune.Platforms.FirstOrDefault(x => RuleAgreement.NamedWithin(x, p.Platform)))
                is not { } item) continue;
            string[] terms = [item.Name, .. item.Aliases];
            if (!terms.Any(t => QuoteCheck.ContainsTermOrThrow(p.Quote, t))) continue;
            var placement = Place(cb, key);
            if (placement == Placement.No) continue;
            var alternative = AlternativeNear(cb, key);
            if (placement == Placement.Preferred)
            {
                if (!alternative) e.ListedAsPreferred = true;
                continue;
            }
            if (alternative)
            {
                if (!e.AlternativeNearby.Contains(item.Name)) e.AlternativeNearby.Add(item.Name);
                continue;
            }
            found = true;
            e.Candidates.Add(new RuleCandidate(PruneRules.EnterprisePlatform,
                p.Years is null ? $"requires {item.Name} experience" : $"requires {item.Name} years", FactKindB, key,
                Norm(p.Quote), item.Name, null));
        }
    }

    /// <summary>
    /// The location rule: every reported arrangement has a verified quote and is <see cref="OptionClass.Ineligible"/>,
    /// and the prefilter's structured group location is ineligible. Key <c>location_options</c>, the normalized quotes
    /// joined with <c> | </c> in answer order, no subject. Also notes an on-site or hybrid arrangement in the home metro
    /// (verified quote) when no arrangement is eligible, for the flag.
    /// </summary>
    private static void Location(Evaluation e, ScreenAAnswer a, CheckedFacts ca, RuleContext ctx)
    {
        var options = a.LocationOptions;
        if (options.Count == 0) return;
        var classes = options.Select(o => LocationEligibility.Option(o, ctx.Metro, ctx.RemoteTerms)).ToList();
        var verified = Enumerable.Range(0, options.Count).Select(i => Verified(ca, $"location_options[{i}]")).ToList();
        if (!classes.Contains(OptionClass.Eligible)
            && Enumerable.Range(0, options.Count).Any(i => classes[i] == OptionClass.HomeMetro && verified[i]))
            e.HomeMetro = true;

        // Any member with an eligible structured location keeps the job; an ineligible or ambiguous group lets the
        // verified location facts and the second check decide. A group never computed (null) keeps the job.
        if (ctx.GroupLocation is not (Prefilter.GroupLocations.Ineligible or Prefilter.GroupLocations.Ambiguous)) return;
        if (!verified.All(v => v) || !classes.All(c => c == OptionClass.Ineligible)) return;
        e.Candidates.Add(new RuleCandidate(PruneRules.Location, "location not eligible", FactKindA, "location_options",
            string.Join(" | ", options.Select(o => Norm(o.Quote))), "", null));
    }

    /// <summary>
    /// The <c>location_unstated</c> rule: the prefilter found no location signal (<see cref="RuleContext.LocationUnknown"/>),
    /// the group's structured location is not eligible (ambiguous or ineligible; a group never computed keeps the job), and
    /// the read states no work arrangement at all. Anything stated, however unclear, keeps the job.
    /// </summary>
    private static void LocationUnstated(Evaluation e, ScreenAAnswer a, RuleContext ctx)
    {
        if (!ctx.LocationUnknown || a.LocationOptions.Count > 0) return;
        if (ctx.GroupLocation is not (Prefilter.GroupLocations.Ineligible or Prefilter.GroupLocations.Ambiguous)) return;
        e.Candidates.Add(new RuleCandidate(PruneRules.LocationUnstated, "location not stated", FactKindA, "location_options", "", "", null));
    }

    /// <summary>
    /// The salary rule, for a job whose pay the prefilter could not decide (<c>PayBasis</c> <c>open</c> or
    /// <c>multiple</c>): request A's verified salary items (<see cref="AiPay"/>) give a USD base pay through
    /// <see cref="PayResolver"/> (chosen by a place when <c>PayBasis</c> is <c>multiple</c>) that <see cref="PayJudge"/> finds
    /// below the floor (<c>pay below floor</c>, subject <c>below</c>) or above the max bottom (<c>pay above max bottom</c>,
    /// subject <c>above</c>). Key <c>salary[i]</c> of the chosen item (for a full span, the item with the highest top). Also
    /// notes pay read in another currency, and pay that cannot be read, for the flags.
    /// </summary>
    private static void Salary(Evaluation e, ScreenAAnswer a, CheckedFacts ca, RuleContext ctx)
    {
        if (ctx.PayBasis == Prefilter.PayBases.Decided)
        {
            DecidedButAiPay(e, a, ca, ctx);
            return;
        }
        if (ctx.PayBasis is not (Prefilter.PayBases.Open or Prefilter.PayBases.Multiple)) return;
        var pay = AiReading(a, ca, ctx.Metro);
        if (pay is { IsOk: true, Kind: PayValues.KindBase } && pay.Currency != PayValues.Usd) e.PayNotUsd = true;
        if (pay.Status == PayValues.Unreadable) e.LocalPayUnclear = true;
        // Pay stated only in another currency, when the profile asks for USD: no USD item at all among the verified items.
        if (ctx.Salary.RemoveNonUsd && pay.IsKnownNonUsd && ItemIndex(pay) is { } other
            && !AiPay.Items(a, ca).Any(i => string.Equals(i.Currency, PayValues.Usd, StringComparison.Ordinal)))
        {
            e.Candidates.Add(new RuleCandidate(PruneRules.Salary, "pay not in USD", FactKindA, pay.Key!, Norm(a.Salary[other].Quote), "not_usd", null));
            return;
        }
        if (!pay.IsJudgeable || ItemIndex(pay) is not { } index) return;
        if (ctx.PayBasis == Prefilter.PayBases.Multiple && !pay.ChosenByPlace) return;

        string reason, subject;
        switch (PayJudge.Judge(pay, ctx.Salary))
        {
            case PayJudgment.Below: (reason, subject) = ("pay below floor", "below"); break;
            case PayJudgment.Above: (reason, subject) = ("pay above max bottom", "above"); break;
            default: return;
        }
        e.Candidates.Add(new RuleCandidate(PruneRules.Salary, reason, FactKindA, pay.Key!, Norm(a.Salary[index].Quote), subject, null));
    }

    /// <summary>
    /// A group the prefilter decided can still show the AI's pay for this job: a range the AI read at a metro or home-state
    /// place beats the board. When the job's full pay (board, text and AI through <see cref="PayResolver"/>) comes from the
    /// AI and is judged below the floor or above the max bottom, the rule raises its candidate (key of the chosen item), and
    /// the second check still decides.
    /// </summary>
    private static void DecidedButAiPay(Evaluation e, ScreenAAnswer a, CheckedFacts ca, RuleContext ctx)
    {
        if (ctx.BoardPay is null && ctx.TextPay is null) return;
        var pay = PayResolver.Resolve(ctx.BoardPay, ctx.TextPay, AiPay.Items(a, ca), ctx.Metro);
        if (pay.Source != PayValues.SourceAi || !pay.IsJudgeable || ItemIndex(pay) is not { } index) return;
        string reason, subject;
        switch (PayJudge.Judge(pay, ctx.Salary))
        {
            case PayJudgment.Below: (reason, subject) = ("pay below floor", "below"); break;
            case PayJudgment.Above: (reason, subject) = ("pay above max bottom", "above"); break;
            default: return;
        }
        e.Candidates.Add(new RuleCandidate(PruneRules.Salary, reason, FactKindA, pay.Key!, Norm(a.Salary[index].Quote), subject, null));
    }

    /// <summary>
    /// The audit's reading of request A's pay: the salary rule's reading and judgment without its
    /// <c>PayBasis</c> gate and without its "chosen by a place" requirement. Pay at or above the ceiling reads
    /// <c>Within</c>; pay that cannot be judged reads <c>None</c>. Pure; a regex timeout reads <c>None</c>.
    /// </summary>
    public static SalaryReading ReadSalary(ScreenAAnswer a, CheckedFacts ca, MetroSettings metro, SalaryRules salary)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(ca);
        ArgumentNullException.ThrowIfNull(metro);
        ArgumentNullException.ThrowIfNull(salary);
        try
        {
            var pay = AiReading(a, ca, metro);
            if (!pay.IsJudgeable) return SalaryReading.None;
            return PayJudge.Judge(pay, salary) switch
            {
                PayJudgment.Below => SalaryReading.Below,
                PayJudgment.Above => SalaryReading.Above,
                _ => SalaryReading.Within,
            };
        }
        catch (RegexMatchTimeoutException)
        {
            return SalaryReading.None;
        }
    }

    /// <summary>Request A's pay on its own: its verified salary items through <see cref="PayResolver"/>. May throw <see cref="RegexMatchTimeoutException"/>.</summary>
    public static ResolvedPay AiReading(ScreenAAnswer a, CheckedFacts ca, MetroSettings metro)
        => PayResolver.Resolve(null, null, AiPay.Items(a, ca), metro);

    // The index i of the chosen item's key salary[i].
    private static int? ItemIndex(ResolvedPay pay)
        => pay.Key is { } k && k.StartsWith("salary[", StringComparison.Ordinal) && k.EndsWith(']')
           && int.TryParse(k.AsSpan(7, k.Length - 8), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i)
            ? i : null;

    private static void Seniority(Evaluation e, ScreenAAnswer a, CheckedFacts ca)
    {
        const string key = "seniority_fit";
        var f = a.SeniorityFit;
        if (f.Value is not ("junior" or "manager")) return;
        var placement = Place(ca, key, needDescription: false);
        if (placement == Placement.No || !Decide(e, placement)) return;
        e.Candidates.Add(new RuleCandidate(PruneRules.Seniority, f.Value == "junior" ? "junior role" : "manager role", FactKindA, key,
            Norm(f.Quote), "", null));
    }
}
