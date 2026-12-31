using System.Globalization;
using JobRadar.Core.Ingest;

namespace JobRadar.Tests.Ingest;

/// <summary>Synthetic StapplyRow builder for the ingest tests.</summary>
internal static class StageRow
{
    public static readonly DateTimeOffset Base = new(2026, 11, 1, 15, 30, 0, TimeSpan.Zero);

    public static StapplyRow Make(
        string atsId,
        string? tenant = "example",
        string ats = "greenhouse",
        string? url = null,
        string company = "Example Co",
        string title = "Senior Software Engineer",
        DateTimeOffset? postedAt = null,
        DateTimeOffset? fetchedAt = null,
        string? requisitionId = null,
        string? location = "Minneapolis, MN")
        => new(
            AtsType: ats,
            AtsId: atsId,
            Tenant: tenant,
            Url: url ?? $"https://careers.example.com/jobs?gh_jid={Uri.EscapeDataString(atsId)}",
            ApplyUrl: null,
            Company: company,
            Title: title,
            Location: location,
            CountryIso: "US",
            LocationLabels: location is null ? [] : [location],
            LocationCountries: ["US"],
            Workplace: Workplace.Hybrid,
            PostedAt: postedAt,
            SourceUpdatedAt: null,
            FetchedAt: fetchedAt,
            IsStale: false,
            RequisitionId: requisitionId,
            InternalJobId: null,
            SalaryMin: 120000,
            SalaryMax: 300000,
            SalaryCurrency: "USD",
            SalaryPeriod: "YEAR",
            SalarySummary: null,
            DescriptionMd5: new string('c', 32),
            DescriptionLength: 1200);
}

public sealed class RowHashTests
{
    [Fact]
    public void Same_row_gives_the_same_64_char_lowercase_hex()
    {
        var a = RowHash.Compute(StageRow.Make("1"));
        Assert.Equal(a, RowHash.Compute(StageRow.Make("1")));
        Assert.Matches("^[0-9a-f]{64}$", a);
    }

    [Fact]
    public void Each_mapped_field_changes_the_hash()
    {
        var row = StageRow.Make("1", postedAt: StageRow.Base);
        var baseline = RowHash.Compute(row);
        StapplyRow[] variants =
        [
            row with { AtsType = "lever" }, row with { AtsId = "2" }, row with { Tenant = "other" }, row with { Tenant = null },
            row with { Url = row.Url + "&x=1" }, row with { ApplyUrl = "https://careers.example.com/apply" },
            row with { Company = "Example Co 2" }, row with { Title = "Staff Engineer" }, row with { Location = null },
            row with { CountryIso = "CA" }, row with { LocationLabels = ["Denver, CO"] }, row with { LocationCountries = [null] },
            row with { Workplace = Workplace.Remote }, row with { PostedAt = null }, row with { PostedAt = StageRow.Base.ToOffset(TimeSpan.FromHours(-5)) },
            row with { SourceUpdatedAt = StageRow.Base }, row with { IsStale = true }, row with { RequisitionId = "R-1" },
            row with { InternalJobId = "42" }, row with { SalaryMin = 120001 }, row with { SalaryMax = null },
            row with { SalaryCurrency = "EUR" }, row with { SalaryPeriod = "HOUR" }, row with { SalarySummary = "x" },
            row with { DescriptionMd5 = new string('d', 32) }, row with { DescriptionLength = 1 },
        ];
        var hashes = variants.Select(RowHash.Compute).ToList();
        Assert.All(hashes, h => Assert.NotEqual(baseline, h));
        Assert.Equal(hashes.Count, hashes.Distinct().Count());
    }

    [Fact]
    public void Fetched_at_is_not_hashed_and_null_differs_from_empty()
    {
        var row = StageRow.Make("1");
        Assert.Equal(RowHash.Compute(row), RowHash.Compute(row with { FetchedAt = StageRow.Base }));
        Assert.NotEqual(RowHash.Compute(row with { ApplyUrl = null }), RowHash.Compute(row with { ApplyUrl = "" }));
        Assert.NotEqual(RowHash.Compute(row with { LocationLabels = ["a", "b"] }), RowHash.Compute(row with { LocationLabels = ["a\u001eb"] }));
        Assert.NotEqual(RowHash.Compute(row with { LocationLabels = [] }), RowHash.Compute(row with { LocationLabels = [""] }));
    }

    [Fact]
    public void Hash_is_culture_invariant()
    {
        var row = StageRow.Make("1", postedAt: StageRow.Base) with { SalaryMin = 1234.5 };
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var us = RowHash.Compute(row);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(us, RowHash.Compute(row));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}

public sealed class JobDatesTests
{
    private static readonly DateTimeOffset FirstSeen = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(-15, false, false, true)]   // posted more than 14 days before first seen
    [InlineData(-14, false, false, false)]  // exactly 14 days: known
    [InlineData(-1, true, true, false)]     // dated: first-run and new-tenant flags do not matter
    [InlineData(3, false, false, false)]    // posted in the future: not unknown here
    public void Dated_jobs(int postedOffsetDays, bool firstRun, bool newTenant, bool expected)
        => Assert.Equal(expected, JobDates.AgeUnknown(FirstSeen.AddDays(postedOffsetDays), FirstSeen, firstRun, newTenant));

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void Dateless_jobs(bool firstRun, bool newTenant, bool expected)
        => Assert.Equal(expected, JobDates.AgeUnknown(null, FirstSeen, firstRun, newTenant));
}

