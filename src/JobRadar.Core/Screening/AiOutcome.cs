using JobRadar.Core.Pay;
using JobRadar.Core.Profiles;
using JobRadar.Core.Ranking;

namespace JobRadar.Core.Screening;

/// <summary>
/// How far one fact request (A or B) was read for the current key: no answer yet, an answer that cannot be read,
/// or a usable answer with current checks.
/// </summary>
public enum FactKindState { Missing, Exhausted, Read }

/// <summary>How far a job's facts were read, for the run counts: <c>read</c>, <c>partly read</c>, <c>not read</c> or <c>not screened</c>.</summary>
public enum FactsSummary { Read, PartlyRead, NotRead, NotScreened }

/// <summary>
/// One fact kind's stored rows for the current key: the latest <c>ok</c> row's answer and checks (when
/// <paramref name="HasOkRow"/>), and the count of failed attempts that used an attempt. <c>Id</c> is that ok row's Screenings Id.
/// <paramref name="FieldsHash"/> is that ok row's hash of the ATS fields it read (null on rows written before it existed), and
/// <paramref name="FailedAfterOk"/> counts the failed rows that used an attempt with an Id above that ok row (failed re-reads).
/// </summary>
public sealed record StoredFacts(
    long? Id, string? ResultJson, string? ChecksJson, bool HasOkRow, int FailedAttempts, string? FieldsHash = null, int FailedAfterOk = 0);

/// <summary>
/// The facts of requests A and B. <see cref="Flags"/> are A's flags (when A is read), then B's (when B is read), then
/// <c>description truncated</c> once when a read kind's checks say the posting was cut. <see cref="StackHits"/> are
/// empty unless B is read.
/// </summary>
public sealed record FactsOutcome(FactKindState A, FactKindState B, IReadOnlyList<string> Flags, IReadOnlyList<StackHit> StackHits)
{
    private const string TruncatedFlag = "description truncated";
    private const string CutFlag = "description cut, rules not applied";

    /// <summary>The prune candidates of the active rules, from the kinds that are read.</summary>
    public IReadOnlyList<RuleCandidate> Candidates { get; init; } = [];

    /// <summary>The Id of the ok row whose answer A is read from, or null when A is not read.</summary>
    public long? AId { get; init; }

    /// <summary>The Id of the ok row whose answer B is read from, or null when B is not read.</summary>
    public long? BId { get; init; }

    /// <summary>
    /// A is read and its row's <c>FieldsHash</c> equals the hash of the job's current ATS fields (ordinal). A row with
    /// no hash is never fields-current.
    /// </summary>
    public bool AFieldsCurrent { get; init; }

    /// <summary>
    /// A is read and its pay may be used: its row has no <c>FieldsHash</c> (a legacy answer, written before fields were
    /// hashed) or a hash equal to the current fields' (ordinal). The one gate of every reader of request A's pay: the AI
    /// pay items and extras, the audit reading, the salary rule's flags and its candidates' re-read test. A hash that
    /// differs from the current fields (or a current hash that cannot be built) is not usable.
    /// </summary>
    public bool APayUsable { get; init; }

    /// <summary>
    /// A kind has no answer yet but a counted failed call, with attempts left: the read failed and the next run retries it.
    /// </summary>
    public bool RetryingRead { get; init; }

    /// <summary>The failed re-reads of A since its read row are below the attempt limit.</summary>
    public bool AReReadsLeft { get; init; } = true;

    /// <summary>The per-job inputs of the location and salary rules the candidates were built with, or null.</summary>
    public RuleContext? Context { get; init; }

    /// <summary>
    /// The audit's reading of A's local base range, whatever <c>PayBasis</c> says: read only when A is read
    /// and fields-current and a <see cref="Context"/> is given, else <see cref="SalaryReading.None"/>.
    /// </summary>
    public SalaryReading Salary { get; init; } = SalaryReading.None;

    /// <summary>
    /// Request A's salary items whose quotes verified, as pay items (<see cref="Pay.AiPay"/>), for the job's resolved pay; null
    /// when A is not read, its pay is not usable (<see cref="APayUsable"/>: read under other ATS fields) or its places could
    /// not be read in time.
    /// </summary>
    public IReadOnlyList<PayItem>? AiPay { get; init; }

