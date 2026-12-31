using System.Text.RegularExpressions;
using JobRadar.Core.Locations;

namespace JobRadar.Tests.Locations;

public sealed class MetroMatcherTests
{
    private static readonly IReadOnlyList<JobRadar.Core.Profiles.MetroPlace> Places = TestProfiles.LoadFixture().Metro.Places;

    [Fact]
    public void Timeout_keeps_with_a_cannot_tell_flag()
    {
        var flags = new List<string>();
        Assert.False(MetroMatcher.Matches("Minneapolis, MN", Places, flags, _ => throw new RegexMatchTimeoutException()));
        Assert.Equal(["cannot tell: metro check timed out"], flags);
    }

    [Fact]
    public void Matches_without_timeout_as_before()
    {
        var flags = new List<string>();
        Assert.True(MetroMatcher.Matches("Minneapolis, MN", Places, flags));
        Assert.False(MetroMatcher.Matches("Austin, TX", Places, flags));
        Assert.Empty(flags);
    }
}
