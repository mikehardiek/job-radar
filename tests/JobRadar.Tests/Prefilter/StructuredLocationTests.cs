using System.Text.RegularExpressions;
using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;
using JobRadar.Core.Titles;
using JobRadar.Core.Workday;
using Pf = JobRadar.Core.Prefilter.Prefilter;

namespace JobRadar.Tests.Prefilter;

/// <summary>
/// The per-job inputs the prefilter hands the AI rules: the best structured location class of the posting group
/// and whether the salary step could decide pay. Generic places only (the fixture metro, Austin TX, Toronto, Berlin).
/// </summary>
public sealed class StructuredLocationTests
{
    private static readonly Profile P = TestProfiles.LoadFixture();

    private static PrefilterJob Job(
        long id = 1, string? location = "Austin, TX", string? iso = "US", string?[]? countries = null, string[]? labels = null,
        Workplace wp = Workplace.Onsite, string title = "Senior Software Engineer", bool phrase = false, long? group = null,
        double? min = null, double? max = null, string? cur = null, string? period = null, string? summary = null)
        => new(id, "greenhouse", "Example Co", "example", title, title.ToLowerInvariant(), location, iso,
            countries ?? [iso], labels ?? [], wp, false, null, $"example|{title.ToLowerInvariant()}|{id}", group, false, 5000, phrase, "ok",
            min, max, cur, period, summary) { AtsId = $"id-{id}" };

    private static string Classify(PrefilterJob j) => StructuredLocation.Classify(j, P);

    // ---------- one per row of the class table ----------

    [Fact]
    public void Metro_place_is_eligible()
    {
        Assert.Equal(GroupLocations.Eligible, Classify(Job(location: "Minneapolis, MN")));
        Assert.Equal(GroupLocations.Eligible, Classify(Job(location: "Austin, TX", labels: ["Saint Paul, MN"])));
    }

    [Fact]
    public void Metro_cannot_tell_is_ambiguous() =>
        Assert.Equal(GroupLocations.Ambiguous, Classify(Job(location: "Bloomington")));

    [Fact]
    public void Remote_workplace_is_eligible()
    {
        Assert.Equal(GroupLocations.Eligible, Classify(Job(location: "United States", wp: Workplace.Remote)));
        Assert.Equal(GroupLocations.Eligible, Classify(Job(location: "Remote - US", wp: Workplace.Unknown)));
        Assert.Equal(GroupLocations.Eligible, Classify(Job(location: "Austin, TX", labels: ["Remote"], wp: Workplace.Onsite)));
    }

    [Fact]
    public void Remote_label_limited_to_other_states_is_ineligible()
    {
        Assert.Equal(GroupLocations.Ineligible, Classify(Job(location: "Remote - Texas", wp: Workplace.Remote)));
        Assert.Equal(GroupLocations.Ineligible, Classify(Job(location: "Remote - TX", wp: Workplace.Unknown)));
    }

    [Fact]
    public void Non_us_is_ineligible()
    {
        Assert.Equal(GroupLocations.Ineligible, Classify(Job(location: "Toronto, Canada", iso: "CA")));
        Assert.Equal(GroupLocations.Ineligible, Classify(Job(location: "Berlin, Germany", iso: "DE", wp: Workplace.Hybrid)));
    }

    [Fact]
    public void Count_only_is_ambiguous() =>
        Assert.Equal(GroupLocations.Ambiguous, Classify(Job(location: "3 Locations", iso: null, countries: [])));

    [Fact]
    public void Country_only_is_ambiguous()
    {
        Assert.Equal(GroupLocations.Ambiguous, Classify(Job(location: "United States")));
        Assert.Equal(GroupLocations.Ambiguous, Classify(Job(location: null, iso: null, countries: [])));
    }

    [Fact]
    public void Specific_us_city_outside_metro_is_ineligible()
    {
        Assert.Equal(GroupLocations.Ineligible, Classify(Job(location: "Austin, TX")));
        Assert.Equal(GroupLocations.Ineligible, Classify(Job(location: "Austin, TX", wp: Workplace.Hybrid)));
        Assert.Equal(GroupLocations.Ineligible, Classify(Job(location: "Austin, TX", wp: Workplace.Unknown)));
    }