    /// <summary>Request A's verified pay extras (bonus, commission, equity), for the job's resolved pay; empty when A is not read.</summary>
    public IReadOnlyList<PayExtra> AiExtras { get; init; } = [];

    /// <summary>The facts the rank reads, from the read kinds only (<see cref="RankFacts.None"/> parts for a kind not read).</summary>
    public RankFacts RankFacts { get; init; } = RankFacts.None;

    /// <summary>The Id of the fact row <paramref name="c"/> came from (<see cref="AId"/> or <see cref="BId"/> by its fact kind), or null.</summary>
    public long? FactRowId(RuleCandidate c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return c.FactKind switch
        {
            RuleCandidates.FactKindA => AId,
            RuleCandidates.FactKindB => BId,
            _ => null,
        };
    }

    public FactsSummary Summary =>
        A == FactKindState.Exhausted || B == FactKindState.Exhausted ? FactsSummary.NotRead
        : A == FactKindState.Read && B == FactKindState.Read ? FactsSummary.Read
        : A == FactKindState.Read || B == FactKindState.Read ? FactsSummary.PartlyRead
        : FactsSummary.NotScreened;

    /// <summary>
    /// Reads the stored rows of both kinds. A kind is <see cref="FactKindState.Exhausted"/> when its latest ok row's
    /// answer or checks do not parse, when its checks have a version other than <see cref="FactChecks.Version"/>, or
    /// when it has no ok row and its failed attempts reached <paramref name="maxAttempts"/>. <paramref name="currentFieldsHash"/>
    /// is <see cref="PostingBlock.FieldsHash"/> of the job's current fields (null when unknown: A is then not fields-current).
    /// <paramref name="context"/> holds the location and salary rules' inputs (null: those rules give nothing).
    /// </summary>
    public static FactsOutcome From(
        StoredFacts a, StoredFacts b, int maxAttempts, StackSettings stack, PruneSettings prune, string? currentFieldsHash = null,
        RuleContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(prune);
        var (aState, aAnswer, aChecks) = Read<ScreenAAnswer>(a, maxAttempts, ScreenAAnswer.TryParse);
        var (bState, bAnswer, bChecks) = Read<ScreenBAnswer>(b, maxAttempts, ScreenBAnswer.TryParse);

        var aFieldsCurrent = aAnswer is not null && a.FieldsHash is not null && currentFieldsHash is not null
                             && string.Equals(a.FieldsHash, currentFieldsHash, StringComparison.Ordinal);
        var aPayUsable = aAnswer is not null
                         && (a.FieldsHash is null
                             || (currentFieldsHash is not null && string.Equals(a.FieldsHash, currentFieldsHash, StringComparison.Ordinal)));
        var flags = new List<string>();
        if (aAnswer is not null) flags.AddRange(FactFlags.FromA(aAnswer, aChecks!, prune, context, aFieldsCurrent, aPayUsable));
        if (bAnswer is not null) flags.AddRange(FactFlags.FromB(bAnswer, bChecks!, stack, prune));
        // "listed as preferred" is one flag per job, whichever kind it came from.
        flags = [.. flags.Where((f, i) => f != FactFlags.ListedAsPreferred || flags.IndexOf(f) == i)];
        if (aChecks?.Truncated == true || bChecks?.Truncated == true)
        {
            flags.Add(TruncatedFlag);
            if (prune.Rules.Count > 0) flags.Add(CutFlag);
        }
        var hits = bAnswer is null ? [] : StackMatch.Hits(bAnswer, bChecks!, stack);
        return new FactsOutcome(aState, bState, flags, hits)
        {
            Candidates = RuleCandidates.From(aAnswer, aChecks, bAnswer, bChecks, stack, prune, context),
            AId = aAnswer is null ? null : a.Id,
            BId = bAnswer is null ? null : b.Id,
            AFieldsCurrent = aFieldsCurrent,
            APayUsable = aPayUsable,
            AReReadsLeft = a.FailedAfterOk < maxAttempts,
            RetryingRead = (aState == FactKindState.Missing && a.FailedAttempts > 0) || (bState == FactKindState.Missing && b.FailedAttempts > 0),
            Context = context,
            RankFacts = RankFactsOf(aAnswer, aChecks, bAnswer, bChecks, [.. hits.Select(h => h.Name)]),
            Salary = aAnswer is not null && aPayUsable && context is not null
                ? RuleCandidates.ReadSalary(aAnswer, aChecks!, context.Metro, context.Salary)
                : SalaryReading.None,
            AiPay = aAnswer is null || !aPayUsable ? null : AiItems(aAnswer, aChecks!),
            AiExtras = aAnswer is null || !aPayUsable ? [] : Pay.AiPay.Extras(aAnswer, aChecks!),
        };
    }

