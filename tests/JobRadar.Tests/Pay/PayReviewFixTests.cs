using System.Diagnostics;
using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Pay;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;
using JobRadar.Core.Screening;
using JobRadar.Tests.Screening;

namespace JobRadar.Tests.Pay;

/// <summary>Regression tests for reading and choosing pay. Invented amounts only.</summary>
public sealed class PayReviewFixTests
{
    private static readonly MetroSettings Metro = TestProfiles.LoadFixture().Metro;
    private static readonly SalaryRules Rules = new(100_000, 300_000) { MaxBottomUsd = 190_000 };

    // ---------- B1 (a): a pay noun bound to the figure ----------

    [Theory]
    [InlineData("Our enterprise customers pay $50,000 per year for the platform.")]
    [InlineData("We help families pay off $30,000 in debt.")]
    [InlineData("Our customer base spends $75,000 a year with us.")]
    [InlineData("Workers' compensation claims above $40,000 go to legal.")]
    [InlineData("Compensation: every employee receives a $25,000 education benefit.")]
    [InlineData("Total compensation package valued at $95,000.")]
    [InlineData("You will carry a quota of $800,000 with competitive base pay.")]
    [InlineData("Base: $90,000 of revenue per seat.")]
    [InlineData("Referral salary bonus: $5,000 for every hire.")]
    public void Money_that_is_not_the_salary_is_never_a_single_figure(string text) => Assert.Empty(PayTextExtractor.Extract(text));

    [Theory]
    [InlineData("The salary is $135,000 per year.", PayBound.Exact)]
    [InlineData("Base salary: $135,000.", PayBound.Exact)]
    [InlineData("Compensation will be $135,000.", PayBound.Exact)]
    [InlineData("This role offers $135,000 base salary.", PayBound.Exact)]
    [InlineData("Base pay ranges from $135,000 depending on level.", PayBound.Minimum)]
    public void A_pay_noun_bound_to_the_figure_reads(string text, PayBound bound)
    {
        var r = Assert.Single(PayTextExtractor.Extract(text));
        Assert.Equal((135_000d, bound), (r.Min, r.Bound));
    }

    // ---------- a starting figure in its posting's context ----------

    [Theory]
    [InlineData("This is a full-time salaried role with a compensation starting at $135,000.")]
    // A period run straight into the next sentence, whose words must not count against the figure.
    [InlineData("This is a full-time salaried role with a compensation starting at $135,000.Benefits include health cover and a 401(k).")]
    // A range elsewhere on the same line (a one-paragraph posting) no longer hides the figure's own sentence.
    [InlineData("We offer a $1,000 - $2,000 learning stipend. This is a full-time salaried role with a compensation starting at $135,000. We offer great benefits.")]
    public void A_compensation_starting_at_reads_as_a_minimum_in_its_context(string text)
    {
        var r = Assert.Single(PayTextExtractor.Extract(text));
        Assert.Equal((135_000d, PayBound.Minimum, "YEAR"), (r.Min, r.Bound, r.Period));
    }

    [Fact]
    public void A_monthly_rate_with_a_tilde_reads_as_a_monthly_maximum()
    {
        var r = Assert.Single(PayTextExtractor.Extract("We anticipate a maximum monthly rate of ~$12,250/month."));
        Assert.Equal((12_250d, PayBound.Maximum, "MONTH"), (r.Min, r.Bound, r.Period));
    }

    [Theory]
    [InlineData("The interest rate of $5,000 applies to the loan.")]
    [InlineData("Our rate of $12,000 per month covers the platform.")]
    [InlineData("A range of $1,000 - $2,000 applies. Salary: $135,000 or $140,000 by level.")]
    public void A_bare_rate_or_two_figures_never_read(string text) => Assert.DoesNotContain(PayTextExtractor.Extract(text), r => r.Bound != PayBound.Range);

    // ---------- B2: minimum and maximum words anywhere before the figure ----------

    [Theory]
    [InlineData("The maximum salary is $150,000.", PayBound.Maximum)]
    [InlineData("Maximum base salary for this role is $150,000.", PayBound.Maximum)]
    [InlineData("The minimum salary is $150,000.", PayBound.Minimum)]
    [InlineData("Starting base salary for this role is $150,000.", PayBound.Minimum)]
    public void A_minimum_or_maximum_word_before_the_figure_sets_its_bound(string text, PayBound bound)
        => Assert.Equal(bound, Assert.Single(PayTextExtractor.Extract(text)).Bound);

    // ---------- B1 (b): a text single figure alone never decides in the prefilter ----------

