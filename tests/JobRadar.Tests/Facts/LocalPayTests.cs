using System.Text.RegularExpressions;
using JobRadar.Core.Facts;
using JobRadar.Core.Profiles;

namespace JobRadar.Tests.Facts;

public class LocalPayTests
{
    private static readonly MetroSettings Metro = TestProfiles.LoadFixture().Metro;

    private static PayRange R(double min, double max, string[]? places = null, bool catchAll = false,
        bool examples = false, PayKind kind = PayKind.Base, string period = "YEAR", string currency = "USD")
        => new(min, max, currency, period, places ?? [], catchAll, examples, kind, "label");

    private static LocalPayResult Resolve(params PayRange[] ranges) => LocalPay.Resolve(ranges, Metro);

    [Fact]
    public void Fixture_is_minneapolis_in_mn() => Assert.Equal("MN", Metro.HomeState);

    [Fact]
    public void Non_usd_ote_and_not_base_are_none()
    {
        Assert.Equal(LocalPayStatus.None, Resolve(R(120_000, 150_000, currency: "CAD")).Status);
        Assert.Equal(LocalPayStatus.None, Resolve(R(120_000, 150_000, kind: PayKind.Ote)).Status);
        Assert.Equal(LocalPayStatus.None, Resolve(R(120_000, 150_000, kind: PayKind.NotBase)).Status);
        Assert.Equal(LocalPayStatus.None, Resolve().Status);
    }

    [Fact]
    public void Level_ranges_are_unclear()
    {
        var r = Resolve(R(120_000, 150_000, kind: PayKind.Level), R(140_000, 170_000, kind: PayKind.Level));
        Assert.Equal(LocalPayStatus.Unclear, r.Status);
        Assert.Equal(2, r.Candidates);
    }

    [Fact]
    public void Period_other_is_unclear()
        => Assert.Equal(LocalPayStatus.Unclear, Resolve(R(120_000, 150_000, period: "OTHER")).Status);

    [Theory]
    [InlineData(30_000, 40_000, "HOUR")]
    [InlineData(8_000, 9_000, "YEAR")]
    public void Implausible_range_is_unclear(double min, double max, string period)
        => Assert.Equal(LocalPayStatus.Unclear, Resolve(R(min, max, period: period)).Status);

    [Fact]
    public void Hourly_range_inside_the_window_is_local()
        => Assert.Equal(LocalPayStatus.Local, Resolve(R(60, 75, period: "HOUR")).Status);

    [Fact]
    public void Single_unplaced_range_is_local()
    {
        var r = Resolve(R(120_000, 150_000));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("only range", r.Why);
        Assert.Equal(120_000, r.Range!.Min);
        Assert.Equal(1, r.Candidates);
    }

    [Fact]
    public void Single_range_placed_elsewhere_is_the_pay()
    {
        var r = Resolve(R(120_000, 150_000, ["California"]));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("only range", r.Why);
    }

    [Theory]
    [InlineData("The likely salary range for this position is $107,000 - $143,000.")]
    [InlineData("The projected compensation range for this position is $107,000 to $143,000.")]
    [InlineData("The estimated pay range is $107,000 - $143,000 for full-time employees.")]
    public void Words_around_a_single_range_do_not_hide_it(string text)
    {
        var r = FromText(text);
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal(143_000, r.Range!.Max);
    }

    [Fact]
    public void A_single_range_that_is_not_a_year_or_hour_or_is_implausible_stays_unclear()
    {
        Assert.Equal(LocalPayStatus.Unclear, Resolve(R(9_000, 11_000) with { Period = "MONTH" }).Status);
        Assert.Equal(LocalPayStatus.Unclear, Resolve(R(1_000, 2_000)).Status);
    }

    [Fact]
    public void Metro_tier_is_chosen()
    {
        var r = Resolve(R(150_000, 190_000, ["San Francisco"]), R(130_000, 165_000, ["Minneapolis"]),
            R(110_000, 140_000, catchAll: true));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("Minneapolis", r.Why);
        Assert.Equal(130_000, r.Range!.Min);
        Assert.Equal(3, r.Candidates);
    }

    [Fact]
    public void Metro_beats_home_state()
    {
        var r = Resolve(R(130_000, 165_000, ["Minneapolis"]), R(115_000, 145_000, ["Minnesota"]));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("Minneapolis", r.Why);
    }

    [Fact]
    public void A_city_in_the_home_state_is_not_the_home_state()
    {
        var r = Resolve(R(130_000, 165_000, ["Rochester, MN"]), R(110_000, 140_000, catchAll: true));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("all other locations", r.Why);
        Assert.Equal(110_000, r.Range!.Min);
    }

    [Fact]
    public void Home_state_tier_is_chosen()
    {
        var r = Resolve(R(130_000, 165_000, ["Minnesota", "Wisconsin"]), R(110_000, 140_000, catchAll: true));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("Minnesota", r.Why);
        Assert.Equal(130_000, r.Range!.Min);
    }

