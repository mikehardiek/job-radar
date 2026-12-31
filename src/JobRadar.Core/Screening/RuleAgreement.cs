using JobRadar.Core.Facts;
using JobRadar.Core.Pay;
using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;

namespace JobRadar.Core.Screening;

/// <summary>How a blind second check compares with the first answer's candidate.</summary>
public enum Judgment { Agree, Disagree, Unclear }

/// <summary>
/// The profile limits the <c>location</c> and <c>salary</c> judgments map answers with: the metro and home state,
/// the salary floor and max bottom, and the job's <c>PayBasis</c> (a <c>multiple</c> basis needs a range chosen by a place).
/// </summary>
public sealed record RuleLimits(MetroSettings Metro, SalaryRules Salary, string? PayBasis = null)
{
    /// <summary>The profile's remote location terms, so a remote arrangement's quote can name its states; empty reads no quote.</summary>
    public IReadOnlyList<string> RemoteTerms { get; init; } = [];
}

/// <summary>
/// Decides whether a stored second-check answer agrees with a prune candidate, from the answer and the checks code
/// stored beside it. Pure: no model call, no posting text. Order: missing or unclear data gives <c>Unclear</c> first, then a
/// clear answer the other way gives <c>Disagree</c> (always with a verified quote, which may sit anywhere in the posting),
/// then anything that blocks agreement (a quote outside the candidate's span, a preferred section, an inline preference, a
/// subject the quote does not name) gives <c>Unclear</c>, else <c>Agree</c>.
/// </summary>
public static class RuleAgreement
{
    /// <param name="limits">The profile limits of the <c>location</c> and <c>salary</c> rules; null judges those two <c>Unclear</c>.</param>
    public static Judgment Judge(RuleCandidate c, PruneVerifierAnswer v, VerifyChecks checks, PruneSettings prune, RuleLimits? limits = null)
        => Judge(c, v, checks, prune, limits, (o, m) => LocationEligibility.Option(o, m, limits?.RemoteTerms ?? []),
            ranges => AiPay.Items(ranges, _ => true));

    /// <summary><see cref="Judge(RuleCandidate, PruneVerifierAnswer, VerifyChecks, PruneSettings, RuleLimits?)"/> with the arrangement and pay mapping given (for timeout tests).</summary>
    internal static Judgment Judge(RuleCandidate c, PruneVerifierAnswer v, VerifyChecks checks, PruneSettings prune, RuleLimits? limits,
        Func<LocationOption, MetroSettings, OptionClass> classify, Func<IReadOnlyList<SalaryFact>, IReadOnlyList<PayItem>> toItems)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(checks);
        ArgumentNullException.ThrowIfNull(prune);

        if (checks.ChecksFailed || checks.Version != VerifyChecks.CurrentVersion || checks.TextVersion != FactChecks.Version) return Judgment.Unclear;
        if (!checks.QuoteOk) return Judgment.Unclear;

