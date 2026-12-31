using JobRadar.Core.Ingest;

namespace JobRadar.Tests.Ingest;

public class GuardTests
{
    private static readonly DateTimeOffset Gen = new(2026, 11, 20, 6, 0, 0, TimeSpan.Zero);
    private static readonly string[] Mapped = ["ats_id", "title", "url"];
    private static readonly string[] Cols = ["ats_id", "title", "url", "extra"];

    private static SnapshotManifest Manifest(
        long greenhouse = 1000, long lever = 500, string version = "2.0", string[]? columns = null,
        string[]? stale = null, bool leverAbsent = false, DateTimeOffset? generatedAt = null)
    {
        var slices = new Dictionary<string, SliceInfo>
        {
            ["greenhouse"] = new("greenhouse", "u1", "h", 1, greenhouse),
        };
        if (!leverAbsent) slices["lever"] = new("lever", "u2", "h", 1, lever);
        return new SnapshotManifest(generatedAt ?? Gen, version, columns ?? Cols,
            new HashSet<string>(stale ?? []), slices, new SliceInfo("tenant_status", "u3", "h", 1, 10));
    }

    private static GuardHistory History(
        IReadOnlyDictionary<string, long>? reference = null, AcceptedSchema? schema = null, bool noSchema = false,
        SnapshotRef? last = null, IReadOnlyList<int>? usEng = null, DateTimeOffset? staleFor = null)
        => new(last, noSchema ? null : schema ?? new AcceptedSchema("2.0", Cols), Mapped,
            reference ?? new Dictionary<string, long> { ["greenhouse"] = 1000, ["lever"] = 500 },
            usEng ?? [], staleFor);

    private static GuardResult Eval(SnapshotManifest m, GuardHistory h, DateTimeOffset? now = null,
        IReadOnlyDictionary<string, string?>? etags = null, params string[] sources)
        => Guard.Evaluate(new GuardInput(m, etags ?? new Dictionary<string, string?>(),
            sources.Length == 0 ? ["greenhouse", "lever"] : sources, h, now ?? Gen.AddHours(1), 36));

    private static GuardResult.Proceed Proceeds(GuardResult r) => Assert.IsType<GuardResult.Proceed>(r);

    [Fact]
    public void Matching_references_proceed_without_warnings()
    {
        var p = Proceeds(Eval(Manifest(), History()));
        Assert.Equal(["greenhouse", "lever"], p.OkSources.Order());
        Assert.Empty(p.Warned);
        Assert.Empty(p.SchemaWarnings);
        Assert.False(p.Bootstrap);
    }

    [Fact]
    public void Source_drop_of_exactly_30_percent_is_ok_and_30_point_1_is_warned()
    {
        // lever reference 1000: 700 is 30% below, 699 is 30.1% below. Greenhouse is kept steady for the total.
        var h = History(new Dictionary<string, long> { ["greenhouse"] = 10000, ["lever"] = 1000 });
        var ok = Proceeds(Eval(Manifest(greenhouse: 10000, lever: 700), h));
        Assert.Contains("lever", ok.OkSources);

        var warned = Proceeds(Eval(Manifest(greenhouse: 10000, lever: 699), h));
        Assert.DoesNotContain("lever", warned.OkSources);
        Assert.Contains("30%", warned.Warned["lever"]);
    }

    [Fact]
    public void Total_drop_of_exactly_20_percent_proceeds_and_20_point_1_fails()
    {
        // Reference 1000 + 1000, each source at most 20% down (under the 30% source limit).
        var h = History(new Dictionary<string, long> { ["greenhouse"] = 1000, ["lever"] = 1000 });
        Proceeds(Eval(Manifest(800, 800), h));

        // 799 + 800 = 1599 of 2000 is 20.05% below.
        var fail = Assert.IsType<GuardResult.Fail>(Eval(Manifest(800, 799), h));
        Assert.Contains("total", fail.Reason);
    }

