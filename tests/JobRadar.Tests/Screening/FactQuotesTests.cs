using System.Text.Json.Nodes;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class FactQuotesTests
{
    private static ScreenAAnswer A()
    {
        var n = JsonNode.Parse(FactFixtures.AJson())!;
        n["clearance"] = JsonNode.Parse("""{ "value": "active_required", "quote": "active secret clearance", "section": "required", "confidence": "high" }""");
        n["seniority_fit"]!["quote"] = "Junior Engineer";
        Assert.True(ScreenAAnswer.TryParse(n.ToJsonString(), out var a));
        return a!;
    }

    private static ScreenBAnswer B()
    {
        var n = JsonNode.Parse(FactFixtures.BJson())!;
        n["languages_required"]!.AsArray().Add(new JsonObject
        {
            ["language"] = "Fortran", ["hard_requirement"] = true, ["is_primary"] = false, ["years_required"] = 5,
            ["equivalent_accepted"] = false, ["section"] = "required", ["quote"] = "5 years of Fortran required",
        });
        n["agent_requirement"]!["quote"] = "build agents with ExampleFramework";
        n["security_domain_required"]!["quote"] = "security research background";
        n["enterprise_platform_years_required"] = new JsonArray(new JsonObject
        {
            ["platform"] = "ExamplePlatform", ["years"] = 5, ["required"] = true, ["section"] = "required",
            ["quote"] = "5 years of ExamplePlatform",
        });
        Assert.True(ScreenBAnswer.TryParse(n.ToJsonString(), out var b));
        return b!;
    }

    [Theory]
    [InlineData("languages_required[0]", "5+ years of Python")]
    [InlineData("languages_required[1]", "5 years of Fortran required")]
    [InlineData("iac_years_required", "Experience with Terraform")]
    [InlineData("cloud", "deploy on AWS or GCP")]
    [InlineData("clearance", "active secret clearance")]
    [InlineData("agent_requirement", "build agents with ExampleFramework")]
    [InlineData("security_domain_required", "security research background")]
    [InlineData("enterprise_platform_years_required[0]", "5 years of ExamplePlatform")]
    [InlineData("seniority_fit", "Junior Engineer")]
    public void Fact_quote_for_each_candidate_key(string key, string quote) => Assert.Equal(quote, FactQuotes.Of(A(), B(), key));

    [Theory]
    [InlineData("location_options")]
    [InlineData("salary[0]")]
    [InlineData("languages_required[7]")]
    [InlineData("languages_required[x]")]
    [InlineData("enterprise_platform_years_required[-1]")]
    [InlineData("")]
    public void Unknown_key_gives_null(string key) => Assert.Null(FactQuotes.Of(A(), B(), key));

    [Fact]
    public void Missing_answer_gives_null()
    {
        Assert.Null(FactQuotes.Of(null, B(), "clearance"));
        Assert.Null(FactQuotes.Of(A(), null, "cloud"));
    }
}
