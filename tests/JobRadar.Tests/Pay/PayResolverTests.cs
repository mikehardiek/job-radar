using JobRadar.Core.Facts;
using JobRadar.Core.Pay;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Pay;

/// <summary>The one pay resolver (fixture metro Minneapolis, home state MN). Invented amounts only.</summary>
public sealed class PayResolverTests
{
    private static readonly MetroSettings Metro = TestProfiles.LoadFixture().Metro;

    private static PayItem T(double? min, double? max, string? place = null, bool catchAll = false, string period = "YEAR",
        string currency = "USD", PayKind kind = PayKind.Base, PayBound bound = PayBound.Range, bool examples = false, int i = 0)
        => new(min, max, currency, period, kind, bound, place is null ? [] : [place], catchAll, examples, PaySource.Text, $"pay[{i}]", "label");

    private static PayItem A(double? min, double? max, string? place = null, bool catchAll = false, string period = "YEAR",
        string currency = "USD", PayKind kind = PayKind.Base, PayBound bound = PayBound.Range, int i = 0)
        => T(min, max, place, catchAll, period, currency, kind, bound, i: i) with { Source = PaySource.Ai, Key = $"salary[{i}]" };

    private static IReadOnlyList<PayItem> Board(double? min, double? max, string? currency = "USD", string? period = "YEAR", string? summary = null)
        => BoardPay.Items(new SalaryFields(min, max, currency, period, summary));

    private static ResolvedPay Text(params PayItem[] items) => PayResolver.Resolve(null, items, null, Metro);

    // ---------- within one source: the LocalPay order ----------

    public static TheoryData<string, PayItem[], string, string, double, double> WithinSource => new()
    {
        { "only range", [T(120_000, 150_000)], PayValues.ChoiceOnly, PayValues.ShapeRange, 120_000, 150_000 },
        { "only range placed elsewhere", [T(120_000, 150_000, "Denver")], PayValues.ChoiceOnly, PayValues.ShapeRange, 120_000, 150_000 },
        { "metro tier", [T(150_000, 190_000, "San Francisco"), T(130_000, 165_000, "Minneapolis", i: 1), T(110_000, 140_000, catchAll: true, i: 2)],
            PayValues.ChoiceMetro, PayValues.ShapeRange, 130_000, 165_000 },
        { "home state tier", [T(130_000, 165_000, "Minnesota"), T(110_000, 140_000, catchAll: true, i: 1)],
            PayValues.ChoiceState, PayValues.ShapeRange, 130_000, 165_000 },
        { "catch-all", [T(150_000, 190_000, "Denver"), T(80_000, 95_000, catchAll: true, i: 1)],
            PayValues.ChoiceCatchAll, PayValues.ShapeRange, 80_000, 95_000 },
        { "full span", [T(150_000, 190_000, "Denver"), T(80_000, 95_000, "Austin", i: 1)],
            PayValues.ChoiceFullSpan, PayValues.ShapeRange, 80_000, 190_000 },
        { "levels span", [T(95_000, 115_000, kind: PayKind.Level), T(120_000, 140_000, kind: PayKind.Level, i: 1)],
            PayValues.ChoiceFullSpan, PayValues.ShapeRange, 95_000, 140_000 },
        { "hourly", [T(60, 75, period: "HOUR")], PayValues.ChoiceOnly, PayValues.ShapeRange, 124_800, 156_000 },
        { "weekly", [T(2_000, 2_500, period: "WEEK")], PayValues.ChoiceOnly, PayValues.ShapeRange, 104_000, 130_000 },
        { "monthly", [T(9_000, 11_000, period: "MONTH")], PayValues.ChoiceOnly, PayValues.ShapeRange, 108_000, 132_000 },
        { "single figure", [T(135_000, 135_000, bound: PayBound.Exact)], PayValues.ChoiceOnly, PayValues.ShapeSingle, 135_000, 135_000 },
        { "from", [T(135_000, null, bound: PayBound.Minimum)], PayValues.ChoiceOnly, PayValues.ShapeFrom, 135_000, 135_000 },
        { "up to", [T(null, 150_000, bound: PayBound.Maximum)], PayValues.ChoiceOnly, PayValues.ShapeUpTo, 150_000, 150_000 },
        { "monthly tier at the metro", [T(12_000, 14_000, "Minneapolis", period: "MONTH"), T(9_000, 11_000, catchAll: true, period: "MONTH", i: 1)],
            PayValues.ChoiceMetro, PayValues.ShapeRange, 144_000, 168_000 },
    };

