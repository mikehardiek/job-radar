using JobRadar.Core.Facts;
using JobRadar.Core.Pay;
using JobRadar.Core.Prefilter;

namespace JobRadar.Tests.Facts;

/// <summary>Extractor version 3: single figures, pay extras, place hygiene and the board summary. Invented amounts only.</summary>
public sealed class PayTextExtractorV3Tests
{
    [Theory]
    [InlineData("The likely salary range for this position is $134,382 - $132,150. This is not a guarantee.")]
    [InlineData("Salary: $134,382 - $132,150 per year.")]
    [InlineData("Intro text on the same line. Salary: $132,150 - $134,382 per year.")]
    public void A_range_written_high_to_low_reads_whole_never_from_inside_a_figure(string text)
    {
        var r = Assert.Single(PayTextExtractor.Extract(text));
        Assert.Equal((132_150d, 134_382d), (r.Min, r.Max));
        Assert.DoesNotMatch(@"\$\d$", r.Label);
    }

    [Fact]
    public void A_range_on_a_later_line_keeps_its_position_in_the_text()
    {
        var r = Assert.Single(PayTextExtractor.Extract("About the team.\nPay range: $120,000 - $140,000 per year."));
        Assert.Equal((120_000d, 140_000d), (r.Min, r.Max));
        Assert.Equal("Pay range:", r.Label.Trim());
    }

    public static TheoryData<string, double, PayBound, string> SingleFigures => new()
    {
        { "Salary: $135,000 per year.", 135_000, PayBound.Exact, "YEAR" },
        { "The starting salary is $85,000.", 85_000, PayBound.Minimum, "YEAR" },
        { "Base pay up to $150K.", 150_000, PayBound.Maximum, "YEAR" },
        { "Compensation: $120,000+ depending on experience.", 120_000, PayBound.Minimum, "YEAR" },
        { "Salary: $9,000 per month.", 9_000, PayBound.Exact, "MONTH" },
        { "Base pay starts at $2,400 per week.", 2_400, PayBound.Minimum, "WEEK" },
    };

    [Theory]
    [MemberData(nameof(SingleFigures))]
    public void A_single_figure_with_a_pay_phrase_is_read(string text, double amount, PayBound bound, string period)
    {
        var r = Assert.Single(PayTextExtractor.Extract(text));
        Assert.Equal((amount, amount, bound, period, "USD"), (r.Min, r.Max, r.Bound, r.Period, r.Currency));
        Assert.Empty(r.Places);
        Assert.Equal(PayKind.Base, r.Kind);
    }

    [Theory]
    [InlineData("We offer a $5,000 learning budget and a competitive salary.")]
    [InlineData("A sign-on bonus of $10,000 comes on top of the salary.")]
    [InlineData("The company raised $50M last year.")]
    [InlineData("You will manage $275,500 of cloud spend.")]
    [InlineData("Salary: $1,500.")]
    [InlineData("Salary of $120,000 or $130,000 depending on level.")]
    [InlineData("Salary: $900 per year.")]
    [InlineData("Founded in 2015, we pay well.")]
    public void A_figure_that_is_not_plainly_the_pay_is_skipped(string text) => Assert.Empty(PayTextExtractor.Extract(text));

