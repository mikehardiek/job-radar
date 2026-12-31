using System.Text.Json.Nodes;
using JobRadar.Core.Profiles;
using JobRadar.Core.Titles;

namespace JobRadar.Tests.Profiles;

public class ProfileSectionsTests
{
    private static JsonObject Fixture() => JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();

    private static IReadOnlyList<string> Throws(JsonObject o)
        => Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(o.ToJsonString())).Errors;

    [Fact]
    public void Profile_carries_the_new_sections()
    {
        var p = TestProfiles.LoadFixture();
        Assert.Equal(["greenhouse", "ashby", "lever", "workday", "smartrecruiters", "workable", "rippling"], p.Ingest.Sources);
        Assert.Equal(["engineer", "developer", "programmer", "architect", "technical staff"], p.Ingest.TitleTerms);
        Assert.Equal(["remote", "work from home", "wfh", "virtual", "distributed", "home-based", "anywhere", "work at home",
            "telecommuter", "offsite", "off-site"], p.Remote.LocationTerms);
        Assert.Equal(26, p.Remote.DescriptionPhrases.Count);
        Assert.Contains("remote (us)", p.Remote.DescriptionPhrases);
        Assert.Contains("location flexible", p.Remote.DescriptionPhrases);
        Assert.DoesNotContain("remote", p.Remote.DescriptionPhrases);
        var bloom = Assert.Single(p.Metro.Places, x => x.Name == "Bloomington");
        Assert.Equal(["MN", "Minnesota", "Minn"], bloom.RequiresState);
        Assert.Contains(p.Metro.Places, x => x.RequiresState is null);
        var rule = Assert.Single(p.Titles.Removals, r => r.Category == "example-rescue");
        Assert.Contains("flux capacitor", rule.RescueTokens);
    }

    [Theory]
    [InlineData("ingest")]
    [InlineData("remote")]
    [InlineData("metro")]
    public void Each_new_section_is_required(string section)
    {
        var o = Fixture();
        o.Remove(section);
        Assert.Equal($"$.{section}: required field is missing", Throws(o).Single());
    }

    [Theory]
    [InlineData("ingest", "sources")]
    [InlineData("ingest", "titleTerms")]
    [InlineData("remote", "locationTerms")]
    [InlineData("remote", "descriptionPhrases")]
    [InlineData("metro", "places")]
    public void Each_new_field_is_required(string section, string field)
    {
        var o = Fixture();
        o[section]!.AsObject().Remove(field);
        Assert.StartsWith($"$.{section}.{field}: required field is missing", Throws(o).Single());
    }

    [Fact]
    public void Empty_title_terms_are_rejected()
    {
        var o = Fixture();
        o["ingest"]!["titleTerms"] = new JsonArray();
        Assert.StartsWith("$.ingest.titleTerms", Throws(o).Single());
    }

    [Fact]
    public void Unknown_source_is_rejected()
    {
        var o = Fixture();
        o["ingest"]!["sources"]!.AsArray().Add("greenhose");
        Assert.StartsWith("$.ingest.sources[7]: unknown source", Throws(o).Single());
    }

    [Fact]
    public void Single_word_description_phrase_is_rejected()
    {
        var o = Fixture();
        o["remote"]!["descriptionPhrases"]!.AsArray().Add("remote");
        Assert.Contains("multi-word", Throws(o).Single());
    }

    [Fact]
    public void Metro_place_needs_explicit_requiresState()
    {
        var o = Fixture();
        o["metro"]!["places"] = new JsonArray(new JsonObject { ["name"] = "Edina" });
        Assert.StartsWith("$.metro.places[0].requiresState", Throws(o).Single());

        o["metro"]!["places"] = new JsonArray(new JsonObject { ["name"] = "Edina", ["requiresState"] = "Minnesota" });
        Assert.StartsWith("$.metro.places[0].requiresState", Throws(o).Single());

        o["metro"]!["places"] = new JsonArray(new JsonObject { ["name"] = "Edina", ["requiresState"] = new JsonArray() });
        Assert.StartsWith("$.metro.places[0].requiresState", Throws(o).Single());

        o["metro"]!["places"] = new JsonArray(new JsonObject { ["name"] = "Edina", ["requiresState"] = new JsonArray("MN", "") });
        Assert.StartsWith("$.metro.places[0].requiresState", Throws(o).Single());
    }

    [Theory]
    [InlineData("Gizmo Engineer", TitleOutcome.Remove)]
    [InlineData("Gizmo Platform Engineer", TitleOutcome.Borderline)]
    [InlineData("Gizmo Engineer, Flux Capacitor", TitleOutcome.Borderline)]
    [InlineData("Engineer, Gizmo Platform Services", TitleOutcome.Borderline)]
    // The rule never fires on titles without the keyword.
    [InlineData("Platform Engineer", TitleOutcome.Keep)]
    [InlineData("Senior Software Engineer", TitleOutcome.Keep)]
    public void Rescue_rule_from_the_fixture(string title, TitleOutcome expected)
    {
        var p = TestProfiles.LoadFixture();
        var verdict = new TitleRules(p.Titles, p.HardwareCompanies).Evaluate(title, "Acme Widgets");
        Assert.Equal(expected, verdict.Outcome);
        if (expected != TitleOutcome.Keep) Assert.Equal("example-rescue", verdict.Category);
    }
}
