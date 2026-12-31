using System.Text.Json.Nodes;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Titles;

namespace JobRadar.Tests.Prefilter;

public class FreshnessAndRemoteOptionsTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 11, 22, 14, 30, 0, TimeSpan.Zero);

    private static PrefilterJob Job(
        string? location = "Denver, CO", Workplace wp = Workplace.Onsite, DateTimeOffset? posted = null,
        bool phrase = false, string? iso = "US", string[]? countries = null, long id = 1)
        => new(id, "greenhouse", "Example Co", "example", "Senior Software Engineer", "senior software engineer",
            location, iso, countries ?? ["US"], [], wp, false, posted, $"example|t|{id}", null, true, 5000, phrase, "ok",
            null, null, null, null, null);

    private static Profile Load(Action<JsonObject> edit)
    {
        var o = JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        edit(o);
        return ProfileLoader.Load(o.ToJsonString());
    }

    private static Profile WithMaxAge(int days) => Load(o => o["freshness"] = new JsonObject { ["maxPostingAgeDays"] = days });

    private static StepResult Run(PrefilterJob j, Profile p, DateTimeOffset? asOf)
    {
        var ctx = new PrefilterContext(new TitleRules(p.Titles, p.HardwareCompanies), p, [], new HashSet<(string, string)>())
        {
            AsOf = asOf,
        };
        return JobRadar.Core.Prefilter.Prefilter.Evaluate([j], ctx)[j.JobId];
    }

    // ------------------------------------------------------------------ freshness

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(30)]
    [InlineData(90)]
    public void Posting_at_the_limit_is_kept_and_one_day_older_is_removed(int maxDays)
    {
        var p = WithMaxAge(maxDays);
        var remote = Workplace.Remote;

        Assert.False(Run(Job(wp: remote, posted: AsOf.AddDays(-maxDays)), p, AsOf).Removed);

        var older = AsOf.AddDays(-(maxDays + 1));
        var r = Run(Job(wp: remote, posted: older), p, AsOf);
        Assert.True(r.Removed);
        Assert.Equal("stale_posting", r.RemovedBy);
        Assert.Equal($"posted {older:yyyy-MM-dd}, over the {maxDays}-day limit", r.Reason);
    }

    [Fact]
    public void Age_counts_whole_calendar_days()
    {
        var p = WithMaxAge(30);
        var late = new DateTimeOffset(2026, 10, 23, 0, 1, 0, TimeSpan.Zero);   // 30 calendar days before AsOf
        Assert.False(Run(Job(wp: Workplace.Remote, posted: late), p, AsOf).Removed);
        Assert.True(Run(Job(wp: Workplace.Remote, posted: new DateTimeOffset(2026, 10, 22, 23, 59, 0, TimeSpan.Zero)), p, AsOf).Removed);
    }

    [Fact]
    public void Reason_is_the_same_on_later_runs()
    {
        var p = WithMaxAge(30);
        var j = Job(wp: Workplace.Remote, posted: AsOf.AddDays(-40));
        Assert.Equal(Run(j, p, AsOf).Reason, Run(j, p, AsOf.AddDays(5)).Reason);
    }

    [Fact]
    public void Undated_posting_is_kept()
        => Assert.False(Run(Job(wp: Workplace.Remote, posted: null), WithMaxAge(1), AsOf).Removed);

    [Fact]
    public void Without_an_as_of_time_the_age_check_is_skipped()
        => Assert.False(Run(Job(wp: Workplace.Remote, posted: AsOf.AddDays(-400)), WithMaxAge(1), null).Removed);

    [Fact]
    public void Max_age_defaults_to_90_days_when_the_section_is_absent()
    {
        var p = Load(o => o.Remove("freshness"));
        Assert.Equal(90, p.Freshness.MaxPostingAgeDays);
        Assert.False(Run(Job(wp: Workplace.Remote, posted: AsOf.AddDays(-90)), p, AsOf).Removed);
        Assert.True(Run(Job(wp: Workplace.Remote, posted: AsOf.AddDays(-91)), p, AsOf).Removed);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("3651")]
    [InlineData("2.5")]
    [InlineData("\"30\"")]
    public void Invalid_max_age_is_rejected(string value)
    {
        var o = JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        o["freshness"] = JsonNode.Parse($$"""{"maxPostingAgeDays": {{value}}}""");
        var errors = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(o.ToJsonString())).Errors;
        Assert.StartsWith("$.freshness.maxPostingAgeDays: ", Assert.Single(errors));
    }

    [Fact]
    public void Public_sample_sets_90_days()
        => Assert.Equal(90, TestProfiles.LoadSample().Freshness.MaxPostingAgeDays);

    // ------------------------------------------------------------------ hybrid

    private static StepResult Sig(PrefilterJob j, Profile p) => SignalStep.Evaluate(j, p);

    [Fact]
    public void Hybrid_outside_the_metro_is_removed_by_default()
    {
        var p = TestProfiles.LoadFixture();
        Assert.True(p.Remote.HybridCountsOnlyInMetro);
        var r = Sig(Job(wp: Workplace.Hybrid), p);
        Assert.True(r.Removed);
        Assert.Equal("remote_signal", r.RemovedBy);
    }

    [Fact]
    public void Hybrid_in_the_metro_is_kept()
        => Assert.False(Sig(Job(location: "Minneapolis, MN", wp: Workplace.Hybrid), TestProfiles.LoadFixture()).Removed);

    [Fact]
    public void Hybrid_anywhere_counts_when_the_option_is_off()
    {
        var p = Load(o => o["remote"]!["hybridCountsOnlyInMetro"] = false);
        Assert.False(Sig(Job(wp: Workplace.Hybrid), p).Removed);
    }

    // ------------------------------------------------------------------ description phrases

    [Fact]
    public void Description_phrase_with_a_specific_other_city_is_removed_by_default()
    {
        var p = TestProfiles.LoadFixture();
        Assert.True(p.Remote.DescriptionPhrasesNeedGenericLocation);
        Assert.True(Sig(Job(location: "San Francisco, CA", phrase: true), p).Removed);
    }

    [Theory]
    [InlineData("United States")]
    [InlineData("USA")]
    [InlineData("3 Locations")]
    public void Description_phrase_with_a_generic_location_is_kept(string location)
    {
        var r = Sig(Job(location: location, phrase: true), TestProfiles.LoadFixture());
        Assert.False(r.Removed);
        Assert.DoesNotContain(r.Flags, f => f.StartsWith("cannot tell", StringComparison.Ordinal));
    }

    [Fact]
    public void Description_phrase_with_no_location_is_kept()
    {
        var r = Sig(Job(location: null, iso: null, countries: [], phrase: true), TestProfiles.LoadFixture());
        Assert.False(r.Removed);
        Assert.Empty(r.Flags);
    }

    [Fact]
    public void Description_phrase_counts_anywhere_when_the_option_is_off()
    {
        var p = Load(o => o["remote"]!["descriptionPhrasesNeedGenericLocation"] = false);
        Assert.False(Sig(Job(location: "San Francisco, CA", phrase: true), p).Removed);
    }

    [Theory]
    [InlineData("hybridCountsOnlyInMetro")]
    [InlineData("descriptionPhrasesNeedGenericLocation")]
    public void Remote_options_must_be_booleans(string field)
    {
        var o = JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        o["remote"]![field] = "yes";
        var errors = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(o.ToJsonString())).Errors;
        Assert.Equal($"$.remote.{field}: expected true or false", Assert.Single(errors));
    }
}
