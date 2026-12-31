using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

/// <summary>
/// The outcome of one prefilter audit, computed live from the AI decision (pure): <c>confirmed</c> when the AI would
/// remove the job too, <c>wrong</c> when it would keep it, <c>cannot tell</c> when it cannot judge yet or at all. The audit
/// never changes a verdict.
/// </summary>
public static class AuditOutcome
{
    public const string Confirmed = "confirmed";
    public const string Wrong = "wrong";
    public const string CannotTell = "cannot tell";

    /// <summary>The audited prefilter reasons, in the round-robin order of the sample.</summary>
    public static IReadOnlyList<string> Reasons { get; } = ["title", "location", "remote_signal", "remote_state", "salary"];

    /// <summary>The AI rule that can judge an audited reason: <c>role</c>, <c>location</c> or <c>salary</c>; null for any other reason.</summary>
    public static string? RuleFor(string reason) => reason switch
    {
        "title" => "role",
        "location" or "remote_signal" or "remote_state" => PruneRules.Location,
        "salary" => PruneRules.Salary,
        _ => null,
    };

    /// <summary>
    /// In order: <c>cannot tell</c> when the reason has no rule that can judge it or that rule is not in <c>prune.rules</c>;
    /// <c>confirmed</c> when the role check removes or would remove the job; <c>cannot tell</c> when the role is not decided
    /// or a fact kind is not read; <c>confirmed</c> when any rule removes or would remove it; <c>cannot tell</c> while a
    /// rule is pending, unsure or needs a re-read; else <c>wrong</c>. A <c>salary</c> removal has decided pay, so the salary
    /// rule never runs on it: after the rules that remove, it is judged from <see cref="FactsOutcome.Salary"/>:
    /// below the floor or above the max bottom <c>confirmed</c>, no reading <c>cannot tell</c>, within the range <c>wrong</c>
    /// unless another rule is still pending, unsure or needs a re-read.
    /// </summary>
    public static string Of(string removedBy, RoleOutcome role, FactsOutcome facts, IReadOnlyList<RuleOutcome> rules, PruneSettings prune)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(prune);
        var rule = RuleFor(removedBy);
        if (rule is null || (rule != "role" && !prune.Rules.Contains(rule, StringComparer.Ordinal))) return CannotTell;
        if (role.Kind is RoleOutcomeKind.Removed or RoleOutcomeKind.WouldRemove) return Confirmed;
        if (role.Kind is not (RoleOutcomeKind.Pass or RoleOutcomeKind.FlaggedUnsure)) return CannotTell;
        if (facts.A != FactKindState.Read || facts.B != FactKindState.Read) return CannotTell;
        if (rules.Any(r => r.Kind is RuleOutcomeKind.Removed or RuleOutcomeKind.WouldRemove)) return Confirmed;
        if (rule == PruneRules.Salary)
        {
            if (facts.Salary is SalaryReading.Below or SalaryReading.Above) return Confirmed;
            if (facts.Salary == SalaryReading.None) return CannotTell;
            rules = [.. rules.Where(r => r.Rule != PruneRules.Salary)];
        }
        if (rules.Any(r => r.Kind is RuleOutcomeKind.Pending or RuleOutcomeKind.Unsure or RuleOutcomeKind.NeedsReread)) return CannotTell;
        return Wrong;
    }
}