    [Fact]
    public void Home_state_code_counts()
        => Assert.Equal("MN", Resolve(R(130_000, 165_000, ["MN"]), R(110_000, 140_000, catchAll: true)).Why);

    [Fact]
    public void Tiers_elsewhere_without_catch_all_are_unclear()
        => Assert.Equal(LocalPayStatus.Unclear,
            Resolve(R(150_000, 190_000, ["Denver"]), R(130_000, 165_000, ["Austin"])).Status);

    [Fact]
    public void Example_places_make_the_catch_all_unclear()
        => Assert.Equal(LocalPayStatus.Unclear,
            Resolve(R(130_000, 165_000, ["Denver", "Austin"], examples: true), R(110_000, 140_000, catchAll: true)).Status);

    [Fact]
    public void New_york_alone_is_a_city_not_the_home_state()
    {
        var r = LocalPay.Resolve([R(150_000, 190_000, ["New York"]), R(110_000, 140_000, catchAll: true)],
            Metro with { HomeState = "NY" });
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("all other locations", r.Why);
    }

    [Fact]
    public void Requires_state_place_without_state_is_unclear()
        => Assert.Equal(LocalPayStatus.Unclear,
            Resolve(R(150_000, 190_000, ["Bloomington"]), R(110_000, 140_000, catchAll: true)).Status);

    [Fact]
    public void Two_metro_tiers_with_different_numbers_are_unclear()
        => Assert.Equal(LocalPayStatus.Unclear,
            Resolve(R(150_000, 190_000, ["Minneapolis"]), R(130_000, 165_000, ["Minneapolis"])).Status);

    [Fact]
    public void Two_metro_tiers_with_equal_numbers_are_local()
        => Assert.Equal(LocalPayStatus.Local,
            Resolve(R(150_000, 190_000, ["Minneapolis"]), R(150_000, 190_000, ["Saint Paul"])).Status);

    [Theory]
    [InlineData("Tier 1")]
    [InlineData("Zone B")]
    [InlineData("Metro 2")]
    [InlineData("Band A")]
    [InlineData("Midwest")]
    [InlineData("High cost markets")]
    [InlineData("West Coast")]
    [InlineData("HCOL")]
    [InlineData("Pacific Northwest")]
    [InlineData("Major metros")]
    public void A_place_naming_nowhere_next_to_a_catch_all_is_unclear(string place)
    {
        var r = Resolve(R(150_000, 190_000, [place]), R(80_000, 95_000, catchAll: true));
        Assert.Equal(LocalPayStatus.Unclear, r.Status);
        Assert.Equal("place cannot tell", r.Why);
    }

    [Theory]
    [InlineData("Rochester, MN")]
    [InlineData("Denver")]
    [InlineData("Kansas City")]
    [InlineData("Mountain View")]
    [InlineData("San Francisco Bay Area")]
    [InlineData("New York City")]
    [InlineData("Central Texas")]
    public void A_recognizable_place_elsewhere_leaves_the_catch_all(string place)
    {
        var r = Resolve(R(150_000, 190_000, [place]), R(80_000, 95_000, catchAll: true));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("all other locations", r.Why);
    }

    [Theory]
    [InlineData("Tier One")]
    [InlineData("tier a")]
    [InlineData("Market A")]
    [InlineData("Top markets")]
    [InlineData("Tier 3 (B)")]
    [InlineData("Zone two")]
    public void Lone_letters_numbers_and_top_name_nowhere(string place)
        => Assert.Equal(LocalPayStatus.Unclear,
            Resolve(R(150_000, 190_000, [place]), R(80_000, 95_000, catchAll: true)).Status);

    [Theory]
    [InlineData("All other US locations")]
    [InlineData("Any other location")]
    [InlineData("Everywhere else")]
    [InlineData("Rest of the US")]
    [InlineData("Other US cities")]
    [InlineData("Remaining locations")]
    public void A_relative_catch_all_alone_is_the_pay(string label)
    {
        var r = Resolve(R(80_000, 95_000, catchAll: true) with { Label = label });
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("only range", r.Why);
    }

    [Theory]
    [InlineData("US employees (any location)")]
    [InlineData("Nationwide")]
    [InlineData("All US locations")]
    public void An_absolute_catch_all_alone_is_local(string label)
    {
        var r = Resolve(R(80_000, 95_000, catchAll: true) with { Label = label });
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("all other locations", r.Why);
    }

    [Fact]
    public void A_relative_catch_all_next_to_a_tier_is_local()
    {
        var r = Resolve(R(150_000, 190_000, ["Denver"]), R(80_000, 95_000, catchAll: true) with { Label = "All other US locations" });
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("all other locations", r.Why);
    }

    [Fact]
    public void A_vague_tier_does_not_block_an_explicit_metro_tier()
    {
        var r = Resolve(R(150_000, 190_000, ["Tier 2"]), R(130_000, 165_000, ["Minneapolis"]), R(80_000, 95_000, catchAll: true));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("Minneapolis", r.Why);
    }

