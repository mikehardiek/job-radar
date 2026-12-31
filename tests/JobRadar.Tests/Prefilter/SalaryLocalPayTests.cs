using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;

namespace JobRadar.Tests.Prefilter;

public class SalaryLocalPayTests
{
    private static readonly SalaryRules Rules = new(100_000, 300_000) { MaxBottomUsd = 190_000 };
    private static readonly MetroSettings Metro = TestProfiles.LoadFixture().Metro;

    private static PrefilterJob Job(long id, double? min = null, double? max = null, string? cur = "USD",
        string? period = "YEAR", string? summary = null)
        => new(id, "greenhouse", "Example Co", "example", "Software Engineer", "software engineer", "Remote - US", "US",
            ["US"], [], Workplace.Remote, false, null, $"example|t|{id}", 100, false, 5000, false, "ok",
            min, max, min is null && max is null ? null : cur, min is null && max is null ? null : period, summary);

    private static PayRange Range(double min, double max, string? place = null, bool catchAll = false, string period = "YEAR")
        => new(min, max, "USD", period, place is null ? [] : [place], catchAll, false, PayKind.Base, "label");

    private static JobFacts Facts(params PayRange[] ranges) => new(JobFacts.CurrentVersion, FactsSource.Text, ranges, null);

    private const string LocalUnclear = "salary: local range unclear";

