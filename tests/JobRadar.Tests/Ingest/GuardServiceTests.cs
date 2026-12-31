using System.Text.Json;
using JobRadar.Core.Ingest;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

public class GuardServiceTests(SqlFixture fixture) : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Gen = new(2026, 11, 20, 6, 0, 0, TimeSpan.Zero);
    private static readonly string[] AllMapped = [.. StapplyRow.MappedColumns.Keys];

    private (int Code, string Out, string Err) Cli(params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = TestCli.Run([.. args, "--connection", fixture.ConnectionString], o, e);
        return (code, o.ToString(), e.ToString());
    }

    private async Task ResetAsync()
    {
        await using var db = fixture.NewContext();
        await db.Runs.ExecuteDeleteAsync(Ct);
        await db.GuardBaselines.ExecuteDeleteAsync(Ct);
        await db.IngestStatus.ExecuteDeleteAsync(Ct);
    }

    private async Task AddRunAsync(string state, DateTimeOffset at, long greenhouse, long lever,
        string version = "2.0", string[]? columns = null, string? counts = null, string? manifestCountsJson = null)
    {
        await using var db = fixture.NewContext();
        db.Runs.Add(new RunRow
        {
            Kind = RunValues.KindNightly, Trigger = RunValues.TriggerSchedule,
            StartedAt = at, FinishedAt = at, State = state, SnapshotGeneratedAt = at,
            SliceETagsJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["greenhouse"] = "\"a\"" }),
            ManifestCountsJson = manifestCountsJson
                ?? JsonSerializer.Serialize(new Dictionary<string, long> { ["greenhouse"] = greenhouse, ["lever"] = lever }),
            SchemaVersion = version,
            SchemaColumnsJson = JsonSerializer.Serialize(columns ?? AllMapped),
            CountsJson = counts,
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<GuardResult> EvalAsync(SnapshotManifest m)
    {
        await using var db = fixture.NewContext();
        var h = await GuardService.LoadHistoryAsync(db, Ct);
        return Guard.Evaluate(new GuardInput(m, new Dictionary<string, string?>(), ["greenhouse", "lever"], h, DateTimeOffset.UtcNow, 36));
    }

    private static SnapshotManifest Manifest(long greenhouse, long lever, DateTimeOffset gen)
        => new(gen, "2.0", AllMapped, new HashSet<string>(),
            new Dictionary<string, SliceInfo>
            {
                ["greenhouse"] = new("greenhouse", "u", "h", 1, greenhouse),
                ["lever"] = new("lever", "u", "h", 1, lever),
            },
            new SliceInfo("tenant_status", "u", "h", 1, 1));

    [Fact, Trait("Category", "Integration")]
    public async Task Empty_database_is_bootstrap()
    {
        await ResetAsync();
        var r = await EvalAsync(Manifest(100, 100, Gen));
        Assert.True(Assert.IsType<GuardResult.Proceed>(r).Bootstrap);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Last_succeeded_run_is_the_reference()
    {
        await ResetAsync();
        await AddRunAsync(RunValues.StateSucceeded, Gen.AddDays(-2), 1000, 500);
        var ok = await EvalAsync(Manifest(1000, 500, Gen));
        Assert.False(Assert.IsType<GuardResult.Proceed>(ok).Bootstrap);
        var warned = Assert.IsType<GuardResult.Proceed>(await EvalAsync(Manifest(1000, 100, Gen)));
        Assert.Contains("lever", warned.Warned.Keys);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Accept_source_clears_a_30_percent_warning()
    {
        await ResetAsync();
        await AddRunAsync(RunValues.StateSucceeded, Gen.AddDays(-2), 1000, 500);
        await AddRunAsync(RunValues.StateFailed, Gen.AddDays(-1), 1000, 100);
        Assert.Contains("lever", Assert.IsType<GuardResult.Proceed>(await EvalAsync(Manifest(1000, 100, Gen))).Warned.Keys);

        var (code, o, _) = Cli("guard", "accept", "lever");
        Assert.Equal(0, code);
        Assert.Contains("accepted lever", o);
        Assert.Empty(Assert.IsType<GuardResult.Proceed>(await EvalAsync(Manifest(1000, 100, Gen))).Warned);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Accept_total_clears_a_20_percent_failure()
    {
        await ResetAsync();
        await AddRunAsync(RunValues.StateSucceeded, Gen.AddDays(-2), 1000, 1000);
        await AddRunAsync(RunValues.StateFailed, Gen.AddDays(-1), 790, 790);
        Assert.IsType<GuardResult.Fail>(await EvalAsync(Manifest(790, 790, Gen)));

        Assert.Equal(0, Cli("guard", "accept", "total").Code);
        Assert.IsType<GuardResult.Proceed>(await EvalAsync(Manifest(790, 790, Gen)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Accept_schema_refuses_a_missing_mapped_column_and_stores_nothing()
    {
        await ResetAsync();
        string[] cols = [.. AllMapped.Where(c => c != "raw")];
        await AddRunAsync(RunValues.StateFailed, Gen, 100, 100, version: "2.1", columns: cols);

        var (code, _, err) = Cli("guard", "accept", "schema");
        Assert.Equal(1, code);
        Assert.Contains("a mapped column is missing (raw); update the column mapping in code first", err);
        await using var db = fixture.NewContext();
        Assert.Empty(await db.GuardBaselines.ToListAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Accept_schema_clears_the_additive_change_warnings()
    {
        await ResetAsync();
        string[] cols = [.. AllMapped, "brand_new"];
        await AddRunAsync(RunValues.StateSucceeded, Gen.AddDays(-2), 100, 100);
        await AddRunAsync(RunValues.StateFailed, Gen.AddDays(-1), 100, 100, version: "2.1", columns: cols);
        var m = Manifest(100, 100, Gen) with { SchemaVersion = "2.1", SchemaColumns = cols };

        Assert.NotEmpty(Assert.IsType<GuardResult.Proceed>(await EvalAsync(m)).SchemaWarnings);
        Assert.Equal(0, Cli("guard", "accept", "schema").Code);
        Assert.Empty(Assert.IsType<GuardResult.Proceed>(await EvalAsync(m)).SchemaWarnings);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Accept_total_with_malformed_counts_exits_1_and_stores_nothing()
    {
        await ResetAsync();
        await AddRunAsync(RunValues.StateFailed, Gen, 0, 0, manifestCountsJson: "not json");
        var (code, _, _) = Cli("guard", "accept", "total");
        Assert.Equal(1, code);
        await using var db = fixture.NewContext();
        Assert.Empty(await db.GuardBaselines.ToListAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Accept_source_absent_from_the_latest_manifest_exits_1()
    {
        await ResetAsync();
        await AddRunAsync(RunValues.StateFailed, Gen, 0, 0, manifestCountsJson: "{\"greenhouse\":5}");
        Assert.Equal(1, Cli("guard", "accept", "lever").Code);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_lasting_us_eng_drop_fails_until_accept_us_eng_then_passes()
    {
        await ResetAsync();
        var past = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 7; i++)
            await AddRunAsync(RunValues.StateSucceeded, past.AddDays(i), 1, 1, counts: $"{{\"{GuardService.UsEngCountKey}\":100}}");

        await using (var db = fixture.NewContext())
        {
            var h = await GuardService.LoadHistoryAsync(db, Ct);
            Assert.NotNull(Guard.CheckUsEngSlice(10, h.UsEngHistory));
        }

        Assert.Equal(0, Cli("guard", "accept", "us-eng").Code);
        await using (var db = fixture.NewContext())
        {
            Assert.Single(await db.GuardBaselines.Where(b => b.Kind == GuardBaselineKind.UsEng).ToListAsync(Ct));
            var h = await GuardService.LoadHistoryAsync(db, Ct);
            Assert.Empty(h.UsEngHistory);
            Assert.Null(Guard.CheckUsEngSlice(10, h.UsEngHistory));
        }

        // Runs after the acceptance rebuild the history; the check returns once 7 exist.
        var after = DateTimeOffset.UtcNow.AddMinutes(5);
        for (var i = 0; i < 7; i++)
            await AddRunAsync(RunValues.StateSucceeded, after.AddMinutes(i), 1, 1, counts: $"{{\"{GuardService.UsEngCountKey}\":10}}");
        await using (var db = fixture.NewContext())
        {
            var h = await GuardService.LoadHistoryAsync(db, Ct);
            Assert.Equal(7, h.UsEngHistory.Count);
            Assert.Null(Guard.CheckUsEngSlice(10, h.UsEngHistory));
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_succeeded_run_without_the_survivor_key_is_left_out_of_the_us_eng_history()
    {
        await ResetAsync();
        for (var i = 0; i < 7; i++)
            await AddRunAsync(RunValues.StateSucceeded, Gen.AddDays(i), 1, 1,
                counts: i == 3 ? "{}" : $"{{\"{GuardService.UsEngCountKey}\":100}}");
        await using var db = fixture.NewContext();
        Assert.Equal(6, (await GuardService.LoadHistoryAsync(db, Ct)).UsEngHistory.Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_later_succeeded_run_supersedes_an_older_baseline_and_a_later_baseline_supersedes_an_older_run()
    {
        await ResetAsync();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var db = fixture.NewContext())
        {
            db.GuardBaselines.Add(new GuardBaselineRow { Kind = GuardBaselineKind.Source, Source = "lever", RowCount = 900, AcceptedAt = t0 });
            db.GuardBaselines.Add(new GuardBaselineRow
            {
                Kind = GuardBaselineKind.Schema, SchemaVersion = "1.0", SchemaColumnsJson = "[\"ats_id\"]", AcceptedAt = t0,
            });
            await db.SaveChangesAsync(Ct);
        }

        await AddRunAsync(RunValues.StateSucceeded, t0.AddDays(1), 1000, 500, version: "2.0");
        await using (var db = fixture.NewContext())
        {
            var h = await GuardService.LoadHistoryAsync(db, Ct);
            Assert.Equal(500, h.SourceReference["lever"]);
            Assert.Equal("2.0", h.AcceptedSchema!.Version);

            db.GuardBaselines.Add(new GuardBaselineRow { Kind = GuardBaselineKind.Source, Source = "lever", RowCount = 321, AcceptedAt = t0.AddDays(2) });
            db.GuardBaselines.Add(new GuardBaselineRow
            {
                Kind = GuardBaselineKind.Schema, SchemaVersion = "3.0", SchemaColumnsJson = "[\"ats_id\"]", AcceptedAt = t0.AddDays(2),
            });
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = fixture.NewContext())
        {
            var h = await GuardService.LoadHistoryAsync(db, Ct);
            Assert.Equal(321, h.SourceReference["lever"]);
            Assert.Equal(1000, h.SourceReference["greenhouse"]);
            Assert.Equal("3.0", h.AcceptedSchema!.Version);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stale_failure_is_once_per_snapshot_with_the_status_row_loaded_from_sql()
    {
        await ResetAsync();
        await AddRunAsync(RunValues.StateSucceeded, Gen, 10, 10);
        var m = Manifest(10, 10, Gen);
        var etags = new Dictionary<string, string?> { ["greenhouse"] = "\"a\"" };
        var now = Gen.AddHours(40);

        async Task<GuardResult> EvalNowAsync()
        {
            await using var db = fixture.NewContext();
            var h = await GuardService.LoadHistoryAsync(db, Ct);
            return Guard.Evaluate(new GuardInput(m, etags, ["greenhouse", "lever"], h, now, 36));
        }

        Assert.IsType<GuardResult.StaleFailure>(await EvalNowAsync());

        await using (var db = fixture.NewContext())
        {
            db.IngestStatus.Add(new IngestStatusRow { Id = 1, LastStaleFailureFor = Gen });
            await db.SaveChangesAsync(Ct);
        }

        Assert.IsType<GuardResult.AlreadyProcessed>(await EvalNowAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unknown_source_exits_1_and_stores_nothing()
    {
        await ResetAsync();
        await AddRunAsync(RunValues.StateFailed, Gen, 10, 10);
        var (code, _, err) = Cli("guard", "accept", "nosuch");
        Assert.Equal(1, code);
        Assert.Contains("nosuch", err);
        await using var db = fixture.NewContext();
        Assert.Empty(await db.GuardBaselines.ToListAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Accept_without_any_run_exits_1()
    {
        await ResetAsync();
        Assert.Equal(1, Cli("guard", "accept", "total").Code);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Status_prints_references_and_last_decision()
    {
        await ResetAsync();
        await AddRunAsync(RunValues.StateSucceeded, Gen, 1234, 55);
        var (code, o, _) = Cli("guard", "status");
        Assert.Equal(0, code);
        Assert.Contains("greenhouse: 1234", o);
        Assert.Contains("lever: 55", o);
        Assert.Contains("Last decision: succeeded", o);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task UsEng_history_comes_from_succeeded_runs_oldest_first_capped_at_seven()
    {
        await ResetAsync();
        for (var i = 0; i < 9; i++)
            await AddRunAsync(RunValues.StateSucceeded, Gen.AddDays(i), 1, 1, counts: $"{{\"{GuardService.UsEngCountKey}\":{i}}}");
        await using var db = fixture.NewContext();
        var h = await GuardService.LoadHistoryAsync(db, Ct);
        Assert.Equal([2, 3, 4, 5, 6, 7, 8], h.UsEngHistory);
    }
}
