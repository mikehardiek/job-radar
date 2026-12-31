using JobRadar.Core.Pay;

namespace JobRadar.Tests.Pay;

/// <summary>The one pay display line, and the yearly conversion. Invented amounts only.</summary>
public sealed class PayFormatTests
{
    private static ResolvedPay Pay(double min, double max, string shape = PayValues.ShapeRange, string currency = "USD",
        string kind = PayValues.KindBase, string choice = PayValues.ChoiceOnly, params PayExtra[] extras)
        => new()
        {
            Status = PayValues.Ok, YearMin = min, YearMax = max, Shape = shape, Currency = currency, Kind = kind, Choice = choice,
            Extras = extras,
        };

    private static readonly PayExtra Bonus15 = new(PayExtra.AnnualBonus, 15, null, "text", null);
    private static readonly PayExtra Bonus = new(PayExtra.SigningBonus, null, null, "ai", null);
    private static readonly PayExtra Equity = new(PayExtra.Equity, null, null, "ai", null);

    public static TheoryData<ResolvedPay, string> Lines => new()
    {
        { Pay(120_000, 150_000, extras: [Bonus15, Equity]), "$120k–$150k + bonus 15%, equity" },
        { Pay(135_000, 135_000, PayValues.ShapeSingle), "$135k" },
        { Pay(135_000, 135_000, PayValues.ShapeFrom, extras: [Bonus]), "from $135k + bonus" },
        { Pay(150_000, 150_000, PayValues.ShapeUpTo), "up to $150k" },
        { Pay(103_000, 171_000, choice: PayValues.ChoiceFullSpan), "$103k–$171k (all locations)" },
        { Pay(180_000, 220_000, kind: PayValues.KindOte), "OTE $180k–$220k" },
        { Pay(110_000, 140_000, currency: "CAD"), "CAD 110k–140k" },
        { Pay(127_500, 150_000), "$127.5k–$150k" },
        { Pay(114_400, 135_200), "$114.4k–$135.2k" },
    };

    [Theory]
    [MemberData(nameof(Lines))]
    public void Formats_a_resolved_pay(ResolvedPay pay, string expected) => Assert.Equal(expected, PayText.Format(pay));

    [Fact]
    public void No_pay_or_unreadable_pay_shows_nothing()
    {
        Assert.Null(PayText.Format(ResolvedPay.NoPay));
        Assert.Null(PayText.Format(ResolvedPay.Unreadable(PayValues.WhyPeriod, PaySource.Text)));
        Assert.Null(PayText.Format(null));
    }

    [Theory]
    [InlineData(55d, 65d, "HOUR", 114_400d, 135_200d)]
    [InlineData(2_000d, 2_500d, "WEEK", 104_000d, 130_000d)]
    [InlineData(9_000d, 11_000d, " month ", 108_000d, 132_000d)]
    [InlineData(120_000d, null, "YEAR", 120_000d, 120_000d)]
    [InlineData(null, 150_000d, "year", 150_000d, 150_000d)]
    public void Converts_to_a_year(double? min, double? max, string period, double lo, double hi)
        => Assert.Equal((lo, hi), PayYear.Of(min, max, period));

    [Theory]
    [InlineData("DAY")]
    [InlineData("OTHER")]
    [InlineData("")]
    public void A_day_or_unknown_period_is_not_converted(string period) => Assert.Null(PayYear.Of(100, 200, period));
}
