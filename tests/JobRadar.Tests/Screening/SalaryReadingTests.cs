using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

/// <summary>The audit's reading of request A's local base range (fixture floor 120000, home metro Minneapolis).</summary>
public sealed class SalaryReadingTests
{
    private static readonly Profile Fixture = TestProfiles.LoadFixture();
    private static readonly SalaryRules WithMaxBottom = Fixture.Salary with { MaxBottomUsd = 280_000 };

    private static SalaryFact Pay(double? min, double? max, string quote, string currency = "USD", string period = "year",
        string kind = "base", params string[] places) => new(min, max, currency, period, kind, places, quote);

    private static ScreenAAnswer WithPay(params SalaryFact[] salary) => FactFixtures.NeutralA() with { Salary = salary };

    private static CheckedFacts Checks(int count, bool ok = true)
    {
        var keys = Enumerable.Range(0, count).Select(i => $"salary[{i}]").ToList();
        return new(FactChecks.Version, keys.ToDictionary(k => k, _ => ok), false)
        {
            Section = keys.ToDictionary(k => k, _ => "required"),
            InDescription = keys.ToDictionary(k => k, _ => true),
            PreferenceNear = keys.ToDictionary(k => k, _ => false),
            Alternatives = keys.ToDictionary(k => k, _ => false),
            SentenceFlags = keys.ToDictionary(k => k, _ => false),
        };
    }

    private static SalaryReading Read(ScreenAAnswer a, CheckedFacts c, SalaryRules? salary = null) =>
        RuleCandidates.ReadSalary(a, c, Fixture.Metro, salary ?? Fixture.Salary);

    private static (double Min, double Max)? Yearly(ScreenAAnswer a, CheckedFacts c) =>
        RuleCandidates.AiReading(a, c, Fixture.Metro) is { IsJudgeable: true, YearMin: { } min, YearMax: { } max } ? (min, max) : null;

    [Fact]
    public void Yearly_pay_annualizes_hours_and_takes_one_figure_as_the_pay()
    {
        Assert.Equal((85_000d, 85_000d), Yearly(WithPay(Pay(85_000, 85_000, "The starting salary is $85,000")), Checks(1)));
        Assert.Equal((62.5 * 2080, 75d * 2080), Yearly(WithPay(Pay(62.5, 75, "$62.50 - $75 an hour", period: "hour")), Checks(1)));
        Assert.Equal((137_000d, 137_000d), Yearly(WithPay(Pay(137_000, null, "from $137,000")), Checks(1)));
    }

    [Fact]
    public void Yearly_pay_picks_the_metro_range_else_spans_all_ranges()
    {
        var tiers = WithPay(Pay(150_000, 190_000, "NY", places: "New York"), Pay(95_000, 115_000, "MSP", places: "Minneapolis"));
        Assert.Equal((95_000d, 115_000d), Yearly(tiers, Checks(2)));
        var unclear = WithPay(Pay(150_000, 190_000, "NY", places: "New York"), Pay(95_000, 115_000, "SF", places: "San Francisco"));
        Assert.Equal((95_000d, 190_000d), Yearly(unclear, Checks(2)));
    }

    [Fact]
    public void Yearly_pay_skips_unverified_ote_and_non_usd_items()
    {
        Assert.Null(Yearly(WithPay(Pay(95_000, 115_000, "q")), Checks(1, ok: false)));
        Assert.Null(Yearly(WithPay(Pay(95_000, 115_000, "q", kind: "ote")), Checks(1)));
        Assert.Null(Yearly(WithPay(Pay(95_000, 115_000, "q", currency: "CAD")), Checks(1)));
    }

    [Fact]
    public void Yearly_pay_reads_a_month_as_twelve()
        => Assert.Equal((108_000d, 132_000d), Yearly(WithPay(Pay(9_000, 11_000, "q", period: "month")), Checks(1)));

