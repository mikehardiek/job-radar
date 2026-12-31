using JobRadar.Core.Facts;

namespace JobRadar.Tests.Facts;

public class RemoteScopeLocationTests
{
    [Theory]
    [InlineData("Remote - Texas", "TX")]
    [InlineData("Remote (CA, NY, WA)", "CA,NY,WA")]
    [InlineData("Remote, MO", "MO")]
    [InlineData("Texas (Remote)", "TX")]
    [InlineData("Work at Home - Texas", "TX")]
    [InlineData("Work At Home-Idaho", "ID")]
    [InlineData("Telecommuter - Oregon", "OR")]
    public void Location_limited_to_states(string location, string expected)
    {
        var s = RemoteScopeParser.FromLocations(location, []);
        Assert.NotNull(s);
        Assert.False(s.AnyUs);
        Assert.Equal(expected.Split(','), s.AllowedStates);
        Assert.True(s.Evidence.Length <= 200);
    }

    [Theory]
    [InlineData("Remote - US")]
    [InlineData("Remote, United States")]
    [InlineData("US Off-Site")]
    [InlineData("Offsite - USA")]
    public void Location_open_to_all_of_the_us(string location)
    {
        var s = RemoteScopeParser.FromLocations(location, []);
        Assert.NotNull(s);
        Assert.True(s.AnyUs);
    }

    [Fact]
    public void Labels_are_combined_into_a_union()
    {
        var s = RemoteScopeParser.FromLocations("Remote - Texas", ["Remote - Texas", "Remote - Minnesota"]);
        Assert.NotNull(s);
        Assert.Equal(["MN", "TX"], s.AllowedStates);
    }

    [Fact]
    public void An_office_label_beside_an_offsite_label_is_ignored()
    {
        var s = RemoteScopeParser.FromLocations("2 Locations", ["Austin", "Offsite - Ohio"]);
        Assert.NotNull(s);
        Assert.Equal(["OH"], s.AllowedStates);
    }

    [Fact]
    public void A_bare_remote_label_makes_it_unknown()
        => Assert.Null(RemoteScopeParser.FromLocations("Remote - Texas", ["Remote - Texas", "Remote"]));

    [Theory]
    [InlineData("Remote - New York, NY")]
    [InlineData("Remote - Washington, DC")]
    [InlineData("Remote - Austin, TX")]
    [InlineData("Remote OK")]
    [InlineData("OFFSITE")]
    [InlineData("OFFSITE - USA - Ohio")]
    [InlineData("USA, TN, Remote")]
    [InlineData("New York or Remote (US)")]
    [InlineData("Telecommuter TX")]
    [InlineData("Off Site Parking")]
    [InlineData("Remote")]
    [InlineData("Denver, CO")]
    public void Cannot_tell_is_null(string location)
        => Assert.Null(RemoteScopeParser.FromLocations(location, []));

    [Fact]
    public void Eligibility_description_scope_decides_alone()
    {
        var any = new RemoteScope(true, [], [], "e");
        var tx = new RemoteScope(false, ["TX"], [], "e");
        Assert.False(RemoteEligibility.Check(any, tx, "MN").Excluded);
    }

    [Fact]
    public void Eligibility_location_limited_to_other_states_excludes()
    {
        var scope = new RemoteScope(false, ["CA", "WA"], [], "e");
        var (excluded, reason) = RemoteEligibility.Check(null, scope, "MN");
        Assert.True(excluded);
        Assert.Equal("remote limited to CA, WA; home state MN", reason);
    }

    [Fact]
    public void Eligibility_excluded_state_excludes()
    {
        var scope = new RemoteScope(true, [], ["MN"], "e");
        var (excluded, reason) = RemoteEligibility.Check(scope, null, "MN");
        Assert.True(excluded);
        Assert.Equal("remote excludes MN", reason);
    }

    [Fact]
    public void Eligibility_without_home_state_never_excludes()
        => Assert.False(RemoteEligibility.Check(new RemoteScope(false, ["CA"], [], "e"), null, null).Excluded);
}