    private static IReadOnlyList<PayItem>? AiItems(ScreenAAnswer a, CheckedFacts checks)
    {
        try
        {
            return Pay.AiPay.Items(a, checks);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static readonly string[] IacMentionedValues = ["years_required", "years_preferred", "mentioned_no_years"];

    /// <summary>
    /// The rank's facts: agent class and employer type count as read; every other fact needs its quote verified (IaC its
    /// <c>iac_years_required</c> quote). Whether pay is published is the job's resolved pay, not a fact.
    /// </summary>
    private static RankFacts RankFactsOf(ScreenAAnswer? a, CheckedFacts? ca, ScreenBAnswer? b, CheckedFacts? cb, IReadOnlyList<string> stackItems)
    {
        static bool Verified(CheckedFacts? c, string key) => c is not null && c.QuoteOk.TryGetValue(key, out var ok) && ok;
        var f = RankFacts.None;
        if (a is not null)
        {
            f = f with
            {
                EmployerType = a.EmployerType.Value,
                RepostingVerified = a.EmployerType.Value == "reposting_account" && Verified(ca, "employer_type"),
                Contract = a.ContractOrW2.Value == "yes" && Verified(ca, "contract_or_w2"),
                ClearanceSponsored = a.Clearance.Value == "obtainable_sponsored" && Verified(ca, "clearance"),
                Travel = a.TravelHeavy.Value == "yes" && Verified(ca, "travel_heavy"),
            };
        }
        if (b is not null)
        {
            f = f with
            {
                AgentClass = b.AgentRequirement.Value,
                IacMentioned = IacMentionedValues.Contains(b.IacYearsRequired.Value, StringComparer.Ordinal)
                               && Verified(cb, "iac_years_required"),
                DeepDistributed = b.DeepDistributedSystemsRequired.Value == "yes" && Verified(cb, "deep_distributed_systems_required"),
                SelfDisqualifier = b.SelfDisqualifier.Value == "yes" && Verified(cb, "self_disqualifier"),
                Devrel = b.Devrel.Value == "yes" && Verified(cb, "devrel"),
                StackItems = stackItems,
            };
        }
        return f;
    }

    private delegate bool Parser<T>(string json, out T? answer);

    /// <summary>The kind's state, with its answer and checks only when it is read.</summary>
    private static (FactKindState State, T? Answer, CheckedFacts? Checks) Read<T>(StoredFacts s, int maxAttempts, Parser<T> parse)
        where T : class
    {
        if (!s.HasOkRow)
            return (s.FailedAttempts >= maxAttempts ? FactKindState.Exhausted : FactKindState.Missing, null, null);
        if (s.ResultJson is null || !parse(s.ResultJson, out var answer) || answer is null) return (FactKindState.Exhausted, null, null);
        if (CheckedFacts.FromJson(s.ChecksJson) is not { Version: FactChecks.Version } checks) return (FactKindState.Exhausted, null, null);
        return (FactKindState.Read, answer, checks);
    }
}

/// <summary>
/// The override columns of one job: <see cref="State"/> is one of the <see cref="AiOutcome"/> states; <see cref="Flags"/>
/// may be empty.
/// </summary>
public sealed record AiTarget(string State, string? Reason, string? RemovedBy, IReadOnlyList<string> Flags);

/// <summary>Combines a job's role outcome and facts into its override (pure, no I/O).</summary>
public static class AiOutcome
{
    public const string Kept = "kept";
    public const string Flagged = "flagged";
    public const string PendingRecheck = "pending_recheck";
    public const string Removed = "removed";

    private const string PartlyReadFlag = "facts partly read";
    private const string NotReadFlag = "facts not read, read it";
    private const string RetryingReadFlag = "AI read failed, will retry";

    /// <summary>The override for <paramref name="role"/> and <paramref name="facts"/> with no prune rule outcome.</summary>
    public static AiTarget? Combine(RoleOutcome role, FactsOutcome facts) => Combine(role, facts, []);

    /// <summary>
    /// The override for <paramref name="role"/>, <paramref name="facts"/> and the prune rule outcomes <paramref name="rules"/>,
    /// or null for none. Removed, WouldRemove, NeedsVerifier and NeedsRoleCheck ignore the facts and the rules. For Pass and
    /// FlaggedUnsure, in rule order (<see cref="PruneRules.All"/>): the first rule that is <see cref="RuleOutcomeKind.Removed"/>
    /// and enforcing removes the job (<c>RemovedBy</c> the rule name, its reason; no flags). Otherwise the flags are the role
    /// flag (when unsure), the rule flags in rule order, the facts' flags, <c>facts partly read</c> when one kind is read and
    /// the other missing, <c>facts not read, read it</c> when a kind is exhausted, and <c>AI read failed, will retry</c> when a
    /// kind's call failed with attempts left (<see cref="FactsOutcome.RetryingRead"/>; a note, not a reason to flag). The job is <c>pending_recheck</c> when
    /// an enforcing rule is <see cref="RuleOutcomeKind.Pending"/> or <see cref="RuleOutcomeKind.NeedsReread"/> (a pending
    /// or stale shadow rule changes nothing), else
    /// <c>flagged</c> when a rule is unsure or would remove, the role is unsure or a kind is exhausted, has no override
    /// when the role passed and no facts are stored, and is <c>kept</c> otherwise. The reason of a job not removed is the
    /// first would-remove reason in rule order, else the role's.
    /// </summary>
    public static AiTarget? Combine(RoleOutcome role, FactsOutcome facts, IReadOnlyList<RuleOutcome> rules)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(rules);
        switch (role.Kind)
        {
            case RoleOutcomeKind.Removed:
                return new AiTarget(Removed, role.Reason, "role", []);
            case RoleOutcomeKind.WouldRemove:
                return new AiTarget(Flagged, role.Reason, null, [role.Flag!]);
            case RoleOutcomeKind.NeedsVerifier:
                return new AiTarget(PendingRecheck, null, null, []);
            case RoleOutcomeKind.NeedsRoleCheck:
                return null;
        }

        var ordered = rules.OrderBy(r => RuleOrder(r.Rule)).ToList();
        if (ordered.FirstOrDefault(r => r.Kind == RuleOutcomeKind.Removed && r.Enforcing) is { } removal)
            return new AiTarget(Removed, removal.Reason, removal.Rule, []);

        var unsure = role.Kind == RoleOutcomeKind.FlaggedUnsure;
        var exhausted = facts.A == FactKindState.Exhausted || facts.B == FactKindState.Exhausted;
        if (!unsure && !facts.RetryingRead && facts.A == FactKindState.Missing && facts.B == FactKindState.Missing && ordered.Count == 0)
            return null;

        var flags = new List<string>();
        if (unsure) flags.Add(role.Flag!);
        flags.AddRange(ordered.Where(r => r.Flag is not null).Select(r => r.Flag!));
        flags.AddRange(facts.Flags);
        if ((facts.A, facts.B) is (FactKindState.Read, FactKindState.Missing) or (FactKindState.Missing, FactKindState.Read))
            flags.Add(PartlyReadFlag);
        if (exhausted) flags.Add(NotReadFlag);
        if (facts.RetryingRead) flags.Add(RetryingReadFlag);

        var reason = ordered.FirstOrDefault(r => r.Kind == RuleOutcomeKind.WouldRemove)?.Reason ?? role.Reason;
        // A Removed outcome that is not enforcing should not occur; it never removes and asks for a look.
        var ruleNeedsLook = ordered.Any(r => r.Kind is RuleOutcomeKind.Unsure or RuleOutcomeKind.WouldRemove or RuleOutcomeKind.Removed);
        var state = ordered.Any(r => r.Kind is RuleOutcomeKind.Pending or RuleOutcomeKind.NeedsReread && r.Enforcing) ? PendingRecheck
            : unsure || exhausted || ruleNeedsLook ? Flagged
            : Kept;
        return new AiTarget(state, reason, null, flags);
    }

    /// <summary>The rule's place in <see cref="PruneRules.All"/>; an unknown name sorts last.</summary>
    private static int RuleOrder(string rule)
    {
        for (var i = 0; i < PruneRules.All.Count; i++)
        {
            if (string.Equals(PruneRules.All[i], rule, StringComparison.Ordinal)) return i;
        }
        return int.MaxValue;
    }
}
