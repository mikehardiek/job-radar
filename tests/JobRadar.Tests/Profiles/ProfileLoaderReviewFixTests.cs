using System.Text.Json;
using JobRadar.Core.Profiles;

namespace JobRadar.Tests.Profiles;

public class ProfileLoaderReviewFixTests
{
    private static IReadOnlyList<string> Throws(string json)
        => Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(json)).Errors;

    // Patterns are serialized, so they are written here as plain regex text.
    private static string Profile(string removalPattern, string keepPattern)
        => JsonSerializer.Serialize(new
        {
            salary = new { floorUsd = 100, ceilingUsd = 200 },
            titles = new
            {
                removals = new[] { new { category = "c", pattern = removalPattern, rescueTokens = Array.Empty<string>() } },
                keepPatterns = new[] { keepPattern },
            },
            hardwareCompanies = Array.Empty<string>(),
            ingest = new { sources = new[] { "greenhouse" }, titleTerms = new[] { "engineer" } },
            remote = new { locationTerms = new[] { "remote" }, descriptionPhrases = new[] { "fully remote" } },
            metro = new { places = new[] { new { name = "Minneapolis", requiresState = new[] { "MN" } } } },
        });

    [Theory]
    [InlineData("a*")]
    [InlineData("(x)?")]
    [InlineData("^")]
    [InlineData(@"\b")]
    public void Removal_pattern_matching_empty_string_is_an_error(string pattern)
    {
        var e = Throws(Profile(pattern, "member of technical staff")).Single();
        Assert.StartsWith("$.titles.removals[0].pattern", e);
        Assert.Contains("empty", e);
    }

    [Fact]
    public void Keep_pattern_matching_empty_string_is_an_error()
    {
        var e = Throws(Profile(@"\bstaff\b", "a*")).Single();
        Assert.StartsWith("$.titles.keepPatterns[0]", e);
        Assert.Contains("empty", e);
    }

    [Fact]
    public void Ordinary_patterns_still_load()
        => Assert.Single(ProfileLoader.Load(Profile(@"\bstaff\b", "member of technical staff")).Titles.Removals);
}
