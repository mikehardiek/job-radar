using JobRadar.Core.Profiles;
using JobRadar.Core.Ranking;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;

namespace JobRadar.Tests.Screening;

public sealed class AiOutcomeTests
{
    private const string Removal = "not a software role: sales or presales";
    private const string PartlyRead = "facts partly read";
    private const string NotRead = "facts not read, read it";
    private const string Unsure = "role unsure, read it";
    private static readonly string[] AFlags = ["heavy travel"];
    private static readonly string[] BFlags = ["devrel"];

    private static readonly StackSettings Stack = new(
    [
        new StackItem("Python", []),
        new StackItem("PostgreSQL", ["postgres"]),
        new StackItem("Kubernetes", ["k8s"]),
        new StackItem("Go", ["golang"]),
    ]);

    private static readonly RoleOutcome Pass = new(RoleOutcomeKind.Pass, null, null);
    private static readonly RoleOutcome FlaggedUnsure = new(RoleOutcomeKind.FlaggedUnsure, null, Unsure);

    /// <summary>A facts outcome whose read kinds carry one sample flag each, A's before B's.</summary>
    private static FactsOutcome Facts(FactKindState a, FactKindState b) => new(a, b,
        [.. a == FactKindState.Read ? AFlags : [], .. b == FactKindState.Read ? BFlags : []], []);

    private static readonly FactsOutcome BothRead = Facts(FactKindState.Read, FactKindState.Read);

    // ------------------------------------------------------------ Combine: role outcomes that ignore facts

    [Fact]
    public void Removed_role_is_removed_by_role_and_ignores_facts()
    {
        var t = AiOutcome.Combine(new RoleOutcome(RoleOutcomeKind.Removed, Removal, null), BothRead);
        Assert.Equal(new AiTarget(AiOutcome.Removed, Removal, "role", []), t, Same);
    }

    [Fact]
    public void Would_remove_is_flagged_with_its_flag_and_ignores_facts()
    {
        var t = AiOutcome.Combine(new RoleOutcome(RoleOutcomeKind.WouldRemove, Removal, "would remove: " + Removal), BothRead);
        Assert.Equal(new AiTarget(AiOutcome.Flagged, Removal, null, ["would remove: " + Removal]), t, Same);
    }

    [Fact]
    public void Needs_verifier_is_pending_recheck_and_ignores_facts()
    {
        var t = AiOutcome.Combine(new RoleOutcome(RoleOutcomeKind.NeedsVerifier, null, null), BothRead);
        Assert.Equal(new AiTarget(AiOutcome.PendingRecheck, null, null, []), t, Same);
    }

    [Fact]
    public void Needs_role_check_has_no_override_and_ignores_facts() =>
        Assert.Null(AiOutcome.Combine(new RoleOutcome(RoleOutcomeKind.NeedsRoleCheck, null, null), BothRead));

    [Fact]
    public void States_match_the_verdict_values()
    {
        Assert.Equal(VerdictValues.StateKept, AiOutcome.Kept);
        Assert.Equal(VerdictValues.StateFlagged, AiOutcome.Flagged);
        Assert.Equal(VerdictValues.StatePendingRecheck, AiOutcome.PendingRecheck);
        Assert.Equal(VerdictValues.StateRemoved, AiOutcome.Removed);
    }

    // ------------------------------------------------------------ Combine: Pass over every A and B state

    public static TheoryData<FactKindState, FactKindState, string?, string[]> PassCases => new()
    {
        { FactKindState.Missing, FactKindState.Missing, null, [] },
        { FactKindState.Missing, FactKindState.Read, AiOutcome.Kept, ["devrel", PartlyRead] },
        { FactKindState.Read, FactKindState.Missing, AiOutcome.Kept, ["heavy travel", PartlyRead] },
        { FactKindState.Read, FactKindState.Read, AiOutcome.Kept, ["heavy travel", "devrel"] },
        { FactKindState.Exhausted, FactKindState.Missing, AiOutcome.Flagged, [NotRead] },
        { FactKindState.Missing, FactKindState.Exhausted, AiOutcome.Flagged, [NotRead] },
        { FactKindState.Exhausted, FactKindState.Exhausted, AiOutcome.Flagged, [NotRead] },
        { FactKindState.Read, FactKindState.Exhausted, AiOutcome.Flagged, ["heavy travel", NotRead] },
        { FactKindState.Exhausted, FactKindState.Read, AiOutcome.Flagged, ["devrel", NotRead] },
    };

    [Theory, MemberData(nameof(PassCases))]
    public void Pass_combines_with_facts(FactKindState a, FactKindState b, string? state, string[] flags)
    {
        var t = AiOutcome.Combine(Pass, Facts(a, b));
        if (state is null)
        {
            Assert.Null(t);
            return;
        }
        Assert.Equal(new AiTarget(state, null, null, flags), t, Same);
    }