    [Fact]
    public void Description_and_title_never_count()
    {
        var j = Job(location: "Austin, TX", title: "Remote Software Engineer", phrase: true) with
        {
            Facts = new JobFacts(JobFacts.CurrentVersion, FactsSource.Text, [], new RemoteScope(true, [], [], "remote anywhere in the US")),
        };
        Assert.Equal(GroupLocations.Ineligible, Classify(j));
    }

    [Fact]
    public void Workday_overlay_locations_are_used()
    {
        var j = Job(location: "2 Locations", iso: null, countries: [], wp: Workplace.Unknown);
        Assert.Equal(GroupLocations.Ambiguous, Classify(j));
        var overlaid = WorkdayOverlay.Apply(j, new WorkdayDetail(["Minneapolis, MN", "Austin, TX"], null, null), j.Location);
        Assert.Equal(GroupLocations.Eligible, Classify(overlaid));
        var elsewhere = WorkdayOverlay.Apply(j, new WorkdayDetail(["Austin, TX", "Toronto, Canada"], null, null), j.Location);
        Assert.Equal(GroupLocations.Ineligible, Classify(elsewhere));
    }

    [Fact]
    public void Best_prefers_eligible_then_ambiguous()
    {
        Assert.Equal(GroupLocations.Eligible, StructuredLocation.Best([GroupLocations.Ineligible, GroupLocations.Eligible, GroupLocations.Ambiguous]));
        Assert.Equal(GroupLocations.Ambiguous, StructuredLocation.Best([GroupLocations.Ineligible, GroupLocations.Ambiguous]));
        Assert.Equal(GroupLocations.Ineligible, StructuredLocation.Best([GroupLocations.Ineligible]));
    }

    // ---------- groups ----------

    private static PrefilterContext Ctx() => new(new TitleRules(P.Titles, P.HardwareCompanies), P, [], new HashSet<(string, string)>());

    [Fact]
    public void Group_best_includes_dedupe_losers()
    {
        // The sticky keeper says New York (kept by step 2 only as cannot tell: a short description); its dedupe-removed copy
        // says Remote - US: the group is eligible.
        var keeper = Job(1, location: "New York, NY", wp: Workplace.Onsite, group: 100) with { IsGroupKeeper = true, DescriptionLength = 100 };
        var copy = Job(2, location: "Remote - US", wp: Workplace.Remote, group: 100);
        var outcome = Pf.EvaluateDetailed([keeper, copy], Ctx());
        Assert.Equal("dedupe", outcome.Results[2].RemovedBy);
        Assert.False(outcome.Results[1].Removed);
        Assert.Equal(GroupLocations.Eligible, outcome.AiInputs[1].GroupLocation);
        Assert.Equal(GroupLocations.Eligible, outcome.AiInputs[2].GroupLocation);
    }

    [Fact]
    public void Group_best_includes_members_removed_by_other_steps()
    {
        // A member removed by the title rule still counts for the group's location.
        var keeper = Job(1, location: "Austin, TX", wp: Workplace.Onsite, group: 200);
        var removed = Job(2, location: "Minneapolis, MN", wp: Workplace.Onsite, group: 200, title: "Widget Engineer");
        var outcome = Pf.EvaluateDetailed([keeper, removed], Ctx());
        Assert.Equal("title", outcome.Results[2].RemovedBy);
        Assert.Equal(GroupLocations.Eligible, outcome.AiInputs[1].GroupLocation);
    }

    [Fact]
    public void Job_without_group_is_its_own_group()
    {
        var a = Job(1, location: "Remote - US", wp: Workplace.Remote);
        var b = Job(2, location: "Austin, TX", wp: Workplace.Onsite);
        var outcome = Pf.EvaluateDetailed([a, b], Ctx());
        Assert.Equal(GroupLocations.Eligible, outcome.AiInputs[1].GroupLocation);
        Assert.Equal(GroupLocations.Ineligible, outcome.AiInputs[2].GroupLocation);
    }