    [Fact]
    public void Local_tier_below_the_floor_removes_even_when_another_tier_is_above()
    {
        var j = Job(1) with { Facts = Facts(Range(150_000, 190_000, "San Francisco"), Range(80_000, 95_000, catchAll: true)) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal("salary", r.RemovedBy);
        Assert.Equal("local range top 95,000 < floor 100,000 (all other locations: 80000-95000 USD YEAR, from description)", r.Reason);
    }

    [Fact]
    public void Local_tier_at_or_above_the_cap_removes()
    {
        var j = Job(1) with { Facts = Facts(Range(195_000, 240_000, "Minneapolis")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal("local range bottom 195,000 >= max bottom 190,000 (Minneapolis: 195000-240000 USD YEAR, from description)", r.Reason);
    }

    [Fact]
    public void Hourly_local_range_is_annualized_in_the_reason()
    {
        var j = Job(1) with { Facts = Facts(Range(40, 45.5, period: "HOUR")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal("local range top 94,640 < floor 100,000 (only range: 40-45.5 USD HOUR, from description)", r.Reason);
    }

    [Fact]
    public void Unreadable_local_range_keeps_and_flags()
    {
        var j = Job(1) with { Facts = Facts(Range(400, 500, "Denver", period: "DAY"), Range(80_000, 95_000, "Austin")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.False(r.Removed);
        Assert.Contains(LocalUnclear, r.Flags);
    }

    [Fact]
    public void Tiers_that_cannot_be_told_apart_are_judged_on_their_full_span()
    {
        var within = Job(1) with { Facts = Facts(Range(150_000, 190_000, "Denver"), Range(80_000, 95_000, "Austin")) };
        var r = SalaryStep.EvaluateGroup([within], Rules, Metro)[1];
        Assert.False(r.Removed);
        Assert.DoesNotContain(LocalUnclear, r.Flags);

        var below = Job(2) with { Facts = Facts(Range(85_000, 99_000, "Denver"), Range(80_000, 95_000, "Austin")) };
        r = SalaryStep.EvaluateGroup([below], Rules, Metro)[2];
        Assert.True(r.Removed);
        Assert.Equal("local range top 99,000 < floor 100,000 (full range: 80000-99000 USD YEAR, from description)", r.Reason);

        var above = Job(3) with { Facts = Facts(Range(200_000, 240_000, "Denver"), Range(195_000, 230_000, "Austin")) };
        r = SalaryStep.EvaluateGroup([above], Rules, Metro)[3];
        Assert.True(r.Removed);
        Assert.Contains("bottom 195,000 >= max bottom 190,000 (full range:", r.Reason);
    }

    [Fact]
    public void A_single_text_range_is_the_pay_whatever_place_it_names()
    {
        var j = Job(1) with { Facts = Facts(Range(80_000, 95_000, "Denver")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Contains("only range", r.Reason);
        Assert.DoesNotContain(LocalUnclear, r.Flags);
    }

    [Fact]
    public void A_monthly_text_range_is_read_as_a_year()
    {
        var j = Job(1) with { Facts = Facts(Range(7_000, 8_000, period: "MONTH")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal("local range top 96,000 < floor 100,000 (only range: 7000-8000 USD MONTH, from description)", r.Reason);
    }

    [Fact]
    public void A_weekly_board_band_is_read_as_a_year()
    {
        var r = SalaryStep.EvaluateGroup([Job(1, 1_500, 1_800, period: "WEEK")], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal("top 93,600 < floor 100,000 (raw: 1500-1800 USD WEEK)", r.Reason);
    }

    // ---------- precedence ----------

    [Fact]
    public void Text_tiers_beat_a_structured_band()
    {
        var j = Job(1, 120_000, 180_000) with
        {
            Facts = Facts(Range(150_000, 190_000, "San Francisco"), Range(80_000, 95_000, catchAll: true)),
        };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.StartsWith("local range top 95,000 < floor 100,000", r.Reason);
    }

    [Fact]
    public void Single_unplaced_text_range_equal_to_the_structured_band_leaves_the_structured_verdict()
    {
        var plain = Job(1, 80_000, 95_000);
        var withFacts = plain with { Facts = Facts(Range(80_000, 95_000)) };
        var expected = SalaryStep.EvaluateGroup([plain], Rules)[1];
        var r = SalaryStep.EvaluateGroup([withFacts], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal(expected.Reason, r.Reason);
        Assert.Equal(expected.Flags, r.Flags);
    }

    [Fact]
    public void One_placed_text_range_equal_to_the_structured_band_leaves_the_structured_band_to_remove()
    {
        var j = Job(1, 80_000, 95_000) with { Facts = Facts(Range(80_000, 95_000, "Denver")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal("top 95,000 < floor 100,000 (raw: 80000-95000 USD YEAR)", r.Reason);
    }

    [Fact]
    public void One_placed_text_range_differing_from_the_structured_band_leaves_the_structured_band_to_decide()
    {
        var j = Job(1, 80_000, 95_000) with { Facts = Facts(Range(110_000, 130_000, "Denver")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.DoesNotContain(LocalUnclear, r.Flags);
    }

    [Fact]
    public void Unclear_text_tiers_widen_a_structured_band_below_the_floor()
    {
        var j = Job(1, 80_000, 95_000) with { Facts = Facts(Range(150_000, 190_000, "Denver"), Range(130_000, 165_000, "Austin")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.False(r.Removed);
        Assert.DoesNotContain(LocalUnclear, r.Flags);
    }

    [Fact]
    public void Without_a_structured_band_the_text_decides()
    {
        var j = Job(1) with { Facts = Facts(Range(80_000, 95_000)) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal("local range top 95,000 < floor 100,000 (only range: 80000-95000 USD YEAR, from description)", r.Reason);
    }

    [Fact]
    public void Single_metro_range_above_the_floor_beats_a_structured_band_below()
    {
        var j = Job(1, 80_000, 95_000) with { Facts = Facts(Range(130_000, 165_000, "Minneapolis")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.False(r.Removed);
        Assert.Empty(r.Flags);
    }

    [Fact]
    public void Single_metro_range_below_the_floor_beats_a_structured_band_above()
    {
        var j = Job(1, 120_000, 180_000) with { Facts = Facts(Range(80_000, 95_000, "Minneapolis")) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.Equal("local range top 95,000 < floor 100,000 (Minneapolis: 80000-95000 USD YEAR, from description)", r.Reason);
    }

    [Fact]
    public void Single_catch_all_range_leaves_a_structured_band()
    {
        var j = Job(1, 120_000, 180_000) with { Facts = Facts(Range(80_000, 95_000, catchAll: true)) };
        Assert.False(SalaryStep.EvaluateGroup([j], Rules, Metro)[1].Removed);
    }

    [Fact]
    public void Implausible_structured_band_keeps_its_flag_and_the_text_band_decides()
    {
        var j = Job(1, 5, 9) with { Facts = Facts(Range(80_000, 95_000)) };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.True(r.Removed);
        Assert.StartsWith("local range top 95,000 < floor 100,000", r.Reason);
        Assert.Contains(SalaryStep.ImplausibleFlag, r.Flags);
    }

    [Fact]
    public void Reason_normalizes_currency_and_period()
    {
        var range = new PayRange(80_000, 95_000, " usd ", " year ", [], false, false, PayKind.Base, "label");
        var j = Job(1) with { Facts = Facts(range) };
        Assert.Equal("local range top 95,000 < floor 100,000 (only range: 80000-95000 USD YEAR, from description)",
            SalaryStep.EvaluateGroup([j], Rules, Metro)[1].Reason);
    }

    [Fact]
    public void Facts_with_no_candidates_leave_the_structured_band()
    {
        var j = Job(1, 120_000, 150_000) with { Facts = Facts() };
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.False(r.Removed);
        Assert.Empty(r.Flags);
    }

    // ---------- groups ----------

    [Fact]
    public void Group_with_one_local_range_fine_and_one_below_is_kept()
    {
        var fine = Job(1) with { Facts = Facts(Range(130_000, 165_000, "Minneapolis")) };
        var below = Job(2) with { Facts = Facts(Range(80_000, 95_000, "Minneapolis")) };
        var res = SalaryStep.EvaluateGroup([fine, below], Rules, Metro);
        Assert.All(res.Values, v => Assert.False(v.Removed));
    }

    [Fact]
    public void Group_member_without_facts_follows_a_text_removal()
    {
        var bare = Job(1);
        var below = Job(2) with { Facts = Facts(Range(80_000, 95_000, "Minneapolis")) };
        var res = SalaryStep.EvaluateGroup([bare, below], Rules, Metro);
        Assert.All(res.Values, v => Assert.True(v.Removed));
        Assert.Equal(res[2].Reason, res[1].Reason);
    }

    [Fact]
    public void Group_with_an_unclear_local_range_is_kept()
    {
        var unclear = Job(1) with { Facts = Facts(Range(400, 500, "Denver", period: "DAY"), Range(80_000, 95_000, "Austin")) };
        var below = Job(2, 80_000, 95_000);
        var res = SalaryStep.EvaluateGroup([unclear, below], Rules, Metro);
        Assert.All(res.Values, v => Assert.False(v.Removed));
        Assert.Contains(LocalUnclear, res[1].Flags);
    }

    [Fact]
    public void Without_metro_settings_text_facts_are_ignored()
    {
        var j = Job(1) with { Facts = Facts(Range(80_000, 95_000)) };
        var r = SalaryStep.EvaluateGroup([j], Rules)[1];
        Assert.False(r.Removed);
        Assert.Empty(r.Flags);
    }
}
