using JobRadar.Screening;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests.Screening;

public sealed class ScreeningOptionsTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void Defaults_when_section_absent()
    {
        var o = ScreeningOptions.Bind(Config([]));

        Assert.False(o.Enabled);
        Assert.Equal("claude-haiku-5-5", o.Model);
        Assert.Equal(4, o.Concurrency);
        Assert.Equal(0.50m, o.MaxRunUsd);
        Assert.Equal(2, o.MaxAttempts);
        Assert.Equal(5, o.MaxConsecutiveErrors);
        Assert.Equal(4000, o.RoleMaxTokens);
        Assert.Equal(16000, o.FactsMaxTokens);
        Assert.Equal(2, o.TransportRetries);
        Assert.Equal(120, o.RequestTimeoutSeconds);
    }

    [Fact]
    public void Retries_may_be_zero()
    {
        var o = ScreeningOptions.Bind(Config(new() { ["Screening:TransportRetries"] = "0", ["Screening:RequestTimeoutSeconds"] = "30" }));

        Assert.Equal((0, 30), (o.TransportRetries, o.RequestTimeoutSeconds));
    }

    [Fact]
    public void Values_bind_key_by_key()
    {
        var o = ScreeningOptions.Bind(Config(new()
        {
            ["Screening:Enabled"] = "true",
            ["Screening:Model"] = "claude-other",
            ["Screening:Concurrency"] = "2",
            ["Screening:MaxRunUsd"] = "1.25",
            ["Screening:MaxAttempts"] = " ",
        }));

        Assert.True(o.Enabled);
        Assert.Equal("claude-other", o.Model);
        Assert.Equal(2, o.Concurrency);
        Assert.Equal(1.25m, o.MaxRunUsd);
        Assert.Equal(2, o.MaxAttempts);
    }

    [Fact]
    public void Dollar_cap_ignores_the_current_culture()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal(0.50m, ScreeningOptions.Bind(Config(new() { ["Screening:MaxRunUsd"] = "0.50" })).MaxRunUsd);
            Assert.Throws<FormatException>(() => ScreeningOptions.Bind(Config(new() { ["Screening:MaxRunUsd"] = "0,5" })));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
        }
    }

    [Theory]
    [InlineData("Concurrency", "0")]
    [InlineData("MaxAttempts", "two")]
    [InlineData("MaxRunUsd", "-1")]
    [InlineData("MaxRunUsd", "0,5")]
    [InlineData("MaxRunUsd", "1,000")]
    [InlineData("MaxRunUsd", "1e2")]
    [InlineData("Enabled", "yes")]
    [InlineData("TransportRetries", "-1")]
    [InlineData("RequestTimeoutSeconds", "0")]
    public void Malformed_values_throw(string key, string value) =>
        Assert.Throws<FormatException>(() => ScreeningOptions.Bind(Config(new() { ["Screening:" + key] = value })));

    [Fact]
    public void Facts_max_tokens_binds_and_needs_at_least_one()
    {
        Assert.Equal(9000, ScreeningOptions.Bind(Config(new() { ["Screening:FactsMaxTokens"] = "9000" })).FactsMaxTokens);
        Assert.Throws<FormatException>(() => ScreeningOptions.Bind(Config(new() { ["Screening:FactsMaxTokens"] = "0" })));
    }

    [Fact]
    public void Budget_defaults()
    {
        var o = ScreeningOptions.Bind(Config([]));
        Assert.Equal((5.00m, 30.00m), (o.DailyBudgetUsd, o.MonthlyBudgetUsd));
    }

    [Fact]
    public void Budget_parses_invariant()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var o = ScreeningOptions.Bind(Config(new() { ["Screening:DailyBudgetUsd"] = "2.50", ["Screening:MonthlyBudgetUsd"] = "12" }));
            Assert.Equal((2.50m, 12m), (o.DailyBudgetUsd, o.MonthlyBudgetUsd));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
        }
    }

    [Theory]
    [InlineData("DailyBudgetUsd", "2,5")]
    [InlineData("DailyBudgetUsd", "-1")]
    [InlineData("MonthlyBudgetUsd", "1,000")]
    [InlineData("MonthlyBudgetUsd", "+3")]
    public void Budget_rejects_comma_and_sign(string key, string value)
    {
        var ex = Assert.Throws<FormatException>(() => ScreeningOptions.Bind(Config(new() { ["Screening:" + key] = value })));
        Assert.Contains("Screening:" + key, ex.Message);
    }
}
