using JobRadar.Core.Screening;

namespace JobRadar.Screening.Eval;

/// <summary>
/// One case's outcome. <see cref="Outcome"/> is <c>pruned</c>, <c>kept</c> or <c>not checked</c>; <see cref="PrunedBy"/>
/// is <c>role</c> or the prune rule; <see cref="Reason"/> the deciding reason (for a kept case with an unsure rule,
/// <c>unsure: &lt;rules&gt;</c>); <see cref="Quote"/> the deciding quote; <see cref="PrefilterRemovedBy"/> a linked job's
/// current prefilter removal; <see cref="AnswerSource"/> where the answers came from: <c>stored</c>, <c>cache</c>,
/// <c>called</c> or <c>mixed</c>.
/// </summary>
public sealed record EvalOutcome(
    string CaseId, string Outcome, string? PrunedBy, string? Reason, string? Quote, string? PrefilterRemovedBy, string AnswerSource)
{
    public const string Pruned = "pruned";
    public const string Kept = "kept";
    public const string NotChecked = "not checked";

    private readonly IReadOnlyList<string>? prunedByAll;

    /// <summary>
    /// Every rule that would prune the case: <c>role</c> when the role prunes it, then each prune rule that removes or would
    /// remove it, in rule order (<see cref="PrunedBy"/> is the first). Empty unless pruned.
    /// </summary>
    public IReadOnlyList<string> PrunedByAll
    {
        get => prunedByAll ?? (PrunedBy is null ? [] : [PrunedBy]);
        init => prunedByAll = value;
    }

    /// <summary>
    /// The rules that ran on the case: <c>role</c>, then, once both fact kinds are read, each prune rule that is active and
    /// could fire on it, in rule order. Empty when not checked. A rule's false-prune n counts only these cases.
    /// </summary>
    public IReadOnlyList<string> Evaluated { get; init; } = [];

    /// <summary>A case whose calls failed or were left by the cap.</summary>
    public static EvalOutcome Unchecked(string caseId, string answerSource, string? prefilterRemovedBy = null, string? reason = null) =>
        new(caseId, NotChecked, null, reason, null, prefilterRemovedBy, answerSource);

    /// <summary>
    /// The mapping of a case decided as live: pruned by the role when it is <see cref="RoleOutcomeKind.Removed"/> or
    /// <see cref="RoleOutcomeKind.WouldRemove"/>; else, when the role passed (or is unsure) and both fact kinds are read, pruned
    /// by the first rule in rule order that is <see cref="RuleOutcomeKind.Removed"/> or <see cref="RuleOutcomeKind.WouldRemove"/>
    /// (enforcing or shadow); not checked while the role or a rule waits (pending, a needed re-read) or a fact kind is not read;
    /// kept otherwise, with an unsure rule listed in the reason. <see cref="PrunedByAll"/> lists every pruning rule.
    /// <paramref name="roleQuote"/> is the deciding role answer's quote; <paramref name="quoteOf"/> gives a rule candidate's
    /// original quote (null falls back to its normalized quote). <paramref name="activeRules"/> are the prune rules that are
    /// active and could fire on this case (every prune rule when null); with the rules that decided, they make
    /// <see cref="Evaluated"/> once the facts are read.
    /// </summary>
    public static EvalOutcome From(
        string caseId, RoleOutcome role, FactsOutcome facts, IReadOnlyList<RuleOutcome> rules, string answerSource,
        string? prefilterRemovedBy = null, string? roleQuote = null, Func<RuleCandidate, string?>? quoteOf = null,
        IReadOnlyCollection<string>? activeRules = null)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(rules);
        var factsRead = facts.A == FactKindState.Read && facts.B == FactKindState.Read;
        var ordered = factsRead ? rules.OrderBy(r => RuleOrder(r.Rule)).ToList() : [];
        var pruning = ordered.Where(r => r.Kind is RuleOutcomeKind.Removed or RuleOutcomeKind.WouldRemove)
            .Select(r => r.Rule).Distinct(StringComparer.Ordinal).ToList();
        IReadOnlyList<string> evaluated = factsRead
            ? ["role", .. (activeRules ?? PruneRules.All).Concat(ordered.Select(r => r.Rule)).Distinct(StringComparer.Ordinal).OrderBy(RuleOrder)]
            : ["role"];
        switch (role.Kind)
        {
            case RoleOutcomeKind.Removed or RoleOutcomeKind.WouldRemove:
                return new(caseId, Pruned, "role", role.Reason, roleQuote, prefilterRemovedBy, answerSource)
                {
                    PrunedByAll = ["role", .. pruning], Evaluated = evaluated,
                };
            case RoleOutcomeKind.NeedsVerifier or RoleOutcomeKind.NeedsRoleCheck:
                return Unchecked(caseId, answerSource, prefilterRemovedBy, "role not decided");
        }
        if (!factsRead) return Unchecked(caseId, answerSource, prefilterRemovedBy, "facts not read");

        if (ordered.FirstOrDefault(r => r.Kind is RuleOutcomeKind.Removed or RuleOutcomeKind.WouldRemove) is { } prune)
        {
            var c = facts.Candidates.FirstOrDefault(x => x.Rule == prune.Rule && x.Reason == prune.Reason)
                    ?? facts.Candidates.FirstOrDefault(x => x.Rule == prune.Rule);
            var quote = c is null ? null : quoteOf?.Invoke(c) ?? c.Quote;
            return new(caseId, Pruned, prune.Rule, prune.Reason, quote, prefilterRemovedBy, answerSource)
            {
                PrunedByAll = pruning, Evaluated = evaluated,
            };
        }
        if (ordered.Any(r => r.Kind is RuleOutcomeKind.Pending or RuleOutcomeKind.NeedsReread))
            return Unchecked(caseId, answerSource, prefilterRemovedBy, "a rule is still pending");
        var unsure = ordered.Where(r => r.Kind == RuleOutcomeKind.Unsure).Select(r => r.Rule).Distinct(StringComparer.Ordinal).ToList();
        return new(caseId, Kept, null, unsure.Count > 0 ? "unsure: " + string.Join(", ", unsure) : null, null, prefilterRemovedBy, answerSource)
        {
            Evaluated = evaluated,
        };
    }

    private static int RuleOrder(string rule)
    {
        for (var i = 0; i < PruneRules.All.Count; i++)
        {
            if (string.Equals(PruneRules.All[i], rule, StringComparison.Ordinal)) return i;
        }
        return int.MaxValue;
    }
}
