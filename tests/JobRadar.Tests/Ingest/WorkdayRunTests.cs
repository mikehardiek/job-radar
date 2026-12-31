using System.Net;
using System.Text;
using System.Text.Json;
using JobRadar.Core.Workday;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests.Ingest;

/// <summary>
/// The Workday lookup inside a run (<see cref="IngestRun"/> with a <see cref="WorkdayLookupService"/>), the
/// <c>workday lookup</c> pass and the gone flag. Fake HTTP only: no test reaches a real Workday host.
/// </summary>
public sealed class WorkdayRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SnapA = T0.AddHours(-1);

    private const string IndiaOnly = """{"jobPostingInfo": {"location": "Pune, India", "additionalLocations": ["Bangalore, India"]}}""";

    /// <summary>
    /// greenhouse g1, g2 kept; workday w1 ("2 Locations", kept as cannot tell until the lookup) and w2 (US remote, kept).
    /// w1 and w2 have different titles so they never share a provisional group.
    /// </summary>
    private static FixtureSnapshot Snapshot() => new()
    {
        GeneratedAt = SnapA,
        Slices =
        {
            ["greenhouse"] = [new("g1"), new("g2", Title: "Backend Engineer")],
            ["workday"] =
            [
                new("w1", Company: "Acme Co", Slug: "acme", Location: "2 Locations", CountryIso: null, Workplace: null),
                new("w2", Title: "Platform Engineer", Company: "Acme Co", Slug: "acme"),
            ],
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

    private static WorkdayLookupService Lookup(IngestWorld w, FakeWorkday http)
        => new(w.ConnectionString, http, new WorkdayLookupOptions { PerHostDelayMs = 0 }, w.Clock, (_, _) => Task.CompletedTask);

    private static async Task<VerdictRow> VerdictAsync(IngestWorld w, string atsId)
    {
        await using var db = w.Db();
        var id = (await db.Jobs.AsNoTracking().SingleAsync(j => j.AtsId == atsId, Ct)).Id;
        return await db.Verdicts.AsNoTracking().SingleAsync(v => v.JobId == id, Ct);
    }

    private static async Task<RunRow> RunRowAsync(IngestWorld w, long id)
    {
        await using var db = w.Db();
        return await db.Runs.AsNoTracking().SingleAsync(r => r.Id == id, Ct);
    }

    private static JsonElement Counts(RunRow run) => JsonDocument.Parse(run.CountsJson!).RootElement.Clone();

    [Fact, Trait("Category", "Integration")]
    public async Task Successful_run_looks_up_and_reprefilters()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());
        var http = new FakeWorkday { Respond = _ => (HttpStatusCode.OK, IndiaOnly) };

        var outcome = await w.NewRun(lookup: Lookup(w, http)).ExecuteAsync(new RunRequest(RunValues.TriggerOnDemand), Ct);

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        Assert.Single(http.Requests);
        Assert.Contains("acme.wd1.myworkdayjobs.com/wday/cxs/acme/Careers/job/City/Engineer_w1", http.Requests[0]);
        var v = await VerdictAsync(w, "w1");
        Assert.Equal((VerdictValues.StateRemoved, "location"), (v.State, v.RemovedBy));
        Assert.Equal("non-US location: Pune, India; Bangalore, India", v.RemovedReason);
        Assert.Equal(VerdictValues.StateNotScreened, (await VerdictAsync(w, "w2")).State);

        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        var counts = Counts(run);
        var lookup = counts.GetProperty("workdayLookup");
        Assert.Equal((1, 1, 0, 0), (lookup.GetProperty("selected").GetInt32(), lookup.GetProperty("ok").GetInt32(),
            lookup.GetProperty("gone").GetInt32(), lookup.GetProperty("failed").GetInt32()));
        var after = counts.GetProperty("prefilterAfterLookup");
        Assert.Equal(1, after.GetProperty("removedBy").GetProperty("location").GetInt32());
        Assert.False(counts.TryGetProperty("workdayLookupError", out _));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Us_eng_count_is_recorded_after_the_lookup_pass()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());
        var http = new FakeWorkday { Respond = _ => (HttpStatusCode.OK, IndiaOnly) };

        var outcome = await w.NewRun(lookup: Lookup(w, http)).ExecuteAsync(new RunRequest(RunValues.TriggerOnDemand), Ct);

        var counts = Counts(await RunRowAsync(w, outcome.RunId!.Value));
        // Before the lookup: greenhouse 2, workday 2. After it: w1 is removed.
        Assert.Equal(3, counts.GetProperty(GuardService.UsEngCountKey).GetInt32());
        var bySource = counts.GetProperty(GuardService.UsEngBySourceKey);
        Assert.Equal((2, 1), (bySource.GetProperty("greenhouse").GetInt32(), bySource.GetProperty("workday").GetInt32()));
        // The first prefilter pass is kept as it was.
        Assert.Equal(4, counts.GetProperty("prefilter").GetProperty("survivors").GetInt32());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lookup_failure_keeps_the_run_succeeded()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());
        var http = new FakeWorkday { Throw = _ => new InvalidOperationException("lookup exploded") };

        var outcome = await w.NewRun(lookup: Lookup(w, http)).ExecuteAsync(new RunRequest(RunValues.TriggerOnDemand), Ct);

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        var counts = Counts(run);
        Assert.Contains("lookup exploded", counts.GetProperty("workdayLookupError").GetString());
        Assert.Equal(4, counts.GetProperty(GuardService.UsEngCountKey).GetInt32());
        Assert.Equal(VerdictValues.StateNotScreened, (await VerdictAsync(w, "w1")).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Prefilter_only_run_also_looks_up()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());
        Assert.Equal(RunValues.StateSucceeded, (await w.RunAsync(ct: Ct)).State);
        Assert.Equal(VerdictValues.StateNotScreened, (await VerdictAsync(w, "w1")).State);
        var http = new FakeWorkday { Respond = _ => (HttpStatusCode.OK, IndiaOnly) };

        var outcome = await w.NewRun(lookup: Lookup(w, http)).ExecuteAsync(new RunRequest(RunValues.TriggerOnDemand), Ct);

        Assert.Equal((0, RunValues.StateAlreadyProcessed), (outcome.ExitCode, outcome.State));
        Assert.Single(http.Requests);
        Assert.Equal((VerdictValues.StateRemoved, "location"), ((await VerdictAsync(w, "w1")).State, (await VerdictAsync(w, "w1")).RemovedBy));
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateAlreadyProcessed, run.State);
        var counts = Counts(run);
        Assert.Equal(1, counts.GetProperty("workdayLookup").GetProperty("ok").GetInt32());
        Assert.Equal(1, counts.GetProperty("prefilterAfterLookup").GetProperty("removedBy").GetProperty("location").GetInt32());
        Assert.True(counts.TryGetProperty("prefilter", out _));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_lookup_keeps_ingest_filter_removals()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());
        Assert.Equal(RunValues.StateSucceeded, (await w.RunAsync(ct: Ct)).State);
        // The next snapshot keeps g2 in its slice under a title the ingest filter drops: removed by ingest_filter.
        var next = Snapshot().With(SnapA.AddDays(1), s => s.Slices["greenhouse"][1] = new("g2", Title: "Account Executive"));
        w.Publish(next);
        w.Clock.Now = next.GeneratedAt.AddHours(1);
        Assert.Equal(RunValues.StateSucceeded, (await w.RunAsync(ct: Ct)).State);
        Assert.Equal("ingest_filter", (await VerdictAsync(w, "g2")).RemovedBy);
        var http = new FakeWorkday { Respond = _ => (HttpStatusCode.OK, IndiaOnly) };

        var outcome = await w.NewRun(lookup: Lookup(w, http)).LookupAndPrefilterAsync(100, Ct);

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        var g2 = await VerdictAsync(w, "g2");
        Assert.Equal((VerdictValues.StateRemoved, "ingest_filter"), (g2.State, g2.RemovedBy));
        Assert.Equal("location", (await VerdictAsync(w, "w1")).RemovedBy);
        Assert.Equal(VerdictValues.StateNotScreened, (await VerdictAsync(w, "g1")).State);

        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal((RunValues.KindOnDemand, RunValues.TriggerOnDemand, RunValues.StateSucceeded), (run.Kind, run.Trigger, run.State));
        Assert.Null(run.SnapshotGeneratedAt);   // never part of the guard history
        var counts = Counts(run);
        Assert.Equal(1, counts.GetProperty("workdayLookup").GetProperty("ok").GetInt32());
        Assert.Equal(1, counts.GetProperty("prefilterAfterLookup").GetProperty("removedBy").GetProperty("ingest_filter").GetInt32());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_lookup_honours_max_and_exits_1_while_a_run_holds_the_lock()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());
        Assert.Equal(RunValues.StateSucceeded, (await w.RunAsync(ct: Ct)).State);
        var http = new FakeWorkday { Respond = _ => (HttpStatusCode.OK, IndiaOnly) };
        int runs;
        await using (var db = w.Db()) runs = await db.Runs.CountAsync(Ct);

        await using (var held = await RunLock.TryAcquireAsync(w.ConnectionString, Ct))
        {
            Assert.NotNull(held);
            var busy = await w.NewRun(lookup: Lookup(w, http)).LookupAndPrefilterAsync(100, Ct);
            Assert.Equal((IngestRun.ExitUsage, IngestRun.BusyMessage), (busy.ExitCode, busy.Message));
        }
        Assert.Empty(http.Requests);
        await using (var db = w.Db()) Assert.Equal(runs, await db.Runs.CountAsync(Ct));

        var none = await w.NewRun(lookup: Lookup(w, http)).LookupAndPrefilterAsync(0, Ct);
        Assert.Equal(0, none.ExitCode);
        Assert.Empty(http.Requests);
        Assert.Equal(VerdictValues.StateNotScreened, (await VerdictAsync(w, "w1")).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lookup_is_off_without_a_service()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());

        var outcome = await w.RunAsync(ct: Ct);

        Assert.Equal(RunValues.StateSucceeded, outcome.State);
        await using var db = w.Db();
        Assert.Equal(0, await db.WorkdayDetails.CountAsync(Ct));
        var counts = Counts(await RunRowAsync(w, outcome.RunId!.Value));
        Assert.False(counts.TryGetProperty("workdayLookup", out _));
        Assert.False(counts.TryGetProperty("prefilterAfterLookup", out _));
        Assert.Equal(VerdictValues.StateNotScreened, (await VerdictAsync(w, "w1")).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Gone_detail_flags_the_job()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());
        Assert.Equal(RunValues.StateSucceeded, (await w.RunAsync(ct: Ct)).State);
        await using (var db = w.Db())
        {
            var id = (await db.Jobs.SingleAsync(j => j.AtsId == "w1", Ct)).Id;
            db.WorkdayDetails.Add(new WorkdayDetailRow
            {
                JobId = id, Status = WorkdayDetailStatus.Gone, HttpStatus = 404, LocationsJson = "[]",
                SourceLocation = "2 Locations", Attempts = 2, NotFoundCount = 2, FetchedAt = w.Clock.Now,
            });
            await db.SaveChangesAsync(Ct);
        }

        // An on-demand run on the processed snapshot re-runs the prefilter (no lookup service).
        Assert.Equal(RunValues.StateAlreadyProcessed, (await w.RunAsync(ct: Ct)).State);

        var v = await VerdictAsync(w, "w1");
        Assert.Equal(VerdictValues.StateNotScreened, v.State);
        var flags = JsonSerializer.Deserialize<List<string>>(v.PrefilterFlagsJson!)!;
        Assert.Contains(WorkdayOverlay.PostingNotFoundFlag, flags);
        Assert.Equal("workday posting not found", WorkdayOverlay.PostingNotFoundFlag);
        Assert.DoesNotContain(WorkdayOverlay.PostingNotFoundFlag, JsonSerializer.Deserialize<List<string>>((await VerdictAsync(w, "w2")).PrefilterFlagsJson!)!);
    }

    [Fact]
    public void Workday_settings_override_the_defaults()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WorkdayLookup:Enabled"] = "false",
            ["WorkdayLookup:MaxPerRun"] = "300",
            ["WorkdayLookup:MaxPerHost"] = "40",
            ["WorkdayLookup:PerHostDelayMs"] = "1500",
            ["WorkdayLookup:MaxParallelHosts"] = "2",
            ["WorkdayLookup:TimeoutSeconds"] = "10",
            ["WorkdayLookup:TimeBudgetMinutes"] = "30",
            ["WorkdayLookup:RetryAfterDays"] = "5",
            ["WorkdayLookup:MaxAttempts"] = "4",
            ["WorkdayLookup:UserAgent"] = "Example/1.0",
        }).Build();

        var o = Cli.BindWorkdayOptions(config);
        Assert.False(o.Enabled);
        Assert.Equal((300, 40, 1500, 2), (o.MaxPerRun, o.MaxPerHost, o.PerHostDelayMs, o.MaxParallelHosts));
        Assert.Equal((10, 30, 5, 4, "Example/1.0"), (o.TimeoutSeconds, o.TimeBudgetMinutes, o.RetryAfterDays, o.MaxAttempts, o.UserAgent));

        var defaults = Cli.BindWorkdayOptions(new ConfigurationBuilder().Build());
        var fresh = new WorkdayLookupOptions();
        Assert.Equal((fresh.Enabled, fresh.MaxPerRun, fresh.MaxPerHost, fresh.PerHostDelayMs, fresh.UserAgent),
            (defaults.Enabled, defaults.MaxPerRun, defaults.MaxPerHost, defaults.PerHostDelayMs, defaults.UserAgent));

        Assert.Throws<FormatException>(() => Cli.BindWorkdayOptions(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["WorkdayLookup:Enabled"] = "maybe" }).Build()));
        Assert.Throws<FormatException>(() => Cli.BindWorkdayOptions(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["WorkdayLookup:MaxPerRun"] = "many" }).Build()));
    }

    [Theory]
    [InlineData("MaxPerRun", "0")]
    [InlineData("MaxPerHost", "0")]
    [InlineData("MaxParallelHosts", "0")]
    [InlineData("TimeoutSeconds", "0")]
    [InlineData("TimeBudgetMinutes", "-1")]
    [InlineData("MaxAttempts", "0")]
    [InlineData("PerHostDelayMs", "-1")]
    [InlineData("RetryAfterDays", "-5")]
    public void Out_of_range_workday_settings_are_rejected(string key, string value)
    {
        var ex = Assert.Throws<FormatException>(() => Cli.BindWorkdayOptions(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["WorkdayLookup:" + key] = value }).Build()));
        Assert.Contains("WorkdayLookup:" + key, ex.Message);
        Assert.Contains("at least", ex.Message);
    }

    [Fact]
    public void Zero_delay_and_zero_retry_days_are_accepted()
    {
        var o = Cli.BindWorkdayOptions(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WorkdayLookup:PerHostDelayMs"] = "0",
            ["WorkdayLookup:RetryAfterDays"] = "0",
        }).Build());
        Assert.Equal((0, 0), (o.PerHostDelayMs, o.RetryAfterDays));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Workday_lookup_command_runs_the_pass_and_reports_disabled_and_bad_max()
    {
        using var w = await WorldAsync();
        // No Workday job to look up: the CLI's lookup sends no request (tests never reach a real host).
        w.Publish(new FixtureSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Slices = { ["greenhouse"] = [new("c1")] },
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

        var (code, output, err) = TestCli.Run(settings, "workday", "lookup", "--max", "5", "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        Assert.Contains("workday lookup succeeded", output);
        Assert.Contains("selected 0", output);

        var badMax = TestCli.Run(settings, "workday", "lookup", "--max", "0", "--connection", w.ConnectionString);
        Assert.Equal(1, badMax.Code);

        var disabled = TestCli.Run(new Dictionary<string, string?>(settings) { ["WorkdayLookup:Enabled"] = "false" },
            "workday", "lookup", "--connection", w.ConnectionString);
        Assert.Equal(1, disabled.Code);
        Assert.Contains("disabled", disabled.Err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_step_runs_under_the_lock_before_each_lookup_pass()
    {
        using var w = await WorldAsync();
        w.Publish(Snapshot());
        var calls = new List<string>();
        var problems = new List<string>();
        var http = new FakeWorkday { Respond = _ => (HttpStatusCode.OK, IndiaOnly) };

        // Stage B, then the pass after the lookup (it fetched a job).
        var outcome = await w.NewRun(lookup: Lookup(w, http), recheck: w.ProbingRecheck(calls, problems))
            .ExecuteAsync(new RunRequest(RunValues.TriggerOnDemand), Ct);
        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        Assert.Equal(2, calls.Count);

        // workday lookup: one pass after the lookup, even when nothing is left to look up.
        Assert.Equal(0, (await w.NewRun(lookup: Lookup(w, http), recheck: w.ProbingRecheck(calls, problems)).LookupAndPrefilterAsync(10, Ct)).ExitCode);
        Assert.Equal(3, calls.Count);
        Assert.Empty(problems);
    }

    /// <summary>A fake Workday host. With no <see cref="Respond"/>, any request throws (no test may call it by accident).</summary>
    private sealed class FakeWorkday : HttpMessageHandler
    {
        private readonly List<string> _requests = [];

        public Func<HttpRequestMessage, (HttpStatusCode Status, string Body)>? Respond { get; init; }
        public Func<HttpRequestMessage, Exception>? Throw { get; init; }

        public List<string> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_requests) _requests.Add(request.RequestUri!.ToString());
            if (Throw is { } t) throw t(request);
            if (Respond is null) throw new InvalidOperationException("unexpected Workday request");
            var (status, body) = Respond(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