    private static PrefilterJob Job(long id, double? min = null, double? max = null, string? summary = null)
        => new(id, "greenhouse", "Example Co", "example", "Software Engineer", "software engineer", "Remote - US", "US",
            ["US"], [], Workplace.Remote, false, null, $"example|t|{id}", 100, false, 5000, false, "ok",
            min, max, min is null && max is null ? null : "USD", min is null && max is null ? null : "YEAR", summary);

    private static JobFacts Facts(string text) => TextFacts.From(text);

    [Fact]
    public void A_text_single_figure_below_the_floor_is_shown_but_not_removed_and_leaves_the_pay_basis_open()
    {
        var j = Job(1) with { Facts = Facts("The salary is $85,000 per year.") };
        var pay = SalaryStep.Pay(j, Metro);
        Assert.Equal((PayValues.Ok, PayValues.SourceText, true), (pay.Status, pay.Source, pay.SingleFigure));
        var r = SalaryStep.EvaluateGroup([j], Rules, Metro)[1];
        Assert.False(r.Removed);
        Assert.Empty(r.Flags);
        Assert.Equal(PayBases.Open, SalaryStep.GroupPayBasis([j], Rules, Metro));
        // It neither keeps nor blocks: a member with a board band below the floor still removes the group.
        var res = SalaryStep.EvaluateGroup([j, Job(2, 80_000, 95_000)], Rules, Metro);
        Assert.All(res.Values, v => Assert.True(v.Removed));
    }

    [Fact]
    public void A_text_range_still_decides()
    {
        var j = Job(1) with { Facts = Facts("The salary range is $80,000 - $95,000.") };
        Assert.True(SalaryStep.EvaluateGroup([j], Rules, Metro)[1].Removed);
        Assert.Equal(PayBases.Decided, SalaryStep.GroupPayBasis([j], Rules, Metro));
    }

    // ---------- board tier markers ----------

    [Fact]
    public void A_board_ote_band_is_shown_as_ote_and_keeps_its_group()
    {
        var ote = Job(1, 180_000, 220_000, "$180K - $220K OTE");
        var pay = SalaryStep.Pay(ote, Metro);
        Assert.Equal("OTE $180k–$220k", PayText.Format(pay));
        var res = SalaryStep.EvaluateGroup([ote, Job(2, 80_000, 95_000)], Rules, Metro);
        Assert.All(res.Values, v => Assert.False(v.Removed));
    }

    [Fact]
    public void A_board_band_with_a_bonus_percent_is_base_pay_and_judged()
    {
        var j = Job(1, 80_000, 95_000, "$80K - $95K + 10% bonus");
        Assert.True(SalaryStep.EvaluateGroup([j], Rules, Metro)[1].Removed);
        var pay = JobRadar.Ingest.PayStep.Resolve(new SalaryFields(80_000, 95_000, "USD", "YEAR", "$80K - $95K + 10% bonus"), null, null, Metro);
        Assert.Equal("$80k–$95k + bonus 10%", PayText.Format(pay));
    }

    // ---------- a place-chosen range is never widened by a conflict ----------

    [Fact]
    public void A_metro_range_stands_when_the_ai_differs_and_the_conflict_is_flagged()
    {
        var text = new PayItem(130_000, 165_000, "USD", "YEAR", PayKind.Base, PayBound.Range, ["Minneapolis"], false, false, PaySource.Text, "pay[0]", "Minneapolis");
        var ai = new PayItem(100_000, 190_000, "USD", "YEAR", PayKind.Base, PayBound.Range, [], false, false, PaySource.Ai, "salary[0]", "");
        var p = PayResolver.Resolve(null, [text], [ai], Metro);
        Assert.Equal((PayValues.ChoiceMetro, true, 130_000d, 165_000d), (p.Choice, p.Conflict, p.YearMin!.Value, p.YearMax!.Value));
    }

    // ---------- a decided group with the AI's pay shown ----------