    [Theory]
    [MemberData(nameof(WithinSource))]
    public void A_source_keeps_the_local_pay_order(string name, PayItem[] items, string choice, string shape, double min, double max)
    {
        var p = Text(items);
        Assert.True(p.IsOk, name);
        Assert.Equal((choice, shape, min, max), (p.Choice, p.Shape, p.YearMin!.Value, p.YearMax!.Value));
        Assert.Equal(PayValues.SourceText, p.Source);
        Assert.Equal(PayValues.Usd, p.Currency);
        Assert.Equal(PayValues.KindBase, p.Kind);
    }

    public static TheoryData<string, PayItem[], string> UnreadableCases => new()
    {
        { "daily", [T(400, 500, period: "DAY")], PayValues.WhyPeriod },
        { "daily tier among others", [T(400, 500, "Denver", period: "DAY"), T(80_000, 95_000, "Austin", i: 1)], PayValues.WhyPeriod },
        { "implausible", [T(1_000, 2_000)], PayValues.WhyImplausible },
        { "implausible hourly", [T(30_000, 40_000, period: "HOUR")], PayValues.WhyImplausible },
    };

    [Theory]
    [MemberData(nameof(UnreadableCases))]
    public void Pay_that_cannot_be_read_says_why(string name, PayItem[] items, string why)
    {
        var p = Text(items);
        Assert.Equal((PayValues.Unreadable, why), (p.Status, p.UnreadableWhy));
        Assert.Null(p.YearMin);
        Assert.False(string.IsNullOrEmpty(name));
    }

    [Fact]
    public void No_items_is_no_pay()
    {
        Assert.Equal(PayValues.None, Text().Status);
        Assert.Equal(PayValues.None, PayResolver.Resolve(null, null, null, Metro).Status);
        Assert.Equal(PayValues.None, Text(T(null, null)).Status);
        Assert.Equal(PayValues.None, Text(T(10_000, 20_000, kind: PayKind.NotBase)).Status);
    }

    [Fact]
    public void Another_currency_is_read_but_not_judgeable()
    {
        var p = Text(T(110_000, 140_000, currency: "CAD"));
        Assert.True(p.IsOk);
        Assert.Equal("CAD", p.Currency);
        Assert.False(p.IsJudgeable);
    }

    [Fact]
    public void A_usd_range_beats_another_currency()
    {
        var p = Text(T(110_000, 140_000, currency: "CAD"), T(100_000, 120_000, i: 1));
        Assert.Equal(("USD", 100_000d), (p.Currency, p.YearMin!.Value));
    }

    [Fact]
    public void Ote_alone_is_read_as_ote()
    {
        var p = Text(T(180_000, 220_000, kind: PayKind.Ote));
        Assert.Equal((PayValues.Ok, PayValues.KindOte), (p.Status, p.Kind));
        Assert.False(p.IsJudgeable);
    }

    [Fact]
    public void A_full_span_is_keyed_by_the_item_with_the_highest_top()
    {
        var p = PayResolver.Resolve(null, null, [A(150_000, 190_000, "Denver"), A(80_000, 95_000, "Austin", i: 1)], Metro);
        Assert.Equal(("salary[0]", "full range of 2 ranges", 2), (p.Key, p.ChoiceDetail, p.Candidates));
    }

    [Fact]
    public void A_full_span_of_up_to_figures_is_up_to()
    {
        var p = Text(T(null, 150_000, "Denver", bound: PayBound.Maximum), T(null, 120_000, "Austin", bound: PayBound.Maximum, i: 1));
        Assert.Equal((PayValues.ShapeUpTo, 120_000d, 150_000d), (p.Shape, p.YearMin!.Value, p.YearMax!.Value));
    }

    [Fact]
    public void The_stated_pay_is_kept()
    {
        var p = Text(T(55, 65, period: "HOUR"));
        Assert.Equal((55d, 65d, "HOUR"), (p.StatedMin!.Value, p.StatedMax!.Value, p.StatedPeriod));
    }

    // ---------- between sources ----------

