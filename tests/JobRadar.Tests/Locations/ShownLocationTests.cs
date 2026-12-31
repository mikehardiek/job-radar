using JobRadar.Core.Ingest;
using JobRadar.Core.Locations;
using JobRadar.Core.Profiles;

namespace JobRadar.Tests.Locations;

/// <summary>Which of a job's locations the inbox shows: only those that fit the profile, the most specific first.</summary>
public sealed class ShownLocationTests
{
    // The fixture's home state is MN and its metro is Minneapolis / St. Paul.
    private static readonly Profile P = TestProfiles.LoadFixture();

    private static string? Shown(string? location, string[] labels, Workplace workplace = Workplace.Unknown)
        => ShownLocation.For(location, labels, workplace, P);

    [Fact]
    public void A_single_location_is_shown_as_stored()
        => Assert.Equal("Austin, TX", Shown("Austin, TX", ["Austin, TX"], Workplace.Onsite));

    [Fact]
    public void No_location_is_null()
    {
        Assert.Null(Shown(null, []));
        Assert.Null(Shown("  ", []));
    }

    [Fact]
    public void A_home_metro_place_beats_remote()
        => Assert.Equal("Minneapolis, MN", Shown("Remote - US | Minneapolis, MN | Austin, TX", ["Remote - US", "Minneapolis, MN", "Austin, TX"]));

    [Fact]
    public void Every_home_metro_place_is_shown()
        => Assert.Equal("Minneapolis, MN | St. Paul, MN",
            Shown("Minneapolis, MN | Austin, TX | St. Paul, MN", ["Minneapolis, MN", "Austin, TX", "St. Paul, MN"]));

    [Fact]
    public void Remote_in_the_home_state_beats_remote_us()
        => Assert.Equal("Remote - MN", Shown("Remote - US | Remote - TX | Remote - MN", ["Remote - US", "Remote - TX", "Remote - MN"], Workplace.Remote));

    [Fact]
    public void Work_at_home_per_state_labels_show_the_home_state_only()
        => Assert.Equal("Work At Home-Minnesota",
            Shown("Work At Home-Texas | Work At Home-Minnesota | Work At Home - Utah", ["Work At Home-Texas", "Work At Home-Minnesota", "Work At Home - Utah"], Workplace.Remote));

    [Fact]
    public void Remote_us_is_shown_when_no_place_names_home()
        => Assert.Equal("Remote - US", Shown("Remote - Canada | Remote - US | Austin, TX", ["Remote - Canada", "Remote - US", "Austin, TX"]));

    [Fact]
    public void State_names_of_a_remote_job_count_as_remote_places()
        => Assert.Equal("Minnesota", Shown("Texas | Minnesota", ["Texas", "Minnesota"], Workplace.Remote));

    [Fact]
    public void Without_labels_the_stored_location_is_split()
        => Assert.Equal("Remote - MN", Shown("Remote - TX | Remote - MN", [], Workplace.Remote));

    [Fact]
    public void Without_labels_a_semicolon_list_is_split()
    {
        Assert.Equal("Remote, United States", Shown("Remote, Canada; Remote, United States", [], Workplace.Unknown));
        Assert.Equal("Remote - US", Shown("Remote - US; San Francisco (Hybrid); San Mateo, CA (Hybrid)", []));
    }

    [Fact]
    public void Nothing_that_fits_shows_the_locations_as_stored()
    {
        Assert.Equal("Austin, TX | Denver, CO", Shown("Austin, TX | Denver, CO", ["Austin, TX", "Denver, CO"], Workplace.Onsite));
        Assert.Equal("Remote - TX | Remote - CA", Shown("Remote - TX | Remote - CA", ["Remote - TX", "Remote - CA"], Workplace.Remote));
    }

    [Fact]
    public void An_onsite_place_in_the_home_state_outside_the_metro_does_not_count_as_remote()
        => Assert.Equal("Duluth, MN | Austin, TX", Shown("Duluth, MN | Austin, TX", ["Duluth, MN", "Austin, TX"], Workplace.Onsite));

    [Fact]
    public void Duplicate_labels_are_shown_once()
        => Assert.Equal("Remote - MN", Shown("Remote - MN | Remote - MN | Remote - TX", ["Remote - MN", "Remote - MN", "Remote - TX"], Workplace.Remote));
}
