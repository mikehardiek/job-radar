using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

/// <summary>How code maps one reported work arrangement with the profile's metro and home state. Generic places only.</summary>
public sealed class LocationEligibilityTests
{
    private static readonly MetroSettings Metro = TestProfiles.LoadFixture().Metro;   // the fixture metro, home state MN

    private static LocationOption O(string kind, string[]? places = null, string? country = null, string[]? allowed = null,
        string[]? excluded = null) => new(kind, places ?? [], country, allowed ?? [], excluded ?? [], "a made up quote");

    private static OptionClass Class(LocationOption o, MetroSettings? metro = null) => LocationEligibility.Option(o, metro ?? Metro);

    [Fact]
    public void Unknown_kind_cannot_tell() => Assert.Equal(OptionClass.CannotTell, Class(O("unknown", [])));

    [Fact]
    public void Unknown_kind_naming_an_office_is_judged_on_site()
    {
        Assert.Equal(OptionClass.Ineligible, Class(O("unknown", ["Austin, TX"])));
        Assert.Equal(OptionClass.CannotTell, Class(O("unknown", ["Remote - Texas"])));
        Assert.Equal(OptionClass.CannotTell, Class(O("unknown", ["Austin, TX (work from home)"])));
        Assert.Equal(OptionClass.CannotTell, Class(O("unknown", ["Telecommute"])));
        Assert.Equal(OptionClass.CannotTell, Class(O("unknown", ["Austin, TX"], excluded: ["CA"])));
    }

    [Fact]
    public void Unknown_kind_in_another_country_is_ineligible()
    {
        Assert.Equal(OptionClass.Ineligible, Class(O("unknown", ["Bengaluru"], "India")));
        Assert.Equal(OptionClass.Ineligible, Class(O("unknown", ["Toronto, Canada"])));
        Assert.Equal(OptionClass.CannotTell, Class(O("unknown", [], "USA")));
    }

    [Fact]
    public void Non_us_country_or_places_are_ineligible()
    {
        Assert.Equal(OptionClass.Ineligible, Class(O("remote", country: "Canada")));
        Assert.Equal(OptionClass.Ineligible, Class(O("onsite", ["Minneapolis"], country: "Germany")));
        Assert.Equal(OptionClass.Ineligible, Class(O("remote", ["Toronto, Canada"])));
        Assert.Equal(OptionClass.Ineligible, Class(O("remote", ["Canada"])));
    }

    [Fact]
    public void Remote_in_non_us_country_is_ineligible()
    {
        Assert.Equal(OptionClass.Ineligible, Class(O("remote", ["Berlin"], country: "Germany")));
        Assert.Equal(OptionClass.Ineligible, Class(O("remote", ["Toronto, Canada", "Berlin, Germany"])));
        // A namesake city alone (there are US places called Berlin) cannot tell, so it is not ruled out.
        Assert.Equal(OptionClass.Eligible, Class(O("remote", ["Berlin"])));
        // A two-letter code that is also a US state (DE) cannot be read as a country: kept.
        Assert.Equal(OptionClass.Eligible, Class(O("remote", country: "DE")));
    }

    [Theory]
    [InlineData("MN")]
    [InlineData("Minnesota")]
    [InlineData(" mn ")]
    [InlineData("minnesota ")]
    public void Remote_with_home_state_excluded_is_ineligible(string state) =>
        Assert.Equal(OptionClass.Ineligible, Class(O("remote", country: "US", excluded: ["TX", state])));

    [Theory]
    [InlineData("TX")]
    [InlineData("Texas")]
    [InlineData(" tx")]
    [InlineData("texas")]
    public void Remote_allowed_states_without_home_state_is_ineligible(string state) =>
        Assert.Equal(OptionClass.Ineligible, Class(O("remote", allowed: [state, "California"])));

    [Fact]
    public void Remote_allowed_states_with_home_state_is_eligible()
    {
        Assert.Equal(OptionClass.Eligible, Class(O("remote", allowed: ["TX", "Minnesota"])));
        Assert.Equal(OptionClass.Eligible, Class(O("remote", allowed: [" mn "])));
    }

    [Fact]
    public void Remote_otherwise_is_eligible()
    {
        Assert.Equal(OptionClass.Eligible, Class(O("remote")));
        Assert.Equal(OptionClass.Eligible, Class(O("remote", ["United States"], country: "US")));
        Assert.Equal(OptionClass.Eligible, Class(O("remote", excluded: ["TX"])));
    }

    [Fact]
    public void Remote_without_home_state_set_is_eligible()
    {
        var noHome = Metro with { HomeState = null };
        Assert.Equal(OptionClass.Eligible, Class(O("remote", allowed: ["TX"]), noHome));
        Assert.Equal(OptionClass.Eligible, Class(O("remote", excluded: ["MN"]), noHome));
    }

    [Fact]
    public void Remote_allowed_list_that_names_no_state_cannot_tell() =>
        Assert.Equal(OptionClass.CannotTell, Class(O("remote", allowed: ["the Midwest"])));

    [Fact]
    public void Onsite_or_hybrid_without_places_cannot_tell()
    {
        Assert.Equal(OptionClass.CannotTell, Class(O("onsite")));
        Assert.Equal(OptionClass.CannotTell, Class(O("hybrid", country: "US")));
    }

    [Fact]
    public void Onsite_or_hybrid_in_metro_is_home_metro()
    {
        Assert.Equal(OptionClass.HomeMetro, Class(O("onsite", ["Minneapolis, MN"])));
        Assert.Equal(OptionClass.HomeMetro, Class(O("hybrid", ["Austin, TX", "Saint Paul"])));
    }