    private const string Retrying = "AI read failed, will retry";

    [Fact]
    public void Failed_read_with_attempts_left_is_kept_and_noted()
    {
        var failed = new StoredFacts(null, null, null, false, 1);
        var facts = FactsOutcome.From(failed, new StoredFacts(null, null, null, false, 0), maxAttempts: 2, Stack, PruneSettings.Default);
        Assert.True(facts.RetryingRead);
        Assert.Equal(new AiTarget(AiOutcome.Kept, null, null, [Retrying]), AiOutcome.Combine(Pass, facts), Same);
    }

    [Fact]
    public void Failed_read_beside_a_read_kind_adds_the_note()
    {
        var t = AiOutcome.Combine(Pass, Facts(FactKindState.Read, FactKindState.Missing) with { RetryingRead = true });
        Assert.Equal(new AiTarget(AiOutcome.Kept, null, null, ["heavy travel", PartlyRead, Retrying]), t, Same);
    }

    [Fact]
    public void Never_attempted_read_has_no_note()
    {
        var none = new StoredFacts(null, null, null, false, 0);
        var facts = FactsOutcome.From(none, none, maxAttempts: 2, Stack, PruneSettings.Default);
        Assert.False(facts.RetryingRead);
        Assert.Null(AiOutcome.Combine(Pass, facts));
    }

    [Fact]
    public void Exhausted_read_keeps_todays_flag()
    {
        var spent = new StoredFacts(null, null, null, false, 2);
        var facts = FactsOutcome.From(spent, new StoredFacts(null, null, null, false, 0), maxAttempts: 2, Stack, PruneSettings.Default);
        Assert.False(facts.RetryingRead);
        Assert.Equal(new AiTarget(AiOutcome.Flagged, null, null, [NotRead]), AiOutcome.Combine(Pass, facts), Same);
    }

    // ------------------------------------------------------------ Combine: FlaggedUnsure

    [Fact]
    public void Unsure_without_facts_stays_flagged_with_role_flag() =>
        Assert.Equal(new AiTarget(AiOutcome.Flagged, null, null, [Unsure]),
            AiOutcome.Combine(FlaggedUnsure, Facts(FactKindState.Missing, FactKindState.Missing)), Same);

    [Fact]
    public void Unsure_with_both_kinds_read_is_flagged_with_role_flag_first() =>
        Assert.Equal(new AiTarget(AiOutcome.Flagged, null, null, [Unsure, "heavy travel", "devrel"]),
            AiOutcome.Combine(FlaggedUnsure, BothRead), Same);

    [Fact]
    public void Unsure_with_one_kind_read_adds_partly_read() =>
        Assert.Equal(new AiTarget(AiOutcome.Flagged, null, null, [Unsure, "heavy travel", PartlyRead]),
            AiOutcome.Combine(FlaggedUnsure, Facts(FactKindState.Read, FactKindState.Missing)), Same);

    [Fact]
    public void Unsure_with_exhausted_kind_adds_not_read() =>
        Assert.Equal(new AiTarget(AiOutcome.Flagged, null, null, [Unsure, "devrel", NotRead]),
            AiOutcome.Combine(FlaggedUnsure, Facts(FactKindState.Exhausted, FactKindState.Read)), Same);

    [Fact]
    public void Role_reason_is_carried_on_kept()
    {
        var t = AiOutcome.Combine(new RoleOutcome(RoleOutcomeKind.Pass, "some reason", null), BothRead);
        Assert.Equal("some reason", t!.Reason);
    }

    // ------------------------------------------------------------ FactsOutcome.From

    private static string ChecksA(bool truncated = false, int version = FactChecks.Version) =>
        (FactChecks.CheckA(FactFixtures.A(), FactFixtures.EvidenceA, truncated) with { Version = version }).ToJson();

    private static string ChecksB(bool truncated = false) =>
        FactChecks.CheckB(FactFixtures.B(), FactFixtures.EvidenceB, truncated).ToJson();

    private static StoredFacts ReadA(bool truncated = false) => new(11, FactFixtures.AJson(), ChecksA(truncated), true, 0);

    private static StoredFacts ReadB(bool truncated = false) => new(12, FactFixtures.BJson(), ChecksB(truncated), true, 0);

    private static readonly StoredFacts None = new(null, null, null, false, 0);

    private static FactsOutcome From(StoredFacts a, StoredFacts b) => FactsOutcome.From(a, b, maxAttempts: 2, Stack, PruneSettings.Default);

    private static readonly string[] FixtureAFlags = ["agency, client not named", "contract or W2", "heavy travel", "staff-level"];
    private static readonly string[] FixtureBFlags = ["mostly mentoring", "devrel", "org-wide scope"];

    [Fact]
    public void No_rows_are_missing()
    {
        var f = From(None, new StoredFacts(null, null, null, false, 1));
        Assert.Equal((FactKindState.Missing, FactKindState.Missing), (f.A, f.B));
        Assert.Empty(f.Flags);
        Assert.Empty(f.StackHits);
    }

