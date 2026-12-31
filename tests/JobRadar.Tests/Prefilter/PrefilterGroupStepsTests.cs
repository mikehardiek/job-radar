using System.Globalization;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Titles;
using Pf = JobRadar.Core.Prefilter.Prefilter;

namespace JobRadar.Tests.Prefilter;

/// <summary>Group-aware salary, sticky dedupe, decisions, and the whole Prefilter.Evaluate order.</summary>
public class PrefilterGroupStepsTests
{
    private static readonly Profile P = TestProfiles.LoadFixture();
    private static double Floor => P.Salary.FloorUsd;
    private static double Ceiling => P.Salary.CeilingUsd;

    private static PrefilterContext Ctx(IReadOnlyList<Decision>? ds = null, IReadOnlySet<(string, string)>? filtered = null)
        => new(new TitleRules(P.Titles, P.HardwareCompanies), P, ds ?? [], filtered ?? new HashSet<(string, string)>());

    private static PrefilterJob Job(
        long id, string title = "Senior Software Engineer", string? location = "Remote - US", string? iso = "US",
        string?[]? countries = null, Workplace wp = Workplace.Remote, int len = 5000, bool phrase = false,
        long? group = 100, bool keeper = false, string company = "Example Co", string companyNorm = "example",
        double? min = null, double? max = null, string? cur = null, string? period = null, string? summary = null,
        string provisional = "example|senior software engineer|", bool stale = false)
        => new(id, "greenhouse", company, companyNorm, title, title.ToLowerInvariant(), location, iso,
            countries ?? [iso], [], wp, stale, null, provisional, group, keeper, len, phrase, "ok",
            min, max, cur, period, summary) { AtsId = $"id-{id}" };

    private static string Raw(double? min, double? max, string cur, string period)
        => string.Create(CultureInfo.InvariantCulture, $"(raw: {min}-{max} {cur} {period})");

    // ---------- dedupe ----------

    [Fact]
    public void Dedupe_us_copy_beats_a_longer_nonUs_copy()
    {
        var us = Job(1, location: "Denver, CO", wp: Workplace.Onsite, len: 1000);
        var nonUs = Job(2, location: "Toronto, Canada", iso: "CA", wp: Workplace.Onsite, len: 9000);
        var (keeper, removed) = DedupeStep.Apply([nonUs, us], null);
        Assert.Equal(1, keeper);
        Assert.Equal([(2L, "duplicate of job 1")], removed);
    }

    [Fact]
    public void Dedupe_keeper_is_sticky_against_a_longer_new_member()
    {
        var current = Job(5, len: 1000, keeper: true);
        var longer = Job(3, len: 9000);
        var (keeper, removed) = DedupeStep.Apply([longer, current], 5);
        Assert.Equal(5, keeper);
        Assert.Equal([(3L, "duplicate of job 5")], removed);
    }

    [Fact]
    public void Dedupe_sticky_keeper_yields_to_a_better_location_class()
    {
        var current = Job(5, location: "Toronto, Canada", iso: "CA", wp: Workplace.Onsite, keeper: true);
        var us = Job(6, location: "Denver, CO", wp: Workplace.Onsite, len: 100);
        var (keeper, _) = DedupeStep.Apply([current, us], 5);
        Assert.Equal(6, keeper);
    }

    [Fact]
    public void Dedupe_without_keeper_orders_by_signal_then_salary_then_length_then_id()
    {
        var noSignal = Job(1, location: "Denver, CO", wp: Workplace.Onsite, len: 9000);
        var signal = Job(2, location: "Denver, CO", wp: Workplace.Remote, len: 100);
        Assert.Equal(2, DedupeStep.Apply([noSignal, signal], null).KeeperId);

        var paid = Job(3, len: 100, min: Floor, max: Floor + 1, cur: "USD", period: "YEAR");
        var unpaid = Job(4, len: 9000);
        Assert.Equal(3, DedupeStep.Apply([unpaid, paid], null).KeeperId);

        var shorter = Job(5, len: 100);
        var longer = Job(6, len: 200);
        Assert.Equal(6, DedupeStep.Apply([shorter, longer], null).KeeperId);

        var a = Job(8);
        var b = Job(7);
        Assert.Equal(7, DedupeStep.Apply([a, b], null).KeeperId);
    }