    [Fact]
    public void Onsite_where_metro_cannot_tell_cannot_tell() =>
        Assert.Equal(OptionClass.CannotTell, Class(O("onsite", ["Bloomington"])));

    [Fact]
    public void Onsite_or_hybrid_elsewhere_is_ineligible()
    {
        Assert.Equal(OptionClass.Ineligible, Class(O("onsite", ["Austin, TX"])));
        Assert.Equal(OptionClass.Ineligible, Class(O("hybrid", ["Austin, Texas", "New York, NY"], country: "US")));
        Assert.Equal(OptionClass.Ineligible, Class(O("onsite", ["Bloomington, IN"])));
    }

    [Theory]
    [InlineData("onsite", "Minnesota")]
    [InlineData("hybrid", "MN")]
    [InlineData("onsite", "United States")]
    [InlineData("hybrid", "Any US office")]
    [InlineData("onsite", "Multiple locations")]
    [InlineData("hybrid", "HQ")]
    [InlineData("onsite", "Texas, USA")]
    public void Place_without_a_city_cannot_tell(string kind, string place)
    {
        Assert.Equal(OptionClass.CannotTell, Class(O(kind, [place])));
        Assert.Equal(OptionClass.CannotTell, Class(O(kind, ["Austin, TX", place])));
    }

    [Fact]
    public void City_named_like_a_state_still_counts_as_a_city()
    {
        Assert.Equal(OptionClass.Ineligible, Class(O("onsite", ["New York, NY"])));
        Assert.Equal(OptionClass.Ineligible, Class(O("hybrid", ["Washington, DC"])));
    }

    // ------------------------------------------------------------ remote limited to named states

    private static readonly IReadOnlyList<string> Terms = TestProfiles.LoadFixture().Remote.LocationTerms;

    // A remote option with no allowed or excluded states, judged from its quote.
    private static OptionClass Quoted(string quote, MetroSettings? metro = null, string[]? allowed = null) =>
        LocationEligibility.Option(new LocationOption("remote", [], null, allowed ?? [], [], quote), metro ?? Metro, Terms);

    [Theory]
    [InlineData("Location: Remote - TX")]
    [InlineData("Remote - DC")]
    [InlineData("Remote, Texas")]
    public void Remote_dash_other_state_is_ineligible(string quote) => Assert.Equal(OptionClass.Ineligible, Quoted(quote));

    [Fact]
    public void State_name_then_remote_is_ineligible() => Assert.Equal(OptionClass.Ineligible, Quoted("Location: Wisconsin Remote"));

    [Fact]
    public void State_then_work_from_home_is_ineligible() => Assert.Equal(OptionClass.Ineligible, Quoted("WI - Work from home"));

    [Fact]
    public void Several_other_states_are_ineligible() =>
        Assert.Equal(OptionClass.Ineligible, Quoted("Remote (Texas, Florida or Georgia)"));

    [Theory]
    [InlineData("Location: Remote - MN")]
    [InlineData("Minnesota Remote")]
    public void Home_state_named_is_eligible(string quote) => Assert.Equal(OptionClass.Eligible, Quoted(quote));

    [Fact]
    public void Home_state_among_others_is_eligible() => Assert.Equal(OptionClass.Eligible, Quoted("Remote - Texas or Minnesota"));

    [Theory]
    [InlineData("Remote - US")]
    [InlineData("Location: Remote")]
    [InlineData("United States (Remote)")]
    public void Us_wide_is_eligible(string quote) => Assert.Equal(OptionClass.Eligible, Quoted(quote));

    [Theory]
    [InlineData("Remote OK")]
    [InlineData("New York or Remote")]
    [InlineData("Remote / Texas")]
    public void Remote_beside_an_alternative_or_ok_stays_eligible(string quote) => Assert.Equal(OptionClass.Eligible, Quoted(quote));

    [Fact]
    public void State_named_for_travel_stays_eligible() =>
        Assert.Equal(OptionClass.Eligible, Quoted("Remote, with quarterly travel to our Texas office"));

    [Fact]
    public void Headquarters_state_stays_eligible() => Assert.Equal(OptionClass.Eligible, Quoted("Remote; HQ in Ohio"));

    [Fact]
    public void No_home_state_set_stays_eligible() =>
        Assert.Equal(OptionClass.Eligible, Quoted("Remote - TX", Metro with { HomeState = null }));

    [Fact]
    public void Allowed_states_still_decide_first() =>
        Assert.Equal(OptionClass.Eligible, Quoted("Remote - TX", allowed: ["Minnesota"]));

    [Fact]
    public void Without_remote_terms_the_quote_is_not_read() =>
        Assert.Equal(OptionClass.Eligible, LocationEligibility.Option(new LocationOption("remote", [], null, [], [], "Remote - TX"), Metro));

    [Fact]
    public void With_unclear_is_ineligible_only_a_clear_arrangement_keeps()
    {
        var strict = Metro with { UnclearIsIneligible = true };
        Assert.Equal(OptionClass.Ineligible, Class(O("hybrid"), strict));
        Assert.Equal(OptionClass.Ineligible, Class(O("unknown", []), strict));
        Assert.Equal(OptionClass.Ineligible, Class(O("hybrid", ["Remote - Texas"]), strict));
        Assert.Equal(OptionClass.CannotTell, Class(O("hybrid")));   // off by default
        Assert.Equal(OptionClass.Eligible, Class(O("remote"), strict));
    }
}
