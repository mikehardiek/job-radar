using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

/// <summary>
/// <see cref="NeedsReread"/>: a field rule's candidate whose request A answer was read under other ATS fields (or before
/// the fields were hashed); no second check counts until A is read again, and it acts like <see cref="Pending"/>.
/// </summary>
public enum RuleOutcomeKind { Pending, NeedsReread, Unsure, Kept, WouldRemove, Removed }

/// <summary>
/// One prune rule's outcome for a job's candidate. <see cref="Reason"/> is the candidate's fixed reason; <see cref="Flag"/>
/// is <c>&lt;rule label&gt; unsure, read it</c> for <see cref="RuleOutcomeKind.Unsure"/>, <c>would remove: &lt;reason&gt;</c> for
/// <see cref="RuleOutcomeKind.WouldRemove"/>, else null. <see cref="Enforcing"/> is true when the rule is in <c>rules.enabled</c>.
/// </summary>
public sealed record RuleOutcome(string Rule, RuleOutcomeKind Kind, string Reason, string? Flag, bool Enforcing);

/// <summary>
/// One stored second-check row of a prune rule for the job's current key (description hash, model, the rule's prompt
/// version). <see cref="FieldsHash"/> is the hash of the ATS header lines the call saw.
/// </summary>
public sealed record VerifyRow(long Id, string State, bool CountsAsAttempt, string? ResultJson, string? ChecksJson, string? FieldsHash = null);

/// <summary>Picks the stored second check that counts for a prune candidate and maps it to the rule's outcome. Pure, no I/O.</summary>
public static class RuleDecision
{
    /// <summary>The <c>Screenings.State</c> of a row with an answer (<c>ScreeningStates.Ok</c>); every other state is a failed call.</summary>
    public const string OkState = "ok";

    /// <summary>
    /// The outcome of <paramref name="c"/>, whose fact came from row <paramref name="factRowId"/>, from the rule's verify rows
    /// <paramref name="rows"/> (all of the current key, in any order). Only rows with an Id above the fact row are read. The
    /// counting row is the newest <c>ok</c> one whose stored checks name this exact candidate (fact row Id, candidate key, quote,
    /// subject and branch, compared ordinally) at the current checks versions; only its answer is judged. With no counting
    /// row: failed rows that used an attempt and <c>ok</c> rows whose checks are missing or unreadable use attempts, and the
    /// rule is <see cref="RuleOutcomeKind.Unsure"/> when the newest row is such an <c>ok</c> row or the attempts reached
    /// <paramref name="maxAttempts"/>, else <see cref="RuleOutcomeKind.Pending"/>. A row for another candidate or version
    /// uses no attempt, and so does a row of a field rule (<see cref="PruneRules.FieldRules"/>) whose <c>FieldsHash</c> is not
    /// <paramref name="currentFieldsHash"/> (ordinal). Removal needs an <see cref="Judgment.Agree"/> judgment and
    /// <paramref name="enforcing"/>. <paramref name="limits"/> are the profile limits the location and salary judgments need.
    /// </summary>
    public static RuleOutcome Decide(
        RuleCandidate c, long factRowId, IReadOnlyList<VerifyRow> rows, int maxAttempts, PruneSettings prune, bool enforcing,
        string? currentFieldsHash = null, RuleLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(prune);
        var fieldRule = IsFieldRule(c.Rule);

        var attempts = 0;
        var newestUnreadable = false;
        var first = true;
        VerifyRow? counting = null;
        VerifyChecks? countingChecks = null;
        foreach (var row in rows.Where(r => r.Id > factRowId && (!fieldRule || string.Equals(r.FieldsHash, currentFieldsHash, StringComparison.Ordinal)))
                     .OrderByDescending(r => r.Id))
        {
            if (row.State == OkState)
            {
                var checks = VerifyChecks.FromJson(row.ChecksJson);
                if (checks is null)
                {
                    attempts++;
                    if (first) newestUnreadable = true;
                }
                else if (Matches(checks, c, factRowId))
                {
                    counting = row;
                    countingChecks = checks;
                    break;
                }
            }
            else if (row.CountsAsAttempt)
            {
                attempts++;
            }
            first = false;
        }

        if (counting is null)
        {
            return newestUnreadable || attempts >= maxAttempts
                ? Unsure(c, enforcing)
                : new RuleOutcome(c.Rule, RuleOutcomeKind.Pending, c.Reason, null, enforcing);
        }

        if (counting.ResultJson is null || !PruneVerifierAnswer.TryParse(c.Rule, counting.ResultJson, out var answer) || answer is null)
            return Unsure(c, enforcing);

        return RuleAgreement.Judge(c, answer, countingChecks!, prune, limits) switch
        {
            Judgment.Agree when enforcing => new RuleOutcome(c.Rule, RuleOutcomeKind.Removed, c.Reason, null, true),
            Judgment.Agree => new RuleOutcome(c.Rule, RuleOutcomeKind.WouldRemove, c.Reason, $"would remove: {c.Reason}", false),
            Judgment.Disagree => new RuleOutcome(c.Rule, RuleOutcomeKind.Kept, c.Reason, null, enforcing),
            _ => Unsure(c, enforcing),
        };
    }

