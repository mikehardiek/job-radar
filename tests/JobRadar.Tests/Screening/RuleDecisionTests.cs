using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;

namespace JobRadar.Tests.Screening;

/// <summary>
/// Which stored second check counts for a prune candidate and the rule's outcome from it. Every removal needs
/// an <c>ok</c> verify row above the fact row whose stored candidate and versions equal the current ones, and an
/// enforcing rule.
/// </summary>
public sealed class RuleDecisionTests
{
    private const long FactRow = 100;
    private const int MaxAttempts = 2;
    private const string Agree = """{"clearance":"held_required","quote":"active clearance required"}""";
    private const string Disagree = """{"clearance":"obtainable","quote":"active clearance required"}""";
    private const string Unclear = """{"clearance":"unclear","quote":"active clearance required"}""";

    private static readonly PruneSettings Prune = new([PruneRules.Clearance, PruneRules.Language, PruneRules.Seniority],
        new LanguageLists([new StackItem("Fortran", [])], [], []), [], []);

    private static readonly RuleCandidate Clearance = new(
        PruneRules.Clearance, "requires an active clearance", RuleCandidates.FactKindA, "clearance", "active clearance required", "", null);

    private static VerifyChecks Checks(RuleCandidate? c = null, long against = FactRow) =>
        VerifyChecks.CandidateOnly(c ?? Clearance, against, checksFailed: false) with
        {
            QuoteOk = true, SameSpan = true, Section = PostingSections.Required, PreferenceNear = false, Alternatives = false,
        };

    private static VerifyRow Ok(long id, string answer = Agree, VerifyChecks? checks = null) =>
        new(id, ScreeningStates.Ok, true, answer, (checks ?? Checks()).ToJson());

    private static VerifyRow Failed(long id, bool counts = true) => new(id, ScreeningStates.Retry, counts, null, null);

    private static RuleOutcome Decide(IReadOnlyList<VerifyRow> rows, bool enforcing = true, RuleCandidate? c = null) =>
        RuleDecision.Decide(c ?? Clearance, FactRow, rows, MaxAttempts, Prune, enforcing);

    [Fact]
    public void No_row_is_pending()
    {
        var o = Decide([]);
        Assert.Equal(new RuleOutcome(PruneRules.Clearance, RuleOutcomeKind.Pending, "requires an active clearance", null, true), o);
    }

