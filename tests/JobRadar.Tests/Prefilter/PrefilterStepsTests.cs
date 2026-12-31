using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Titles;

namespace JobRadar.Tests.Prefilter;

public class PrefilterStepsTests
{
    private static readonly Profile P = TestProfiles.LoadFixture();
    private static TitleRules Rules() => new(P.Titles, P.HardwareCompanies);

    private static PrefilterJob Job(
        string title = "Senior Software Engineer", string? location = "Denver, CO", string? iso = "US",
        string[]? countries = null, string[]? labels = null, Workplace wp = Workplace.Onsite, bool stale = false,
        DateTimeOffset? posted = null, int len = 5000, bool phrase = false, string state = "ok", long id = 1)
        => new(id, "greenhouse", "Example Co", "example", title, title.ToLowerInvariant(), location, iso,
            countries ?? ["US"], labels ?? [], wp, stale, posted, "example|t|r", null, true, len, phrase, state,
            null, null, null, null, null);

    private static StepResult Early(PrefilterJob j, params PrefilterJob[] group)
        => EarlySteps.Evaluate(j, group.Length == 0 ? [j] : group, Rules());

    [Fact]
    public void Title_remove()
    {
        var r = Early(Job(title: "Widget Engineer"));
        Assert.True(r.Removed);
        Assert.Equal("title", r.RemovedBy);
        Assert.Equal("title: example-plain", r.Reason);
    }

    [Fact]
    public void Title_borderline_flags_and_keeps()
    {
        var r = Early(Job(title: "Gizmo Platform Engineer"));
        Assert.False(r.Removed);
        Assert.Contains("title borderline: example-rescue", r.Flags);
    }

    [Fact]
    public void Title_timeout_flags()
    {
        var set = new TitleRuleSet([new TitleRemovalRule("bad", "^(a+)+$", [])], []);
        var rules = new TitleRules(set, [], TimeSpan.FromMilliseconds(1));
        var title = new string('a', 40) + "!";
        var j = Job(title: title);
        var r = EarlySteps.Evaluate(j, [j], rules);
        Assert.False(r.Removed);
        Assert.Contains("title rule timeout", r.Flags);
    }

    [Fact]
    public void Stale_removal_reason()
    {
        var r = Early(Job(stale: true, posted: new DateTimeOffset(2024, 3, 5, 0, 0, 0, TimeSpan.Zero)));
        Assert.True(r.Removed);
        Assert.Equal("stale_posting", r.RemovedBy);
        Assert.Equal("posted over a year ago (2024-03-05)", r.Reason);
    }

    [Fact]
    public void NonUs_removed_only_when_whole_group_nonUs()
    {
        var a = Job(location: "Toronto, Canada", iso: "CA", countries: ["CA"], id: 1);
        var b = Job(location: "Berlin, Germany", iso: "DE", countries: ["DE"], id: 2);
        var us = Job(location: "Denver, CO", id: 3);

        var removed = Early(a, a, b);
        Assert.True(removed.Removed);
        Assert.Equal("location", removed.RemovedBy);
        Assert.Equal("non-US location: Toronto, Canada", removed.Reason);

        Assert.False(Early(a, a, b, us).Removed);
    }

    private static StepResult Sig(PrefilterJob j) => SignalStep.Evaluate(j, P);

    [Fact]
    public void Metro_in_label_only_is_kept()
        => Assert.False(Sig(Job(location: "Somewhere, US", labels: ["Saint Paul, MN"])).Removed);

    [Theory]
    [InlineData("Saint Paul, MN")]
    [InlineData("St. Paul, MN")]
    [InlineData("St Paul, MN")]
    [InlineData("Bloomington, MN")]
    [InlineData("Minneapolis, Minnesota, United States")]
    [InlineData("Bloomington, Minnesota")]
    [InlineData("Bloomington, Minn.")]
    [InlineData("Minneapolis, MN")]
    [InlineData("Minneapolis")]
    [InlineData("Saint Paul")]
    public void Metro_places_kept(string loc)
    {
        var r = Sig(Job(location: loc));
        Assert.False(r.Removed);
        Assert.Empty(r.Flags);
    }

    [Fact]
    public void Bare_state_requiring_place_is_kept_and_flagged()
    {
        var r = Sig(Job(location: "Bloomington"));
        Assert.False(r.Removed);
        Assert.Contains("cannot tell: Bloomington without state", r.Flags);
    }

    [Fact]
    public void State_of_another_segment_does_not_satisfy_requirement()
    {
        var r = Sig(Job(location: "Bloomington; Denver, MN"));
        Assert.False(r.Removed);
        Assert.Contains("cannot tell: Bloomington without state", r.Flags);
        Assert.True(Sig(Job(location: "Bloomington, IN; Denver, CO")).Removed);
    }

    [Theory]
    [InlineData("Bloomington, Twin Cities")]
    [InlineData("Plymouth, Hennepin County")]
    [InlineData("Bloomington, Mall of America Office")]
    [InlineData("Roseville, Building 4")]
    [InlineData("Bloomington, Hybrid")]
    [InlineData("Bloomington, Indiana")]
    public void Unqualified_by_a_state_code_is_kept_and_flagged(string loc)
    {
        var r = Sig(Job(location: loc));
        Assert.False(r.Removed);
        Assert.Single(r.Flags);
        Assert.EndsWith(" without state", r.Flags[0]);
    }

    [Theory]
    [InlineData("Bloomington, IN")]
    [InlineData("Plymouth, UK")]
    [InlineData("Paul Street, Denver, CO")]
    public void Non_metro_removed(string loc)
        => Assert.True(Sig(Job(location: loc)).Removed);

    [Fact]
    public void Description_phrase_hit_kept()
        => Assert.False(Sig(Job(location: "United States", phrase: true)).Removed);

    [Fact]
    public void Distributed_systems_only_removed()
        => Assert.True(Sig(Job(title: "Engineer, Data Platform", phrase: false)).Removed);

    [Fact]
    public void Remote_workplace_and_location_terms_kept()
    {
        Assert.False(Sig(Job(wp: Workplace.Remote)).Removed);
        Assert.False(Sig(Job(location: "Remote - US")).Removed);
        Assert.False(Sig(Job(title: "Engineer (Work From Home)")).Removed);
    }

    [Fact]
    public void Distributed_systems_title_hits_location_term_only_as_word()
        => Assert.True(Sig(Job(title: "Engineer, Teleremoted")).Removed);

    [Fact]
    public void Missing_description_flagged()
    {
        var r = Sig(Job(state: "none", len: 0));
        Assert.False(r.Removed);
        Assert.Contains("cannot tell: no description yet", r.Flags);
        Assert.Contains("cannot tell: description fetch failed", Sig(Job(state: "failed", len: 0)).Flags);
        Assert.Contains("cannot tell: short description", Sig(Job(len: 799)).Flags);
        Assert.Equal(["cannot tell: empty description"], Sig(Job(state: "empty", len: 0)).Flags);
    }

    [Fact]
    public void Empty_location_shape_flagged()
    {
        var r = Sig(Job(location: null, iso: null, countries: []));
        Assert.False(r.Removed);
        Assert.Single(r.Flags);
        Assert.StartsWith("cannot tell: ", r.Flags[0]);
    }

    [Fact]
    public void Denver_onsite_long_description_removed()
    {
        var r = Sig(Job());
        Assert.True(r.Removed);
        Assert.Equal("remote_signal", r.RemovedBy);
        Assert.Equal("no remote or metro signal", r.Reason);
    }
}
