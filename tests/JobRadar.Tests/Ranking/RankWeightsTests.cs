using System.Text.Json.Nodes;
using JobRadar.Core.Profiles;
using JobRadar.Core.Ranking;
using JobRadar.Tests.Ingest;
using JobRadar.Worker;

namespace JobRadar.Tests.Ranking;

public sealed class RankWeightsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string With(string? rankJson)
    {
        var node = JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        node.Remove("rank");
        if (rankJson is not null) node["rank"] = JsonNode.Parse(rankJson);
        return node.ToJsonString();
    }

    [Fact]
    public void Each_default_weight_is_pinned()
    {
        var w = RankWeights.Default;
        Assert.Equal(12, w.StackHit);
        Assert.Equal(10, w.AgentExposure);
        Assert.Equal(6, w.AgentNone);
        Assert.Equal(0, w.AgentRequired);
        Assert.Equal(12, w.AgeUnderOneDay);
        Assert.Equal(6, w.AgeOneToThreeDays);
        Assert.Equal(6, w.EmployerDirect);
        Assert.Equal(2, w.AgencyNamedClient);
        Assert.Equal(2, w.AgencyUnnamedClient);
        Assert.Equal(-8, w.RepostingAccount);
        Assert.Equal(5, w.SalaryPublished);
        Assert.Equal(-3, w.Repost);
        Assert.Equal(-10, w.CheckLocation);
        Assert.Equal(-10, w.Contract);
        Assert.Equal(-6, w.IacMentioned);
        Assert.Equal(-5, w.DeepDistributed);
        Assert.Equal(-5, w.ClearanceSponsored);
        Assert.Equal(-4, w.SelfDisqualifier);
        Assert.Equal(-4, w.Travel);
        Assert.Equal(-3, w.Devrel);
        Assert.Equal(0, w.PayLowTop);
        Assert.Equal(0, w.PayHighBottom);
    }

    [Fact]
    public void Keys_are_the_twenty_two_names_in_table_order()
    {
        Assert.Equal(
        [
            "stackHit", "agentExposure", "agentNone", "agentRequired", "ageUnderOneDay", "ageOneToThreeDays", "employerDirect",
            "agencyNamedClient", "agencyUnnamedClient", "repostingAccount", "salaryPublished", "repost", "checkLocation", "contract",
            "iacMentioned", "deepDistributed", "clearanceSponsored", "selfDisqualifier", "travel", "devrel",
            "payLowTop", "payHighBottom",
        ], RankWeights.Keys);
    }

    [Fact]
    public void Sample_profile_weights_equal_defaults()
    {
        var node = JsonNode.Parse(TestProfiles.SampleJson())!;
        var weights = node["rank"]!["weights"]!.AsObject();
        Assert.Equal(RankWeights.Keys, weights.Select(p => p.Key));
        foreach (var key in RankWeights.Keys) Assert.Equal(RankWeights.Default.Get(key), weights[key]!.GetValue<int>());
        Assert.Equal(RankWeights.Default, TestProfiles.LoadSample().Rank.Weights);
    }

    [Fact]
    public void Missing_key_takes_default()
    {
        var p = ProfileLoader.Load(With("""{ "weights": { "stackHit": 3 } }"""));
        Assert.Equal(3, p.Rank.Weights.StackHit);
        Assert.Equal(RankWeights.Default with { StackHit = 3 }, p.Rank.Weights);
    }

    [Fact]
    public void Unknown_weight_key_is_rejected()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(With("""{ "weights": { "payBonus": 3 } }""")));
        Assert.Contains(ex.Errors, e => e.Contains("rank.weights") && e.Contains("payBonus"));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("\"3\"")]
    [InlineData("null")]
    [InlineData("true")]
    public void Non_integer_weight_is_rejected(string value)
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(With($$"""{ "weights": { "travel": {{value}} } }""")));
        Assert.Contains(ex.Errors, e => e.Contains("$.rank.weights.travel") && e.Contains("whole number"));
    }

    [Fact]
    public void Weights_that_are_not_an_object_are_rejected()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(With("""{ "weights": [] }""")));
        Assert.Contains(ex.Errors, e => e.Contains("$.rank.weights"));
    }

    [Fact]
    public void No_staff_weight_exists() =>
        Assert.DoesNotContain(RankWeights.Keys, k => k.Contains("staff", StringComparison.OrdinalIgnoreCase)
                                                    || k.Contains("seniority", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Absent_rank_section_uses_defaults()
    {
        Assert.Equal(RankWeights.Default, ProfileLoader.Load(With(null)).Rank.Weights);
        Assert.Equal(RankWeights.Default, ProfileLoader.Load(With("{}")).Rank.Weights);
        Assert.Equal(RankSettings.Default, ProfileLoader.Load(With(null)).Rank);
    }

    [Fact]
    public void Screening_sections_differ_when_rank_changes()
    {
        var stored = With("""{ "weights": { "travel": -4 } }""");
        Assert.False(Cli.ScreeningSectionsDiffer(stored, ProfileLoader.Load(With(null))));
        Assert.True(Cli.ScreeningSectionsDiffer(stored, ProfileLoader.Load(With("""{ "weights": { "travel": -9 } }"""))));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Seed_prints_apply_hint_when_rank_changes()
    {
        using var w = new IngestWorld(DateTimeOffset.UtcNow);
        await w.SeedProfileAsync(ct: Ct);
        var node = JsonNode.Parse(IngestWorld.FixtureProfileJson())!.AsObject();
        node["rank"] = JsonNode.Parse("""{ "weights": { "stackHit": 1 } }""");
        var file = Path.Combine(w.Root, "profile.json");
        File.WriteAllText(file, node.ToJsonString());
        var (code, output, err) = TestCli.Run("profile", "seed", "--file", file, "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        Assert.Contains("roles, rules, prune or rank changed", output);
        Assert.Contains("screen apply", output);
    }

    [Fact]
    public void Rank_weights_accept_pay_keys()
    {
        var p = ProfileLoader.Load(With("""{ "weights": { "payLowTop": -3, "payHighBottom": 3 } }"""));
        Assert.Equal(-3, p.Rank.Weights.PayLowTop);
        Assert.Equal(3, p.Rank.Weights.PayHighBottom);
    }

    [Fact]
    public void Rank_pay_reads_thresholds()
    {
        var p = ProfileLoader.Load(With("""{ "pay": { "lowTopUsd": 100000, "highBottomUsd": 140000 } }"""));
        Assert.Equal(new RankPay(100000, 140000), p.Rank.Pay);
    }

    [Fact]
    public void Rank_pay_absent_is_none()
    {
        Assert.Equal(RankPay.None, ProfileLoader.Load(With(null)).Rank.Pay);
        Assert.Equal(RankPay.None, ProfileLoader.Load(With("""{ "weights": {} }""")).Rank.Pay);
    }

    [Fact]
    public void Rank_pay_unknown_key_is_rejected()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(With("""{ "pay": { "other": 1 } }""")));
        Assert.Contains(ex.Errors, e => e.StartsWith("$.rank.pay.other: unknown key", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("\"x\"")]
    public void Rank_pay_threshold_must_be_positive_whole_number(string value)
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(With($$"""{ "pay": { "lowTopUsd": {{value}} } }""")));
        Assert.Contains("$.rank.pay.lowTopUsd: expected a positive whole number", ex.Errors);
    }

    [Fact]
    public void Docs_rank_and_stack_group_examples_load()
    {
        var node = JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        node["rank"] = JsonNode.Parse("""
            { "weights": { "stackHit": 12, "contract": -10, "payLowTop": -3, "payHighBottom": 3 },
              "pay": { "lowTopUsd": 100000, "highBottomUsd": 140000 } }
            """);
        node["stack"] = JsonNode.Parse("""
            { "items": [
              { "name": "Go", "aliases": ["golang"], "group": "Language", "points": 12 },
              { "name": "Rust", "aliases": [], "group": "Language", "points": 12 },
              { "name": "PostgreSQL", "aliases": ["postgres"], "group": "Database", "points": 8 }
            ] }
            """);
        var p = ProfileLoader.Load(node.ToJsonString());
        Assert.Equal(new RankPay(100000, 140000), p.Rank.Pay);
        Assert.Equal(["Language", "Language", "Database"], p.Stack.Items.Select(i => i.Group));
    }
}