    // ---------- pay basis ----------

    private static readonly SalaryRules Rules = new(120_000, 300_000) { MaxBottomUsd = 280_000 };

    private static PayRange Range(double min, double max, string? place = null) =>
        new(min, max, "USD", "YEAR", place is null ? [] : [place], false, false, PayKind.Base, "label");

    [Fact]
    public void Usable_band_in_group_is_decided()
    {
        var banded = Job(1, min: 130_000, max: 150_000, cur: "USD", period: "YEAR");
        Assert.Equal(PayBases.Decided, SalaryStep.GroupPayBasis([banded, Job(2)], Rules, P.Metro));
        var hourly = Job(3, min: 70, max: 80, cur: "USD", period: "HOUR");
        Assert.Equal(PayBases.Decided, SalaryStep.GroupPayBasis([hourly], Rules, P.Metro));
    }

    [Fact]
    public void Local_text_range_is_decided()
    {
        var j = Job(1) with { Facts = new JobFacts(JobFacts.CurrentVersion, FactsSource.Text, [Range(95_000, 115_000, "Minneapolis")], null) };
        Assert.Equal(PayBases.Decided, SalaryStep.GroupPayBasis([j], Rules, P.Metro));
    }

    [Fact]
    public void Multiple_ranges_summary_without_band_is_multiple()
    {
        var ashby = Job(1, min: 95_000, max: 115_000, cur: "USD", period: "YEAR", summary: "Multiple Ranges");
        Assert.Equal(PayBases.Multiple, SalaryStep.GroupPayBasis([ashby], Rules, P.Metro));
        var ote = Job(2, summary: "OTE 150k");
        Assert.Equal(PayBases.Multiple, SalaryStep.GroupPayBasis([ote, Job(3)], Rules, P.Metro));
        Assert.Equal(PayBases.Multiple, SalaryStep.GroupPayBasis([Job(4, summary: "base plus 10% bonus")], Rules, P.Metro));
    }

    [Fact]
    public void No_salary_information_is_open()
    {
        Assert.Equal(PayBases.Open, SalaryStep.GroupPayBasis([Job(1), Job(2)], Rules, P.Metro));
        var euro = Job(3, min: 95_000, max: 115_000, cur: "EUR", period: "YEAR");
        Assert.Equal(PayBases.Open, SalaryStep.GroupPayBasis([euro], Rules, P.Metro));
    }

    [Fact]
    public void Removed_before_salary_step_is_null()
    {
        var removed = Job(1, title: "Widget Engineer", min: 130_000, max: 150_000, cur: "USD", period: "YEAR");
        var kept = Job(2, location: "Remote - US", wp: Workplace.Remote);
        var outcome = Pf.EvaluateDetailed([removed, kept], Ctx());
        Assert.Equal("title", outcome.Results[1].RemovedBy);
        Assert.Null(outcome.AiInputs[1].PayBasis);
        Assert.Equal(PayBases.Open, outcome.AiInputs[2].PayBasis);
        Assert.NotNull(outcome.AiInputs[1].GroupLocation);
    }

    [Fact]
    public void Tier_marker_timeout_counts_as_marker()
    {
        Assert.True(SalaryStep.HasTierMarker("Pay", _ => throw new RegexMatchTimeoutException()));
        Assert.False(SalaryStep.HasTierMarker("Pay"));
        Assert.True(SalaryStep.HasTierMarker("Multiple Ranges"));
    }

    [Theory]
    [InlineData("Minnesota")]
    [InlineData("Multiple Locations")]
    [InlineData("USA - Various")]
    [InlineData("Austin, TX; Minnesota")]
    public void Ats_location_without_a_city_is_ambiguous(string location) =>
        Assert.Equal(GroupLocations.Ambiguous, Classify(Job(location: location, wp: Workplace.Onsite)));

