using JobRadar.Core.Profiles;
using JobRadar.Core.Titles;

namespace JobRadar.Tests;

/// <summary>Shared access to the two profile files the tests use.</summary>
internal static class TestProfiles
{
    /// <summary>The synthetic profile used for rule behavior. Its title rules are invented test cases.</summary>
    public static string FixturePath() => Path.Combine(AppContext.BaseDirectory, "Fixtures", "test-profile.json");

    /// <summary>The public starter profile shipped in config/.</summary>
    public static string SamplePath() => Path.Combine(AppContext.BaseDirectory, "config", "profile.sample.json");

    public static string FixtureJson() => File.ReadAllText(FixturePath());

    public static string SampleJson() => File.ReadAllText(SamplePath());

    public static Profile LoadFixture() => ProfileLoader.Load(FixtureJson());

    public static Profile LoadSample() => ProfileLoader.Load(SampleJson());

    public static TitleRules FixtureRules()
    {
        var p = LoadFixture();
        return new TitleRules(p.Titles, p.HardwareCompanies);
    }

    public static TitleRules SampleRules()
    {
        var p = LoadSample();
        return new TitleRules(p.Titles, p.HardwareCompanies);
    }
}