    [Fact]
    public void Top_under_floor_is_below() =>
        Assert.Equal(SalaryReading.Below, Read(WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base")), Checks(1)));

    [Fact]
    public void Bottom_at_max_bottom_is_above() =>
        Assert.Equal(SalaryReading.Above, Read(WithPay(Pay(280_000, 320_000, "$280,000 to $320,000 base")), Checks(1), WithMaxBottom));

    [Fact]
    public void Range_inside_is_within()
    {
        Assert.Equal(SalaryReading.Within, Read(WithPay(Pay(130_000, 150_000, "$130,000 to $150,000 base")), Checks(1), WithMaxBottom));
        Assert.Equal(SalaryReading.Within, Read(WithPay(Pay(100_000, 120_000, "$100,000 to $120,000 base")), Checks(1)));
    }

    [Fact]
    public void Hourly_range_is_annualized()
    {
        Assert.Equal(SalaryReading.Below, Read(WithPay(Pay(50, 55, "$50 to $55 per hour", period: "hour")), Checks(1)));
        Assert.Equal(SalaryReading.Within, Read(WithPay(Pay(70, 80, "$70 to $80 per hour", period: "hour")), Checks(1)));
    }

    [Fact]
    public void Place_chosen_range_is_read_without_a_pay_basis()
    {
        var a = WithPay(Pay(150_000, 190_000, "New York: $150,000 to $190,000", places: "New York"),
            Pay(95_000, 115_000, "Minneapolis: $95,000 to $115,000", places: "Minneapolis, MN"));
        Assert.Equal(SalaryReading.Below, Read(a, Checks(2)));
    }

    [Fact]
    public void A_single_figure_and_an_open_end_are_read_as_that_figure()
    {
        Assert.Equal(SalaryReading.Below, Read(WithPay(Pay(115_000, 115_000, "The starting salary is $115,000")), Checks(1)));
        Assert.Equal(SalaryReading.Below, Read(WithPay(Pay(115_000, null, "from $115,000")), Checks(1)));
        Assert.Equal(SalaryReading.Below, Read(WithPay(Pay(null, 115_000, "up to $115,000")), Checks(1)));
        Assert.Equal(SalaryReading.Above, Read(WithPay(Pay(285_000, null, "starting at $285,000")), Checks(1), WithMaxBottom));
        Assert.Equal(SalaryReading.Within, Read(WithPay(Pay(null, 285_000, "up to $285,000")), Checks(1), WithMaxBottom));
    }

    [Fact]
    public void Ote_is_none()
    {
        Assert.Equal(SalaryReading.None, Read(WithPay(Pay(95_000, 115_000, "OTE $95,000 to $115,000", kind: "ote")), Checks(1)));
        var a = WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base")) with
        {
            OteNotBase = new Fact("yes", "on-target earnings", "required", "high"),
        };
        Assert.Equal(SalaryReading.None, Read(a, Checks(1)));
    }

    [Fact]
    public void Non_usd_only_is_none() =>
        Assert.Equal(SalaryReading.None, Read(WithPay(Pay(95_000, 115_000, "CA$95,000 to CA$115,000", currency: "CAD")), Checks(1)));

    [Fact]
    public void Unverified_quote_is_none() =>
        Assert.Equal(SalaryReading.None, Read(WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base")), Checks(1, ok: false)));

    [Fact]
    public void Unclear_local_reading_is_none()
    {
        var levels = WithPay(Pay(95_000, 115_000, "Level 2: $95,000 to $115,000", kind: "level"),
            Pay(120_000, 140_000, "Level 3: $120,000 to $140,000", kind: "level"));
        Assert.Equal(SalaryReading.Within, Read(levels, Checks(2)));   // the full span, 95k to 140k
        Assert.Equal(SalaryReading.None, Read(WithPay(Pay(8_000, 9_000, "$8,000 to $9,000", period: "unknown")), Checks(1)));
    }

    [Fact]
    public void No_salary_is_none() => Assert.Equal(SalaryReading.None, Read(WithPay(), Checks(0)));
}