    [Fact]
    public void Attempts_at_the_limit_are_exhausted() =>
        Assert.Equal(FactKindState.Exhausted, From(new StoredFacts(null, null, null, false, 2), None).A);

    [Fact]
    public void Unparsable_answer_is_exhausted() =>
        Assert.Equal(FactKindState.Exhausted, From(new StoredFacts(null, "{\"not\":\"an answer\"}", ChecksA(), true, 0), None).A);

    [Fact]
    public void Unparsable_checks_are_exhausted()
    {
        Assert.Equal(FactKindState.Exhausted, From(new StoredFacts(null, FactFixtures.AJson(), "{}", true, 0), None).A);
        Assert.Equal(FactKindState.Exhausted, From(None, new StoredFacts(null, FactFixtures.BJson(), null, true, 0)).B);
    }

    [Fact]
    public void Other_check_version_is_exhausted() =>
        Assert.Equal(FactKindState.Exhausted, From(new StoredFacts(null, FactFixtures.AJson(), ChecksA(version: FactChecks.Version + 1), true, 0), None).A);

    [Fact]
    public void Read_kinds_give_a_flags_then_b_flags_and_stack_hits()
    {
        var f = From(ReadA(), ReadB());
        Assert.Equal((FactKindState.Read, FactKindState.Read), (f.A, f.B));
        Assert.Equal([.. FixtureAFlags, .. FixtureBFlags], f.Flags);
        Assert.Equal([new StackHit("Python", "required"), new StackHit("PostgreSQL", "preferred")], f.StackHits);
    }

    [Fact]
    public void Stack_hits_need_b_read()
    {
        var f = From(ReadA(), None);
        Assert.Equal(FixtureAFlags, f.Flags);
        Assert.Empty(f.StackHits);
    }

    [Fact]
    public void Truncated_flag_once()
    {
        Assert.Equal([.. FixtureAFlags, .. FixtureBFlags, "description truncated"], From(ReadA(true), ReadB(true)).Flags);
        Assert.Equal([.. FixtureAFlags, .. FixtureBFlags, "description truncated"], From(ReadA(), ReadB(true)).Flags);
        Assert.Equal([.. FixtureBFlags, "description truncated"], From(None, ReadB(true)).Flags);
        Assert.Equal([.. FixtureAFlags], From(ReadA(), ReadB()).Flags.Take(4));
        Assert.DoesNotContain("description truncated", From(ReadA(), ReadB()).Flags);
    }

    [Fact]
    public void Truncated_checks_of_an_unread_kind_add_no_flag() =>
        Assert.DoesNotContain("description truncated",
            From(new StoredFacts(null, FactFixtures.AJson(), ChecksA(truncated: true, version: FactChecks.Version + 1), true, 0), ReadB()).Flags);

    // ------------------------------------------------------------ candidates, row Ids and the cut flag

    private static readonly PruneSettings FortranPrune = new(
        ["language"], new LanguageLists([new StackItem("Fortran", [])], [], []), [], []);

    private const string FortranEvidence = "Requirements:\n5 years of Fortran required\nWe offer snacks.\n";

