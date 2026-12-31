using JobRadar.Core.Facts;
using JobRadar.Core.Pay;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Screening;
using JobRadar.Tests.Screening;

namespace JobRadar.Tests.Pay;

/// <summary>Board fields, text ranges and AI salary items as pay items. Synthetic figures only.</summary>
public sealed class PayAdaptersTests
{
    private static SalaryFact S(double? min, double? max, string currency = "USD", string period = "year", string kind = "base",
        params string[] places) => new(min, max, currency, period, kind, places, "a made up quote");

    [Fact]
    public void Ai_items_map_period_kind_and_currency()
    {
        var r = AiPay.Items(
        [
            S(95_000, 115_000, " usd ", "year", "base"),
            S(50, 55, "USD", "hour", "base"),
            S(9_000, 10_000, "USD", "month", "level"),
            S(150_000, 180_000, "USD", "unknown", "ote"),
            S(10, 20, "USD", "year", "not_base"),
            S(10, 20, "USD", "unknown", "unknown"),
        ], _ => true);
        Assert.Equal(6, r.Count);
        Assert.Equal(("usd", "YEAR", PayKind.Base, 95_000d, 115_000d), (r[0].Currency, r[0].Period, r[0].Kind, r[0].Min!.Value, r[0].Max!.Value));
        Assert.Equal(("HOUR", PayKind.Base), (r[1].Period, r[1].Kind));
        Assert.Equal(("MONTH", PayKind.Level), (r[2].Period, r[2].Kind));
        Assert.Equal(("YEAR", PayKind.Ote), (r[3].Period, r[3].Kind));   // unknown on a yearly-sized amount
        Assert.Equal(PayKind.NotBase, r[4].Kind);
        Assert.Equal(("UNKNOWN", PayKind.NotBase), (r[5].Period, r[5].Kind));
        Assert.All(r, p => Assert.Empty(p.Places));
        Assert.Equal(["salary[0]", "salary[1]", "salary[2]", "salary[3]", "salary[4]", "salary[5]"], r.Select(p => p.Key));
    }

    [Fact]
    public void Ai_items_that_did_not_verify_are_dropped_and_keys_keep_their_place()
    {
        var r = AiPay.Items([S(95_000, 115_000), S(120_000, 140_000)], i => i == 1);
        Assert.Equal("salary[1]", Assert.Single(r).Key);
    }

    [Fact]
    public void Ai_open_ends_set_the_bound()
    {
        var r = AiPay.Items([S(95_000, null), S(null, 115_000), S(100_000, 100_000), S(95_000, 115_000)], _ => true);
        Assert.Equal([PayBound.Minimum, PayBound.Maximum, PayBound.Exact, PayBound.Range], r.Select(p => p.Bound));
    }

    [Fact]
    public void Ai_places_are_reduced_and_joined_into_the_label()
    {
        var r = AiPay.Items([S(95_000, 115_000, places: ["Minneapolis, MN", "Austin, TX"]), S(95_000, 115_000, places: ["All other US locations"]),
            S(150_000, 190_000, places: ["Tier 1 cities such as New York"])], _ => true);
        Assert.Equal("Minneapolis, MN; Austin, TX", r[0].Label);
        Assert.Equal(["Minneapolis, MN", "Austin, TX"], r[0].Places);
        Assert.True(r[1].CatchAll);
        Assert.Empty(r[1].Places);
        Assert.True(r[2].PlacesAreExamples);
    }

