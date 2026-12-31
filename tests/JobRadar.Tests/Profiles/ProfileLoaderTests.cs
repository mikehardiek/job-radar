using JobRadar.Core.Profiles;

namespace JobRadar.Tests.Profiles;

public class ProfileLoaderTests
{
    private const string Titles = "\"titles\":{\"removals\":[],\"keepPatterns\":[]}";

    // The sections every profile must carry besides salary, titles and hardwareCompanies.
    internal const string Sections =
        "\"ingest\":{\"sources\":[\"greenhouse\"],\"titleTerms\":[\"engineer\"]}," +
        "\"remote\":{\"locationTerms\":[\"remote\"],\"descriptionPhrases\":[\"fully remote\"]}," +
        "\"metro\":{\"places\":[{\"name\":\"Minneapolis\",\"requiresState\":[\"MN\"]}]}";

    private static IReadOnlyList<string> Throws(string json)
        => Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(json)).Errors;

    private static string WithRule(string rule)
        => "{\"salary\":{\"floorUsd\":100,\"ceilingUsd\":200},\"titles\":{\"removals\":[" + rule + "],\"keepPatterns\":[]},\"hardwareCompanies\":[]," + Sections + "}";

    [Fact]
    public void Sample_profile_loads()
    {
        var p = TestProfiles.LoadSample();
        Assert.Equal(120000, p.Salary.FloorUsd);
        Assert.Equal(300000, p.Salary.CeilingUsd);
        Assert.NotEmpty(p.Titles.Removals);
        Assert.Equal(new[] { "member of technical staff" }, p.Titles.KeepPatterns);
        Assert.Equal(new[] { "Example Silicon Corp" }, p.HardwareCompanies);
    }

    [Fact]
    public void Valid_rule_is_parsed()
    {
        var p = ProfileLoader.Load(WithRule("{\"category\":\"c\",\"pattern\":\"^intern\",\"rescueTokens\":[\"x\"]}"));
        var r = Assert.Single(p.Titles.Removals);
        Assert.Equal("c", r.Category);
        Assert.Equal(new[] { "x" }, r.RescueTokens);
    }

    [Fact]
    public void Missing_salary_names_the_field()
        => Assert.StartsWith("$.salary", Throws("{" + Titles + ",\"hardwareCompanies\":[]," + Sections + "}").Single());

    [Fact]
    public void Floor_not_below_ceiling()
        => Assert.StartsWith("$.salary.floorUsd", Throws("{\"salary\":{\"floorUsd\":300,\"ceilingUsd\":200}," + Titles + ",\"hardwareCompanies\":[]," + Sections + "}").Single());

    [Fact]
    public void Invalid_regex_names_its_path()
        => Assert.StartsWith("$.titles.removals[0].pattern", Throws(WithRule("{\"category\":\"c\",\"pattern\":\"([\",\"rescueTokens\":[]}")).Single());

    [Fact]
    public void Missing_rescueTokens_is_an_error()
        => Assert.StartsWith("$.titles.removals[0].rescueTokens", Throws(WithRule("{\"category\":\"c\",\"pattern\":\"a\"}")).Single());

    [Fact]
    public void All_errors_reported_together()
        => Assert.Equal(2, Throws("{\"salary\":{\"floorUsd\":300,\"ceilingUsd\":200}," + Titles + "," + Sections + "}").Count);

    [Fact]
    public void Malformed_json_reports_position()
    {
        var e = Throws("{").Single();
        Assert.Matches("(?i)line|position", e);
    }
}