    // ---------- remote entries that name a place (the fixture home state is MN) ----------

    private static Profile Without(string? homeState)
    {
        var o = System.Text.Json.Nodes.JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        o["metro"]!["homeState"] = homeState;
        return ProfileLoader.Load(o.ToJsonString());
    }

    private static PrefilterJob Labelled(params string[] labels) =>
        Job(location: null, iso: null, countries: [], labels: labels, wp: Workplace.Remote);

    private static PrefilterJob WorkdayRemote(params string[] locations)
    {
        var j = Job(location: "2 Locations", iso: null, countries: [], wp: Workplace.Unknown);
        return WorkdayOverlay.Apply(j, new WorkdayDetail(locations, "Fully Remote", null), j.Location);
    }

    public static TheoryData<string[]> RemoteNamingAPlace => new()
    {
        new[] { "Remote Krakow" },
        new[] { "Remote India", "Magarpatta City MH" },
        new[] { "USA > PA > Remote", "Remote, Texas" },
        new[] { "Remote - Austin, TX" },
        new[] { "Remote (Canada)" },
    };

    [Theory]
    [MemberData(nameof(RemoteNamingAPlace))]
    public void Remote_entry_naming_a_foreign_place_or_other_state_is_ambiguous(string[] places)
    {
        Assert.Equal(GroupLocations.Ambiguous, Classify(Labelled(places)));
        Assert.Equal(GroupLocations.Ambiguous, Classify(WorkdayRemote(places)));
        Assert.Equal(GroupLocations.Ambiguous, Classify(Job(location: places[0], iso: null, countries: [], wp: Workplace.Unknown)));
    }

    [Theory]
    [InlineData("Remote")]
    [InlineData("Remote - US")]
    [InlineData("US Remote")]
    [InlineData("United States (Remote)")]
    [InlineData("Remote, USA")]
    [InlineData("Remote - United States of America")]
    [InlineData("Work at Home")]
    [InlineData("US Off-Site")]
    public void Us_wide_remote_entry_stays_eligible(string place)
    {
        Assert.Equal(GroupLocations.Eligible, Classify(Labelled(place)));
        Assert.Equal(GroupLocations.Eligible, Classify(WorkdayRemote(place)));
        Assert.Equal(GroupLocations.Eligible, Classify(Job(location: place, iso: null, countries: [], wp: Workplace.Unknown)));
    }

    [Theory]
    [InlineData("Remote - Minnesota")]
    [InlineData("Remote, MN")]
    [InlineData("USA > MN > Remote")]
    [InlineData("Work at Home - Minnesota")]
    [InlineData("Remote (MN, WI)")]
    [InlineData("Remote - Minneapolis")]
    public void Home_state_or_metro_remote_entry_stays_eligible(string place)
    {
        Assert.Equal(GroupLocations.Eligible, Classify(Labelled(place)));
        Assert.Equal(GroupLocations.Eligible, Classify(WorkdayRemote(place, "Remote India")));
    }

    [Fact]
    public void Any_eligible_remote_entry_keeps_the_job_eligible()
    {
        Assert.Equal(GroupLocations.Eligible, Classify(WorkdayRemote("Remote India", "Remote - US")));
        Assert.Equal(GroupLocations.Eligible, Classify(Job(location: "Austin, TX", labels: ["Remote Krakow", "Remote"], wp: Workplace.Onsite)));
    }

    [Fact]
    public void Remote_workplace_with_a_foreign_or_out_of_state_place_is_ambiguous()
    {
        Assert.Equal(GroupLocations.Ambiguous, Classify(Job(location: "Krakow, Poland", iso: "PL", wp: Workplace.Remote)));
        Assert.Equal(GroupLocations.Ambiguous, Classify(Job(location: "Austin, TX", wp: Workplace.Remote)));
        Assert.Equal(GroupLocations.Eligible, Classify(Job(location: null, iso: null, countries: [], wp: Workplace.Remote)));
    }

