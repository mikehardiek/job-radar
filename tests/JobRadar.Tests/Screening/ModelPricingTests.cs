using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

public sealed class ModelPricingTests
{
    private static readonly ModelPrices Haiku = FakeScreeningModel.Prices;

    [Fact]
    public void Unknown_model_has_no_prices()
    {
        Assert.False(ModelPricing.TryGet("other-model", out _));
        Assert.False(ModelPricing.TryGet("Claude-Haiku-5-5", out _));
        Assert.Equal("No prices for model 'other-model'; screening runs only with a priced model.", ModelPricing.UnpricedMessage("other-model"));
    }

    [Fact]
    public void Haiku_prices_match_constraints()
    {
        Assert.True(ModelPricing.TryGet("claude-haiku-5-5", out var p));
        Assert.Equal(new ModelPrices(0.10m, 0.50m, 0.20m, 0.01m), p);
    }

    [Fact]
    public void Cost_matches_prices()
    {
        Assert.Equal(0.10m, ModelPricing.Cost(Haiku, 1_000_000, 0, 0, 0));
        Assert.Equal(0.50m, ModelPricing.Cost(Haiku, 0, 1_000_000, 0, 0));
        Assert.Equal(0.20m, ModelPricing.Cost(Haiku, 0, 0, 1_000_000, 0));
        Assert.Equal(0.01m, ModelPricing.Cost(Haiku, 0, 0, 0, 1_000_000));
    }

    [Fact]
    public void Worst_case_covers_max_tokens_and_cache_write()
    {
        var request = new ModelRequest("role", new string('s', 3000), CacheSystem: true, new string('u', 3000), "{}", "low", MaxTokens: 4000);

        var worst = ModelPricing.WorstCase(Haiku, request);

        // Input: ceil(6002 / 2) + 200 = 3201 tokens; cache write: ceil(3000 / 2) = 1500 tokens; output: 4000 tokens.
        Assert.True(worst >= 4000 * 0.50m / 1_000_000m + 1500 * 0.20m / 1_000_000m, $"worst case {worst}");
        Assert.Equal((3201 * 0.10m + 4000 * 0.50m + 1500 * 0.20m) / 1_000_000m, worst);
    }

    [Fact]
    public void Worst_case_rounds_odd_lengths_up()
    {
        var request = new ModelRequest("role", new string('s', 3), CacheSystem: true, "u", "{}", "low", MaxTokens: 0);

        // Input: ceil(6 / 2) + 200 = 203; cache write: ceil(3 / 2) = 2.
        Assert.Equal((203 * 0.10m + 2 * 0.20m) / 1_000_000m, ModelPricing.WorstCase(Haiku, request));
    }

    [Fact]
    public void Worst_case_skips_cache_write_when_not_cached()
    {
        var cached = new ModelRequest("role", new string('s', 3000), CacheSystem: true, new string('u', 3000), "{}", "low", 4000);
        var plain = cached with { CacheSystem = false };

        Assert.Equal(1500 * 0.20m / 1_000_000m, ModelPricing.WorstCase(Haiku, cached) - ModelPricing.WorstCase(Haiku, plain));
    }
}
