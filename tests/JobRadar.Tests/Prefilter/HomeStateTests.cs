using System.Text.Json.Nodes;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;

namespace JobRadar.Tests.Prefilter;

public class HomeStateTests
{
    private static PrefilterJob Job(string? location, Workplace wp)
        => new(1, "greenhouse", "Example Co", "example", "Senior Software Engineer", "senior software engineer",
            location, "US", ["US"], [], wp, false, null, "example|t|1", null, true, 5000, false, "ok",
            null, null, null, null, null);

    private static Profile Load(Action<JsonObject> edit)
    {
        var o = JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        edit(o);
        return ProfileLoader.Load(o.ToJsonString());
    }

    [Fact]
    public void Fixture_has_a_home_state() => Assert.Equal("MN", TestProfiles.LoadFixture().Metro.HomeState);

    [Fact]
    public void Remote_listing_limited_to_other_states_is_removed()
    {
        var r = SignalStep.Evaluate(Job("Remote - Texas", Workplace.Remote), TestProfiles.LoadFixture());
        Assert.True(r.Removed);
        Assert.Equal("remote_state", r.RemovedBy);
        Assert.Equal("remote limited to TX; home state MN", r.Reason);
    }

    [Fact]
    public void Remote_listing_including_home_state_is_kept()
        => Assert.False(SignalStep.Evaluate(Job("Remote (MN, WI)", Workplace.Remote), TestProfiles.LoadFixture()).Removed);

    [Fact]
    public void Metro_job_is_kept_even_with_a_state_limit()
        => Assert.False(SignalStep.Evaluate(Job("Minneapolis, MN", Workplace.Hybrid), TestProfiles.LoadFixture()).Removed);

    [Fact]
    public void Hybrid_job_kept_by_the_hybrid_switch_is_not_removed_for_a_state_limit()
    {
        var p = Load(o => o["remote"]!["hybridCountsOnlyInMetro"] = false);
        Assert.False(SignalStep.Evaluate(Job("Remote - Texas", Workplace.Hybrid), p).Removed);
    }

    [Fact]
    public void Work_at_home_location_is_a_remote_signal_with_a_state_limit()
    {
        var p = TestProfiles.LoadFixture();
        var other = SignalStep.Evaluate(Job("Work at Home - Texas", Workplace.Unknown), p);
        Assert.True(other.Removed);
        Assert.Equal("remote_state", other.RemovedBy);
        Assert.Equal("remote limited to TX; home state MN", other.Reason);
        Assert.False(SignalStep.Evaluate(Job("Work at Home - Minnesota", Workplace.Unknown), p).Removed);
        Assert.False(SignalStep.Evaluate(Job("US Off-Site", Workplace.Unknown), p).Removed);
        Assert.False(SignalStep.Evaluate(Job("Telecommuter TX", Workplace.Unknown), p).Removed);
    }

    [Fact]
    public void Home_state_absent_keeps_old_behavior()
    {
        var p = Load(o => o["metro"]!.AsObject().Remove("homeState"));
        Assert.Null(p.Metro.HomeState);
        Assert.False(SignalStep.Evaluate(Job("Remote - Texas", Workplace.Remote), p).Removed);
    }

    [Fact]
    public void Loader_accepts_null_and_lowercase_codes()
    {
        Assert.Null(Load(o => o["metro"]!["homeState"] = null).Metro.HomeState);
        Assert.Equal("MN", Load(o => o["metro"]!["homeState"] = "mn").Metro.HomeState);
    }

    [Theory]
    [InlineData("Minnesota")]
    [InlineData("XX")]
    public void Loader_rejects_names_and_unknown_codes(string value)
    {
        var ex = Assert.Throws<ProfileValidationException>(() => Load(o => o["metro"]!["homeState"] = value));
        Assert.Contains("$.metro.homeState: expected a US state code", ex.Message);
    }
}