    [Fact]
    public void The_board_band_alone_is_the_pay()
    {
        var p = PayResolver.Resolve(Board(120_000, 150_000), null, null, Metro);
        Assert.Equal((PayValues.SourceBoard, PayValues.ChoiceBoard, 120_000d, 150_000d), (p.Source, p.Choice, p.YearMin!.Value, p.YearMax!.Value));
    }

    [Fact]
    public void One_board_figure_is_both_bounds()
    {
        var p = PayResolver.Resolve(Board(135_000, null), null, null, Metro);
        Assert.Equal((PayValues.ShapeSingle, 135_000d, 135_000d), (p.Shape, p.YearMin!.Value, p.YearMax!.Value));
    }

    public static TheoryData<string, IReadOnlyList<PayItem>, PayItem[]?, PayItem[]?, string, double, double> Precedence => new()
    {
        { "board beats one text range", Board(80_000, 95_000), [T(110_000, 130_000)], null, PayValues.SourceBoard, 80_000, 95_000 },
        { "two text ranges beat the board", Board(120_000, 180_000), [T(150_000, 190_000, "San Francisco"), T(80_000, 95_000, catchAll: true, i: 1)], null,
            PayValues.SourceText, 80_000, 95_000 },
        { "a metro text range beats the board", Board(80_000, 95_000), [T(130_000, 165_000, "Minneapolis")], null, PayValues.SourceText, 130_000, 165_000 },
        { "a metro AI range beats the board", Board(80_000, 95_000), null, [A(130_000, 165_000, "Minneapolis")], PayValues.SourceAi, 130_000, 165_000 },
        { "a metro text range beats a metro AI range", [], [T(130_000, 165_000, "Minneapolis")], [A(131_000, 166_000, "Minneapolis")],
            PayValues.SourceText, 130_000, 165_000 },
        { "the board beats an AI only range", Board(80_000, 95_000), null, [A(130_000, 165_000)], PayValues.SourceBoard, 80_000, 95_000 },
        { "text beats AI", [], [T(120_000, 140_000)], [A(120_500, 140_500)], PayValues.SourceText, 120_000, 140_000 },
        { "AI when nothing else", [], null, [A(120_000, 140_000)], PayValues.SourceAi, 120_000, 140_000 },
        { "a text full span takes in the board", Board(80_000, 95_000), [T(150_000, 190_000, "Denver"), T(130_000, 165_000, "Austin", i: 1)], null,
            PayValues.SourceText, 80_000, 190_000 },
        { "an unreadable board leaves the text", Board(5, 9), [T(80_000, 95_000)], null, PayValues.SourceText, 80_000, 95_000 },
        { "a tier-marked board leaves the AI", Board(100_000, 200_000, summary: "Multiple Ranges"), null, [A(120_000, 140_000)], PayValues.SourceAi, 120_000, 140_000 },
        { "a USD text range beats a board in another currency", Board(100_000, 120_000, currency: "CAD"), [T(90_000, 110_000)], null,
            PayValues.SourceText, 90_000, 110_000 },
    };

    [Theory]
    [MemberData(nameof(Precedence))]
    public void Sources_are_chosen_in_order(string name, IReadOnlyList<PayItem> board, PayItem[]? text, PayItem[]? ai, string source, double min, double max)
    {
        var p = PayResolver.Resolve(board, text, ai, Metro);
        Assert.True(p.IsOk, name);
        Assert.Equal((source, min, max), (p.Source, p.YearMin!.Value, p.YearMax!.Value));
    }

    [Fact]
    public void Unreadable_text_tiers_with_no_ai_stay_unreadable_over_a_board_band()
    {
        var p = PayResolver.Resolve(Board(80_000, 95_000), [T(400, 500, "Denver", period: "DAY"), T(80_000, 95_000, "Austin", i: 1)], null, Metro);
        Assert.Equal((PayValues.Unreadable, PayValues.SourceText), (p.Status, p.Source));
    }

    [Fact]
    public void Unreadable_text_gives_way_to_a_readable_ai_reading()
    {
        var p = PayResolver.Resolve([], [T(400, 500, period: "DAY")], [A(120_000, 140_000)], Metro);
        Assert.Equal((PayValues.Ok, PayValues.SourceAi), (p.Status, p.Source));
    }

    [Fact]
    public void Text_and_ai_that_differ_span_both_and_say_so()
    {
        var p = PayResolver.Resolve([], [T(120_000, 140_000)], [A(100_000, 160_000)], Metro);
        Assert.Equal((PayValues.ChoiceFullSpan, true, 100_000d, 160_000d), (p.Choice, p.Conflict, p.YearMin!.Value, p.YearMax!.Value));
        Assert.Equal(PayValues.SourceText, p.Source);
    }