    [Fact]
    public void Dedupe_keeper_that_no_longer_survives_is_replaced()
    {
        var (keeper, removed) = DedupeStep.Apply([Job(3, len: 10), Job(4, len: 20)], 99);
        Assert.Equal(4, keeper);
        Assert.Single(removed);
    }

    // ---------- salary ----------

    [Fact]
    public void Salary_group_with_one_member_below_and_one_above_is_kept()
    {
        var below = Job(1, min: Floor * 0.5, max: Floor * 0.75, cur: "USD", period: "YEAR");
        var above = Job(2, min: Floor, max: Floor * 1.25, cur: "USD", period: "YEAR");
        var r = SalaryStep.EvaluateGroup([below, above], P.Salary);
        Assert.All(r.Values, v => Assert.False(v.Removed));
    }

    [Fact]
    public void Salary_group_with_every_usable_member_below_is_removed_with_the_exact_reason()
    {
        var min = Floor * 0.5;
        var max = Floor * 0.75;
        var below = Job(1, min: min, max: max, cur: "USD", period: "YEAR");
        var noBand = Job(2);
        var r = SalaryStep.EvaluateGroup([below, noBand], P.Salary);

        var expected = string.Create(CultureInfo.InvariantCulture, $"top {max:N0} < floor {Floor:N0} ") + Raw(min, max, "USD", "YEAR");
        Assert.True(r[1].Removed);
        Assert.Equal("salary", r[1].RemovedBy);
        Assert.Equal(expected, r[1].Reason);
        Assert.True(r[2].Removed);   // the whole group goes
        Assert.Equal("salary", r[2].RemovedBy);
    }

    [Fact]
    public void Salary_hour_one_dollar_over_floor_per_hour_is_kept()
    {
        var hourly = Floor / 2080 + 1;
        var r = SalaryStep.EvaluateGroup([Job(1, min: hourly - 10, max: hourly, cur: "USD", period: "HOUR")], P.Salary);
        Assert.False(r[1].Removed);
    }