    [Fact]
    public void A_vague_tier_does_not_block_a_home_state_tier()
    {
        var r = Resolve(R(150_000, 190_000, ["Midwest"]), R(130_000, 165_000, ["Minnesota"]));
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("Minnesota", r.Why);
    }

    [Fact]
    public void Chosen_by_place_is_true_only_for_metro_and_home_state_tiers()
    {
        Assert.True(LocalPay.ChosenByPlace(Resolve(R(130_000, 165_000, ["Minneapolis"]))));
        Assert.True(LocalPay.ChosenByPlace(Resolve(R(130_000, 165_000, ["Minnesota"]))));
        Assert.False(LocalPay.ChosenByPlace(Resolve(R(130_000, 165_000))));
        Assert.False(LocalPay.ChosenByPlace(Resolve(R(130_000, 165_000, catchAll: true))));
        Assert.False(LocalPay.ChosenByPlace(Resolve(R(130_000, 165_000, ["Denver"]))));
    }

    [Fact]
    public void Two_catch_alls_are_unclear()
        => Assert.Equal(LocalPayStatus.Unclear,
            Resolve(R(150_000, 190_000, catchAll: true), R(130_000, 165_000, catchAll: true)).Status);
    private static LocalPayResult FromText(string text) => LocalPay.Resolve(PayTextExtractor.Extract(text), Metro);

    [Fact]
    public void An_unplaced_range_next_to_a_catch_all_is_unclear()
    {
        var r = Resolve(R(130_000, 155_000), R(90_000, 110_000, catchAll: true) with { Label = "All other US locations" });
        Assert.Equal(LocalPayStatus.Unclear, r.Status);
        Assert.Equal("place cannot tell", r.Why);
    }

    [Fact]
    public void A_parenthesized_place_list_after_the_range_places_it()
    {
        var r = FromText("Base salary range: $130,000 - $155,000 (Minneapolis, Chicago, Denver)\nAll other US locations: $90,000 - $110,000");
        Assert.Equal(LocalPayStatus.Local, r.Status);
        Assert.Equal("Minneapolis", r.Why);
        Assert.Equal(130_000, r.Range!.Min);
    }

    // Places read from a trailing parenthetical are weak; they never unblock the catch-all.
    [Theory]
    [InlineData("Base salary range: $130,000 - $155,000 (midpoint shown)")]
    [InlineData("Base salary range: $130,000 - $155,000 (cash)")]
    [InlineData("Base salary range: $130,000 - $155,000 (Software Engineer)")]
    [InlineData("Base salary range: $130,000 - $155,000 (New York City)")]
    [InlineData("Tier 1: $130,000 - $155,000 (total)")]
    public void A_parenthetical_place_never_unblocks_the_catch_all(string first)
    {
        var r = FromText(first + "\nAll other US locations: $90,000 - $110,000");
        Assert.Equal(LocalPayStatus.Unclear, r.Status);
    }

    [Fact]
    public void A_place_after_the_range_in_prose_blocks_the_catch_all()
    {
        var r = FromText("The base pay range is $130,000 - $155,000 for candidates in Minneapolis. All other US locations: $90,000 - $110,000.");
        Assert.NotEqual(LocalPayStatus.Local, r.Status);
    }

    [Theory]
    [InlineData("OTE: $150,000 - $190,000\nAll other US locations: $90,000 - $110,000")]
    [InlineData("Canada: CA$130,000 - CA$150,000\nAll other US locations: $90,000 - $110,000")]
    public void A_lone_relative_catch_all_next_to_an_ote_or_non_usd_range_is_the_pay(string text)
        => Assert.Equal(LocalPayStatus.Local, FromText(text).Status);

    [Fact]
    public void A_numbered_location_heading_blocks_the_catch_all()
    {
        var text = "Compensation:\nSF/NY: $150,000 - $180,000\nOther US locations: $120,000 - $140,000\nLocation 1: $100,000 - $110,000";
        Assert.Equal(3, PayTextExtractor.Extract(text).Count);
        Assert.Equal(LocalPayStatus.Unclear, FromText(text).Status);
    }

    [Theory]
    [InlineData("Location 1")]
    [InlineData("Geo Group 2")]
    [InlineData("Group A")]
    [InlineData("Market 2")]
    public void Numbered_location_group_and_market_names_name_nowhere(string place)
        => Assert.True(LocalPay.NamesNowhere(place));

    [Fact]
    public void A_regex_timeout_is_unclear()
    {
        var r = LocalPay.Resolve([R(130_000, 155_000)], Metro, (_, _) => throw new RegexMatchTimeoutException());
        Assert.Equal(LocalPayStatus.Unclear, r.Status);
        Assert.Equal("timeout", r.Why);
        Assert.Null(r.Range);
        Assert.Equal(1, r.Candidates);
    }
}