    [Fact]
    public void The_salary_rule_raises_a_candidate_when_the_full_pay_comes_from_the_ai()
    {
        var a = FactFixtures.NeutralA() with
        {
            Salary = [new SalaryFact(80_000, 95_000, "USD", "year", "base", ["Minneapolis"], "Minneapolis: $80,000 to $95,000")],
        };
        var checks = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool> { ["salary[0]"] = true }, false);
        var board = BoardPay.Items(new SalaryFields(120_000, 150_000, "USD", "YEAR", null));
        var ctx = new RuleContext(Metro, Rules, null, PayBases.Decided) { BoardPay = board, TextPay = [] };
        var prune = new PruneSettings([PruneRules.Salary], LanguageLists.Empty, [], []);
        var c = Assert.Single(RuleCandidates.From(a, checks, null, null, new StackSettings([]), prune, ctx));
        Assert.Equal(("pay below floor", "salary[0]"), (c.Reason, c.CandidateKey));
        // Without the board and text given, a decided group gives no salary candidate, as before.
        Assert.Empty(RuleCandidates.From(a, checks, null, null, new StackSettings([]), prune, ctx with { BoardPay = null, TextPay = null }));
        // The board wins over an AI range not chosen by a place: no candidate.
        var unplaced = a with { Salary = [a.Salary[0] with { Places = [] }] };
        Assert.Empty(RuleCandidates.From(unplaced, checks, null, null, new StackSettings([]), prune, ctx));
    }

    // ---------- the board summary ----------

    [Theory]
    [InlineData("$120K - $150K plus equity")]
    [InlineData("$120K - $150K and a $5K stipend")]
    [InlineData("$120K - $150K, total compensation")]
    public void A_board_summary_with_other_money_does_not_read(string summary)
        => Assert.Equal(PayValues.WhyNoFigures, Assert.Single(BoardPay.Items(new SalaryFields(null, null, "USD", null, summary))).Unreadable);

    [Fact]
    public void A_board_currency_field_wins_over_the_summary_guess()
    {
        var item = Assert.Single(BoardPay.Items(new SalaryFields(null, null, "CAD", null, "$120K - $150K")));
        Assert.Equal(("CAD", 120_000d), (item.Currency, item.Min!.Value));
        Assert.Null(item.Unreadable);
    }

    [Fact]
    public void A_bare_summary_reads_without_a_pay_word()
    {
        var item = Assert.Single(BoardPay.Items(new SalaryFields(null, null, null, null, "$120K - $150K")));
        Assert.Equal(("USD", 150_000d), (item.Currency, item.Max!.Value));
    }

    // ---------- long lines ----------

    [Theory]
    [InlineData("$1 ")]
    [InlineData("$1 - $2 ")]
    public void A_long_line_of_figures_reads_in_under_a_second(string unit)
    {
        var text = string.Concat(Enumerable.Repeat(unit, 200 * 1024 / unit.Length));
        var clock = Stopwatch.StartNew();
        PayTextExtractor.Read(text);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), clock.Elapsed.ToString());
    }

    // ---------- minor ----------

    [Fact]
    public void Another_currency_has_no_usd_plausibility_window()
    {
        var p = PayResolver.Resolve(BoardPay.Items(new SalaryFields(8_000_000, 12_000_000, "JPY", "YEAR", null)), null, null, Metro);
        Assert.Equal((PayValues.Ok, "JPY"), (p.Status, p.Currency));
        Assert.Equal("JPY 8000k–12000k", PayText.Format(p));
        var text = new PayItem(500_000, 700_000, "INR", "MONTH", PayKind.Base, PayBound.Range, [], false, false, PaySource.Text, "pay[0]", "");
        Assert.True(PayResolver.Resolve(null, [text], null, Metro).IsOk);
    }

    [Fact]
    public void A_span_widened_by_the_board_is_a_range_not_up_to()
    {
        PayItem UpTo(double max, string place, int i) =>
            new(null, max, "USD", "YEAR", PayKind.Base, PayBound.Maximum, [place], false, false, PaySource.Text, $"pay[{i}]", place);
        var p = PayResolver.Resolve(BoardPay.Items(new SalaryFields(90_000, 110_000, "USD", "YEAR", null)),
            [UpTo(150_000, "Denver", 0), UpTo(120_000, "Austin", 1)], null, Metro);
        Assert.Equal((PayValues.ShapeRange, 90_000d, 150_000d), (p.Shape, p.YearMin!.Value, p.YearMax!.Value));
    }

    [Fact]
    public void A_board_minimum_of_zero_shows_as_up_to()
    {
        var p = PayResolver.Resolve(BoardPay.Items(new SalaryFields(0, 150_000, "USD", "YEAR", null)), null, null, Metro);
        Assert.Equal("up to $150k", PayText.Format(p));
        Assert.Equal(PayJudgment.Within, PayJudge.Judge(p, Rules with { MaxBottomUsd = 140_000 }));
    }

    [Fact]
    public void A_blank_currency_shows_as_unknown()
    {
        var ai = new PayItem(110_000, 140_000, "", "YEAR", PayKind.Base, PayBound.Range, [], false, false, PaySource.Ai, "salary[0]", "");
        var p = PayResolver.Resolve(null, null, [ai], Metro);
        Assert.Equal("110k–140k (currency unknown)", PayText.Format(p));
        Assert.Equal("110k–140k (currency unknown)", PayText.Format(p with { Currency = PayText.UnknownCurrency }));
        Assert.DoesNotContain("XXX", PayText.Format(p with { Currency = PayText.UnknownCurrency })!);
    }
}
