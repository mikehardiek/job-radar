using System.Net;
using System.Text.Json;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Ingest.Listings;
using JobRadar.Tests.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Listings;

/// <summary>The listing check inside <c>run</c> and the <c>listings check</c> command. Fake HTTP only.</summary>
public sealed class ListingRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SnapA = T0.AddHours(-1);

    /// <summary>greenhouse g1 (its fixture URL has no numeric id: not checkable) and workday w1 (requisition id w1).</summary>
    private static FixtureSnapshot Snapshot() => new()
    {
        GeneratedAt = SnapA,
        Slices =
        {
            ["greenhouse"] = [new("g1")],
            ["workday"] = [new("w1", Title: "Platform Engineer", Company: "Acme Co", Slug: "acme")],
        },
        TenantStatus =
        [
            ("greenhouse", "example", "Example Co", "ok"),
            ("workday", "https://acme.wd1.myworkdayjobs.com/Careers", "Acme Co", "ok"),
        ],
    };

    private static async Task<IngestWorld> WorldAsync()
    {
        var w = new IngestWorld(T0);
        await w.SeedProfileAsync(ct: Ct);
        w.Clock.Now = SnapA.AddHours(1);
        return w;
    }

    private static ListingCheckService Listings(IngestWorld w, HttpMessageHandler http)
        => new(w.ConnectionString, http, new WorkdayLookupOptions { PerHostDelayMs = 0 }, w.Clock, ListingCheckers.All(), (_, _) => Task.CompletedTask);

    private static IngestRun NewRun(IngestWorld w, ListingCheckService listings)
        => new(new FolderStapplySource(w.SourceDir), w.Options, w.ConnectionString, w.Store, w.Clock, listings: listings);

    /// <summary>
    /// Runs snapshot A without the check, then marks the jobs interested (without a role check no job is scored into the
    /// inbox; the shortlist's jobs are checked too) and publishes snapshot B for the run under test.
    /// </summary>
    private static async Task SeedInterestedAsync(IngestWorld w, FixtureSnapshot a, params string[] atsIds)
    {
        w.Publish(a);
        Assert.Equal(0, (await w.RunAsync(ct: Ct)).ExitCode);
        await MarkInterestedAsync(w, atsIds);
        var b = a.With(a.GeneratedAt.AddDays(1));
        w.Publish(b);
        w.Clock.Now = b.GeneratedAt.AddHours(1);
    }

    private static async Task MarkInterestedAsync(IngestWorld w, params string[] atsIds)
    {
        var actions = new JobRadar.App.Actions.ActionService(w.ConnectionString, w.Clock);
        await using var db = w.Db();
        foreach (var id in atsIds)
            await actions.MarkInterestedAsync((await db.Jobs.AsNoTracking().SingleAsync(j => j.AtsId == id, Ct)).Id, Ct);
    }

    private static async Task<JsonElement> CountsAsync(IngestWorld w, long runId)
    {
        await using var db = w.Db();
        var run = await db.Runs.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        return JsonDocument.Parse(run.CountsJson!).RootElement.Clone();
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_run_that_ingests_checks_listings_and_records_the_counts()
    {
        using var w = await WorldAsync();
        await SeedInterestedAsync(w, Snapshot(), "g1", "w1");
        var http = new ListingCheckerTests.FakeHttp((_, _) => (HttpStatusCode.OK, """{"total":0,"jobPostings":[]}"""));

        var outcome = await NewRun(w, Listings(w, http)).ExecuteAsync(new RunRequest(RunValues.TriggerOnDemand), Ct);

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        // Not found by the requisition id, so also searched by the title before it counts as taken down.
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal("https://acme.wd1.myworkdayjobs.com/wday/cxs/acme/Careers/jobs", r.Url));
        var counts = (await CountsAsync(w, outcome.RunId!.Value)).GetProperty(IngestRun.ListingCheckKey);
        Assert.Equal((1, 0, 1, 0, 1), (counts.GetProperty("checked").GetInt32(), counts.GetProperty("listed").GetInt32(),
            counts.GetProperty("takenDown").GetInt32(), counts.GetProperty("unknown").GetInt32(), counts.GetProperty("notCheckable").GetInt32()));
        await using var db = w.Db();
        var check = await db.ListingChecks.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(((await db.Jobs.SingleAsync(j => j.AtsId == "w1", Ct)).Id, false), (check.JobId, check.Listed));

        // A prefilter-only run of the same snapshot does not check again.
        var again = await NewRun(w, Listings(w, http)).ExecuteAsync(new RunRequest(RunValues.TriggerOnDemand), Ct);
        Assert.Equal(RunValues.StateAlreadyProcessed, again.State);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_failing_check_never_fails_the_run()
    {
        using var w = await WorldAsync();
        await SeedInterestedAsync(w, Snapshot(), "g1", "w1");
        var http = new ListingCheckerTests.FakeHttp((_, _) => throw new InvalidOperationException("listing check exploded"));

        var outcome = await NewRun(w, Listings(w, http)).ExecuteAsync(new RunRequest(RunValues.TriggerOnDemand), Ct);

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        var counts = await CountsAsync(w, outcome.RunId!.Value);
        Assert.Contains("listing check exploded", counts.GetProperty(IngestRun.ListingCheckErrorKey).GetString());
        Assert.False(counts.TryGetProperty(IngestRun.ListingCheckKey, out _));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Listings_check_command_prints_the_summary_and_refuses_while_busy()
    {
        using var w = await WorldAsync();
        w.Publish(new FixtureSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Slices = { ["greenhouse"] = [new("c1"), new("c2", Title: "Backend Engineer")] },
            TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
        });
        var settings = new Dictionary<string, string?>
        {
            ["Ingest:SourceFolder"] = w.SourceDir,
            ["Ingest:ArchiveFolder"] = w.ArchiveDir,
            ["Ingest:DuckDbTempDirectory"] = Path.Combine(w.Root, "duckdb-tmp"),
            ["Ingest:DuckDbThreads"] = "1",
            ["Ingest:DuckDbMemoryLimit"] = "256MB",
        };
        Assert.Equal(0, TestCli.Run(settings, "run", "--connection", w.ConnectionString).Code);
        await MarkInterestedAsync(w, "c1", "c2");

        // The fixture's Greenhouse URLs carry no numeric job id: nothing is sent (tests never reach a real host).
        var (code, output, err) = TestCli.Run(settings, "listings", "check", "--max", "5", "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        Assert.Equal("listings check: 0 checked, 0 listed, 0 taken down, 0 unknown, 2 not checkable", output.Trim());

        Assert.Equal(1, TestCli.Run(settings, "listings", "check", "--max", "0", "--connection", w.ConnectionString).Code);

        await using (var held = await RunLock.TryAcquireAsync(w.ConnectionString, Ct))
        {
            Assert.NotNull(held);
            var busy = TestCli.Run(settings, "listings", "check", "--connection", w.ConnectionString);
            Assert.Equal(1, busy.Code);
            Assert.Contains(IngestRun.BusyMessage, busy.Err);
        }
    }
}