public sealed class DropGuardTests
{
    [Theory]
    // No previous count: never hold.
    [InlineData(null, 0L, null, false, false)]
    [InlineData(null, 0L, 10L, true, false)]
    // Not held last snapshot: hold when current < 0.5 × prev.
    [InlineData(10L, 4L, null, false, true)]
    [InlineData(10L, 5L, null, false, false)]   // exactly half: not a drop
    [InlineData(3L, 0L, 3L, false, true)]
    [InlineData(3L, 1L, null, false, true)]     // 1 < 1.5
    [InlineData(3L, 2L, null, false, false)]
    [InlineData(0L, 0L, 0L, false, false)]
    [InlineData(10L, 20L, 5L, false, false)]
    // Held last snapshot (prev = the dropped count, prevPrev = the count before the drop).
    [InlineData(4L, 3L, 10L, true, false)]     // the drop persists (3 < 5): release
    [InlineData(0L, 0L, 3L, true, false)]      // 0 < 1.5: release
    [InlineData(4L, 9L, 10L, true, false)]     // recovered (9 >= 2): release
    [InlineData(4L, 5L, 10L, true, false)]     // 5 >= 0.5 × 10 but also 5 >= 0.5 × 4: release
    [InlineData(4L, 1L, null, true, false)]    // no count before the drop: release
    [InlineData(10L, 4L, 8L, true, true)]      // inconsistent history: 4 >= 4 (not persisted), 4 < 5 (not recovered): hold
    public void Truth_table(long? prev, long current, long? prevPrev, bool heldLast, bool expected)
        => Assert.Equal(expected, DropGuard.ShouldHold(prev, current, prevPrev, heldLast));

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(1L, null, false)]
    [InlineData(1L, 3L, true)]
    [InlineData(5L, 10L, false)]
    public void Held_last_snapshot_from_the_two_counts_before(long? prev, long? prevPrev, bool expected)
        => Assert.Equal(expected, DropGuard.HeldLastSnapshot(prev, prevPrev));
}

public sealed class TenantKeysTests
{
    [Fact]
    public void Greenhouse_name_keys_resolve_and_sum_per_slug_and_unresolvable_names_drop()
    {
        var map = new Dictionary<string, string> { ["example co"] = "example" };
        var totals = TenantKeys.ResolveTotals(new Dictionary<string, long>
        {
            ["example"] = 3, ["name:example co"] = 2, ["name:unknown co"] = 7, ["other"] = 1,
        }, map);
        Assert.Equal(2, totals.Count);
        Assert.Equal(5, totals["example"]);
        Assert.Equal(1, totals["other"]);
    }

    [Fact]
    public void Company_totals_normalize_and_sum()
    {
        var totals = TenantKeys.CompanyTotals(new Dictionary<string, long>
        {
            ["example co"] = 2, ["example co, inc."] = 3, ["example labs"] = 1,
        });
        Assert.Equal(5, totals["company:example"]);
        Assert.Equal(1, totals["company:example labs"]);
        Assert.Equal(TenantKeys.CompanyKey("Example Co"), TenantKeys.JobKey(null, Normalize("Example Co")));
        Assert.Equal("example", TenantKeys.JobKey("example", "whatever"));
    }

    private static string Normalize(string s) => JobRadar.Core.Text.Normalize.Company(s);

    [Fact]
    public void Status_map_keys_every_source_by_its_slug_and_prefers_a_non_counting_status_on_conflict()
    {
        var map = TenantKeys.StatusMap(
        [
            new TenantStatusRow("greenhouse", "example", "Example Co", "OK "),
            new TenantStatusRow("workable", "workable", "Workable", "empty"),   // the single source-level row
            new TenantStatusRow("lever", "dup", "Dup", "ok"),
            new TenantStatusRow("lever", "dup", "Dup", "blocked"),
            new TenantStatusRow("lever", "dup", "Dup", "ok"),
        ]);
        Assert.Equal(3, map.Count);
        Assert.Equal("ok", map[("greenhouse", "example")]);
        Assert.Equal("empty", map[("workable", TenantKeys.WorkableStatusKey)]);
        Assert.Equal("blocked", map[("lever", "dup")]);
        Assert.True(TenantKeys.CountsMisses("ok"));
        Assert.True(TenantKeys.CountsMisses("empty"));
        Assert.False(TenantKeys.CountsMisses("blocked"));
        Assert.False(TenantKeys.CountsMisses(null));
    }

    [Fact]
    public void Workable_jobs_take_the_source_level_status_key_and_others_their_own_key()
    {
        Assert.Equal("workable", TenantKeys.StatusKey("workable", "company:example labs"));
        Assert.Equal("example", TenantKeys.StatusKey("greenhouse", "example"));
        Assert.Equal("company:example", TenantKeys.StatusKey("greenhouse", "company:example"));
    }
}
