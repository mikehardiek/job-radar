using JobRadar.Core.Pay;
using JobRadar.Core.Salary;

namespace JobRadar.Tests.Pay;

/// <summary>The one floor / max bottom / ceiling comparison. Invented limits: floor 100k, max bottom 190k, ceiling 300k.</summary>
public sealed class PayJudgeTests
{
    private static readonly SalaryRules Rules = new(100_000, 300_000) { MaxBottomUsd = 190_000 };

    private static ResolvedPay Pay(double min, double max, string shape = PayValues.ShapeRange, string currency = "USD",
        string kind = PayValues.KindBase, string status = PayValues.Ok)
        => new() { Status = status, YearMin = min, YearMax = max, Shape = shape, Currency = currency, Kind = kind };

    public static TheoryData<double, double, string, PayJudgment> Cases => new()
    {
        { 80_000, 95_000, PayValues.ShapeRange, PayJudgment.Below },
        { 80_000, 100_000, PayValues.ShapeRange, PayJudgment.Within },
        { 95_000, 95_000, PayValues.ShapeSingle, PayJudgment.Below },
        { 120_000, 150_000, PayValues.ShapeRange, PayJudgment.Within },
        { 189_999, 400_000, PayValues.ShapeRange, PayJudgment.Within },
        { 190_000, 240_000, PayValues.ShapeRange, PayJudgment.Above },
        { 200_000, 200_000, PayValues.ShapeSingle, PayJudgment.Above },
        // "Starting at X" is X–X on both checks.
        { 95_000, 95_000, PayValues.ShapeFrom, PayJudgment.Below },
        { 195_000, 195_000, PayValues.ShapeFrom, PayJudgment.Above },
        { 135_000, 135_000, PayValues.ShapeFrom, PayJudgment.Within },
        // "Up to X" is judged on the floor only.
        { 95_000, 95_000, PayValues.ShapeUpTo, PayJudgment.Below },
        { 195_000, 195_000, PayValues.ShapeUpTo, PayJudgment.Within },
        { 320_000, 320_000, PayValues.ShapeUpTo, PayJudgment.NotJudged },
        // At or above the ceiling: above when the max bottom catches it first.
        { 320_000, 400_000, PayValues.ShapeRange, PayJudgment.Above },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Judges_usd_base_pay(double min, double max, string shape, PayJudgment expected)
        => Assert.Equal(expected, PayJudge.Judge(Pay(min, max, shape), Rules));

    [Fact]
    public void Without_a_max_bottom_high_pay_is_within_until_the_ceiling()
    {
        var rules = Rules with { MaxBottomUsd = null };
        Assert.Equal(PayJudgment.Within, PayJudge.Judge(Pay(220_000, 260_000), rules));
        Assert.Equal(PayJudgment.NotJudged, PayJudge.Judge(Pay(300_000, 400_000), rules));
    }

    [Fact]
    public void Other_currencies_ote_and_unread_pay_are_never_judged()
    {
        Assert.Equal(PayJudgment.NotJudged, PayJudge.Judge(Pay(50_000, 60_000, currency: "CAD"), Rules));
        Assert.Equal(PayJudgment.NotJudged, PayJudge.Judge(Pay(50_000, 60_000, kind: PayValues.KindOte), Rules));
        Assert.Equal(PayJudgment.NotJudged, PayJudge.Judge(ResolvedPay.Unreadable(PayValues.WhyPeriod, PaySource.Text), Rules));
        Assert.Equal(PayJudgment.NotJudged, PayJudge.Judge(ResolvedPay.NoPay, Rules));
    }

    [Fact]
    public void Pay_in_another_known_currency_is_not_usd_only_when_the_profile_asks()
    {
        var withFlag = Rules with { RemoveNonUsd = true };
        Assert.Equal(PayJudgment.NotUsd, PayJudge.Judge(Pay(60_000, 70_000, currency: "EUR"), withFlag));
        Assert.Equal(PayJudgment.NotJudged, PayJudge.Judge(Pay(60_000, 70_000, currency: "EUR"), Rules));
        Assert.Equal(PayJudgment.NotJudged, PayJudge.Judge(Pay(60_000, 70_000, currency: PayText.UnknownCurrency), withFlag));
        Assert.Equal(PayJudgment.Within, PayJudge.Judge(Pay(120_000, 150_000), withFlag));
    }
}
