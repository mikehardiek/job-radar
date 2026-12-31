using System.Text.Json.Nodes;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;

namespace JobRadar.Tests.Prefilter;

public class SalaryMaxBottomTests
{
    private static readonly SalaryRules Rules = new(100_000, 300_000) { MaxBottomUsd = 190_000 };

    private static PrefilterJob Job(long id, double? min = null, double? max = null, string? cur = "USD",
        string? period = "YEAR", string? summary = null)
        => new(id, "greenhouse", "Example Co", "example", "Software Engineer", "software engineer", "Remote - US", "US",
            ["US"], [], Workplace.Remote, false, null, $"example|t|{id}", 100, false, 5000, false, "ok",
            min, max, min is null && max is null ? null : cur, min is null && max is null ? null : period, summary);

    private static StepResult One(PrefilterJob j, SalaryRules r) => SalaryStep.EvaluateGroup([j], r)[j.JobId];

    [Fact]
    public void Band_starting_at_the_max_bottom_is_removed()
    {
        var r = One(Job(1, 190_000, 240_000), Rules);
        Assert.True(r.Removed);
        Assert.Equal("salary", r.RemovedBy);
        Assert.Equal("bottom 190,000 >= max bottom 190,000 (raw: 190000-240000 USD YEAR)", r.Reason);
    }

    [Fact]
    public void Band_starting_just_below_the_max_bottom_is_kept()
        => Assert.False(One(Job(1, 189_999, 400_000), Rules).Removed);

    [Fact]
    public void Band_starting_above_the_ceiling_is_removed_when_max_bottom_is_set()
        => Assert.True(One(Job(1, 320_000, 400_000), Rules).Removed);

    [Fact]
    public void Hourly_band_is_annualized()
        => Assert.True(One(Job(1, 100, 130, period: "HOUR"), Rules).Removed);

    [Fact]
    public void Without_max_bottom_nothing_is_removed_for_high_pay()
        => Assert.False(One(Job(1, 220_000, 260_000), Rules with { MaxBottomUsd = null }).Removed);

    [Fact]
    public void Job_without_salary_is_kept()
        => Assert.False(One(Job(1), Rules).Removed);

    [Fact]
    public void Group_is_removed_when_every_band_starts_above_and_unpriced_members_follow()
    {
        var res = SalaryStep.EvaluateGroup([Job(1, 210_000, 260_000), Job(2), Job(3, 230_000, 280_000)], Rules);
        Assert.All(res.Values, v => Assert.True(v.Removed));
        Assert.StartsWith("bottom 210,000", res[2].Reason);
    }

    [Fact]
    public void Group_is_kept_when_one_band_starts_below()
    {
        var res = SalaryStep.EvaluateGroup([Job(1, 210_000, 260_000), Job(2, 180_000, 240_000)], Rules);
        Assert.All(res.Values, v => Assert.False(v.Removed));
    }

    [Fact]
    public void Group_is_kept_when_one_member_has_unclear_salary()
    {
        var res = SalaryStep.EvaluateGroup([Job(1, 210_000, 260_000), Job(2, 210_000, 260_000, summary: "OTE $300K")], Rules);
        Assert.All(res.Values, v => Assert.False(v.Removed));
    }

    [Fact]
    public void Low_pay_removal_still_works_with_max_bottom_set()
    {
        var r = One(Job(1, 60_000, 90_000), Rules);
        Assert.True(r.Removed);
        Assert.StartsWith("top 90,000 < floor", r.Reason);
    }

    // ---------- loader ----------

    private static JsonObject Fixture() => JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();

    [Fact]
    public void Max_bottom_is_off_when_absent_or_null()
    {
        Assert.Null(TestProfiles.LoadFixture().Salary.MaxBottomUsd);
        var o = Fixture();
        o["salary"]!["maxBottomUsd"] = null;
        Assert.Null(ProfileLoader.Load(o.ToJsonString()).Salary.MaxBottomUsd);
    }

    [Fact]
    public void Max_bottom_is_read()
    {
        var o = Fixture();
        var floor = o["salary"]!["floorUsd"]!.GetValue<double>();
        o["salary"]!["maxBottomUsd"] = floor + 50_000;
        Assert.Equal(floor + 50_000, ProfileLoader.Load(o.ToJsonString()).Salary.MaxBottomUsd);
    }

    [Theory]
    [InlineData("\"200000\"", "expected a number or null")]
    [InlineData("0", "must be greater than floorUsd")]
    public void Invalid_max_bottom_is_rejected(string value, string message)
    {
        var o = Fixture();
        o["salary"]!["maxBottomUsd"] = JsonNode.Parse(value);
        var errors = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(o.ToJsonString())).Errors;
        Assert.Equal($"$.salary.maxBottomUsd: {message}", Assert.Single(errors));
    }

    [Fact]
    public void Max_bottom_equal_to_the_floor_is_rejected()
    {
        var o = Fixture();
        o["salary"]!["maxBottomUsd"] = o["salary"]!["floorUsd"]!.GetValue<double>();
        Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(o.ToJsonString()));
    }

    [Fact]
    public void A_band_in_another_currency_is_removed_only_with_remove_non_usd()
    {
        var r = One(Job(1, 60_000, 70_000, cur: "EUR"), Rules with { RemoveNonUsd = true });
        Assert.True(r.Removed);
        Assert.StartsWith("pay not in USD (EUR", r.Reason);
        Assert.False(One(Job(1, 60_000, 70_000, cur: "EUR"), Rules).Removed);
    }

    [Fact]
    public void A_usd_member_keeps_a_group_whose_other_member_pays_in_another_currency()
    {
        var res = SalaryStep.EvaluateGroup([Job(1, 60_000, 70_000, cur: "EUR"), Job(2, 120_000, 150_000)], Rules with { RemoveNonUsd = true });
        Assert.All(res.Values, v => Assert.False(v.Removed));
    }
}