    [Fact]
    public void Warning_a_source_removes_it_from_both_sides_of_the_total()
    {
        var p = Proceeds(Eval(Manifest(greenhouse: 1000, lever: 10), History()));
        Assert.Contains("lever", p.Warned.Keys);
        Assert.Equal(["greenhouse"], p.OkSources);
    }

    [Fact]
    public void Source_absent_from_the_manifest_is_warned_not_failed()
    {
        var p = Proceeds(Eval(Manifest(leverAbsent: true), History()));
        Assert.Contains("absent", p.Warned["lever"]);
        Assert.Equal(["greenhouse"], p.OkSources);
    }

    [Fact]
    public void Stale_sources_are_warned()
    {
        var p = Proceeds(Eval(Manifest(stale: ["lever"]), History()));
        Assert.Contains("stale_sources", p.Warned["lever"]);
    }

    [Fact]
    public void Only_ingested_sources_are_checked()
    {
        var p = Proceeds(Eval(Manifest(lever: 1), History(), sources: "greenhouse"));
        Assert.Empty(p.Warned);
        Assert.Equal(["greenhouse"], p.OkSources);
    }

    [Fact]
    public void Added_column_and_version_change_are_warnings()
    {
        var p = Proceeds(Eval(Manifest(version: "2.1", columns: [.. Cols, "brand_new"]), History()));
        Assert.Equal(2, p.SchemaWarnings.Count);
        Assert.Contains(p.SchemaWarnings, w => w.Contains("brand_new"));
        Assert.Contains(p.SchemaWarnings, w => w.Contains("2.1"));
    }

    [Fact]
    public void Removed_mapped_column_fails()
    {
        var fail = Assert.IsType<GuardResult.Fail>(Eval(Manifest(columns: ["ats_id", "url"]), History()));
        Assert.Contains("title", fail.Reason);
    }

    [Fact]
    public void Removed_unmapped_column_is_not_a_failure()
        => Proceeds(Eval(Manifest(columns: ["ats_id", "title", "url"]), History()));

    [Fact]
    public void A_missing_mapped_column_fails_even_when_the_schema_was_accepted()
    {
        var cols = new[] { "ats_id", "url" };
        Assert.IsType<GuardResult.Fail>(Eval(Manifest(columns: cols), History(schema: new AcceptedSchema("2.0", cols))));
    }

    [Fact]
    public void Version_change_that_also_removes_a_mapped_column_fails()
        => Assert.IsType<GuardResult.Fail>(Eval(Manifest(version: "3.0", columns: ["ats_id", "url"]), History()));

    [Fact]
    public void Schema_failure_beats_a_total_failure()
    {
        var fail = Assert.IsType<GuardResult.Fail>(Eval(Manifest(1, 1, columns: ["ats_id"]), History()));
        Assert.StartsWith("schema", fail.Reason);
    }

    [Fact]
    public void Unchanged_manifest_short_circuits_before_the_schema_check()
    {
        var etags = new Dictionary<string, string?> { ["greenhouse"] = "\"a\"" };
        var last = new SnapshotRef(Gen, new Dictionary<string, string?>(etags));
        var r = Eval(Manifest(columns: ["ats_id"]), History(last: last), Gen.AddHours(1), etags);
        Assert.IsType<GuardResult.AlreadyProcessed>(r);
    }

    [Fact]
    public void A_manifest_older_than_the_last_succeeded_run_is_no_new_snapshot()
    {
        var last = new SnapshotRef(Gen, new Dictionary<string, string?> { ["greenhouse"] = "\"a\"" });
        var etags = new Dictionary<string, string?> { ["greenhouse"] = "\"old\"" };
        Assert.IsType<GuardResult.NoNewSnapshot>(Eval(Manifest(generatedAt: Gen.AddDays(-1)), History(last: last), Gen.AddHours(1), etags));
        // Even when stale, and even with a broken schema: it is never processed.
        Assert.IsType<GuardResult.NoNewSnapshot>(Eval(Manifest(generatedAt: Gen.AddDays(-3), columns: ["ats_id"]), History(last: last), Gen.AddDays(2), etags));
    }

