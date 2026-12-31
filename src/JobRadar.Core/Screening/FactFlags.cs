using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

/// <summary>
/// The fixed informational flags read from fact answers. A matching value with a verified quote gives the flag; with
/// an unverified quote it gives <c>unverified: &lt;flag&gt;</c>. The order is fixed: the existing flags, then the prune
/// flags. The <c>description truncated</c> and <c>description cut, rules not applied</c> flags are added once by the
/// facts outcome, not here.
/// </summary>
public static class FactFlags
{
    public const string ListedAsPreferred = "listed as preferred";
    public const string OnSiteInHomeMetro = "on site in home metro";
    public const string PayNotInUsd = "pay not in USD";

    /// <summary>
    /// Request A's flags. The location and salary rules' flags need <paramref name="context"/>; the location flag needs a
    /// fields-current answer (<paramref name="fieldsCurrent"/>) and the salary flags an answer whose pay is usable
    /// (<paramref name="payUsable"/>, see <see cref="FactsOutcome.APayUsable"/>; by default the same as fields-current): a
    /// stale answer gives none of them.
    /// </summary>
    public static IReadOnlyList<string> FromA(ScreenAAnswer a, CheckedFacts ca, PruneSettings prune, RuleContext? context = null,
        bool fieldsCurrent = false, bool? payUsable = null)
    {
        var pay = payUsable ?? fieldsCurrent;
        var flags = new List<string>();
        Add(flags, ca, "employer_type", a.EmployerType, "agency_unnamed_client", "agency, client not named");
        Add(flags, ca, "employer_type", a.EmployerType, "reposting_account", "reposting account");
        Add(flags, ca, "clearance", a.Clearance, "obtainable_sponsored", "clearance sponsored");
        Add(flags, ca, "contract_or_w2", a.ContractOrW2, "yes", "contract or W2");
        Add(flags, ca, "travel_heavy", a.TravelHeavy, "yes", "heavy travel");
        Add(flags, ca, "ote_not_base", a.OteNotBase, "yes", "pay is OTE");
        Add(flags, ca, "seniority_fit", a.SeniorityFit, "staff_plus", "staff-level");
        var e = RuleCandidates.EvaluateA(a, ca, prune, context);
        AddPrune(flags, e);
        if (fieldsCurrent && e.HomeMetro) flags.Add(OnSiteInHomeMetro);
        if (pay && e.PayNotUsd) flags.Add(PayNotInUsd);
        if (pay && e.LocalPayUnclear) flags.Add(Prefilter.SalaryStep.LocalUnclearFlag);
        return flags;
    }

    public static IReadOnlyList<string> FromB(ScreenBAnswer b, CheckedFacts cb, StackSettings stack, PruneSettings prune)
    {
        var flags = new List<string>();
        Add(flags, cb, "mostly_mentoring", b.MostlyMentoring, "yes", "mostly mentoring");
        Add(flags, cb, "devrel", b.Devrel, "yes", "devrel");
        Add(flags, cb, "staff_scope", b.StaffScope, "org_wide_direction", "org-wide scope");
        AddPrune(flags, RuleCandidates.EvaluateB(b, cb, stack, prune));
        if (b.SelfDisqualifier.Value == "yes" && cb.QuoteOk.TryGetValue("self_disqualifier", out var ok) && ok)
            flags.Add("may need a credential");
        return flags;
    }

    /// <summary>The informational flags, in order: alongside, alternative nearby, primary, listed as preferred.</summary>
    private static void AddPrune(List<string> flags, RuleCandidates.Evaluation e)
    {
        foreach (var name in e.Alongside) flags.Add($"{name} required alongside");
        foreach (var name in e.AlternativeNearby) flags.Add($"{name} required, alternative nearby");
        foreach (var name in e.Primary) flags.Add($"{name} primary");
        if (e.ListedAsPreferred) flags.Add(ListedAsPreferred);
    }

    private static void Add(List<string> flags, CheckedFacts checks, string key, Fact fact, string value, string flag)
    {
        if (fact.Value != value) return;
        var verified = checks.QuoteOk.TryGetValue(key, out var ok) && ok;
        flags.Add(verified ? flag : "unverified: " + flag);
    }
}