        var judgment = (c.Rule, v) switch
        {
            (PruneRules.Language, LanguageVerifierAnswer a) => Language(c, a, checks, prune),
            (PruneRules.IacYears, IacVerifierAnswer a) => Iac(a),
            (PruneRules.Cloud, CloudVerifierAnswer a) => Cloud(a, checks, prune),
            (PruneRules.Clearance, ClearanceVerifierAnswer a) => Clearance(a, checks),
            (PruneRules.AgentsProduct, AgentsVerifierAnswer a) => Agents(c, a, checks),
            (PruneRules.SecurityDomain, SecurityVerifierAnswer a) => Security(a, checks),
            (PruneRules.EnterprisePlatform, PlatformVerifierAnswer a) => Platform(c, a, checks, prune),
            (PruneRules.Seniority, SeniorityVerifierAnswer a) => Seniority(c, a),
            (PruneRules.Location, LocationVerifierAnswer a) when limits is not null => TimeoutUnclear(() => Location(a, limits, classify)),
            (PruneRules.Salary, SalaryVerifierAnswer a) when limits is not null => TimeoutUnclear(() => Salary(c, a, limits, toItems)),
            (PruneRules.Travel, TravelVerifierAnswer a) => Travel(a),
            _ => Judgment.Unclear,
        };
        // Agreement needs the verifier's quote in the candidate's span; a clear answer the other way does not (it usually
        // quotes the contrary text elsewhere). Seniority, security and travel read the whole posting, so they have no span (security
        // still rejects a preferred section or a preference near the quote). A cloud asked for strongly on another line counts
        // too, when that line sits in a required section with no preference near it.
        if (judgment == Judgment.Agree && c.Rule is not (PruneRules.Seniority or PruneRules.SecurityDomain or PruneRules.Location or PruneRules.Salary or PruneRules.Travel)
            && !checks.SameSpan
            && !CloudOffSpan(c, checks) && !LanguageOffSpan(c, checks)) return Judgment.Unclear;
        return judgment;
    }

    private static Judgment Language(RuleCandidate c, LanguageVerifierAnswer a, VerifyChecks checks, PruneSettings prune)
    {
        if (c.Branch == RuleCandidates.YearsBranch)
        {
            if (prune.Languages.Known.Count == 0 || prune.Languages.IsKnown(c.Subject)) return Judgment.Disagree;
            var same = a.Languages.Select((x, i) => (x, i)).Where(t => SameLanguage(c.Subject, t.x.Language)).ToList();
            if (same.Count == 0 || checks.Item != same[0].i) return Judgment.Unclear;
            return same.Any(t => NotRequired(t.x, prune)) ? Judgment.Disagree : Judgment.Agree;
        }
        var primary = c.Branch == RuleCandidates.PrimaryBranch;
        if (!primary && c.Branch != RuleCandidates.RequiredBranch) return Judgment.Unclear;
        var item = PruneSettings.Match(primary ? prune.Languages.Primary : prune.Languages.Required, c.Subject);
        if (item is null) return Judgment.Unclear;

        var named = a.Languages.Select((x, i) => (x, i)).Where(t => Names(item, t.x.Language)).ToList();
        if (named.Count == 0) return Judgment.Unclear;
        var (first, index) = named[0];
        if (checks.Item != index) return Judgment.Unclear;
        if (primary && first.MainLanguage == "unclear") return Judgment.Unclear;

        if (named.Any(t => NotRequired(t.x, prune))) return Judgment.Disagree;
        if (primary)
        {
            if (first.MainLanguage == "no") return Judgment.Disagree;
            var other = a.Languages.Where(x => !Names(item, x.Language) && x.Required);
            if (other.Any(x => PruneSettings.Match(prune.Languages.Required, x.Language) is null)) return Judgment.Disagree;
        }
        return Judgment.Agree;
    }

    /// <summary>
    /// The second check finds the language not required: an accepted alternative counts when its options leave the person a
    /// way in (<see cref="Alternatives.OptionsFit"/>, read on the second check's quote), so "Go or Python" stays required for
    /// someone who knows neither; with no alternative, its own "required" decides.
    /// </summary>
    private static bool NotRequired(LanguageVerifierItem x, PruneSettings prune) =>
        x.AlternativeAccepted ? Alternatives.OptionsFit(x.Quote, prune.Languages, x.Language) : !x.Required;

    private static Judgment Iac(IacVerifierAnswer a)
    {
        if (a.YearsApplyToTool == "unclear") return Judgment.Unclear;
        if (a.Years is null || a.YearsApplyToTool == "no" || !a.Required) return Judgment.Disagree;
        var tool = a.Tool.Trim();
        if (tool.Length == 0 || !QuoteCheck.ContainsTerm(a.Quote, tool)) return Judgment.Unclear;
        return Judgment.Agree;
    }

    private static Judgment Cloud(CloudVerifierAnswer a, VerifyChecks checks, PruneSettings prune)
    {
        // Checks made under another keep list are not trusted until screen recheck recomputes them.
        if (!string.Equals(checks.KeepKey, prune.KeepCloudsKey, StringComparison.Ordinal)) return Judgment.Unclear;
        if (checks.KeepCloudNamed) return Judgment.Disagree;
        if (a.CloudsRequired.Count == 0 || a.AlternativeAccepted || checks.Alternatives) return Judgment.Disagree;
        if (a.CloudsRequired.Any(n => PruneSettings.Match(prune.CloudsPruneWhenOnly, n) is null)) return Judgment.Disagree;
        if (a.Strength == CloudVerifierAnswer.Unclear) return Judgment.Unclear;
        return a.Strength == CloudVerifierAnswer.Core ? Judgment.Agree : Judgment.Disagree;
    }

    private static Judgment Clearance(ClearanceVerifierAnswer a, VerifyChecks checks)
    {
        if (a.Clearance == "unclear" || checks.Section is null) return Judgment.Unclear;
        if (a.Clearance is ClearanceVerifierAnswer.Obtainable or ClearanceVerifierAnswer.None || checks.Alternatives) return Judgment.Disagree;
        if (checks.Section == PostingSections.Preferred || checks.PreferenceNear) return Judgment.Unclear;
        return Judgment.Agree;
    }

    private static Judgment Agents(RuleCandidate c, AgentsVerifierAnswer a, VerifyChecks checks)
    {
        if (checks.Section is null || checks.ProductQuoteOk != true) return Judgment.Unclear;
        var framework = c.Subject.Trim();
        var listed = a.Frameworks.Any(f => string.Equals(f.Trim(), framework, StringComparison.OrdinalIgnoreCase));
        if (!a.ProductIsAgents || !a.FrameworkRequired || !listed) return Judgment.Disagree;
        if (framework.Length == 0 || !QuoteCheck.ContainsTerm(a.FrameworkQuote, framework)) return Judgment.Unclear;
        if (checks.Section == PostingSections.Preferred || checks.PreferenceNear) return Judgment.Unclear;
        return Judgment.Agree;
    }

    private static Judgment Security(SecurityVerifierAnswer a, VerifyChecks checks)
    {
        if (a.Required == "unsure" || checks.Section is null) return Judgment.Unclear;
        if (a.Required == "no" || (a.Required == "yes" && a.Section == "preferred")) return Judgment.Disagree;
        if (a.Section != "required" || checks.Section == PostingSections.Preferred || checks.PreferenceNear) return Judgment.Unclear;
        return Judgment.Agree;
    }

    /// <summary>Required heavy travel agrees; light, optional or no travel disagrees; anything else is unclear.</summary>
    private static Judgment Travel(TravelVerifierAnswer a) => a.Travel switch
    {
        TravelVerifierAnswer.HeavyRequired => Judgment.Agree,
        TravelVerifierAnswer.Light or TravelVerifierAnswer.Optional or TravelVerifierAnswer.None => Judgment.Disagree,
        _ => Judgment.Unclear,
    };

    private static Judgment Platform(RuleCandidate c, PlatformVerifierAnswer a, VerifyChecks checks, PruneSettings prune)
    {
        var item = PruneSettings.Match(prune.Platforms, c.Subject);
        if (item is null || !(Names(item, a.Platform) || NamedWithin(item, a.Platform))) return Judgment.Unclear;
        if (!a.Required || checks.Alternatives) return Judgment.Disagree;
        return Judgment.Agree;
    }

    private static Judgment Seniority(RuleCandidate c, SeniorityVerifierAnswer a)
    {
        if (c.Reason == "manager role")
        {
            if (a.Track == "unclear") return Judgment.Unclear;
            return a.Track == SeniorityVerifierAnswer.PeopleManager ? Judgment.Agree : Judgment.Disagree;
        }
        if (c.Reason == "junior role")
        {
            if (a.Level == "unclear") return Judgment.Unclear;
            return a.Level == SeniorityVerifierAnswer.EntryJunior ? Judgment.Agree : Judgment.Disagree;
        }
        return Judgment.Unclear;
    }

    /// <summary>
    /// Every arrangement ineligible agrees; an eligible or home-metro arrangement (its quote verified, as every quote is when
    /// the checks passed) disagrees; anything else (an arrangement code cannot tell, an empty list) is unclear.
    /// </summary>
    private static Judgment Location(LocationVerifierAnswer a, RuleLimits limits, Func<LocationOption, MetroSettings, OptionClass> classify)
    {
        if (a.Arrangements.Count == 0) return Judgment.Unclear;
        var classes = a.Arrangements.Select(o => classify(o, limits.Metro)).ToList();
        if (classes.Any(x => x is OptionClass.Eligible or OptionClass.HomeMetro)) return Judgment.Disagree;
        return classes.All(x => x == OptionClass.Ineligible) ? Judgment.Agree : Judgment.Unclear;
    }

    /// <summary>
    /// The verifier's ranges, read as request A's are (<see cref="AiPay"/>, every item counting as verified, since the
    /// check's quote verified), give a USD base pay through <see cref="PayResolver"/> (chosen by a place for a
    /// <c>multiple</c> pay basis; never a full span for a <c>multiple</c> basis or beside on-target earnings), which
    /// <see cref="PayJudge"/> judges: on the candidate's side it agrees, on the other side it disagrees ("up to X" never
    /// shows a bottom, so it leaves an <c>above</c> candidate unclear). With no such pay, an on-target item that would be
    /// the local range disagrees. Anything else, or an <c>above</c> candidate with no max bottom set, is unclear.
    /// </summary>
    private static Judgment Salary(RuleCandidate c, SalaryVerifierAnswer a, RuleLimits limits,
        Func<IReadOnlyList<SalaryFact>, IReadOnlyList<PayItem>> toItems)
    {
        if (c.Subject is not ("below" or "above" or "not_usd")) return Judgment.Unclear;
        if (c.Subject == "above" && limits.Salary.MaxBottomUsd is null) return Judgment.Unclear;
        var items = toItems(a.Ranges);
        if (items.Count == 0) return Judgment.Unclear;
        if (c.Subject == "not_usd")
        {
            // Agrees when the check reads pay only in another known currency; any USD item disagrees.
            if (items.Any(i => string.Equals(i.Currency, PayValues.Usd, StringComparison.Ordinal))) return Judgment.Disagree;
            return PayResolver.Resolve(null, null, items, limits.Metro).IsKnownNonUsd ? Judgment.Agree : Judgment.Unclear;
        }
        var pay = PayResolver.Resolve(null, null, items, limits.Metro);
        var multiple = limits.PayBasis == Prefilter.PayBases.Multiple;
        var fullSpan = pay.Choice == PayValues.ChoiceFullSpan;
        if (pay.IsJudgeable && !(fullSpan && (multiple || items.Any(i => i.Kind == PayKind.Ote))))
        {
            if (multiple && !pay.ChosenByPlace) return Judgment.Unclear;
            var judgment = PayJudge.Judge(pay, limits.Salary);
            if (c.Subject == "below") return judgment == PayJudgment.Below ? Judgment.Agree : Judgment.Disagree;
            if (pay.Shape == PayValues.ShapeUpTo) return Judgment.Unclear;
            return judgment == PayJudgment.Above ? Judgment.Agree : Judgment.Disagree;
        }
        // The range at the candidate's places is on-target earnings: read the OTE items as base and see which is local.
        var asBase = items.Select(i => i.Kind == PayKind.Ote ? i with { Kind = PayKind.Base } : i).ToList();
        var ote = PayResolver.Resolve(null, null, asBase, limits.Metro);
        if (ote is { IsOk: true, Choice: not PayValues.ChoiceFullSpan }
            && items.FirstOrDefault(i => i.Key == ote.Key) is { Kind: PayKind.Ote })
            return Judgment.Disagree;
        return Judgment.Unclear;
    }

    /// <summary>A regex timeout in the location helpers or pay mapping fails safe: unclear, never an aborted rebuild.</summary>
    private static Judgment TimeoutUnclear(Func<Judgment> judge)
    {
        try
        {
            return judge();
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return Judgment.Unclear;
        }
    }

    private static bool CloudOffSpan(RuleCandidate c, VerifyChecks checks) =>
        c.Rule == PruneRules.Cloud && checks.Section == PostingSections.Required && !checks.PreferenceNear;

    // A required language the second check quotes from another line still agrees, unless that line is in a preferred
    // section or has a preference near it: both reads found it required, and the answer already said no alternative.
    private static bool LanguageOffSpan(RuleCandidate c, VerifyChecks checks) =>
        c.Rule == PruneRules.Language && c.Branch is RuleCandidates.RequiredBranch or RuleCandidates.YearsBranch && !checks.PreferenceNear
        && checks.Section is PostingSections.Required or PostingSections.Neutral or PostingSections.Unknown;

    /// <summary>The second check names the same language ("Swift", "swift"), or a joined name with it as a part ("Swift/Objective-C").</summary>
    internal static bool SameLanguage(string subject, string answer) =>
        LanguageLists.Parts(answer).Any(p => string.Equals(p, subject.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool Names(StackItem item, string term) => PruneSettings.Match([item], term) is not null;

    /// <summary>
    /// The verifier named a product of the listed platform ("SAP Integration Middleware" for SAP): the name or an alias is a
    /// whole term inside the answer, and the answer does not join several platforms ("MS-Dynamics/Salesforce" stays unclear).
    /// </summary>
    internal static bool NamedWithin(StackItem item, string platform)
    {
        if (platform.IndexOfAny(['/', ',', '&', ';', '|']) >= 0) return false;
        var padded = " " + platform + " ";
        if (padded.Contains(" or ", StringComparison.OrdinalIgnoreCase) || padded.Contains(" and ", StringComparison.OrdinalIgnoreCase)) return false;
        return item.Aliases.Prepend(item.Name).Any(t => QuoteCheck.ContainsTerm(platform, t));
    }
}