    /// <summary>
    /// The outcome of a field rule's candidate whose request A answer is not fields-current: <see cref="RuleOutcomeKind.NeedsReread"/>
    /// with no flag while re-reads are left, else <see cref="RuleOutcomeKind.Unsure"/> with the rule's unsure flag.
    /// </summary>
    public static RuleOutcome Stale(RuleCandidate c, bool reReadsLeft, bool enforcing)
    {
        ArgumentNullException.ThrowIfNull(c);
        return reReadsLeft ? new RuleOutcome(c.Rule, RuleOutcomeKind.NeedsReread, c.Reason, null, enforcing) : Unsure(c, enforcing);
    }

    /// <summary>
    /// The outcome of one candidate of <paramref name="facts"/>, or null when its fact row is not read. A field rule's
    /// candidate whose request A answer is not fields-current goes to <see cref="Stale"/>; every other candidate to
    /// <see cref="Decide"/> with <paramref name="rows"/> (the rule's verify rows of the current key).
    /// </summary>
    public static RuleOutcome? ForCandidate(
        RuleCandidate c, FactsOutcome facts, IReadOnlyList<VerifyRow> rows, int maxAttempts, PruneSettings prune, bool enforcing,
        string? currentFieldsHash, RuleLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.FactRowId(c) is not { } factRowId) return null;
        // The salary rule reads pay, so it takes the one gate every reader of request A's pay shares (a legacy answer with no
        // fields hash counts); the other field rules keep the strict fields-current test.
        var current = c.Rule == PruneRules.Salary ? facts.APayUsable : facts.AFieldsCurrent;
        if (IsFieldRule(c.Rule) && !current) return Stale(c, facts.AReReadsLeft, enforcing);
        if (PruneRules.NoSecondCheck.Contains(c.Rule, StringComparer.Ordinal))
        {
            return enforcing
                ? new RuleOutcome(c.Rule, RuleOutcomeKind.Removed, c.Reason, null, true)
                : new RuleOutcome(c.Rule, RuleOutcomeKind.WouldRemove, c.Reason, $"would remove: {c.Reason}", false);
        }
        return Decide(c, factRowId, rows, maxAttempts, prune, enforcing, currentFieldsHash, limits);
    }

    private static bool IsFieldRule(string rule) => PruneRules.FieldRules.Contains(rule, StringComparer.Ordinal);

    /// <summary>The stored checks were written for this exact candidate and fact row, at the current check versions.</summary>
    private static bool Matches(VerifyChecks k, RuleCandidate c, long factRowId) => k.IsFor(c, factRowId) && k.IsCurrent;

    private static RuleOutcome Unsure(RuleCandidate c, bool enforcing) =>
        new(c.Rule, RuleOutcomeKind.Unsure, c.Reason, $"{PruneRules.Label(c.Rule)} unsure, read it", enforcing);
}