    [Fact]
    public void Without_a_home_state_state_named_remote_stays_eligible_but_foreign_is_ambiguous()
    {
        var p = Without(null);
        Assert.Null(p.Metro.HomeState);
        Assert.Equal(GroupLocations.Eligible, StructuredLocation.Classify(Labelled("Remote, Texas"), p));
        Assert.Equal(GroupLocations.Eligible, StructuredLocation.Classify(Labelled("USA > PA > Remote"), p));
        Assert.Equal(GroupLocations.Eligible, StructuredLocation.Classify(Labelled("Remote - Texas"), p));
        Assert.Equal(GroupLocations.Eligible, StructuredLocation.Classify(Labelled("Remote - US"), p));
        Assert.Equal(GroupLocations.Ambiguous, StructuredLocation.Classify(Labelled("Remote Krakow"), p));
        Assert.Equal(GroupLocations.Ambiguous, StructuredLocation.Classify(WorkdayRemote("Remote India", "Magarpatta City MH"), p));
    }

    [Fact]
    public void Another_home_state_moves_the_line()
    {
        var p = Without("TX");
        Assert.Equal(GroupLocations.Eligible, StructuredLocation.Classify(Labelled("Remote, Texas"), p));
        Assert.Equal(GroupLocations.Eligible, StructuredLocation.Classify(WorkdayRemote("USA > PA > Remote", "Remote, Texas"), p));
        Assert.Equal(GroupLocations.Ambiguous, StructuredLocation.Classify(Labelled("USA > PA > Remote"), p));
    }

    // ---------- the prefilter's own removals do not change (they never read GroupLocation) ----------

    // The removal step of each input before this change: as labels, then as Workday locations (null: kept).
    public static TheoryData<string[], string?, string?> PrefilterRemovals => new()
    {
        { new[] { "Remote Krakow" }, "location", null },
        { new[] { "Remote India", "Magarpatta City MH" }, "location", null },
        { new[] { "USA > PA > Remote", "Remote, Texas" }, null, null },
        { new[] { "Remote - Austin, TX" }, null, null },
        { new[] { "Remote - US" }, null, null },
        { new[] { "Remote - Minnesota" }, null, null },
        { new[] { "Remote - Texas" }, "remote_state", "remote_state" },
    };

    [Theory]
    [MemberData(nameof(PrefilterRemovals))]
    public void Prefilter_removals_are_unchanged(string[] places, string? asLabels, string? asWorkday)
    {
        Assert.Equal(asLabels, Pf.EvaluateDetailed([Labelled(places)], Ctx()).Results[1].RemovedBy);
        Assert.Equal(asWorkday, Pf.EvaluateDetailed([WorkdayRemote(places)], Ctx()).Results[1].RemovedBy);
    }

    // ------------------------------------------------------------ RemoteEntry.StatesOnly

    [Theory]
    [InlineData("Remote - TX", "TX")]
    [InlineData("Location: Wisconsin Remote", "WI")]
    [InlineData("Remote (Texas or Florida)", "TX,FL")]
    [InlineData("Remote - Oklahoma", "OK")]
    [InlineData("USA > PA > Remote", "PA")]
    public void StatesOnly_reads_state_only_remote_entries(string entry, string codes) =>
        Assert.Equal(codes.Split(','), RemoteEntry.StatesOnly(entry, P.Remote.LocationTerms));

    [Theory]
    [InlineData("Remote - US")]
    [InlineData("Remote Krakow")]
    [InlineData("Remote, with quarterly travel to our Texas office")]
    [InlineData("Remote")]
    [InlineData("Remote OK")]
    [InlineData("Remote - OK")]
    [InlineData("Remote (OK)")]
    [InlineData("New York or Remote")]
    [InlineData("California or Remote")]
    [InlineData("Remote / Texas")]
    [InlineData("Remote or Texas")]
    [InlineData("Remote | Washington")]
    [InlineData("Remote & Texas")]
    public void StatesOnly_is_null_for_other_entries(string entry) => Assert.Null(RemoteEntry.StatesOnly(entry, P.Remote.LocationTerms));
}
