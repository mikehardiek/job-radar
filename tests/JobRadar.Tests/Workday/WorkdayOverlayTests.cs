using JobRadar.Core.Ingest;
using JobRadar.Core.Locations;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Titles;
using JobRadar.Core.Workday;

namespace JobRadar.Tests.Workday;

public class WorkdayOverlayTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 11, 22, 14, 30, 0, TimeSpan.Zero);

    private static PrefilterJob Job(string? location = "2 Locations", Workplace wp = Workplace.Unknown, DateTimeOffset? posted = null)
        => new(1, "workday", "Example Co", "example", "Senior Software Engineer", "senior software engineer",
            location, null, [], [], wp, false, posted, "example|t|1", null, true, 5000, false, "ok",
            null, null, null, null, null);

    private static WorkdayDetail Detail(string[] locations, string? remoteType = null, DateOnly? postedOn = null)
        => new(locations, remoteType, postedOn);

    /// <summary>Applies a detail fetched while the job had its current location.</summary>
    private static PrefilterJob Apply(PrefilterJob j, WorkdayDetail d) => WorkdayOverlay.Apply(j, d, j.Location);

    private static StepResult Run(PrefilterJob j)
    {
        var p = TestProfiles.LoadFixture();
        var ctx = new PrefilterContext(new TitleRules(p.Titles, p.HardwareCompanies), p, [], new HashSet<(string, string)>())
        {
            AsOf = AsOf,
        };
        return JobRadar.Core.Prefilter.Prefilter.Evaluate([j], ctx)[j.JobId];
    }

    private static DateOnly DaysAgo(int days) => DateOnly.FromDateTime(AsOf.UtcDateTime).AddDays(-days);

    [Fact]
    public void All_indian_locations_are_removed_by_location()
    {
        var j = Apply(Job(), Detail(["Pune, India", "Bangalore, India"], "Hybrid"));
        Assert.Equal("Pune, India; Bangalore, India", j.Location);
        Assert.Equal(["Pune, India", "Bangalore, India"], j.LocationLabels);
        Assert.Equal(["IN", "IN"], j.LocationCountries);
        Assert.Null(j.CountryIso);

        var r = Run(j);
        Assert.True(r.Removed);
        Assert.Equal("location", r.RemovedBy);
    }

    [Fact]
    public void Mixed_us_and_non_us_locations_are_not_removed_by_location()
    {
        var j = Apply(Job(), Detail(["Bangalore, India", "Plano, Texas"], "Hybrid"));
        Assert.Equal(["IN", null], j.LocationCountries);
        Assert.NotEqual(LocationClass.NonUs,
            LocationClassifier.Classify(j.Location, j.CountryIso, j.LocationCountries, j.LocationLabels).Class);

        Assert.NotEqual("location", Run(j).RemovedBy);
    }

    [Fact]
    public void A_location_naming_no_country_is_uncoded()
    {
        var j = Apply(Job(), Detail(["Bangalore", "Pune, India"]));
        Assert.Equal([null, "IN"], j.LocationCountries);
        Assert.NotEqual("location", Run(j).RemovedBy);
    }

    [Fact]
    public void Remote_us_posting_three_days_old_is_kept()
    {
        var j = Apply(Job(), Detail(["Remote - United States"], "Remote", DaysAgo(3)));
        Assert.Equal(Workplace.Remote, j.Workplace);
        Assert.Equal(new DateTimeOffset(DaysAgo(3).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), j.PostedAt);
        Assert.Equal([null], j.LocationCountries);

        var r = Run(j);
        Assert.False(r.Removed, r.Reason);
    }

    [Fact]
    public void A_start_date_older_than_the_limit_is_stale()
    {
        var max = TestProfiles.LoadFixture().Freshness.MaxPostingAgeDays;
        var j = Apply(Job(posted: AsOf), Detail(["Remote - United States"], "Remote", DaysAgo(max + 1)));

        var r = Run(j);
        Assert.True(r.Removed);
        Assert.Equal("stale_posting", r.RemovedBy);
    }

    [Fact]
    public void Without_a_start_date_the_row_date_is_kept()
    {
        var posted = AsOf.AddDays(-2);
        Assert.Equal(posted, Apply(Job(posted: posted), Detail(["Remote - United States"])).PostedAt);
    }

    [Fact]
    public void Null_remote_type_keeps_the_row_workplace()
    {
        var j = Apply(Job(wp: Workplace.Hybrid), Detail(["Plano, TX"], null));
        Assert.Equal(Workplace.Hybrid, j.Workplace);
        Assert.Equal(Workplace.Hybrid, Apply(Job(wp: Workplace.Hybrid), Detail(["Plano, TX"], "Banana")).Workplace);
    }

    [Theory]
    [InlineData("2 Locations")]
    [InlineData("12 Locations")]
    [InlineData("")]
    [InlineData(null)]
    public void Applies_while_the_stored_location_is_a_count_or_empty(string? location)
        => Assert.Equal("Plano, TX", Apply(Job(location), Detail(["Plano, TX"], "Remote")).Location);

    [Fact]
    public void A_row_whose_location_is_no_longer_a_count_ignores_the_detail()
    {
        var job = Job("Denver, CO", Workplace.Onsite);
        var j = Apply(job, Detail(["Pune, India"], "Remote", DaysAgo(400)));
        Assert.Same(job, j);
    }

    [Fact]
    public void The_only_public_entry_point_takes_the_source_location()
    {
        var apply = Assert.Single(typeof(WorkdayOverlay).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static),
            m => m.Name == nameof(WorkdayOverlay.Apply));
        Assert.Equal(["j", "d", "sourceLocation"], apply.GetParameters().Select(p => p.Name));
    }

    [Fact]
    public void A_count_that_changed_since_the_fetch_keeps_the_job()
    {
        var job = Job("3 Locations");
        var j = WorkdayOverlay.Apply(job, Detail(["Pune, India", "Bangalore, India"], "Hybrid"), sourceLocation: "2 Locations");
        Assert.Same(job, j);
        Assert.NotEqual("location", Run(j).RemovedBy);
    }

    [Fact]
    public void A_row_whose_location_changed_since_the_fetch_ignores_the_detail()
    {
        var job = Job("3 Locations");
        Assert.Same(job, WorkdayOverlay.Apply(job, Detail(["Pune, India"]), sourceLocation: "2 Locations"));
        Assert.Equal("Pune, India", WorkdayOverlay.Apply(job, Detail(["Pune, India"]), sourceLocation: "3 Locations").Location);
        Assert.Equal("Pune, India", WorkdayOverlay.Apply(Job(null), Detail(["Pune, India"]), sourceLocation: null).Location);
        Assert.Equal("Pune, India", WorkdayOverlay.Apply(Job(""), Detail(["Pune, India"]), sourceLocation: null).Location);
    }

    [Fact]
    public void No_locations_keep_the_row_location()
    {
        var job = Job();
        var j = Apply(job, Detail([], "Remote"));
        Assert.Equal("2 Locations", j.Location);
        Assert.Equal(Workplace.Remote, j.Workplace);
    }

    [Theory]
    [InlineData("Pune, India", "IN")]
    [InlineData("IND-Bangalore", "IN")]
    [InlineData("GB - London", "GB")]
    [InlineData("Toronto, Ontario, Canada", "CA")]
    [InlineData("Berlin, Germany", "DE")]
    [InlineData("Plano, TX", null)]
    [InlineData("Remote - United States", null)]
    [InlineData("EMEA", null)]
    [InlineData("Bangalore", null)]
    [InlineData("India; Germany", null)]
    public void Per_location_country_code(string location, string? expected)
        => Assert.Equal(expected, LocationClassifier.NonUsCountryCode(location));

    [Fact]
    public void Every_non_us_country_name_has_a_code()
    {
        foreach (var name in LocationClassifier.NonUsCountryNames)
            Assert.True(LocationClassifier.NonUsCountryIso.ContainsKey(name), name);
    }
}