    [Fact]
    public void Failed_rows_above_the_fact_row_at_the_limit_are_unsure()
    {
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Failed(101)]).Kind);
        var o = Decide([Failed(102), Failed(101)]);
        Assert.Equal((RuleOutcomeKind.Unsure, "clearance unsure, read it"), (o.Kind, o.Flag));
    }

    [Fact]
    public void Failed_rows_that_do_not_count_as_attempts_leave_it_pending() =>
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Failed(103, counts: false), Failed(102, counts: false), Failed(101)]).Kind);

    [Fact]
    public void Failed_verify_older_than_fact_row_is_not_counted() =>
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Failed(101), Failed(99), Failed(98)]).Kind);

    [Fact]
    public void Agreeing_check_removes_only_when_enforcing()
    {
        var removed = Decide([Ok(101)]);
        Assert.Equal(new RuleOutcome(PruneRules.Clearance, RuleOutcomeKind.Removed, "requires an active clearance", null, true), removed);

        var shadow = Decide([Ok(101)], enforcing: false);
        Assert.Equal(new RuleOutcome(PruneRules.Clearance, RuleOutcomeKind.WouldRemove, "requires an active clearance",
            "would remove: requires an active clearance", false), shadow);
    }

    [Fact]
    public void Disagreeing_check_is_kept_with_no_flag()
    {
        var o = Decide([Ok(101, Disagree)]);
        Assert.Equal((RuleOutcomeKind.Kept, (string?)null), (o.Kind, o.Flag));
    }

    [Fact]
    public void Unclear_check_is_unsure()
    {
        var o = Decide([Ok(101, Unclear)]);
        Assert.Equal((RuleOutcomeKind.Unsure, "clearance unsure, read it"), (o.Kind, o.Flag));
    }

    [Fact]
    public void Verify_row_older_than_fact_row_is_ignored()
    {
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(FactRow), Ok(99)]).Kind);
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(FactRow, checks: Checks(against: FactRow))]).Kind);
    }

    public static TheoryData<string> Mismatches() =>
        ["against_id", "candidate_key", "candidate_quote", "subject", "branch", "version", "text_version"];

    private static VerifyChecks Mismatch(string field) => field switch
    {
        "against_id" => Checks(against: FactRow - 1),
        "candidate_key" => Checks() with { CandidateKey = "clearance[1]" },
        "candidate_quote" => Checks() with { CandidateQuote = "active clearance preferred" },
        "subject" => Checks() with { Subject = "Fortran" },
        "branch" => Checks() with { Branch = RuleCandidates.RequiredBranch },
        "version" => Checks() with { Version = VerifyChecks.CurrentVersion + 1 },
        "text_version" => Checks() with { TextVersion = FactChecks.Version - 1 },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    [Theory, MemberData(nameof(Mismatches))]
    public void Row_for_another_candidate_or_version_does_not_count(string field)
    {
        var o = Decide([Ok(101, checks: Mismatch(field))]);
        Assert.Equal(RuleOutcomeKind.Pending, o.Kind);
        // It uses no attempt either: one failed row more is still below the limit.
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(102, checks: Mismatch(field)), Failed(101)]).Kind);
    }

    [Fact]
    public void Candidate_compare_is_ordinal()
    {
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(101, checks: Checks() with { CandidateQuote = "Active clearance required" })]).Kind);
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(101, checks: Checks() with { CandidateKey = "Clearance" })]).Kind);
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(101, checks: Checks() with { Subject = " " })]).Kind);
    }

    [Fact]
    public void Language_branch_must_match()
    {
        var c = new RuleCandidate(PruneRules.Language, "requires Fortran", RuleCandidates.FactKindB, "languages_required[0]",
            "5 years of fortran required", "Fortran", RuleCandidates.RequiredBranch);
        const string answer = """{"languages":[{"language":"Fortran","required":true,"alternative_accepted":false,"main_language":"yes","quote":"5 years of Fortran required"}]}""";
        var good = Checks(c) with { Item = 0 };
        Assert.Equal(RuleOutcomeKind.Removed, Decide([Ok(101, answer, good)], c: c).Kind);
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(101, answer, good with { Branch = RuleCandidates.PrimaryBranch })], c: c).Kind);
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(101, answer, good with { Branch = null })], c: c).Kind);
    }

    [Fact]
    public void Candidate_quote_change_on_same_fact_row_goes_back_to_pending()
    {
        var stored = Ok(101);
        Assert.Equal(RuleOutcomeKind.Removed, Decide([stored]).Kind);
        var changed = Clearance with { Quote = "an active clearance is required" };
        Assert.Equal(RuleOutcomeKind.Pending, Decide([stored], c: changed).Kind);
    }

    [Fact]
    public void Newest_matching_row_is_judged()
    {
        Assert.Equal(RuleOutcomeKind.Kept, Decide([Ok(103, Disagree), Ok(102), Ok(101, Unclear)]).Kind);
        Assert.Equal(RuleOutcomeKind.Removed, Decide([Ok(101, Disagree), Ok(102)]).Kind);   // order of the list does not matter
        // A newer row for another candidate does not hide the matching one.
        Assert.Equal(RuleOutcomeKind.Kept, Decide([Ok(105, checks: Mismatch("candidate_key")), Ok(104, Disagree)]).Kind);
    }

    [Fact]
    public void Ok_verify_row_without_checks_is_not_called_again()
    {
        var none = new VerifyRow(101, ScreeningStates.Ok, true, Agree, null);
        var o = Decide([none]);
        Assert.Equal((RuleOutcomeKind.Unsure, "clearance unsure, read it"), (o.Kind, o.Flag));
        var unreadable = new VerifyRow(101, ScreeningStates.Ok, true, Agree, "{\"version\":1}");
        Assert.Equal(RuleOutcomeKind.Unsure, Decide([unreadable]).Kind);
        var notJson = new VerifyRow(101, ScreeningStates.Ok, true, Agree, "not json");
        Assert.Equal(RuleOutcomeKind.Unsure, Decide([notJson]).Kind);
    }

    [Fact]
    public void Ok_row_without_checks_counts_as_an_attempt_when_not_newest()
    {
        var none = new VerifyRow(101, ScreeningStates.Ok, true, Agree, null);
        Assert.Equal(RuleOutcomeKind.Unsure, Decide([Failed(102), none]).Kind);
        Assert.Equal(RuleOutcomeKind.Pending, Decide([Ok(102, checks: Mismatch("candidate_key")), none]).Kind);
        Assert.Equal(RuleOutcomeKind.Removed, Decide([Ok(102), none]).Kind);
        var old = new VerifyRow(99, ScreeningStates.Ok, true, Agree, null);
        Assert.Equal(RuleOutcomeKind.Pending, Decide([old]).Kind);
    }

    [Fact]
    public void Checks_failed_row_is_unsure()
    {
        var failed = VerifyChecks.CandidateOnly(Clearance, FactRow, checksFailed: true);
        var o = Decide([Ok(101, checks: failed)]);
        Assert.Equal((RuleOutcomeKind.Unsure, "clearance unsure, read it"), (o.Kind, o.Flag));
        // Even with every check field set as if it passed.
        Assert.Equal(RuleOutcomeKind.Unsure, Decide([Ok(101, checks: Checks() with { ChecksFailed = true })]).Kind);
    }

    [Fact]
    public void Unparseable_answer_on_a_matching_row_is_unsure()
    {
        Assert.Equal(RuleOutcomeKind.Unsure, Decide([Ok(101, "{\"clearance\":7}")]).Kind);
        Assert.Equal(RuleOutcomeKind.Unsure, Decide([new VerifyRow(101, ScreeningStates.Ok, true, null, Checks().ToJson())]).Kind);
        // An answer of another rule's shape.
        Assert.Equal(RuleOutcomeKind.Unsure, Decide([Ok(101, """{"track":"ic","level":"senior","quote":"active clearance required"}""")]).Kind);
    }

    [Fact]
    public void Older_matching_verify_row_is_reused_after_revert()
    {
        var other = Clearance with { Quote = "clearance needed on day one" };
        var rows = new[] { Ok(102, Disagree, Checks(other)), Ok(101) };
        Assert.Equal(RuleOutcomeKind.Kept, Decide(rows, c: other).Kind);
        Assert.Equal(RuleOutcomeKind.Removed, Decide(rows).Kind);
    }

    [Fact]
    public void Seniority_can_be_enforcing()
    {
        var c = new RuleCandidate(PruneRules.Seniority, "manager role", RuleCandidates.FactKindA, "seniority", "you will manage a team", "", null);
        const string answer = """{"track":"people_manager","level":"senior","quote":"you will manage a team"}""";
        var o = Decide([Ok(101, answer, Checks(c))], enforcing: true, c: c);
        Assert.Equal((RuleOutcomeKind.Removed, true, (string?)null), (o.Kind, o.Enforcing, o.Flag));
    }

    [Fact]
    public void Outcome_strings_are_fixed()
    {
        var c = new RuleCandidate(PruneRules.Language, "requires Fortran", RuleCandidates.FactKindB, "languages_required[0]",
            "q q", "Fortran", RuleCandidates.RequiredBranch);
        Assert.Equal("language unsure, read it", Decide([Failed(102), Failed(101)], c: c).Flag);
        var platform = c with { Rule = PruneRules.EnterprisePlatform, Reason = "requires ExamplePlatform years", Branch = null };
        Assert.Equal("enterprise platform unsure, read it", Decide([Failed(102), Failed(101)], c: platform).Flag);
        Assert.Equal("would remove: requires an active clearance", Decide([Ok(101)], enforcing: false).Flag);
        Assert.All(new[] { Decide([]), Decide([Ok(101)]), Decide([Ok(101, Disagree)]) }, o => Assert.Null(o.Flag));
    }

    // ------------------------------------------------------------ ATS fields hash

    private const string CurrentHash = "0123456789abcdef";
    private const string OldHash = "fedcba9876543210";
    private const string ManagerAgrees = """{"track":"people_manager","level":"senior","quote":"you will manage a team"}""";

    private static readonly RuleCandidate Manager =
        new(PruneRules.Seniority, "manager role", RuleCandidates.FactKindA, "seniority_fit", "you will manage a team", "", null);

    /// <summary>A facts outcome whose A row is <see cref="FactRow"/>, fields-current or not, with re-reads left or not.</summary>
    private static FactsOutcome FactsA(bool current, bool reReadsLeft = true) =>
        new(FactKindState.Read, FactKindState.Read, [], []) { AId = FactRow, BId = FactRow + 1, AFieldsCurrent = current, AReReadsLeft = reReadsLeft };

    private static VerifyRow OkWithHash(long id, string answer, RuleCandidate c, string? hash) =>
        new(id, ScreeningStates.Ok, true, answer, Checks(c).ToJson(), hash);

    [Fact]
    public void Stale_field_rule_candidate_needs_reread()
    {
        var o = RuleDecision.ForCandidate(Manager, FactsA(current: false), [OkWithHash(101, ManagerAgrees, Manager, CurrentHash)],
            MaxAttempts, Prune, enforcing: true, CurrentHash);
        Assert.Equal(new RuleOutcome(PruneRules.Seniority, RuleOutcomeKind.NeedsReread, "manager role", null, true), o);
        Assert.Equal(new RuleOutcome(PruneRules.Seniority, RuleOutcomeKind.NeedsReread, "manager role", null, false),
            RuleDecision.Stale(Manager, reReadsLeft: true, enforcing: false));
    }

    private static readonly RuleCandidate Unstated =
        new(PruneRules.LocationUnstated, "location not stated", RuleCandidates.FactKindA, "location_options", "", "", null);

    [Fact]
    public void Location_unstated_removes_when_enforcing_without_second_check() =>
        Assert.Equal(new RuleOutcome(PruneRules.LocationUnstated, RuleOutcomeKind.Removed, "location not stated", null, true),
            RuleDecision.ForCandidate(Unstated, FactsA(current: true), [], MaxAttempts, Prune, enforcing: true, CurrentHash));

    [Fact]
    public void Location_unstated_would_remove_in_shadow() =>
        Assert.Equal(new RuleOutcome(PruneRules.LocationUnstated, RuleOutcomeKind.WouldRemove, "location not stated",
                "would remove: location not stated", false),
            RuleDecision.ForCandidate(Unstated, FactsA(current: true), [], MaxAttempts, Prune, enforcing: false, CurrentHash));

    [Fact]
    public void Location_unstated_needs_reread_when_answer_not_fields_current() =>
        Assert.Equal(RuleOutcomeKind.NeedsReread,
            RuleDecision.ForCandidate(Unstated, FactsA(current: false), [], MaxAttempts, Prune, enforcing: true, CurrentHash)!.Kind);

    [Fact]
    public void A_salary_candidate_from_a_legacy_answer_is_decided_but_one_from_other_fields_needs_a_reread()
    {
        var salary = new RuleCandidate(PruneRules.Salary, "pay below floor", RuleCandidates.FactKindA, "salary[0]", "q", "below", null);
        var legacy = new FactsOutcome(FactKindState.Read, FactKindState.Read, [], []) { AId = FactRow, BId = FactRow + 1, APayUsable = true };
        Assert.Equal(RuleOutcomeKind.Pending, RuleDecision.ForCandidate(salary, legacy, [], 2, PruneSettings.Default, true, "h")!.Kind);
        var stale = legacy with { APayUsable = false };
        Assert.Equal(RuleOutcomeKind.NeedsReread, RuleDecision.ForCandidate(salary, stale, [], 2, PruneSettings.Default, true, "h")!.Kind);
        // The other field rules keep the strict fields-current test: a legacy answer still needs a re-read.
        Assert.Equal(RuleOutcomeKind.NeedsReread, RuleDecision.ForCandidate(Manager, legacy, [], 2, PruneSettings.Default, true, "h")!.Kind);
    }

    [Fact]
    public void Stale_candidate_with_no_rereads_left_is_unsure()
    {
        var o = RuleDecision.ForCandidate(Manager, FactsA(current: false, reReadsLeft: false), [], MaxAttempts, Prune, enforcing: true, CurrentHash);
        Assert.Equal(new RuleOutcome(PruneRules.Seniority, RuleOutcomeKind.Unsure, "manager role", "seniority unsure, read it", true), o);
    }

    [Fact]
    public void Fields_current_field_rule_candidate_decides_from_matching_rows()
    {
        var o = RuleDecision.ForCandidate(Manager, FactsA(current: true), [OkWithHash(101, ManagerAgrees, Manager, CurrentHash)],
            MaxAttempts, Prune, enforcing: true, CurrentHash);
        Assert.Equal(RuleOutcomeKind.Removed, o!.Kind);
    }

    [Fact]
    public void Non_field_rule_ignores_fields_hash()
    {
        // Clearance from the same stale A row decides as before, and its verify rows count whatever their hash.
        var o = RuleDecision.ForCandidate(Clearance, FactsA(current: false), [OkWithHash(101, Agree, Clearance, OldHash)],
            MaxAttempts, Prune, enforcing: true, CurrentHash);
        Assert.Equal(RuleOutcomeKind.Removed, o!.Kind);
        var none = RuleDecision.ForCandidate(Clearance, FactsA(current: false), [OkWithHash(101, Agree, Clearance, null)],
            MaxAttempts, Prune, enforcing: true, CurrentHash);
        Assert.Equal(RuleOutcomeKind.Removed, none!.Kind);
    }

    [Fact]
    public void Verify_row_with_other_fields_hash_does_not_count_or_use_attempt()
    {
        VerifyRow[] rows =
        [
            OkWithHash(104, ManagerAgrees, Manager, OldHash),
            OkWithHash(103, ManagerAgrees, Manager, null),
            new(102, ScreeningStates.Retry, true, null, null, OldHash),
            new(101, ScreeningStates.Retry, true, null, null, OldHash),
        ];
        var o = RuleDecision.Decide(Manager, FactRow, rows, MaxAttempts, Prune, enforcing: true, CurrentHash);
        Assert.Equal((RuleOutcomeKind.Pending, (string?)null), (o.Kind, o.Flag));
        var counted = RuleDecision.Decide(Manager, FactRow, [OkWithHash(105, ManagerAgrees, Manager, CurrentHash), .. rows], MaxAttempts, Prune,
            enforcing: true, CurrentHash);
        Assert.Equal(RuleOutcomeKind.Removed, counted.Kind);
    }

    [Fact]
    public void No_fact_row_gives_no_outcome() =>
        Assert.Null(RuleDecision.ForCandidate(Manager, new FactsOutcome(FactKindState.Missing, FactKindState.Read, [], []) { BId = 7 }, [],
            MaxAttempts, Prune, enforcing: true, CurrentHash));
}
