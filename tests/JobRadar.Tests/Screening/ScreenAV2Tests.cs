using System.Text.Json.Nodes;
using JobRadar.Core.Facts;
using JobRadar.Core.Pay;
using JobRadar.Core.Screening;
using JobRadar.Ingest;

namespace JobRadar.Tests.Screening;

/// <summary>Request A v2 and the salary second check v2: bound, week and pay extras. Synthetic answers only.</summary>
public sealed class ScreenAV2Tests
{
    private static ScreenAAnswer Parse(Action<JsonObject> edit)
    {
        var node = JsonNode.Parse(FactFixtures.AJson())!.AsObject();
        edit(node);
        Assert.True(ScreenAAnswer.TryParse(node.ToJsonString(), out var a));
        return a!;
    }

    [Fact]
    public void Bound_week_and_extras_are_read()
    {
        var a = Parse(n =>
        {
            n["salary"]![0]!["bound"] = "minimum";
            n["salary"]![0]!["period"] = "week";
            n["compensation_extras"] = new JsonArray(
                new JsonObject { ["type"] = "annual_bonus", ["percent"] = 12, ["amount"] = null, ["quote"] = "a 12% annual bonus" },
                new JsonObject { ["type"] = "equity", ["percent"] = null, ["amount"] = null, ["quote"] = "generous equity grant" });
        });
        Assert.Equal(("minimum", "week"), (a.Salary[0].Bound, a.Salary[0].Period));
        Assert.Equal(["annual_bonus", "equity"], a.CompensationExtras.Select(x => x.Type));
        Assert.Equal(12d, a.CompensationExtras[0].Percent);
    }

    [Fact]
    public void A_v1_answer_without_bound_or_extras_still_parses()
    {
        var a = Parse(n =>
        {
            n["salary"]!.AsArray()[0]!.AsObject().Remove("bound");
            n.Remove("compensation_extras");
        });
        Assert.Null(a.Salary[0].Bound);
        Assert.Empty(a.CompensationExtras);
    }

    [Theory]
    [InlineData("bound", "\"sometimes\"")]
    [InlineData("type", "\"stipend\"")]
    public void An_unknown_bound_or_extra_type_is_rejected(string field, string value)
    {
        var node = JsonNode.Parse(FactFixtures.AJson())!.AsObject();
        node["compensation_extras"] = new JsonArray(
            new JsonObject { ["type"] = "equity", ["percent"] = null, ["amount"] = null, ["quote"] = "equity grant" });
        if (field == "bound") node["salary"]![0]!["bound"] = JsonNode.Parse(value);
        else node["compensation_extras"]![0]!["type"] = JsonNode.Parse(value);
        Assert.False(ScreenAAnswer.TryParse(node.ToJsonString(), out _));
    }

    [Fact]
    public void The_model_bound_wins_over_the_figures()
    {
        var items = AiPay.Items([new SalaryFact(135_000, 135_000, "USD", "year", "base", [], "starting at $135,000") { Bound = "minimum" }], _ => true);
        Assert.Equal(PayBound.Minimum, Assert.Single(items).Bound);
        var week = AiPay.Items([new SalaryFact(2_000, 2_500, "USD", "week", "base", [], "a week")], _ => true);
        Assert.Equal("WEEK", Assert.Single(week).Period);
    }

    [Fact]
    public void Extra_quotes_are_checked_and_unverified_extras_are_not_shown()
    {
        var a = FactFixtures.A() with
        {
            CompensationExtras =
            [
                new CompensationExtra("annual_bonus", 10, null, "base pay range is 100,000"),
                new CompensationExtra("equity", null, null, "stock options for everyone"),
            ],
        };
        var checks = FactChecks.CheckA(a, FactFixtures.EvidenceA, false);
        Assert.True(checks.QuoteOk["compensation_extras[0]"]);
        Assert.False(checks.QuoteOk["compensation_extras[1]"]);
        var extra = Assert.Single(AiPay.Extras(a, checks));
        Assert.Equal((PayExtra.AnnualBonus, 10d, "ai"), (extra.Type, extra.Percent!.Value, extra.Source));
    }

    [Fact]
    public void Text_extras_come_first_and_an_ai_extra_fills_a_missing_percent()
    {
        var facts = new JobFacts(JobFacts.CurrentVersion, FactsSource.Text, [], null)
        {
            Extras = [new PayMention(PayExtra.AnnualBonus, null)],
        };
        var merged = PayStep.Extras(new JobRadar.Core.Prefilter.SalaryFields(null, null, null, null, null), facts,
            [new PayExtra(PayExtra.AnnualBonus, 15, null, "ai", "q"), new PayExtra(PayExtra.Equity, null, null, "ai", "RSUs")]);
        Assert.Equal([(PayExtra.AnnualBonus, (double?)15, "text"), (PayExtra.Equity, null, "ai")], merged.Select(e => (e.Type, e.Percent, e.Source)));
    }

    [Fact]
    public void The_verified_extras_reach_the_facts_outcome()
    {
        var node = JsonNode.Parse(FactFixtures.AJson())!.AsObject();
        node["compensation_extras"] = new JsonArray(
            new JsonObject { ["type"] = "equity", ["percent"] = null, ["amount"] = null, ["quote"] = "base pay range is 100,000" });
        var json = node.ToJsonString();
        Assert.True(ScreenAAnswer.TryParse(json, out var a));
        var stored = new StoredFacts(11, json, FactChecks.CheckA(a!, FactFixtures.EvidenceA, false).ToJson(), true, 0, FieldsHash: "0123456789abcdef");
        var none = new StoredFacts(null, null, null, false, 0);
        var outcome = FactsOutcome.From(stored, none, 2, new JobRadar.Core.Profiles.StackSettings([]), JobRadar.Core.Profiles.PruneSettings.Default, "0123456789abcdef");
        // Read under other ATS fields, the extras are not shown.
        Assert.Empty(FactsOutcome.From(stored, none, 2, new JobRadar.Core.Profiles.StackSettings([]), JobRadar.Core.Profiles.PruneSettings.Default, "fedcba9876543210").AiExtras);
        Assert.Equal(PayExtra.Equity, Assert.Single(outcome.AiExtras).Type);
        Assert.Empty(FactsOutcome.From(none, none, 2, new JobRadar.Core.Profiles.StackSettings([]), JobRadar.Core.Profiles.PruneSettings.Default).AiExtras);
    }
}