    [Fact]
    public void A_reference_of_zero_is_a_real_reference_not_bootstrap()
    {
        var h = History(new Dictionary<string, long> { ["greenhouse"] = 0, ["lever"] = 0 });
        var p = Proceeds(Eval(Manifest(5, 5), h));
        Assert.False(p.Bootstrap);
        Assert.Equal(2, p.OkSources.Count);
    }

    [Fact]
    public void No_accepted_schema_and_no_reference_is_bootstrap()
    {
        Assert.True(Proceeds(Eval(Manifest(), History(noSchema: true))).Bootstrap);
        var p = Proceeds(Eval(Manifest(), History(reference: new Dictionary<string, long>())));
        Assert.True(p.Bootstrap);
        Assert.Empty(p.Warned);
    }

    [Fact]
    public void Unchanged_manifest_is_already_processed_until_stale_then_one_stale_failure_per_snapshot()
    {
        var etags = new Dictionary<string, string?> { ["greenhouse"] = "\"a\"", ["lever"] = "\"b\"" };
        var last = new SnapshotRef(Gen, new Dictionary<string, string?>(etags));

        Assert.IsType<GuardResult.AlreadyProcessed>(Eval(Manifest(), History(last: last), Gen.AddHours(36), etags));

        var stale = Eval(Manifest(), History(last: last), Gen.AddHours(36).AddMinutes(1), etags);
        Assert.Equal(Gen, Assert.IsType<GuardResult.StaleFailure>(stale).GeneratedAt);

        var again = Eval(Manifest(), History(last: last, staleFor: Gen), Gen.AddHours(50), etags);
        Assert.IsType<GuardResult.AlreadyProcessed>(again);

        // A newer snapshot that goes stale later fails once more.
        var next = Gen.AddHours(24);
        var last2 = new SnapshotRef(next, new Dictionary<string, string?>(etags));
        var stale2 = Eval(Manifest(generatedAt: next), History(last: last2, staleFor: Gen), next.AddHours(40), etags);
        Assert.Equal(next, Assert.IsType<GuardResult.StaleFailure>(stale2).GeneratedAt);
    }

    [Fact]
    public void Changed_etag_is_not_unchanged()
    {
        var last = new SnapshotRef(Gen, new Dictionary<string, string?> { ["greenhouse"] = "\"a\"", ["lever"] = "\"b\"" });
        var etags = new Dictionary<string, string?> { ["greenhouse"] = "\"a\"", ["lever"] = "\"c\"" };
        Proceeds(Eval(Manifest(), History(last: last), Gen.AddHours(100), etags));
    }

    [Fact]
    public void Uniqueness_warns_only_on_duplicates()
    {
        Assert.Null(Guard.CheckUniqueness(10, 10));
        Assert.Equal("duplicate ats_id", Guard.CheckUniqueness(10, 9));
    }

    [Fact]
    public void UsEng_slice_fails_under_half_the_mean_but_only_with_seven_runs()
    {
        int[] seven = [100, 100, 100, 100, 100, 100, 100];
        Assert.Null(Guard.CheckUsEngSlice(50, seven));
        Assert.NotNull(Guard.CheckUsEngSlice(49, seven));
        Assert.Null(Guard.CheckUsEngSlice(0, seven[..6]));
        Assert.NotNull(Guard.CheckUsEngSlice(0, seven));
    }

    [Fact]
    public void UsEng_slice_uses_the_last_seven_of_a_longer_history()
    {
        int[] history = [1000, 1000, 100, 100, 100, 100, 100, 100, 100];
        Assert.Null(Guard.CheckUsEngSlice(50, history));
    }
}
