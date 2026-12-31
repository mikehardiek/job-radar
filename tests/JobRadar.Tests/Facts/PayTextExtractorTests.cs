using System.Text.RegularExpressions;
using JobRadar.Core.Facts;

namespace JobRadar.Tests.Facts;

public class PayTextExtractorTests
{
    [Fact]
    public void Base_salary_per_year()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Base salary: $140,000 - $175,000 per year."));
        Assert.Equal(140000, r.Min);
        Assert.Equal(175000, r.Max);
        Assert.Equal("USD", r.Currency);
        Assert.Equal("YEAR", r.Period);
        Assert.Equal(PayKind.Base, r.Kind);
        Assert.Empty(r.Places);
        Assert.False(r.CatchAll);
        Assert.True(r.Label.Length <= 200);
    }

    [Fact]
    public void Tier_headings_on_their_own_lines()
    {
        var text = "Tier 1 Pay Range (examples: San Francisco, NYC)\n$150,000-$190,000 USD\n"
                 + "Tier 2 Pay Range (examples: Denver, Austin)\n$130,000-$170,000 USD\n"
                 + "Tier 3 Pay Range (all other US locations)\n$120,000-$155,000 USD";
        var r = PayTextExtractor.Extract(text);
        Assert.Equal(3, r.Count);
        Assert.Equal(["San Francisco", "NYC"], r[0].Places);
        Assert.True(r[0].PlacesAreExamples);
        Assert.False(r[0].CatchAll);
        Assert.Equal(["Denver", "Austin"], r[1].Places);
        Assert.True(r[1].PlacesAreExamples);
        Assert.True(r[2].CatchAll);
        Assert.Equal([150000d, 130000d, 120000d], r.Select(x => x.Min));
        Assert.All(r, x => Assert.Equal("USD", x.Currency));
    }

    [Fact]
    public void Zone_definitions_elsewhere_in_the_text()
    {
        var text = "Zone A: $165,000 - $205,000\nZone B: $140,000 - $175,000\n...\n"
                 + "Zone A - New York metro area, Seattle metro area\nZone B - all other cities in the US";
        var r = PayTextExtractor.Extract(text);
        Assert.Equal(2, r.Count);
        Assert.Equal(["New York metro area", "Seattle metro area"], r[0].Places);
        Assert.False(r[0].CatchAll);
        Assert.True(r[1].CatchAll);
    }

    [Fact]
    public void Currencies_per_country()
    {
        var r = PayTextExtractor.Extract("US employees (any location): $150,000-$180,000 USD\nCanadian employees: $140,000-$170,000 CAD");
        Assert.Equal(["USD", "CAD"], r.Select(x => x.Currency));
        Assert.True(r[0].CatchAll);
    }

    [Fact]
    public void Market_anchor_gives_the_place()
    {
        var r = Assert.Single(PayTextExtractor.Extract(
            "Salary Range: $135,000 - $170,000 / year. The range above is based upon the Denver, Colorado labor market."));
        Assert.Equal(["Denver, Colorado"], r.Places);
        Assert.False(r.CatchAll);
    }

    [Fact]
    public void City_and_state_stay_together()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Tier 1 (Rochester, MN; Denver, CO): $150,000 - $180,000"));
        Assert.Equal(["Rochester, MN", "Denver, CO"], r.Places);
    }

    [Fact]
    public void Ote_label()
    {
        var r = Assert.Single(PayTextExtractor.Extract("OTE: $255,000 - $300,000"));
        Assert.Equal(PayKind.Ote, r.Kind);
        Assert.Equal(255000, r.Min);
    }

    [Fact]
    public void Base_and_ote_in_one_line()
    {
        var r = PayTextExtractor.Extract("Base: $150,000 - $180,000. OTE: $220,000 - $260,000.");
        Assert.Equal([PayKind.Base, PayKind.Ote], r.Select(x => x.Kind));
    }

    [Fact]
    public void Level_labels()
    {
        var r = PayTextExtractor.Extract("Senior: $150,000 - $180,000\nStaff: $185,000 - $230,000");
        Assert.Equal([PayKind.Level, PayKind.Level], r.Select(x => x.Kind));
    }

    [Theory]
    [InlineData("Summary pay range: Level 3: $112,200 - $151,800 Level 4: $136,850 - $185,150 The 401(k) helps you save.")]
    [InlineData("Summary Pay Range Associate (Level 2) : $98,600.00 - $133,400.00 Experienced (Level 3) $119,850 - $162,150 "
        + "Lead (Level 4) $146,200 - $197,800 Language Requirements: Not Applicable")]
    public void Level_ranges_running_on_in_one_sentence_are_all_read(string text)
    {
        var r = PayTextExtractor.Extract(text);
        Assert.True(r.Count >= 2);
        Assert.All(r, x => Assert.Equal(PayKind.Level, x.Kind));
    }

    [Fact]
    public void A_range_after_a_pay_range_without_a_level_or_place_label_still_needs_a_pay_word()
        => Assert.Single(PayTextExtractor.Extract("Base pay: $110,000 - $130,000 and projects from $500,000 to $900,000 a year."));

    [Fact]
    public void A_range_after_a_new_sentence_still_needs_a_pay_word()
        => Assert.Single(PayTextExtractor.Extract("Base pay: $110,000 - $130,000. Level 3 teams ship $5 - $9 releases."));

    [Fact]
    public void Hourly_range()
    {
        var r = Assert.Single(PayTextExtractor.Extract("$65 - $85 per hour"));
        Assert.Equal("HOUR", r.Period);
        Assert.Equal(65, r.Min);
        Assert.Equal(85, r.Max);
    }

    [Fact]
    public void Monthly_range_is_a_month()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Salary: $8,500 - $11,000 per month."));
        Assert.Equal("MONTH", r.Period);
    }

    [Theory]
    [InlineData("Salary: $2,000 - $2,500 per week.", "WEEK")]
    [InlineData("Salary: $2,000 - $2,500 weekly.", "WEEK")]
    [InlineData("Pay: $1,000 - $1,200 per day.", "DAY")]
    [InlineData("Salary: $4,000 - $5,000 bi-weekly.", "OTHER")]
    [InlineData("Salary: $120,000 - $150,000, paid monthly.", "OTHER")]
    [InlineData("Salary: $120,000 - $150,000 for a 12-month contract.", "OTHER")]
    [InlineData("Salary: $120,000 - $150,000. Full time, 40 hours per week.", "YEAR")]
    public void Periods_need_an_explicit_rate_and_an_amount_that_fits_it(string text, string period)
        => Assert.Equal(period, Assert.Single(PayTextExtractor.Extract(text)).Period);

    [Theory]
    [InlineData("Pay range: $135K-$165K")]
    [InlineData("Pay range: $135-165K")]
    public void K_suffix(string text)
    {
        var r = Assert.Single(PayTextExtractor.Extract(text));
        Assert.Equal(135000, r.Min);
        Assert.Equal(165000, r.Max);
    }

    [Fact]
    public void Tier_number_is_not_an_amount()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Tier 3 - $95,000 - $130,000 (all other locations)"));
        Assert.Equal(95000, r.Min);
        Assert.Equal(130000, r.Max);
        Assert.True(r.CatchAll);
    }

    [Fact]
    public void Trailing_currency_code_wins()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Pay range: $120,000 - $150,000 AUD"));
        Assert.Equal("AUD", r.Currency);
    }

    [Theory]
    [InlineData("California pay range: $195,000 - $240,000 USD", "California")]
    [InlineData("NYC Pay Range: $195,000 - $240,000", "NYC")]
    [InlineData("SF Bay Area: $195,000 - $240,000", "SF Bay Area")]
    public void Place_in_the_label(string text, string place)
    {
        var r = Assert.Single(PayTextExtractor.Extract(text));
        Assert.Equal([place], r.Places);
        Assert.False(r.CatchAll);
    }

    [Fact]
    public void Label_without_a_place_is_unplaced_not_catch_all()
    {
        var r = Assert.Single(PayTextExtractor.Extract("The base pay range for this role is $140,000 - $175,000."));
        Assert.Empty(r.Places);
        Assert.False(r.CatchAll);
    }

    [Theory]
    [InlineData("Sign-on bonus: $10,000 - $25,000.")]
    [InlineData("Typical deal sizes range from $255,000 to $1,000,000.")]
    [InlineData("Relocation allowance $5,000 - $10,000")]
    [InlineData("We raised $20M - $30M")]
    [InlineData("3-5 years of experience")]
    [InlineData("")]
    [InlineData("Day rate $600 - $800.")]
    [InlineData("$10,000 - $20,000 annual bonus.")]
    [InlineData("Target: $140,000 - $175,000")]
    [InlineData("Expected: $140,000 - $175,000")]
    public void Not_pay(string text)
    {
        Assert.Empty(PayTextExtractor.Extract(text));
    }

    [Fact]
    public void Non_base_word_after_the_range_drops_it()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Salary: $140,000 - $175,000\n$1,000 - $2,000 annual wellness stipend"));
        Assert.Equal(140000, r.Min);
        Assert.Equal(175000, r.Max);
    }

    [Fact]
    public void Non_base_words_after_a_labelled_salary_are_additional_pay()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Base salary: $140,000 - $175,000 plus bonus and equity."));
        Assert.Equal(PayKind.Base, r.Kind);
        Assert.Equal(140000, r.Min);
    }

    [Theory]
    [InlineData("Compensation:\n$10,000 - $20,000 sign-on bonus")]
    [InlineData("Annual: $10,000 - $20,000 bonus")]
    public void Non_base_words_after_a_weak_or_inherited_label_drop_it(string text)
    {
        Assert.Empty(PayTextExtractor.Extract(text));
    }

    [Fact]
    public void Pay_words_after_an_inherited_label_keep_it()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Compensation:\n$140,000 - $175,000 base salary"));
        Assert.Equal(140000, r.Min);
    }

    [Fact]
    public void Empty_tier_definition_keeps_the_tier_name_as_place()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Tier 2: $140,000 - $175,000\nTier 2 -"));
        Assert.Equal(["Tier 2"], r.Places);
        Assert.False(r.CatchAll);
    }

    [Theory]
    [InlineData("Salary: $140,000 - $175,000 per year, paid bi-weekly.")]
    [InlineData("Salary: $140,000 - $175,000 for this exempt, non-hourly position.")]
    public void Year_marker_and_large_amounts_give_year(string text)
    {
        var r = Assert.Single(PayTextExtractor.Extract(text));
        Assert.Equal("YEAR", r.Period);
    }

    [Fact]
    public void Tier_definition_needs_the_exact_name()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Tier 10: $150,000 - $180,000 ... Tier 1 - Boston"));
        Assert.Equal(["Tier 10"], r.Places);
        Assert.False(r.CatchAll);
    }

    [Fact]
    public void Tier_without_a_definition_keeps_the_tier_name_as_place()
    {
        var r = Assert.Single(PayTextExtractor.Extract("The Tier 2 salary range for this role is $140,000 - $175,000."));
        Assert.Equal(["Tier 2"], r.Places);
        Assert.False(r.CatchAll);
    }

    [Fact]
    public void Metro_with_a_place_code_is_a_place()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Metro DC: $180,000 - $220,000"));
        Assert.NotEmpty(r.Places);
    }

    [Theory]
    [InlineData("Washington, D.C. pay range: $180,000 - $220,000")]
    [InlineData("Ft. Lauderdale pay range: $180,000 - $220,000")]
    public void Abbreviation_period_does_not_end_the_label(string text)
    {
        var r = Assert.Single(PayTextExtractor.Extract(text));
        Assert.NotEmpty(r.Places);
    }

    [Fact]
    public void Huge_nested_text_completes()
    {
        var text = string.Concat(Enumerable.Repeat("((12(34)", 25_000));
        Assert.Equal(8 * 25_000, text.Length);
        try
        {
            Assert.Empty(PayTextExtractor.Extract(text));
        }
        catch (RegexMatchTimeoutException)
        {
            // Allowed: the caller catches it.
        }
    }

    [Fact]
    public void Html_is_normalized()
    {
        var r = Assert.Single(PayTextExtractor.Extract("<p>Base salary:</p><p><b>$140,000 &ndash; $175,000</b></p>"));
        Assert.Equal(140000, r.Min);
        Assert.Equal(175000, r.Max);
    }

    [Fact]
    public void Facts_round_trip_through_json()
    {
        var facts = new JobFacts(JobFacts.CurrentVersion, FactsSource.Text,
            [new PayRange(140000, 175000, "USD", "YEAR", ["Denver, CO"], false, true, PayKind.Ote, "Tier 1")],
            new RemoteScope(false, ["CO", "TX"], [], "Remote - CO, TX"));
        var json = facts.ToJson();
        Assert.Contains("\"source\":\"Text\"", json);
        Assert.Contains("\"kind\":\"Ote\"", json);
        Assert.Contains("\"placesAreExamples\":true", json);

        var back = JobFacts.FromJson(json);
        Assert.NotNull(back);
        Assert.Equal(json, back.ToJson());
        Assert.Equal(FactsSource.Text, back.Source);
        var p = Assert.Single(back.Pay);
        Assert.Equal(["Denver, CO"], p.Places);
        Assert.Equal(PayKind.Ote, p.Kind);
        Assert.Equal(["CO", "TX"], back.Remote!.AllowedStates);
    }

    [Fact]
    public void Facts_without_remote_round_trip()
    {
        var facts = new JobFacts(JobFacts.CurrentVersion, FactsSource.Agent, [], null);
        var back = JobFacts.FromJson(facts.ToJson());
        Assert.NotNull(back);
        Assert.Null(back.Remote);
        Assert.Empty(back.Pay);
        Assert.Equal(FactsSource.Agent, back.Source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"version\":1,\"source\":0,\"pay\":[]}")]
    [InlineData("{\"version\":1,\"source\":\"Nope\",\"pay\":[]}")]
    [InlineData("{\"version\":1,\"source\":\"Text\"}")]
    [InlineData("null")]
    public void Malformed_json_is_null(string? json)
    {
        Assert.Null(JobFacts.FromJson(json));
    }
    [Fact]
    public void A_place_parenthetical_after_the_range_places_it()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Salary range: $150,000 - $180,000 (New York City)"));
        Assert.Equal(["New York City"], r.Places);
        Assert.False(r.CatchAll);
        // Weak places; they can select a tier but never unblock a catch-all.
        Assert.True(r.PlacesAreExamples);
    }

    [Fact]
    public void A_parenthetical_after_a_tier_name_adds_to_it()
    {
        var r = Assert.Single(PayTextExtractor.Extract("Tier 1: $130,000 - $155,000 (Austin)"));
        Assert.Equal(["Tier 1", "Austin"], r.Places);
        Assert.True(r.PlacesAreExamples);
        // A lower-case word is not a place: the tier name stands alone.
        Assert.Equal(["Tier 1"], Assert.Single(PayTextExtractor.Extract("Tier 1: $130,000 - $155,000 (total)")).Places);
    }

    [Theory]
    [InlineData("Salary range: $150,000 - $180,000 (per year)")]
    [InlineData("Salary range: $150,000 - $180,000 (USD)")]
    [InlineData("Salary range: $150,000 - $180,000 (depending on experience)")]
    [InlineData("Salary range: $150,000 - $180,000 (DOE)")]
    public void A_non_place_parenthetical_leaves_the_range_unplaced(string text)
        => Assert.Empty(Assert.Single(PayTextExtractor.Extract(text)).Places);

    [Fact]
    public void A_numbered_location_heading_is_a_tier()
    {
        var r = PayTextExtractor.Extract("Location 1: $100,000 - $110,000\nLocation 2: $90,000 - $99,000");
        Assert.Equal(2, r.Count);
        Assert.Equal(["Location 1"], r[0].Places);
        Assert.Equal(["Location 2"], r[1].Places);
    }
}
