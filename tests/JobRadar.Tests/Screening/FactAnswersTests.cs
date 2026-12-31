using System.Text.Json.Nodes;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

/// <summary>The hand-written synthetic answers and the made-up postings they quote. No real posting text.</summary>
internal static class FactFixtures
{
    public const string EvidenceA =
        "Staff Software Engineer\nRemote, US\nWe are hiring for our client, a growing fintech company. "
        + "This is a W2 contract role. You will travel up to 50% of the time. The base pay range is 100,000 to 140,000 USD.";

    public const string EvidenceB =
        "Requirements: 5+ years of Python. Experience with Terraform is a plus. You will deploy on AWS or GCP. "
        + "You will set technical direction across the engineering org and spend most of your time mentoring engineers. "
        + "You will speak at developer conferences. Nice to have: Postgres, container orchestration, Golang services.";

    public static string AJson() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "facts-a-answer.json"));

    public static string BJson() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "facts-b-answer.json"));

    public static ScreenAAnswer A()
    {
        Assert.True(ScreenAAnswer.TryParse(AJson(), out var a));
        return a!;
    }

    public static ScreenBAnswer B()
    {
        Assert.True(ScreenBAnswer.TryParse(BJson(), out var b));
        return b!;
    }

    public static Fact Neutral(string value = "no") => new(value, null, "other", "high");

    /// <summary>Request A with no fact that sets a flag.</summary>
    public static ScreenAAnswer NeutralA() => A() with
    {
        EmployerType = Neutral("direct"),
        Clearance = Neutral("none"),
        ContractOrW2 = Neutral(),
        TravelHeavy = Neutral(),
        OteNotBase = Neutral(),
        SeniorityFit = Neutral("ic_senior"),
    };

    /// <summary>Request B with no fact that sets a flag.</summary>
    public static ScreenBAnswer NeutralB() => B() with
    {
        MostlyMentoring = Neutral(),
        Devrel = Neutral(),
        StaffScope = Neutral("none"),
    };
}

public sealed class FactAnswersTests
{
    [Fact]
    public void Synthetic_a_answer_parses()
    {
        var a = FactFixtures.A();
        var loc = Assert.Single(a.LocationOptions);
        Assert.Equal("remote", loc.Kind);
        Assert.Equal("US", loc.Country);
        Assert.Empty(loc.AllowedStates);
        var pay = Assert.Single(a.Salary);
        Assert.Equal(100000, pay.Min);
        Assert.Equal("base", pay.Kind);
        Assert.Equal(new Fact("none", null, "other", "high"), a.Clearance);
        Assert.Equal("agency_unnamed_client", a.EmployerType.Value);
        Assert.Equal("our client, a growing fintech company", a.EmployerType.Quote);
        Assert.Equal("company_blurb", a.EmployerType.Section);
        Assert.Equal("yes", a.TravelHeavy.Value);
        Assert.Equal("staff_plus", a.SeniorityFit.Value);
    }

    [Fact]
    public void Synthetic_b_answer_parses()
    {
        var b = FactFixtures.B();
        var lang = Assert.Single(b.LanguagesRequired);
        Assert.Equal(new LanguageRequirement("Python", true, true, 5, false, "required", "5+ years of Python"), lang);
        Assert.Equal(["Terraform"], b.IacYearsRequired.Tools);
        Assert.Null(b.IacYearsRequired.Years);
        Assert.Equal("specific_clouds", b.Cloud.Value);
        Assert.Equal(["AWS", "GCP"], b.Cloud.CloudsNamed);
        Assert.Empty(b.AgentRequirement.FrameworksNamed);
        Assert.Empty(b.EnterprisePlatformYearsRequired);
        Assert.Equal("org_wide_direction", b.StaffScope.Value);
        Assert.Equal([new StackHitAnswer("Python", "required", "5+ years of Python"), new StackHitAnswer("postgres", "preferred", "Postgres")],
            b.StackHits);
    }

    [Theory]
    [InlineData("a", "employer_type", "value", "staffing_firm")]
    [InlineData("a", "employer_type", "section", "footer")]
    [InlineData("a", "travel_heavy", "confidence", "certain")]
    [InlineData("b", "cloud", "value", "bogus_cloud")]
    [InlineData("b", "staff_scope", "value", "galaxy")]
    public void Unknown_value_rejected(string kind, string fact, string field, string value)
    {
        var node = JsonNode.Parse(kind == "a" ? FactFixtures.AJson() : FactFixtures.BJson())!;
        node[fact]![field] = value;
        Assert.False(Parse(kind, node.ToJsonString()));
    }

    [Theory]
    [InlineData("a", "travel_heavy")]
    [InlineData("a", "location_options")]
    [InlineData("b", "stack_hits")]
    [InlineData("b", "self_disqualifier")]
    public void Missing_fact_rejected(string kind, string fact)
    {
        var node = JsonNode.Parse(kind == "a" ? FactFixtures.AJson() : FactFixtures.BJson())!.AsObject();
        Assert.True(node.Remove(fact));
        Assert.False(Parse(kind, node.ToJsonString()));
    }

    [Theory]
    [InlineData("a", "clearance", "quote")]
    [InlineData("b", "cloud", "clouds_named")]
    [InlineData("b", "devrel", "confidence")]
    public void Missing_field_rejected(string kind, string fact, string field)
    {
        var node = JsonNode.Parse(kind == "a" ? FactFixtures.AJson() : FactFixtures.BJson())!;
        Assert.True(node[fact]!.AsObject().Remove(field));
        Assert.False(Parse(kind, node.ToJsonString()));
    }

    [Fact]
    public void Missing_list_item_field_rejected()
    {
        var node = JsonNode.Parse(FactFixtures.BJson())!;
        Assert.True(node["stack_hits"]![0]!.AsObject().Remove("quote"));
        Assert.False(ScreenBAnswer.TryParse(node.ToJsonString(), out _));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("")]
    public void Non_json_rejected(string json)
    {
        Assert.False(ScreenAAnswer.TryParse(json, out var a));
        Assert.Null(a);
        Assert.False(ScreenBAnswer.TryParse(json, out var b));
        Assert.Null(b);
    }

    private static bool Parse(string kind, string json) =>
        kind == "a" ? ScreenAAnswer.TryParse(json, out _) : ScreenBAnswer.TryParse(json, out _);
}