    [Fact]
    public void Salary_hour_one_dollar_under_floor_per_hour_is_removed_with_unrounded_top()
    {
        var hourly = Floor / 2080 - 1;
        var r = SalaryStep.EvaluateGroup([Job(1, min: hourly, max: hourly, cur: "USD", period: "HOUR")], P.Salary);
        Assert.True(r[1].Removed);
        var top = hourly * 2080;
        Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"top {top:N0} < floor {Floor:N0} ") + Raw(hourly, hourly, "USD", "HOUR"),
            r[1].Reason);
    }

    [Fact]
    public void Salary_year_max_of_95_is_flagged_implausible_and_kept()
    {
        var r = SalaryStep.EvaluateGroup([Job(1, min: 90, max: 95, cur: "USD", period: "YEAR")], P.Salary);
        Assert.False(r[1].Removed);
        Assert.Contains("salary implausible", r[1].Flags);
    }

    [Fact]
    public void Salary_implausible_member_blocks_group_removal()
    {
        var implausible = Job(1, min: 90, max: 95, cur: "USD", period: "YEAR");
        var below = Job(2, min: Floor * 0.5, max: Floor * 0.75, cur: "USD", period: "YEAR");
        var r = SalaryStep.EvaluateGroup([implausible, below], P.Salary);
        Assert.False(r[1].Removed);
        Assert.False(r[2].Removed);
        Assert.Equal(["salary implausible", "salary unclear in group"], r[1].Flags);
        Assert.Equal(["salary unclear in group"], r[2].Flags);
    }

    [Fact]
    public void Salary_member_with_bottom_above_ceiling_and_OTE_keeps_the_group()
    {
        // Review P1: an OTE band whose bottom is above the ceiling must never be removed with a below-floor member.
        var below = Job(1, min: Floor * 0.6, max: Floor * 0.75, cur: "USD", period: "YEAR");
        var ote = Job(2, min: Ceiling * 1.1, max: Ceiling * 1.4, cur: "USD", period: "YEAR", summary: "OTE");
        var r = SalaryStep.EvaluateGroup([below, ote], P.Salary);
        Assert.All(r.Values, v => Assert.False(v.Removed));
        Assert.All(r.Values, v => Assert.Contains("salary unclear in group", v.Flags));
    }

    [Fact]
    public void Salary_member_with_multiple_ranges_keeps_the_group()
    {
        // Review P2: Multiple Ranges rows hold only the lowest range, so the real range may clear the floor.
        var below = Job(1, min: Floor * 0.6, max: Floor * 0.75, cur: "USD", period: "YEAR");
        var tiered = Job(2, min: Floor * 0.6, max: Floor * 0.8, cur: "USD", period: "YEAR", summary: "Multiple Ranges");
        var r = SalaryStep.EvaluateGroup([below, tiered], P.Salary);
        Assert.All(r.Values, v => Assert.False(v.Removed));
        Assert.All(r.Values, v => Assert.Contains("salary unclear in group", v.Flags));
    }

    [Theory]
    [InlineData("EUR", "YEAR")]
    [InlineData("USD", "DAY")]
    public void Salary_member_with_non_usd_or_other_period_keeps_the_group(string cur, string period)
    {
        var below = Job(1, min: Floor * 0.6, max: Floor * 0.75, cur: "USD", period: "YEAR");
        var other = Job(2, min: Floor * 0.6, max: Floor * 0.75, cur: cur, period: period);
        var r = SalaryStep.EvaluateGroup([below, other], P.Salary);
        Assert.All(r.Values, v => Assert.False(v.Removed));
        Assert.All(r.Values, v => Assert.Contains("salary unclear in group", v.Flags));
    }

    [Fact]
    public void Salary_members_without_salary_information_neither_keep_nor_block()
    {
        var min = Floor * 0.5;
        var max = Floor * 0.75;
        var below = Job(1, min: min, max: max, cur: "USD", period: "YEAR");
        var bare = Job(2);
        var currencyOnly = Job(3, cur: "USD", period: "YEAR");
        var r = SalaryStep.EvaluateGroup([below, bare, currencyOnly], P.Salary);
        var expected = string.Create(CultureInfo.InvariantCulture, $"top {max:N0} < floor {Floor:N0} ") + Raw(min, max, "USD", "YEAR");
        Assert.All(r.Values, v => Assert.Equal(("salary", expected), (v.RemovedBy, v.Reason)));
        Assert.All(r.Values, v => Assert.Empty(v.Flags));
    }

    [Fact]
    public void Salary_group_removed_members_with_usable_bands_keep_their_own_reason()
    {
        var a = Job(1, min: Floor * 0.5, max: Floor * 0.6, cur: "USD", period: "YEAR");
        var b = Job(2, min: Floor * 0.5, max: Floor * 0.75, cur: "USD", period: "YEAR");
        var c = Job(3);
        var r = SalaryStep.EvaluateGroup([a, b, c], P.Salary);
        Assert.StartsWith(string.Create(CultureInfo.InvariantCulture, $"top {Floor * 0.6:N0} "), r[1].Reason);
        Assert.Equal(r[2].Reason, r[3].Reason);
        Assert.StartsWith(string.Create(CultureInfo.InvariantCulture, $"top {Floor * 0.75:N0} "), r[3].Reason);
    }

    [Theory]
    [InlineData("EUR", "YEAR", null)]
    [InlineData("USD", "DAY", null)]
    [InlineData("USD", "YEAR", "Multiple Ranges")]
    [InlineData("USD", "YEAR", "Base plus OTE")]
    [InlineData("USD", "YEAR", "Plus Commission")]
    public void Salary_unusable_band_is_kept(string cur, string period, string? summary)
    {
        var r = SalaryStep.EvaluateGroup(
            [Job(1, min: Floor * 0.5, max: Floor * 0.75, cur: cur, period: period, summary: summary)], P.Salary);
        Assert.False(r[1].Removed);
        Assert.Empty(r[1].Flags);
    }

    [Fact]
    public void Salary_bottom_at_or_above_ceiling_is_never_removed()
    {
        var r = SalaryStep.EvaluateGroup([Job(1, min: Ceiling, max: Ceiling * 1.5, cur: "USD", period: "YEAR")], P.Salary);
        Assert.False(r[1].Removed);
    }

    [Fact]
    public void Salary_group_without_usable_bands_is_kept()
    {
        var r = SalaryStep.EvaluateGroup([Job(1), Job(2, cur: "USD", period: "YEAR")], P.Salary);
        Assert.All(r.Values, v => Assert.False(v.Removed));
    }

    // ---------- decisions ----------

    private static Decision D(string scope, string kind, string company = "example", string? title = null, string reason = "why")
        => new(scope, kind, company, title, reason);

    [Fact]
    public void Decision_company_exclude_removes()
    {
        var r = DecisionStep.Apply(Job(1), [D("company", "exclude")]);
        Assert.True(r.Removed);
        Assert.Equal("decision", r.RemovedBy);
        Assert.Equal("excluded company: why", r.Reason);
    }

    [Theory]
    [InlineData("reposting", "reposting account: why")]
    [InlineData("fit", "looked at before: why")]
    [InlineData("note", "note: why")]
    public void Decision_company_flags(string kind, string flag)
    {
        var r = DecisionStep.Apply(Job(1), [D("company", kind)]);
        Assert.False(r.Removed);
        Assert.Equal([flag], r.Flags);
    }

    [Theory]
    [InlineData("exclude")]
    [InlineData("fit")]
    [InlineData("note")]
    [InlineData("reposting")]
    public void Decision_req_flags_on_exact_company_and_title_and_never_removes(string kind)
    {
        var j = Job(1);
        var r = DecisionStep.Apply(j, [D("req", kind, title: j.TitleNorm)]);
        Assert.False(r.Removed);
        Assert.Equal([$"{kind} (this role): why"], r.Flags);

        Assert.Empty(DecisionStep.Apply(j, [D("req", kind, title: "senior software")]).Flags);
        Assert.Empty(DecisionStep.Apply(j, [D("req", kind, company: "other", title: j.TitleNorm)]).Flags);
        Assert.Empty(DecisionStep.Apply(j, [D("req", kind, title: null)]).Flags);
    }

    [Fact]
    public void Decision_exclude_matches_exact_company_norm_never_a_substring()
    {
        var widgets = Job(1, company: "Acme Widgets", companyNorm: "acme widgets");
        var r = DecisionStep.Apply(widgets, [D("company", "exclude", company: "acme")]);
        Assert.False(r.Removed);
        Assert.Empty(r.Flags);

        var acme = Job(2, company: "Acme", companyNorm: "acme");
        Assert.True(DecisionStep.Apply(acme, [D("company", "exclude", company: "acme")]).Removed);
    }

    // ---------- Prefilter.Evaluate ----------

    [Fact]
    public void Filtered_but_present_is_removed_by_ingest_filter()
    {
        var j = Job(1);
        var r = Pf.Evaluate([j], Ctx(filtered: new HashSet<(string, string)> { ("greenhouse", "id-1") }));
        Assert.True(r[1].Removed);
        Assert.Equal("ingest_filter", r[1].RemovedBy);
        Assert.Equal("no longer matches the title terms or US filter", r[1].Reason);
    }

    [Fact]
    public void Evaluate_returns_one_result_per_job_and_dedupes_survivors_only()
    {
        // The NonUs copy is not removed by location (its provisional group has a US member) and loses dedupe.
        var us = Job(1, location: "Remote - US", len: 100);
        var nonUs = Job(2, location: "Toronto, Canada", iso: "CA", wp: Workplace.Remote, len: 9000);
        var other = Job(3, group: 200, provisional: "example|other|");
        var r = Pf.Evaluate([us, nonUs, other], Ctx());
        Assert.Equal(3, r.Count);
        Assert.False(r[1].Removed);
        Assert.Equal(("dedupe", "duplicate of job 1"), (r[2].RemovedBy, r[2].Reason));
        Assert.False(r[3].Removed);
    }

    [Fact]
    public void Evaluate_salary_sees_members_before_dedupe()
    {
        var below = Floor * 0.75;
        // The longer member has no band and would win dedupe; salary still removes the group from the other member's band.
        var paid = Job(1, len: 100, min: below, max: below, cur: "USD", period: "YEAR");
        var unpaid = Job(2, len: 9000);
        var r = Pf.Evaluate([paid, unpaid], Ctx());
        Assert.Equal("salary", r[1].RemovedBy);
        Assert.Equal("salary", r[2].RemovedBy);
    }

    [Fact]
    public void Evaluate_keeps_sticky_keeper_and_reports_keepers()
    {
        var current = Job(1, len: 100, keeper: true);
        var longer = Job(2, len: 9000);
        var d = Pf.EvaluateDetailed([current, longer], Ctx());
        Assert.False(d.Results[1].Removed);
        Assert.Equal("duplicate of job 1", d.Results[2].Reason);
        Assert.Equal([1L], d.Keepers);
    }

    [Fact]
    public void Evaluate_flags_accumulate_across_steps()
    {
        var j = Job(1, title: "Gizmo Platform Engineer", min: 90, max: 95, cur: "USD", period: "YEAR");
        var r = Pf.Evaluate([j], Ctx([D("company", "note")]));
        Assert.False(r[1].Removed);
        Assert.Equal(["title borderline: example-rescue", "salary implausible", "note: why"], r[1].Flags);
    }

    [Fact]
    public void Reason_texts_per_removed_by_match_the_spec()
    {
        var posted = new DateTimeOffset(2024, 3, 5, 0, 0, 0, TimeSpan.Zero);
        var below = Floor * 0.75;
        var jobs = new[]
        {
            Job(1, group: 1, provisional: "a"),
            Job(2, title: "Widget Engineer", group: 2, provisional: "b"),
            Job(3, group: 3, provisional: "c", stale: true) with { PostedAt = posted },
            Job(4, location: "Toronto, Canada", iso: "CA", group: 4, provisional: "d"),
            Job(5, location: "Denver, CO", wp: Workplace.Onsite, group: 5, provisional: "e"),
            Job(6, group: 6, provisional: "f", min: below, max: below, cur: "USD", period: "YEAR"),
            Job(7, group: 7, provisional: "g", len: 10),
            Job(8, group: 7, provisional: "g", len: 20),
            Job(9, group: 9, provisional: "h", company: "Acme", companyNorm: "acme"),
        };
        var r = Pf.Evaluate(jobs, Ctx(
            [D("company", "exclude", company: "acme", reason: "a reason")],
            new HashSet<(string, string)> { ("greenhouse", "id-1") }));

        Assert.Equal(("ingest_filter", "no longer matches the title terms or US filter"), (r[1].RemovedBy, r[1].Reason));
        Assert.Equal(("title", "title: example-plain"), (r[2].RemovedBy, r[2].Reason));
        Assert.Equal(("stale_posting", "posted over a year ago (2024-03-05)"), (r[3].RemovedBy, r[3].Reason));
        Assert.Equal(("location", "non-US location: Toronto, Canada"), (r[4].RemovedBy, r[4].Reason));
        Assert.Equal(("remote_signal", "no remote or metro signal"), (r[5].RemovedBy, r[5].Reason));
        Assert.Equal(("salary", string.Create(CultureInfo.InvariantCulture, $"top {below:N0} < floor {Floor:N0} ") + Raw(below, below, "USD", "YEAR")),
            (r[6].RemovedBy, r[6].Reason));
        Assert.Equal(("dedupe", "duplicate of job 8"), (r[7].RemovedBy, r[7].Reason));
        Assert.False(r[8].Removed);
        Assert.Equal(("decision", "excluded company: a reason"), (r[9].RemovedBy, r[9].Reason));
    }
}