    [Fact]
    public void A_board_in_another_currency_is_shown_when_nothing_else_reads()
    {
        var p = PayResolver.Resolve(Board(110_000, 140_000, currency: "CAD"), null, null, Metro);
        Assert.Equal(("CAD", PayValues.SourceBoard), (p.Currency, p.Source));
    }

    public static TheoryData<string?, string?, string?, string> BoardUnreadable => new()
    {
        { "USD", "DAY", null, PayValues.WhyPeriod },
        { "USD", "YEAR", "Multiple Ranges", PayValues.WhyTierMarker },
        { null, "YEAR", null, PayValues.WhyCurrency },
    };

    [Theory]
    [MemberData(nameof(BoardUnreadable))]
    public void A_board_band_that_cannot_be_read_says_why(string? currency, string? period, string? summary, string why)
    {
        var p = PayResolver.Resolve(Board(100_000, 120_000, currency, period, summary), null, null, Metro);
        Assert.Equal((PayValues.Unreadable, why, PayValues.SourceBoard), (p.Status, p.UnreadableWhy, p.Source));
    }

    [Fact]
    public void A_board_summary_without_figures_cannot_be_read()
    {
        var p = PayResolver.Resolve(Board(null, null, summary: "Competitive"), null, null, Metro);
        Assert.Equal((PayValues.Unreadable, PayValues.WhyNoFigures), (p.Status, p.UnreadableWhy));
    }

    [Fact]
    public void A_board_band_is_implausible_on_its_top()
    {
        Assert.Equal(PayValues.WhyImplausible, PayResolver.Resolve(Board(90, 95), null, null, Metro).UnreadableWhy);
        Assert.True(PayResolver.Resolve(Board(15_000, 60_000), null, null, Metro).IsOk);
    }

    [Fact]
    public void Without_a_metro_the_text_and_ai_are_ignored()
    {
        var p = PayResolver.Resolve([], [T(120_000, 140_000)], [A(120_000, 140_000)], null);
        Assert.Equal(PayValues.None, p.Status);
    }

    [Fact]
    public void Extras_are_carried()
    {
        var p = PayResolver.Resolve([], [T(120_000, 140_000)], null, Metro,
            [new PayExtra(PayExtra.AnnualBonus, 15, null, "text", null), new PayExtra(PayExtra.Equity, null, null, "ai", "RSUs")]);
        Assert.True(p.HasBonus);
        Assert.True(p.HasEquity);
    }

    // ---------- properties ----------

    private static IEnumerable<(double? Lo, double? Hi, string Period, PayBound Bound, string? Place)> Everything()
    {
        double?[] figures = [null, 50, 2_000, 9_000, 85_000, 135_000, 160_000, 3_000_000];
        string[] periods = ["YEAR", "HOUR", "WEEK", "MONTH", "DAY", "UNKNOWN"];
        PayBound[] bounds = [PayBound.Range, PayBound.Exact, PayBound.Minimum, PayBound.Maximum];
        string?[] places = [null, "Minneapolis", "Denver"];
        foreach (var lo in figures)
            foreach (var hi in figures)
                foreach (var period in periods)
                    foreach (var bound in bounds)
                        foreach (var place in places)
                            yield return (lo, hi, period, bound, place);
    }

    [Fact]
    public void Every_ok_reading_has_both_yearly_bounds_in_order()
    {
        foreach (var x in Everything())
        {
            var item = T(x.Lo, x.Hi, x.Place, period: x.Period, bound: x.Bound);
            foreach (var p in new[]
            {
                Text(item), Text(item, T(120_000, 140_000, catchAll: true, i: 1)),
                PayResolver.Resolve(Board(x.Lo, x.Hi, period: x.Period), [item], [item with { Source = PaySource.Ai }], Metro),
            })
            {
                if (p.IsOk)
                {
                    Assert.NotNull(p.YearMin);
                    Assert.NotNull(p.YearMax);
                    Assert.True(p.YearMin <= p.YearMax, x.ToString());
                }
                else
                {
                    Assert.Null(p.YearMin);
                    Assert.Null(p.YearMax);
                }
            }
        }
    }
}
