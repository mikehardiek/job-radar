using JobRadar.Core.Profiles;
using JobRadar.Core.Ranking;

namespace JobRadar.Tests.Ranking;

public sealed class RankTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A job ten days old with nothing else that scores.</summary>
    private static readonly RankJob OldJob = new(null, Now.AddDays(-10), false, false, false, false);

    private static readonly RankWeights W = RankWeights.Default;

    private static RankResult Score(RankFacts f, RankJob? j = null, DateTimeOffset? now = null) =>
        Rank.Score(f, j ?? OldJob, now ?? Now, W);

    private static void Single(RankFacts f, int score, string reason, RankJob? j = null)
    {
        var r = Score(f, j);
        Assert.Equal(score, r.Score);
        Assert.Equal([reason], r.Reasons);
    }

    [Fact]
    public void Nothing_scores_zero_with_no_reason()
    {
        var r = Score(RankFacts.None);
        Assert.Equal(0, r.Score);
        Assert.Empty(r.Reasons);
    }

    [Fact]
    public void Stack_hits_apply_per_hit() => Single(RankFacts.None with { StackItems = ["Go", "Rust"] }, 24, "stack hits 2 (+24)");

    [Fact]
    public void Agent_exposure_applies() => Single(RankFacts.None with { AgentClass = "exposure" }, 10, "agent exposure (+10)");

    [Fact]
    public void Agent_none_applies() => Single(RankFacts.None with { AgentClass = "none" }, 6, "no agent work (+6)");

    [Fact]
    public void Agent_required_applies_when_weighted() =>
        Assert.Equal(["agent required (+2)"],
            Rank.Score(RankFacts.None with { AgentClass = "required" }, OldJob, Now, W with { AgentRequired = 2 }).Reasons);

    [Fact]
    public void Age_under_one_day_applies() => Single(RankFacts.None, 12, "age 0 days (+12)", OldJob with { FirstSeen = Now.AddHours(-23) });

    [Fact]
    public void Age_one_to_three_days_applies() =>
        Single(RankFacts.None, 6, "age 1 to 3 days (+6)", OldJob with { FirstSeen = Now.AddDays(-3).AddHours(-23) });

    [Fact]
    public void Direct_employer_applies() => Single(RankFacts.None with { EmployerType = "direct" }, 6, "direct employer (+6)");

    [Fact]
    public void Agency_named_client_applies() =>
        Single(RankFacts.None with { EmployerType = "agency_named_client" }, 2, "agency, client named (+2)");

    [Fact]
    public void Agency_unnamed_client_applies() =>
        Single(RankFacts.None with { EmployerType = "agency_unnamed_client" }, 2, "agency, client not named (+2)");

    [Fact]
    public void Reposting_account_applies_only_when_verified()
    {
        Single(RankFacts.None with { EmployerType = "reposting_account", RepostingVerified = true }, -8, "reposting account (-8)");
        Assert.Empty(Score(RankFacts.None with { EmployerType = "reposting_account" }).Reasons);
    }

    [Fact]
    public void Salary_published_when_the_resolved_pay_is_readable() =>
        Single(RankFacts.None, 5, "salary published (+5)", OldJob with { SalaryPublished = true });

    [Fact]
    public void Repost_applies() => Single(RankFacts.None, -3, "repost (-3)", OldJob with { IsRepost = true });

    [Fact]
    public void Check_location_applies() => Single(RankFacts.None, -10, "check location (-10)", OldJob with { CheckLocation = true });

    [Fact]
    public void Contract_applies() => Single(RankFacts.None with { Contract = true }, -10, "contract (-10)");

    [Fact]
    public void Iac_mentioned_applies() => Single(RankFacts.None with { IacMentioned = true }, -6, "IaC mentioned (-6)");

    [Fact]
    public void Deep_distributed_applies() =>
        Single(RankFacts.None with { DeepDistributed = true }, -5, "deep distributed systems (-5)");

    [Fact]
    public void Clearance_sponsored_applies() =>
        Single(RankFacts.None with { ClearanceSponsored = true }, -5, "clearance sponsored (-5)");

    [Fact]
    public void Self_disqualifier_applies() =>
        Single(RankFacts.None with { SelfDisqualifier = true }, -4, "may need a credential (-4)");

    [Fact]
    public void Travel_applies() => Single(RankFacts.None with { Travel = true }, -4, "heavy travel (-4)");

    [Fact]
    public void Devrel_applies() => Single(RankFacts.None with { Devrel = true }, -3, "devrel (-3)");

    [Fact]
    public void Zero_weight_gives_no_reason()
    {
        var r = Score(RankFacts.None with { AgentClass = "required" });
        Assert.Equal(0, r.Score);
        Assert.Empty(r.Reasons);
        Assert.Empty(Rank.Score(RankFacts.None with { StackItems = ["Go", "Rust", "Zig"] }, OldJob, Now, W with { StackHit = 0 }).Reasons);
    }

    [Fact]
    public void Reasons_follow_table_order()
    {
        var f = new RankFacts("exposure", "direct", false, true, true, true, true, true, true, true, ["Go"]);
        var j = new RankJob(null, Now.AddHours(-2), false, true, true, true);
        var r = Score(f, j);
        Assert.Equal(
        [
            "stack hits 1 (+12)", "agent exposure (+10)", "age 0 days (+12)", "direct employer (+6)", "salary published (+5)",
            "repost (-3)", "check location (-10)", "contract (-10)", "IaC mentioned (-6)", "deep distributed systems (-5)",
            "clearance sponsored (-5)", "may need a credential (-4)", "heavy travel (-4)", "devrel (-3)",
        ], r.Reasons);
        Assert.Equal(12 + 10 + 12 + 6 + 5 - 3 - 10 - 10 - 6 - 5 - 5 - 4 - 4 - 3, r.Score);
    }

    [Fact]
    public void Staff_plus_scores_like_ic_senior()
    {
        // No fact the rank reads carries seniority, so a staff-plus job and an ic-senior job with the same facts score the same.
        var f = RankFacts.None with { AgentClass = "none", EmployerType = "direct", StackItems = ["Go", "Rust"] };
        Assert.Equal(Score(f), Score(f with { }), Same);
        Assert.DoesNotContain(typeof(RankFacts).GetProperties(), p => p.Name.Contains("Staff", StringComparison.Ordinal)
                                                                      || p.Name.Contains("Seniority", StringComparison.Ordinal));
    }

    [Fact]
    public void Age_uses_snapshot_not_clock()
    {
        var j = OldJob with { FirstSeen = Now.AddHours(-30) };
        var first = Score(RankFacts.None, j);
        var second = Score(RankFacts.None, j);
        Assert.Equal(first.Score, second.Score);
        Assert.Equal(first.Reasons, second.Reasons);
        Assert.Equal(["age 1 to 3 days (+6)"], first.Reasons);
        // A later snapshot ages the job.
        Assert.Empty(Score(RankFacts.None, j, Now.AddDays(5)).Reasons);
    }

    [Fact]
    public void Age_day_one_takes_one_to_three_weight() =>
        Assert.Equal(["age 1 to 3 days (+6)"], Score(RankFacts.None, OldJob with { FirstSeen = Now.AddHours(-24) }).Reasons);

    [Fact]
    public void Age_four_days_scores_zero() =>
        Assert.Empty(Score(RankFacts.None, OldJob with { FirstSeen = Now.AddDays(-4) }).Reasons);

    [Fact]
    public void Age_unknown_or_no_snapshot_scores_zero()
    {
        var fresh = OldJob with { FirstSeen = Now.AddHours(-1) };
        Assert.Empty(Score(RankFacts.None, fresh with { AgeUnknown = true }).Reasons);
        Assert.Empty(Rank.Score(RankFacts.None, fresh, null, W).Reasons);
    }

    [Fact]
    public void Future_posted_date_scores_zero() =>
        Assert.Empty(Score(RankFacts.None, OldJob with { PostedAt = Now.AddDays(2), FirstSeen = Now.AddDays(1) }).Reasons);

    [Fact]
    public void Age_uses_earlier_of_posted_and_first_seen()
    {
        // Posted ten days ago, first seen an hour ago: the job is old.
        Assert.Empty(Score(RankFacts.None, OldJob with { PostedAt = Now.AddDays(-10), FirstSeen = Now.AddHours(-1) }).Reasons);
        // Posted in the future but first seen two days ago: two days old.
        Assert.Equal(["age 1 to 3 days (+6)"],
            Score(RankFacts.None, OldJob with { PostedAt = Now.AddDays(1), FirstSeen = Now.AddDays(-2) }).Reasons);
    }

    [Fact]
    public void Pay_points_zero_by_default()
    {
        var rank = new RankSettings(W) { Pay = new RankPay(100000, 120000) };
        Assert.Equal(["salary published (+5)"], Rank.Score(RankFacts.None, Pay(90000, 90000), Now, rank, StackSettings.Default).Reasons);
        Assert.Equal(["salary published (+5)"], Rank.Score(RankFacts.None, Pay(130000, 140000), Now, rank, StackSettings.Default).Reasons);
    }

    [Fact]
    public void Missing_facts_still_score_job_fields()
    {
        var j = new RankJob(Now.AddHours(-5), Now.AddHours(-5), false, true, true, true);
        var r = Score(RankFacts.None, j);
        Assert.Equal(["age 0 days (+12)", "salary published (+5)", "repost (-3)", "check location (-10)"], r.Reasons);
        Assert.Equal(4, r.Score);
    }

    private static StackSettings Stack(params StackItem[] items) => new(items);

    private static StackItem Item(string name, string? group = null, int? points = null) => new(name, []) { Group = group, Points = points };

    private static RankResult Grouped(string[] hits, StackSettings stack) =>
        Rank.Score(RankFacts.None with { StackItems = hits }, OldJob, Now, new RankSettings(W), stack);

    [Fact]
    public void Ungrouped_hits_keep_todays_reason()
    {
        var r = Grouped(["Go", "PostgreSQL"], Stack(Item("Go"), Item("PostgreSQL")));
        Assert.Equal(24, r.Score);
        Assert.Equal(["stack hits 2 (+24)"], r.Reasons);
    }

    [Fact]
    public void Group_scores_once_at_its_best_item()
    {
        var stack = Stack(Item("Go", "Lang", 12), Item("Rust", "Lang", 12), Item("PostgreSQL", "DB", 8), Item("MySQL", "DB", 12));
        var r = Grouped(["Go", "Rust", "PostgreSQL", "MySQL"], stack);
        Assert.Equal(24, r.Score);
        Assert.Equal(["stack: Go (+12)", "stack: MySQL (+12)"], r.Reasons);
    }

    [Fact]
    public void Group_takes_lower_item_when_only_it_is_found()
    {
        var stack = Stack(Item("MySQL", "DB", 12), Item("PostgreSQL", "DB", 8));
        var r = Grouped(["PostgreSQL"], stack);
        Assert.Equal(8, r.Score);
        Assert.Equal(["stack: PostgreSQL (+8)"], r.Reasons);
    }

    [Fact]
    public void Points_without_group_is_its_own_group()
    {
        var r = Grouped(["Go", "Rust"], Stack(Item("Go", points: 3), Item("Rust", points: 2)));
        Assert.Equal(5, r.Score);
        Assert.Equal(["stack: Go (+3)", "stack: Rust (+2)"], r.Reasons);
    }

    [Fact]
    public void Group_without_points_uses_stack_hit()
    {
        var r = Grouped(["Go", "Rust"], Stack(Item("Go", "Lang"), Item("Rust", "Lang")));
        Assert.Equal(12, r.Score);
        Assert.Equal(["stack: Go (+12)"], r.Reasons);
    }

    [Fact]
    public void Grouped_and_ungrouped_mix()
    {
        var r = Grouped(["Go", "PostgreSQL"], Stack(Item("Go"), Item("PostgreSQL", "DB", 8)));
        Assert.Equal(20, r.Score);
        Assert.Equal(["stack hits 1 (+12)", "stack: PostgreSQL (+8)"], r.Reasons);
    }

    [Fact]
    public void Zero_point_group_adds_no_reason()
    {
        Assert.Empty(Grouped(["Go"], Stack(Item("Go", "Lang", 0))).Reasons);
    }

    private static readonly RankSettings PayRank = new(W with { PayLowTop = -3, PayHighBottom = 3 }) { Pay = new RankPay(100000, 120000) };

    private static RankJob Pay(int min, int max, bool upTo = false) =>
        OldJob with { SalaryPublished = true, PayMinUsd = min, PayMaxUsd = max, PayUpTo = upTo };

    private static IReadOnlyList<string> PayReasons(RankJob j) => Rank.Score(RankFacts.None, j, Now, PayRank, StackSettings.Default).Reasons;

    [Fact]
    public void Pay_top_at_threshold_applies_low()
    {
        Assert.Equal(["salary published (+5)", "pay top $100k or less (-3)"], PayReasons(Pay(80000, 100000)));
        Assert.Equal(2, Rank.Score(RankFacts.None, Pay(80000, 100000), Now, PayRank, StackSettings.Default).Score);
    }

    [Fact]
    public void Pay_top_above_threshold_does_not_apply() => Assert.Equal(["salary published (+5)"], PayReasons(Pay(80000, 100001)));

    [Fact]
    public void Pay_bottom_at_threshold_applies_high() =>
        Assert.Equal(["salary published (+5)", "pay bottom $120k or more (+3)"], PayReasons(Pay(120000, 140000)));

    [Fact]
    public void Pay_bottom_below_threshold_does_not_apply() => Assert.Equal(["salary published (+5)"], PayReasons(Pay(119999, 140000)));

    [Fact]
    public void Up_to_pay_never_gets_high_bottom() => Assert.Equal(["salary published (+5)"], PayReasons(Pay(150000, 150000, upTo: true)));

    [Fact]
    public void Up_to_pay_can_get_low_top() =>
        Assert.Equal(["salary published (+5)", "pay top $100k or less (-3)"], PayReasons(Pay(90000, 90000, upTo: true)));

    [Fact]
    public void No_usd_pay_scores_no_pay_points() =>
        Assert.Equal(["salary published (+5)"], PayReasons(OldJob with { SalaryPublished = true }));

    [Fact]
    public void Pay_threshold_not_whole_thousand_is_written_in_full()
    {
        var rank = PayRank with { Pay = new RankPay(100500, null) };
        Assert.Contains("pay top $100,500 or less (-3)", Rank.Score(RankFacts.None, Pay(70000, 90000), Now, rank, StackSettings.Default).Reasons);
    }

    private static readonly SameResult Same = new();

    private sealed class SameResult : IEqualityComparer<RankResult>
    {
        public bool Equals(RankResult? x, RankResult? y) => x!.Score == y!.Score && x.Reasons.SequenceEqual(y.Reasons);
        public int GetHashCode(RankResult obj) => obj.Score;
    }
}
