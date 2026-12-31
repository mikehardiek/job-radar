using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests.Ingest;

/// <summary><c>jobradar run</c> through <see cref="TestCli"/>: exit codes, the run lock and the Ingest settings.</summary>
public sealed class RunCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FixtureSnapshot Snapshot() => new()
    {
        // Recent enough that the stale rule never fires against the real clock the CLI uses.
        GeneratedAt = DateTimeOffset.UtcNow.AddHours(-1),
        Slices = { ["greenhouse"] = [new("c1"), new("c2", Title: "Backend Engineer")] },
        TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
    };

    private static Dictionary<string, string?> Settings(IngestWorld w) => new()
    {
        ["Ingest:SourceFolder"] = w.SourceDir,
        ["Ingest:ArchiveFolder"] = w.ArchiveDir,
        ["Ingest:DuckDbTempDirectory"] = Path.Combine(w.Root, "duckdb-tmp"),
        ["Ingest:DuckDbThreads"] = "1",
        ["Ingest:DuckDbMemoryLimit"] = "256MB",
    };

    private static async Task<IngestWorld> WorldAsync()
    {
        var w = new IngestWorld(DateTimeOffset.UtcNow);
        await w.SeedProfileAsync(ct: Ct);
        w.Publish(Snapshot());
        return w;
    }

    [Fact]
    public void Ingest_settings_override_the_defaults()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ingest:ManifestUrl"] = "https://storage.example.test/jobs/v1/manifest.json",
            ["Ingest:StaleSnapshotHours"] = "48",
            ["Ingest:UnconfirmedCloseDays"] = "21",
            ["Ingest:ArchiveDays"] = "30",
            ["Ingest:DuckDbMemoryLimit"] = "1GB",
            ["Ingest:DuckDbThreads"] = "2",
            ["Ingest:DuckDbTempDirectory"] = @"C:\temp\duck",
            ["Ingest:HttpRetries"] = "5",
            ["Ingest:HttpTimeoutSeconds"] = "30",
            ["Ingest:SourceFolder"] = @"C:\temp\src",
            ["Ingest:ArchiveFolder"] = @"C:\temp\store",
        }).Build();

        var o = Cli.BindIngestOptions(config);
        Assert.Equal("https://storage.example.test/jobs/v1/manifest.json", o.ManifestUrl);
        Assert.Equal((48, 21, 30), (o.StaleSnapshotHours, o.UnconfirmedCloseDays, o.ArchiveDays));
        Assert.Equal(("1GB", 2, @"C:\temp\duck"), (o.DuckDbMemoryLimit, o.DuckDbThreads, o.DuckDbTempDirectory));
        Assert.Equal((5, 30), (o.HttpRetries, o.HttpTimeoutSeconds));
        Assert.Equal((@"C:\temp\src", @"C:\temp\store"), (o.SourceFolder, o.ArchiveFolder));

        var defaults = Cli.BindIngestOptions(new ConfigurationBuilder().Build());
        var fresh = new IngestOptions();
        Assert.Equal((fresh.ManifestUrl, fresh.StaleSnapshotHours, fresh.UnconfirmedCloseDays, fresh.ArchiveDays, fresh.HttpTimeoutSeconds, fresh.SourceFolder),
            (defaults.ManifestUrl, defaults.StaleSnapshotHours, defaults.UnconfirmedCloseDays, defaults.ArchiveDays, defaults.HttpTimeoutSeconds, defaults.SourceFolder));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_ingests_the_source_folder_snapshot_and_exits_0()
    {
        using var w = await WorldAsync();
        var (code, output, err) = TestCli.Run(Settings(w), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("run succeeded", output);
        await using var db = w.Db();
        Assert.Equal(2, await db.Jobs.CountAsync(Ct));
        var run = await db.Runs.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((RunValues.TriggerOnDemand, RunValues.StateSucceeded), (run.Trigger, run.State));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_held_lock_exits_1_on_demand_and_0_on_schedule()
    {
        using var w = await WorldAsync();
        await using (var held = await RunLock.TryAcquireAsync(w.ConnectionString, Ct))
        {
            Assert.NotNull(held);
            Assert.Null(await RunLock.TryAcquireAsync(w.ConnectionString, Ct));

            var onDemand = TestCli.Run(Settings(w), "run", "--trigger", "on_demand", "--connection", w.ConnectionString);
            Assert.Equal(1, onDemand.Code);
            Assert.Contains(IngestRun.BusyMessage, onDemand.Err);

            var scheduled = TestCli.Run(Settings(w), "run", "--trigger", "schedule", "--connection", w.ConnectionString);
            Assert.Equal(0, scheduled.Code);
            Assert.Contains(IngestRun.BusyMessage, scheduled.Out);
        }

        await using (var db = w.Db()) Assert.Equal(0, await db.Runs.CountAsync(Ct));
        await using var again = await RunLock.TryAcquireAsync(w.ConnectionString, Ct);
        Assert.NotNull(again); // released on dispose
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_stale_snapshot_exits_3()
    {
        using var w = await WorldAsync();
        Assert.Equal(0, TestCli.Run(Settings(w), "run", "--connection", w.ConnectionString).Code);
        // Pretend the processed snapshot is two days old: republish it with that generated_at and make the stored run
        // match it (time and ETags), so the manifest counts as unchanged and is now stale.
        var now = DateTimeOffset.UtcNow;
        var old = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero).AddHours(-48);
        w.Publish(Snapshot().With(old));
        await using (var db = w.Db())
        {
            var run = await db.Runs.SingleAsync(Ct);
            run.SnapshotGeneratedAt = old;
            var heads = await new FolderStapplySource(w.SourceDir).HeadAsync([IngestWorld.SourceHost + "greenhouse.parquet"], Ct);
            run.SliceETagsJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?> { ["greenhouse"] = heads.Values.Single().ETag });
            await db.SaveChangesAsync(Ct);
        }

        var (code, _, err) = TestCli.Run(Settings(w), "run", "--trigger", "schedule", "--connection", w.ConnectionString);
        Assert.Equal(3, code);
        Assert.Contains("stale snapshot", err);
    }

    [Fact]
    public void An_unknown_trigger_is_a_usage_error()
    {
        var (code, _, _) = TestCli.Run("run", "--trigger", "nightly", "--connection", "Server=x");
        Assert.Equal(1, code);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_malformed_ingest_setting_exits_1()
    {
        using var w = await WorldAsync();
        var settings = Settings(w);
        settings["Ingest:HttpRetries"] = "many";
        var (code, _, err) = TestCli.Run(settings, "run", "--connection", w.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains("Ingest:HttpRetries", err);
    }
}
