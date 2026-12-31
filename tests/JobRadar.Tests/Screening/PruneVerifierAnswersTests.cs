using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class PruneVerifierAnswersTests
{
    [Fact]
    public void Language_answer_parses_with_its_items()
    {
        const string json = """{"languages":[{"language":"Fortran","required":true,"alternative_accepted":false,"main_language":"yes","quote":"must know Fortran"}]}""";

        Assert.True(PruneVerifierAnswer.TryParse(PruneRules.Language, json, out var a));

        var item = Assert.Single(Assert.IsType<LanguageVerifierAnswer>(a).Languages);
        Assert.Equal(new LanguageVerifierItem("Fortran", true, false, "yes", "must know Fortran"), item);
    }

    [Fact]
    public void Each_rule_parses_its_sample()
    {
        var samples = new Dictionary<string, (string Json, Type Type)>
        {
            [PruneRules.IacYears] = ("""{"tool":"Tool","years":5,"years_apply_to_tool":"yes","required":true,"quote":"5 years of Tool"}""", typeof(IacVerifierAnswer)),
            [PruneRules.Cloud] = ("""{"clouds_required":["ExampleCloud"],"alternative_accepted":false,"strength":"core","quote":"ExampleCloud required"}""", typeof(CloudVerifierAnswer)),
            [PruneRules.Clearance] = ("""{"clearance":"held_required","quote":"active clearance"}""", typeof(ClearanceVerifierAnswer)),
            [PruneRules.AgentsProduct] = ("""{"product_is_agents":true,"product_quote":"agents product","framework_required":true,"frameworks":["Fw"],"framework_quote":"Fw experience"}""", typeof(AgentsVerifierAnswer)),
            [PruneRules.SecurityDomain] = ("""{"required":"yes","section":"required","quote":"security experience"}""", typeof(SecurityVerifierAnswer)),
            [PruneRules.EnterprisePlatform] = ("""{"platform":"ExamplePlatform","years":null,"required":false,"quote":"ExamplePlatform plus"}""", typeof(PlatformVerifierAnswer)),
            [PruneRules.Seniority] = ("""{"track":"ic","level":"mid","quote":"mid level"}""", typeof(SeniorityVerifierAnswer)),
            [PruneRules.Travel] = ("""{"travel":"heavy_required","amount":"50%","quote":"travel 50% of the time"}""", typeof(TravelVerifierAnswer)),
        };
        foreach (var (rule, (json, type)) in samples)
        {
            Assert.True(PruneVerifierAnswer.TryParse(rule, json, out var a), rule);
            Assert.IsType(type, a);
        }
    }

    [Theory]
    [InlineData("language", """{"languages":[{"language":"Ada","required":true}]}""")]
    [InlineData("iac_years", """{"tool":"T","years_apply_to_tool":"yes","required":true,"quote":"q q"}""")]
    [InlineData("iac_years", """{"tool":"T","years":"five","years_apply_to_tool":"yes","required":true,"quote":"q q"}""")]
    [InlineData("clearance", """{"clearance":"maybe","quote":"q q"}""")]
    [InlineData("security_domain", """{"required":"yes","section":"neutral","quote":"q q"}""")]
    [InlineData("seniority", """{"track":"ic","level":"expert","quote":"q q"}""")]
    [InlineData("travel", """{"travel":"frequent","amount":"","quote":"q q"}""")]
    [InlineData("travel", """{"travel":"light","quote":"q q"}""")]
    [InlineData("cloud", """{"clouds_required":[1],"alternative_accepted":false,"strength":"core","quote":"q q"}""")]
    [InlineData("cloud", """{"clouds_required":["C"],"alternative_accepted":false,"strength":"strong","quote":"q q"}""")]
    [InlineData("cloud", """{"clouds_required":["C"],"alternative_accepted":false,"quote":"q q"}""")]
    [InlineData("cloud", "not json")]
    [InlineData("cloud", "[]")]
    [InlineData("nonsense", "{}")]
    public void Unreadable_or_incomplete_answers_are_rejected(string rule, string json)
    {
        Assert.False(PruneVerifierAnswer.TryParse(rule, json, out var a));
        Assert.Null(a);
    }

    [Theory]
    [InlineData("""{"clouds_required":["ExampleCloud"],"alternative_accepted":false,"strength":"strong","quote":"q q"}""")]
    [InlineData("""{"clouds_required":["ExampleCloud"],"alternative_accepted":false,"quote":"q q"}""")]
    public void Unknown_strength_is_unparseable(string json)
    {
        Assert.False(PruneVerifierAnswer.TryParse(PruneRules.Cloud, json, out var a));
        Assert.Null(a);
    }

    [Theory]
    [InlineData("core")]
    [InlineData("working")]
    [InlineData("basic")]
    [InlineData("unclear")]
    public void Each_strength_parses(string strength)
    {
        var json = $$"""{"clouds_required":["ExampleCloud"],"alternative_accepted":false,"strength":"{{strength}}","quote":"q q"}""";
        Assert.True(PruneVerifierAnswer.TryParse(PruneRules.Cloud, json, out var a));
        Assert.Equal(strength, Assert.IsType<CloudVerifierAnswer>(a).Strength);
    }

    [Fact]
    public void Location_answer_parses_into_location_options()
    {
        const string json = """{"arrangements":[{"kind":"onsite","places":["Austin, TX"],"country":"US","allowed_states":[],"excluded_states":[],"quote":"On site in Austin"},{"kind":"remote","places":[],"country":null,"allowed_states":["TX"],"excluded_states":["CA"],"quote":"or remote"}]}""";
        Assert.True(PruneVerifierAnswer.TryParse(PruneRules.Location, json, out var a));
        var l = Assert.IsType<LocationVerifierAnswer>(a);
        Assert.Equal(2, l.Arrangements.Count);
        Assert.Equal(("onsite", "Austin, TX", "US", "On site in Austin"), (l.Arrangements[0].Kind, l.Arrangements[0].Places[0], l.Arrangements[0].Country, l.Arrangements[0].Quote));
        Assert.Equal(["TX"], l.Arrangements[1].AllowedStates);
        Assert.Equal(["CA"], l.Arrangements[1].ExcludedStates);
        Assert.True(PruneVerifierAnswer.TryParse(PruneRules.Location, """{"arrangements":[]}""", out var empty));
        Assert.Empty(Assert.IsType<LocationVerifierAnswer>(empty).Arrangements);
    }

    [Fact]
    public void Salary_answer_parses_into_salary_facts()
    {
        const string json = """{"ranges":[{"min":95000,"max":115000,"currency":"USD","period":"year","kind":"base","places":["Minneapolis"],"quote":"base of $95,000"},{"min":null,"max":150000,"currency":"USD","period":"unknown","kind":"ote","places":[],"quote":"OTE up to"}]}""";
        Assert.True(PruneVerifierAnswer.TryParse(PruneRules.Salary, json, out var a));
        var s = Assert.IsType<SalaryVerifierAnswer>(a);
        Assert.Equal(new SalaryFact(95_000, 115_000, "USD", "year", "base", s.Ranges[0].Places, "base of $95,000"), s.Ranges[0]);
        Assert.Equal((null, 150_000d, "ote"), (s.Ranges[1].Min, s.Ranges[1].Max, s.Ranges[1].Kind));
    }

    [Theory]
    [InlineData("location", """{"arrangements":[{"kind":"office","places":[],"country":null,"allowed_states":[],"excluded_states":[],"quote":"q"}]}""")]
    [InlineData("location", """{"arrangements":[{"kind":"remote","places":[],"allowed_states":[],"excluded_states":[],"quote":"q"}]}""")]
    [InlineData("location", """{"options":[]}""")]
    [InlineData("salary", """{"ranges":[{"min":1,"max":2,"currency":"USD","period":"day","kind":"base","places":[],"quote":"q q"}]}""")]
    [InlineData("salary", """{"ranges":[{"min":"1","max":2,"currency":"USD","period":"year","kind":"base","places":[],"quote":"q q"}]}""")]
    [InlineData("salary", """{"ranges":[{"min":1,"max":2,"currency":"USD","period":"year","kind":"base","quote":"q q"}]}""")]
    public void Unreadable_location_or_salary_answers_are_rejected(string rule, string json)
    {
        Assert.False(PruneVerifierAnswer.TryParse(rule, json, out var a));
        Assert.Null(a);
    }
}