    private static StoredFacts FortranB(long id, string evidence = FortranEvidence, bool truncated = false)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(FactFixtures.BJson())!;
        node["languages_required"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
        {
            ["language"] = "Fortran", ["hard_requirement"] = true, ["is_primary"] = false, ["years_required"] = 5,
            ["equivalent_accepted"] = false, ["section"] = "required", ["quote"] = "5 years of Fortran required",
        });
        node["stack_hits"] = new System.Text.Json.Nodes.JsonArray();
        node["cloud"]!["clouds_named"] = new System.Text.Json.Nodes.JsonArray();
        node["cloud"]!["value"] = "not_mentioned";
        node["cloud"]!["quote"] = null;
        node["iac_years_required"]!["quote"] = null;
        var json = node.ToJsonString();
        Assert.True(ScreenBAnswer.TryParse(json, out var b));
        return new StoredFacts(id, json, FactChecks.CheckB(b!, evidence, truncated).ToJson(), true, 0);
    }

    [Fact]
    public void Candidates_come_from_read_kinds_with_the_row_ids()
    {
        var f = FactsOutcome.From(new StoredFacts(7, null, null, false, 0), FortranB(42), 2, Stack, FortranPrune);
        var c = Assert.Single(f.Candidates);
        Assert.Equal(("language", "requires Fortran", "screen_b", "languages_required[0]"), (c.Rule, c.Reason, c.FactKind, c.CandidateKey));
        Assert.Equal((null, 42L), (f.AId, f.BId));
    }

    [Fact]
    public void Ids_are_set_only_for_read_kinds()
    {
        var stale = new StoredFacts(9, FactFixtures.AJson(), ChecksA(version: FactChecks.Version + 1), true, 0);
        var f = From(stale, new StoredFacts(10, null, null, false, 0));
        Assert.Equal((null, null), (f.AId, f.BId));
        Assert.Empty(f.Candidates);
        var read = From(new StoredFacts(11, FactFixtures.AJson(), ChecksA(), true, 0), ReadB());
        Assert.Equal((11L, 12L), (read.AId, read.BId));
    }

    [Fact]
    public void Stale_kind_gives_no_candidates()
    {
        var checks = FactChecks.CheckB(FactFixtures.B(), FactFixtures.EvidenceB, false) with { Version = FactChecks.Version - 1 };
        var stale = FortranB(5) with { ChecksJson = checks.ToJson() };
        var f = FactsOutcome.From(None, stale, 2, Stack, FortranPrune);
        Assert.Empty(f.Candidates);
        Assert.Equal(FactKindState.Exhausted, f.B);
    }

    [Fact]
    public void Cut_flag_follows_the_truncated_flag_only_with_an_active_rule()
    {
        var active = FactsOutcome.From(None, FortranB(5, truncated: true), 2, Stack, FortranPrune);
        Assert.Equal(["description truncated", "description cut, rules not applied"], active.Flags.TakeLast(2));
        Assert.Empty(active.Candidates);
        var inactive = FactsOutcome.From(None, FortranB(5, truncated: true), 2, Stack, PruneSettings.Default);
        Assert.Contains("description truncated", inactive.Flags);
        Assert.DoesNotContain("description cut, rules not applied", inactive.Flags);
    }

    [Fact]
    public void Listed_as_preferred_appears_once_across_both_kinds()
    {
        var prune = new PruneSettings(["language", "clearance"], new LanguageLists([new StackItem("Fortran", [])], [], []), [], []);
        var f = FactsOutcome.From(None, FortranB(5, "Nice to have:\n5 years of Fortran required\n"), 2, Stack, prune);
        Assert.Single(f.Flags, x => x == "listed as preferred");
        Assert.Empty(f.Candidates);
    }

    [Theory]
    [InlineData(FactKindState.Read, FactKindState.Read, FactsSummary.Read)]
    [InlineData(FactKindState.Read, FactKindState.Missing, FactsSummary.PartlyRead)]
    [InlineData(FactKindState.Missing, FactKindState.Read, FactsSummary.PartlyRead)]
    [InlineData(FactKindState.Read, FactKindState.Exhausted, FactsSummary.NotRead)]
    [InlineData(FactKindState.Exhausted, FactKindState.Missing, FactsSummary.NotRead)]
    [InlineData(FactKindState.Missing, FactKindState.Missing, FactsSummary.NotScreened)]
    public void Summary_names_how_far_the_facts_were_read(FactKindState a, FactKindState b, FactsSummary expected) =>
        Assert.Equal(expected, Facts(a, b).Summary);

    // ------------------------------------------------------------ Combine with rule outcomes

    private static RuleOutcome Rule(string rule, RuleOutcomeKind kind, bool enforcing, string? reason = null)
    {
        var r = reason ?? $"reason of {rule}";
        var flag = kind switch
        {
            RuleOutcomeKind.Unsure => $"{PruneRules.Label(rule)} unsure, read it",
            RuleOutcomeKind.WouldRemove => $"would remove: {r}",
            _ => null,
        };
        return new RuleOutcome(rule, kind, r, flag, enforcing);
    }

    private static AiTarget? Combine(RoleOutcome role, params RuleOutcome[] rules) => AiOutcome.Combine(role, BothRead, rules);

    private static AiTarget WithFactFlags(string state) => new(state, null, null, ["heavy travel", "devrel"]);

    [Fact]
    public void Role_outcomes_that_ignore_facts_ignore_rules()
    {
        var rules = new[] { Rule(PruneRules.Language, RuleOutcomeKind.Removed, true), Rule(PruneRules.Cloud, RuleOutcomeKind.Pending, true) };
        Assert.Equal(new AiTarget(AiOutcome.Removed, Removal, "role", []),
            Combine(new RoleOutcome(RoleOutcomeKind.Removed, Removal, null), rules), Same);
        Assert.Equal(new AiTarget(AiOutcome.Flagged, Removal, null, ["would remove: " + Removal]),
            Combine(new RoleOutcome(RoleOutcomeKind.WouldRemove, Removal, "would remove: " + Removal), rules), Same);
        Assert.Equal(new AiTarget(AiOutcome.PendingRecheck, null, null, []),
            Combine(new RoleOutcome(RoleOutcomeKind.NeedsVerifier, null, null), rules), Same);
        Assert.Null(Combine(new RoleOutcome(RoleOutcomeKind.NeedsRoleCheck, null, null), rules));
    }

    [Fact]
    public void No_rules_gives_the_facts_result()
    {
        foreach (var role in new[] { Pass, FlaggedUnsure })
        {
            foreach (var (a, b) in new[] { (FactKindState.Read, FactKindState.Read), (FactKindState.Missing, FactKindState.Missing),
                         (FactKindState.Read, FactKindState.Exhausted), (FactKindState.Missing, FactKindState.Read) })
                Assert.Equal(AiOutcome.Combine(role, Facts(a, b)), AiOutcome.Combine(role, Facts(a, b), []), Same);
        }
    }

    [Fact]
    public void First_enforcing_removed_rule_removes_with_its_name_and_reason()
    {
        var t = Combine(Pass,
            Rule(PruneRules.Language, RuleOutcomeKind.WouldRemove, false),
            Rule(PruneRules.Cloud, RuleOutcomeKind.Removed, true, "requires ExampleCloud"),
            Rule(PruneRules.Clearance, RuleOutcomeKind.Removed, true, "requires an active clearance"));
        Assert.Equal(new AiTarget(AiOutcome.Removed, "requires ExampleCloud", PruneRules.Cloud, []), t, Same);
    }

    [Fact]
    public void Rule_order_is_the_rule_list_not_the_argument_order()
    {
        var t = Combine(Pass,
            Rule(PruneRules.EnterprisePlatform, RuleOutcomeKind.Removed, true),
            Rule(PruneRules.Language, RuleOutcomeKind.Removed, true));
        Assert.Equal((AiOutcome.Removed, PruneRules.Language), (t!.State, t.RemovedBy));
    }

    [Fact]
    public void Role_unsure_job_is_removed_by_an_enforcing_rule() =>
        Assert.Equal(new AiTarget(AiOutcome.Removed, "reason of cloud", PruneRules.Cloud, []),
            Combine(FlaggedUnsure, Rule(PruneRules.Cloud, RuleOutcomeKind.Removed, true)), Same);

    [Fact]
    public void Removed_rule_that_is_not_enforcing_never_removes()
    {
        var t = Combine(Pass, new RuleOutcome(PruneRules.Cloud, RuleOutcomeKind.Removed, "reason of cloud", null, false));
        Assert.Equal((AiOutcome.Flagged, (string?)null), (t!.State, t.RemovedBy));
    }

    [Fact]
    public void Enforcing_removed_beats_another_pending()
    {
        var t = Combine(Pass, Rule(PruneRules.Language, RuleOutcomeKind.Pending, true), Rule(PruneRules.Cloud, RuleOutcomeKind.Removed, true));
        Assert.Equal(new AiTarget(AiOutcome.Removed, "reason of cloud", PruneRules.Cloud, []), t, Same);
    }

    [Fact]
    public void Shadow_would_remove_with_enforcing_pending_is_pending_recheck_with_the_flag()
    {
        var t = Combine(Pass, Rule(PruneRules.Language, RuleOutcomeKind.WouldRemove, false, "requires Fortran"),
            Rule(PruneRules.Cloud, RuleOutcomeKind.Pending, true));
        Assert.Equal(new AiTarget(AiOutcome.PendingRecheck, "requires Fortran", null, ["would remove: requires Fortran", "heavy travel", "devrel"]),
            t, Same);
    }

    [Fact]
    public void Both_in_shadow_is_flagged()
    {
        var t = Combine(Pass, Rule(PruneRules.Language, RuleOutcomeKind.WouldRemove, false, "requires Fortran"),
            Rule(PruneRules.Cloud, RuleOutcomeKind.Pending, false));
        Assert.Equal(new AiTarget(AiOutcome.Flagged, "requires Fortran", null, ["would remove: requires Fortran", "heavy travel", "devrel"]),
            t, Same);
    }

    [Fact]
    public void Shadow_pending_changes_no_state()
    {
        Assert.Equal(AiOutcome.Combine(Pass, BothRead), Combine(Pass, Rule(PruneRules.Language, RuleOutcomeKind.Pending, false)), Same);
        Assert.Equal(AiOutcome.Combine(FlaggedUnsure, BothRead),
            Combine(FlaggedUnsure, Rule(PruneRules.Language, RuleOutcomeKind.Pending, false)), Same);
        Assert.Equal(WithFactFlags(AiOutcome.Kept), Combine(Pass, Rule(PruneRules.Seniority, RuleOutcomeKind.Pending, false)), Same);
    }

    [Fact]
    public void Enforcing_pending_is_pending_recheck() =>
        Assert.Equal(WithFactFlags(AiOutcome.PendingRecheck), Combine(Pass, Rule(PruneRules.Language, RuleOutcomeKind.Pending, true)), Same);

    [Fact]
    public void Unsure_rule_is_flagged() =>
        Assert.Equal(new AiTarget(AiOutcome.Flagged, null, null, ["language unsure, read it", "heavy travel", "devrel"]),
            Combine(Pass, Rule(PruneRules.Language, RuleOutcomeKind.Unsure, true)), Same);

    [Fact]
    public void Kept_rules_leave_the_job_kept() =>
        Assert.Equal(WithFactFlags(AiOutcome.Kept),
            Combine(Pass, Rule(PruneRules.Language, RuleOutcomeKind.Kept, true), Rule(PruneRules.Cloud, RuleOutcomeKind.Kept, false)), Same);

    [Fact]
    public void Flags_are_role_then_rules_in_rule_order_then_facts()
    {
        var t = AiOutcome.Combine(FlaggedUnsure, Facts(FactKindState.Read, FactKindState.Exhausted),
        [
            Rule(PruneRules.Clearance, RuleOutcomeKind.Unsure, true),
            Rule(PruneRules.Language, RuleOutcomeKind.WouldRemove, false, "requires Fortran"),
            Rule(PruneRules.Cloud, RuleOutcomeKind.Kept, true),
        ]);
        Assert.Equal(new AiTarget(AiOutcome.Flagged, "requires Fortran", null,
            [Unsure, "would remove: requires Fortran", "clearance unsure, read it", "heavy travel", NotRead]), t, Same);
    }

    [Fact]
    public void Reason_is_the_first_would_remove_then_the_role_reason()
    {
        var role = new RoleOutcome(RoleOutcomeKind.Pass, "some reason", null);
        Assert.Equal("requires COBOL", AiOutcome.Combine(role, BothRead,
            [Rule(PruneRules.Cloud, RuleOutcomeKind.WouldRemove, false, "requires ExampleCloud"),
             Rule(PruneRules.Language, RuleOutcomeKind.WouldRemove, false, "requires COBOL")])!.Reason);
        Assert.Equal("some reason", AiOutcome.Combine(role, BothRead, [Rule(PruneRules.Cloud, RuleOutcomeKind.Unsure, true)])!.Reason);
        Assert.Null(Combine(Pass, Rule(PruneRules.Cloud, RuleOutcomeKind.Unsure, true))!.Reason);
    }

    private static readonly AiTargetComparer Same = new();

    private sealed class AiTargetComparer : IEqualityComparer<AiTarget?>
    {
        public bool Equals(AiTarget? x, AiTarget? y) =>
            x is null || y is null
                ? x is null && y is null
                : (x.State, x.Reason, x.RemovedBy) == (y.State, y.Reason, y.RemovedBy) && x.Flags.SequenceEqual(y.Flags);

        public int GetHashCode(AiTarget? obj) => obj?.State.GetHashCode(StringComparison.Ordinal) ?? 0;
    }

    // ------------------------------------------------------------ ATS fields hash

    // ------------------------------------------------------------ salary reading for the audit

    private static readonly Profile SalaryFixture = TestProfiles.LoadFixture();   // floor 120000; the fixture A pays 100,000 to 140,000

    private static RuleContext DecidedPay() => new(SalaryFixture.Metro, SalaryFixture.Salary, "eligible", "decided");

    [Fact]
    public void Salary_reading_is_read_from_a_fields_current_A_whatever_the_pay_basis()
    {
        var f = FactsOutcome.From(ReadA() with { FieldsHash = "0123456789abcdef" }, ReadB(), 2, Stack, PruneSettings.Default, "0123456789abcdef", DecidedPay());
        Assert.Equal(SalaryReading.Within, f.Salary);
        Assert.Empty(f.Candidates);   // the rule still gives nothing on decided pay
    }

    [Fact]
    public void Salary_reading_is_none_when_A_is_not_fields_current_or_no_context()
    {
        Assert.Equal(SalaryReading.None,
            FactsOutcome.From(ReadA() with { FieldsHash = "0123456789abcdef" }, ReadB(), 2, Stack, PruneSettings.Default, "fedcba9876543210", DecidedPay()).Salary);
        Assert.Equal(SalaryReading.None,
            FactsOutcome.From(ReadA() with { FieldsHash = "0123456789abcdef" }, ReadB(), 2, Stack, PruneSettings.Default, "0123456789abcdef").Salary);
        Assert.Equal(SalaryReading.None, From(None, ReadB()).Salary);
    }

    [Fact]
    public void A_is_fields_current_only_with_an_equal_hash()
    {
        var current = FactsOutcome.From(ReadA() with { FieldsHash = "0123456789abcdef" }, ReadB(), 2, Stack, PruneSettings.Default, "0123456789abcdef");
        Assert.True(current.AFieldsCurrent);
        var other = FactsOutcome.From(ReadA() with { FieldsHash = "0123456789abcdef" }, ReadB(), 2, Stack, PruneSettings.Default, "fedcba9876543210");
        Assert.False(other.AFieldsCurrent);
        var upper = FactsOutcome.From(ReadA() with { FieldsHash = "0123456789ABCDEF" }, ReadB(), 2, Stack, PruneSettings.Default, "0123456789abcdef");
        Assert.False(upper.AFieldsCurrent);
    }

    [Fact]
    public void Hashless_a_row_is_stale()
    {
        Assert.False(FactsOutcome.From(ReadA(), ReadB(), 2, Stack, PruneSettings.Default, "0123456789abcdef").AFieldsCurrent);
        Assert.False(FactsOutcome.From(None, ReadB(), 2, Stack, PruneSettings.Default, "0123456789abcdef").AFieldsCurrent);
    }

    [Fact]
    public void Failed_rereads_after_the_ok_row_use_up_rereads()
    {
        Assert.True(FactsOutcome.From(ReadA() with { FailedAfterOk = 1 }, ReadB(), 2, Stack, PruneSettings.Default).AReReadsLeft);
        Assert.False(FactsOutcome.From(ReadA() with { FailedAfterOk = 2 }, ReadB(), 2, Stack, PruneSettings.Default).AReReadsLeft);
    }

    [Fact]
    public void Needs_reread_enforcing_gives_pending_recheck() =>
        Assert.Equal(WithFactFlags(AiOutcome.PendingRecheck), Combine(Pass, Rule(PruneRules.Seniority, RuleOutcomeKind.NeedsReread, true)), Same);

    [Fact]
    public void Needs_reread_shadow_changes_no_state()
    {
        Assert.Equal(AiOutcome.Combine(Pass, BothRead), Combine(Pass, Rule(PruneRules.Seniority, RuleOutcomeKind.NeedsReread, false)), Same);
        Assert.Equal(AiOutcome.Combine(FlaggedUnsure, BothRead),
            Combine(FlaggedUnsure, Rule(PruneRules.Seniority, RuleOutcomeKind.NeedsReread, false)), Same);
    }

    // ------------------------------------------------------------ rank facts

    private static StoredFacts WithB(System.Action<System.Text.Json.Nodes.JsonNode> edit)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(FactFixtures.BJson())!;
        edit(node);
        var json = node.ToJsonString();
        Assert.True(ScreenBAnswer.TryParse(json, out var b));
        return new StoredFacts(12, json, FactChecks.CheckB(b!, FactFixtures.EvidenceB, false).ToJson(), true, 0);
    }

    private static StoredFacts WithA(System.Action<System.Text.Json.Nodes.JsonNode> edit)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(FactFixtures.AJson())!;
        edit(node);
        var json = node.ToJsonString();
        Assert.True(ScreenAAnswer.TryParse(json, out var a));
        return new StoredFacts(11, json, FactChecks.CheckA(a!, FactFixtures.EvidenceA, false).ToJson(), true, 0);
    }

    [Fact]
    public void Rank_facts_from_the_fixture_answers()
    {
        var f = From(ReadA(), ReadB()).RankFacts;
        Assert.Equal(["Python", "PostgreSQL"], f.StackItems);
        Assert.Equal(new RankFacts("none", "agency_unnamed_client", false, true, true, false, false, false, true, true, f.StackItems), f);
    }

    [Fact]
    public void Rank_facts_count_only_verified_quoted_facts()
    {
        var unverifiedA = new StoredFacts(11, FactFixtures.AJson(), FactChecks.CheckA(FactFixtures.A(), "Unrelated text.", false).ToJson(), true, 0);
        var unverifiedB = new StoredFacts(12, FactFixtures.BJson(), FactChecks.CheckB(FactFixtures.B(), "Unrelated text.", false).ToJson(), true, 0);
        var f = From(unverifiedA, unverifiedB).RankFacts;
        Assert.False(f.Contract);
        Assert.False(f.Travel);
        Assert.False(f.Devrel);
        Assert.Empty(f.StackItems);
        var reposting = WithA(n => n["employer_type"] = System.Text.Json.Nodes.JsonNode.Parse(
            """{ "value": "reposting_account", "quote": "not in the posting", "section": "other", "confidence": "low" }"""));
        Assert.False(From(reposting, None).RankFacts.RepostingVerified);
        var verified = WithA(n => n["employer_type"] = System.Text.Json.Nodes.JsonNode.Parse(
            """{ "value": "reposting_account", "quote": "our client, a growing fintech company", "section": "other", "confidence": "low" }"""));
        Assert.True(From(verified, None).RankFacts.RepostingVerified);
    }

    [Fact]
    public void Agent_class_and_employer_type_count_as_read()
    {
        var unverifiedA = new StoredFacts(11, FactFixtures.AJson(), FactChecks.CheckA(FactFixtures.A(), "Unrelated text.", false).ToJson(), true, 0);
        var exposure = WithB(n => n["agent_requirement"]!["value"] = "exposure");
        var f = From(unverifiedA, exposure).RankFacts;
        Assert.Equal("agency_unnamed_client", f.EmployerType);
        Assert.Equal("exposure", f.AgentClass);
    }

    [Fact]
    public void Missing_kind_gives_no_rank_facts()
    {
        Assert.Equal(RankFacts.None, From(None, None).RankFacts);
        var onlyA = From(ReadA(), None).RankFacts;
        Assert.Null(onlyA.AgentClass);
        Assert.Empty(onlyA.StackItems);
        Assert.False(onlyA.Devrel);
        Assert.True(onlyA.Contract);
        var onlyB = From(None, ReadB()).RankFacts;
        Assert.Null(onlyB.EmployerType);
        Assert.False(onlyB.Contract);
        Assert.Equal(2, onlyB.StackItems.Count);
    }

    [Theory]
    [InlineData("years_required", true)]
    [InlineData("years_preferred", true)]
    [InlineData("mentioned_no_years", true)]
    [InlineData("not_mentioned", false)]
    [InlineData("unknown", false)]
    public void Iac_mentioned_values(string value, bool mentioned) =>
        Assert.Equal(mentioned, From(None, WithB(n => n["iac_years_required"]!["value"] = value)).RankFacts.IacMentioned);

    [Fact]
    public void Unverified_iac_quote_gives_no_iac_mentioned()
    {
        var unverifiedB = new StoredFacts(12, FactFixtures.BJson(), FactChecks.CheckB(FactFixtures.B(), "Unrelated text.", false).ToJson(), true, 0);
        Assert.Equal("mentioned_no_years", FactFixtures.B().IacYearsRequired.Value);
        Assert.False(From(None, unverifiedB).RankFacts.IacMentioned);
    }

    // AI pay counts only from an answer read under the job's current ATS fields, as the other field facts.
    private static FactsOutcome Current(StoredFacts a) =>
        FactsOutcome.From(a with { FieldsHash = "0123456789abcdef" }, None, 2, Stack, PruneSettings.Default, "0123456789abcdef");

    [Fact]
    public void Unverified_salary_quote_gives_no_ai_pay_item()
    {
        var unverifiedA = new StoredFacts(11, FactFixtures.AJson(), FactChecks.CheckA(FactFixtures.A(), "Unrelated text.", false).ToJson(), true, 0);
        Assert.Empty(Current(unverifiedA).AiPay!);
        Assert.Null(From(None, ReadB()).AiPay);
    }

    [Fact]
    public void Ai_pay_items_need_an_answer_whose_pay_is_usable()
    {
        Assert.NotEmpty(Current(ReadA()).AiPay!);
        // A legacy answer, written before fields were hashed, counts; a hash of other fields does not.
        Assert.NotEmpty(From(ReadA(), None).AiPay!);
        Assert.NotEmpty(FactsOutcome.From(ReadA(), None, 2, Stack, PruneSettings.Default, "fedcba9876543210").AiPay!);
        Assert.Null(FactsOutcome.From(ReadA() with { FieldsHash = "0123456789abcdef" }, None, 2, Stack, PruneSettings.Default, "fedcba9876543210").AiPay);
        Assert.Null(FactsOutcome.From(ReadA() with { FieldsHash = "0123456789abcdef" }, None, 2, Stack, PruneSettings.Default).AiPay);
    }

    [Fact]
    public void One_pay_gate_for_every_reader_of_request_a_pay()
    {
        var legacy = FactsOutcome.From(ReadA(), ReadB(), 2, Stack, PruneSettings.Default, "0123456789abcdef", DecidedPay());
        Assert.Equal((false, true), (legacy.AFieldsCurrent, legacy.APayUsable));   // the location and seniority rules still re-read it
        Assert.Equal(SalaryReading.Within, legacy.Salary);
        Assert.NotNull(legacy.AiPay);
        var other = FactsOutcome.From(ReadA() with { FieldsHash = "0123456789abcdef" }, ReadB(), 2, Stack, PruneSettings.Default, "fedcba9876543210", DecidedPay());
        Assert.Equal((false, false), (other.AFieldsCurrent, other.APayUsable));
        Assert.Equal(SalaryReading.None, other.Salary);
        Assert.Null(other.AiPay);
    }

    [Fact]
    public void Ai_pay_items_keep_their_kind_and_open_ends()
    {
        var ote = WithA(n => n["salary"]![0]!["kind"] = "ote");
        Assert.Equal(JobRadar.Core.Facts.PayKind.Ote, Current(ote).AiPay![0].Kind);
        var maxOnly = WithA(n => { n["salary"]![0]!["min"] = null; n["salary"]![0]!.AsObject().Remove("bound"); });
        Assert.Equal(JobRadar.Core.Pay.PayBound.Maximum, Current(maxOnly).AiPay![0].Bound);
    }

    [Fact]
    public void Staff_plus_and_ic_senior_give_the_same_rank_facts()
    {
        var senior = WithA(n => n["seniority_fit"]!["value"] = "ic_senior");
        var orgWide = WithB(n => n["staff_scope"]!["value"] = "none");
        Assert.Equal(From(ReadA(), ReadB()).RankFacts, From(senior, orgWide).RankFacts);
    }
}