    [Fact]
    public void A_figure_on_a_line_with_a_range_is_left_to_the_range()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Salary range: $120,000 - $150,000; minimum $120,000."));
        Assert.Equal((120_000d, 150_000d, PayBound.Range), (r.Min, r.Max, r.Bound));
    }

    [Fact]
    public void Ranges_come_before_single_figures()
    {
        var r = PayTextExtractor.Extract("Denver salary range: $120,000 - $150,000\nMinneapolis salary: $140,000 per year.");
        Assert.Equal(2, r.Count);
        Assert.Equal(PayBound.Range, r[0].Bound);
        Assert.Equal((140_000d, PayBound.Exact), (r[1].Min, r[1].Bound));
    }

    public static TheoryData<string, string[]> ExtrasCases => new()
    {
        { "Base salary: $120,000 - $150,000 plus a 15% annual bonus and RSUs.", ["annual_bonus:15", "equity:"] },
        { "Salary range: $120,000 - $150,000.\nThis role is eligible for a sign-on bonus and stock options.", ["signing_bonus:", "equity:"] },
        { "Salary range: $120,000 - $150,000, plus commission.", ["commission:"] },
        { "Salary range: $120,000 - $150,000.\n\nAbout us\nWe offer equity and an annual bonus.", [] },
        { "Salary range: $120,000 - $150,000.\nBonus points for Go experience.", [] },
        { "We offer equity and an annual bonus.", [] },
        { "Salary: $135,000 per year.\nThis role is bonus eligible.", ["annual_bonus:"] },
    };

    [Theory]
    [MemberData(nameof(ExtrasCases))]
    public void Extras_are_read_only_beside_the_pay(string text, string[] expected)
    {
        var (_, extras) = PayTextExtractor.Read(text);
        Assert.Equal(expected, extras.Select(e => $"{e.Type}:{e.Percent}"));
    }

    [Theory]
    [InlineData("remote", 0)]
    [InlineData("for new hires", 0)]
    [InlineData("Austin", 1)]
    [InlineData("Minnesota", 1)]
    [InlineData("MN", 1)]
    public void A_place_needs_a_capital_a_state_or_a_tier_name(string label, int count)
        => Assert.Equal(count, PayTextExtractor.ReducePlaces(label).Places.Count);

    [Fact]
    public void Text_facts_carry_the_extras_and_bounds_through_json()
    {
        var facts = TextFacts.From("Base pay starting at $135,000 per year. Eligible for an annual bonus.");
        Assert.Equal(JobFacts.CurrentVersion, facts.Version);
        Assert.Equal(3, JobFacts.CurrentVersion);
        var back = JobFacts.FromJson(facts.ToJson());
        Assert.NotNull(back);
        Assert.Equal(PayBound.Minimum, Assert.Single(back.Pay).Bound);
        Assert.Equal(PayExtra.AnnualBonus, Assert.Single(back.Extras).Type);
    }

    [Fact]
    public void Version_2_json_reads_with_no_extras_and_ranges()
    {
        var old = """{"version":2,"source":"Text","pay":[{"min":1,"max":2,"currency":"USD","period":"YEAR","places":[],"catchAll":false,"placesAreExamples":false,"kind":"Base","label":""}],"remote":null}""";
        var f = JobFacts.FromJson(old);
        Assert.NotNull(f);
        Assert.Empty(f.Extras);
        Assert.Equal(PayBound.Range, Assert.Single(f.Pay).Bound);
    }

    // ---------- the board summary ----------

    private static PayItem Summary(string summary) => Assert.Single(BoardPay.Items(new SalaryFields(null, null, null, null, summary)));

    [Fact]
    public void A_board_summary_with_no_figures_is_read_as_a_salary_line()
    {
        var range = Summary("$120K - $150K");
        Assert.Equal((120_000d, 150_000d, "USD", "YEAR"), (range.Min!.Value, range.Max!.Value, range.Currency, range.Period));
        Assert.Null(range.Unreadable);
        var hourly = Summary("$55 - $65 per hour");
        Assert.Equal(("HOUR", 55d), (hourly.Period, hourly.Min!.Value));
        var from = Summary("Starting at $135,000 per year");
        Assert.Equal((PayBound.Minimum, 135_000d), (from.Bound, from.Min!.Value));
        Assert.Null(from.Max);
    }

    [Fact]
    public void A_board_summary_that_does_not_read_stays_unreadable()
    {
        Assert.Equal(PayValues.WhyNoFigures, Summary("Competitive").Unreadable);
        Assert.Equal(PayValues.WhyTierMarker, Summary("Multiple Ranges").Unreadable);
    }

    [Fact]
    public void A_read_summary_is_judged_by_the_salary_step()
    {
        var rules = new JobRadar.Core.Salary.SalaryRules(100_000, 300_000);
        var j = new PrefilterJob(1, "greenhouse", "Example Co", "example", "Software Engineer", "software engineer", "Remote - US", "US",
            ["US"], [], JobRadar.Core.Ingest.Workplace.Remote, false, null, "example|t|1", 100, false, 5000, false, "ok",
            null, null, null, null, "$80K - $95K");
        var r = SalaryStep.EvaluateGroup([j], rules)[1];
        Assert.True(r.Removed);
    }

    [Fact]
    public void The_text_extras_show_whichever_source_gives_the_pay()
    {
        var facts = TextFacts.From("Salary range: $120,000 - $150,000 plus a 10% annual bonus.");
        var pay = JobRadar.Ingest.PayStep.Resolve(new SalaryFields(133_000, 161_000, "USD", "YEAR", null), facts, null, TestProfiles.LoadFixture().Metro);
        Assert.Equal(("board", true), (pay.Source, pay.HasBonus));
        Assert.Equal("$133k–$161k + bonus 10%", PayText.Format(pay));
    }
}