    [Fact]
    public void Ote_not_base_reads_base_items_as_ote()
    {
        var a = FactFixtures.NeutralA() with
        {
            Salary = [S(95_000, 115_000)],
            OteNotBase = new Fact("yes", "on-target earnings", "required", "high"),
        };
        var checks = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool> { ["salary[0]"] = true }, false);
        Assert.Equal(PayKind.Ote, Assert.Single(AiPay.Items(a, checks)).Kind);
    }

    [Fact]
    public void Board_fields_are_one_item()
    {
        Assert.Empty(BoardPay.Items(new SalaryFields(null, null, "USD", "YEAR", null)));
        var r = Assert.Single(BoardPay.Items(new SalaryFields(150_000, 120_000, " usd ", " year ", null)));
        Assert.Equal((120_000d, 150_000d, "USD", "YEAR", PayBound.Range), (r.Min!.Value, r.Max!.Value, r.Currency, r.Period, r.Bound));
        Assert.Null(r.Unreadable);
        var one = Assert.Single(BoardPay.Items(new SalaryFields(135_000, null, "USD", "YEAR", null)));
        Assert.Equal((135_000d, 135_000d, PayBound.Exact), (one.Min!.Value, one.Max!.Value, one.Bound));
    }

    [Theory]
    [InlineData("Multiple Ranges")]
    [InlineData("Up to 20%")]
    public void A_tier_marker_other_than_ote_or_a_bonus_makes_the_board_unreadable(string summary)
        => Assert.Equal(PayValues.WhyTierMarker, Assert.Single(BoardPay.Items(new SalaryFields(100_000, 150_000, "USD", "YEAR", summary))).Unreadable);

    [Theory]
    [InlineData("$180K - $220K OTE")]
    [InlineData("10% commission")]
    [InlineData("On-target earnings")]
    public void Ote_or_commission_on_the_board_reads_as_ote(string summary)
    {
        var item = Assert.Single(BoardPay.Items(new SalaryFields(180_000, 220_000, "USD", "YEAR", summary)));
        Assert.Null(item.Unreadable);
        Assert.Equal(PayKind.Ote, item.Kind);
        Assert.Empty(BoardPay.Extras(new SalaryFields(180_000, 220_000, "USD", "YEAR", summary)));
    }

    [Fact]
    public void A_board_bonus_percent_keeps_the_band_as_base_and_is_an_extra()
    {
        var fields = new SalaryFields(120_000, 150_000, "USD", "YEAR", "$120K - $150K + 10% bonus");
        var item = Assert.Single(BoardPay.Items(fields));
        Assert.Equal((PayKind.Base, (string?)null), (item.Kind, item.Unreadable));
        var bonus = Assert.Single(BoardPay.Extras(fields));
        Assert.Equal((PayExtra.AnnualBonus, 10d, "board"), (bonus.Type, bonus.Percent!.Value, bonus.Source));
    }

    [Fact]
    public void A_board_summary_with_a_bonus_and_no_figures_reads_the_base_band()
    {
        var item = Assert.Single(BoardPay.Items(new SalaryFields(null, null, "USD", null, "$120K - $150K + 10% bonus")));
        Assert.Equal((120_000d, 150_000d, PayKind.Base), (item.Min!.Value, item.Max!.Value, item.Kind));
    }

    [Fact]
    public void A_board_minimum_of_zero_is_up_to_the_maximum()
    {
        var item = Assert.Single(BoardPay.Items(new SalaryFields(0, 150_000, "USD", "YEAR", null)));
        Assert.Equal((null, 150_000d, PayBound.Maximum), (item.Min, item.Max!.Value, item.Bound));
    }

    [Fact]
    public void A_timeout_reading_the_summary_counts_as_a_tier_marker()
        => Assert.True(BoardPay.HasTierMarker("x", _ => throw new System.Text.RegularExpressions.RegexMatchTimeoutException()));

    [Fact]
    public void Text_ranges_keep_their_order_and_places()
    {
        var r = TextPay.Items([new PayRange(120_000, 150_000, "USD", "year", ["Denver"], false, false, PayKind.Base, "Denver")]);
        var item = Assert.Single(r);
        Assert.Equal(("pay[0]", "YEAR", PaySource.Text), (item.Key, item.Period, item.Source));
        Assert.Equal(["Denver"], item.Places);
    }
}
