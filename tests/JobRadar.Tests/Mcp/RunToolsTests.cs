using System.ComponentModel;
using System.Text.Json;
using JobRadar.App.Runs;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using JobRadar.Tests.Runs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>
/// <c>start_run</c> and <c>run_status</c> over this class's own fixture database. The worker is an empty file in a temp app
/// folder and the process start is a fake, so no test runs the worker. The clock starts Thursday 2026-12-10 15:00 UTC, 09:00 local.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private const string TodayText = "2026-12-10 (Thursday)";
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    private readonly string _appDir = Path.Combine(Path.GetTempPath(), $"jr-mcp-runs-{Guid.NewGuid():N}");
    private readonly MovableClock _time = new(Start);
    private readonly FakeRunStarter _starter = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RunInstall Install => new(Path.Combine(_appDir, "worker", "jobradar.exe"), Path.Combine(_appDir, "logs"));

    private RunStarter Starter(IRunProcessStarter? starter = null, string? workerConnection = "use-fixture")
        => new(db.ConnectionString, Install, () => workerConnection == "use-fixture" ? db.ConnectionString : workerConnection, starter ?? _starter, _time);

    private RunTools Tools(RunStarter? starter = null, string? connection = "use-fixture")
        => new(starter ?? Starter(), new RunHistory(db.ConnectionString),
            new DatabaseGate(connection == "use-fixture" ? db.ConnectionString : connection, _time), _time, NullLogger<RunTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_appDir, "worker"));
        await File.WriteAllBytesAsync(Install.WorkerExe, [], Ct);
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Runs;", Ct);
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_appDir, recursive: true);
        return ValueTask.CompletedTask;
    }

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    private async Task<List<ChangeLogRow>> StartRowsAsync()
    {
        await using var context = db.NewContext();
        return await context.ChangeLog.AsNoTracking().Where(r => r.Tool == "start_run").ToListAsync(Ct);
    }

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);

        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.StartRun(Ct)));
        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.RunStatus(Ct)));
        Assert.Empty(_starter.Starts);
    }

    [Fact]
    public async Task Start_runs_the_installed_worker_with_fixed_arguments()
    {
        var result = await Tools().StartRun(Ct);

        var start = Assert.Single(_starter.Starts);
        Assert.Equal(Install.WorkerExe, start.FileName);
        Assert.Equal("run --trigger on_demand", start.Arguments);
        Assert.Equal(Path.Combine(_appDir, "worker"), start.WorkingDirectory);
        Assert.Equal(Path.Combine(_appDir, "logs"), Path.GetDirectoryName(start.LogPath));
        Assert.Equal("run-now-20261210-090000.log", Path.GetFileName(start.LogPath));

        Assert.Equal(TodayText, result.Today);
        Assert.Equal("2026-12-10 09:00", result.StartedAt);
        Assert.Equal("run-now-20261210-090000.log", result.LogFile);

        var row = Assert.Single(await StartRowsAsync());
        Assert.Equal(Start, row.At);
        Assert.Null(row.UndoWith);
        Assert.Null(row.ApplicationId);
        Assert.Null(row.PreviousJson);
        Assert.Contains("run-now-20261210-090000.log", row.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_is_refused_while_the_run_lock_is_held()
    {
        await using var held = await RunLock.TryAcquireAsync(db.ConnectionString, Ct);
        Assert.NotNull(held);

        Assert.Equal("A run is in progress; call run_status. Nothing was started.", await RefusedAsync(() => Tools().StartRun(Ct)));

        Assert.Empty(_starter.Starts);
        Assert.Empty(await StartRowsAsync());
        // The lock is still the test's: no other session can take it.
        await using var other = await RunLock.TryAcquireAsync(db.ConnectionString, Ct);
        Assert.Null(other);
    }

    [Fact]
    public async Task Cooldown_is_shared_between_starters()
    {
        // Two connector processes (Claude Desktop and Claude Code), each with its own starter, on one database.
        var desktopStarts = new FakeRunStarter();
        var codeStarts = new FakeRunStarter();
        var desktop = Tools(Starter(desktopStarts));
        var code = Tools(Starter(codeStarts));

        await desktop.StartRun(Ct);
        _time.Advance(TimeSpan.FromMinutes(9));

        Assert.Equal("A run was started at 09:00; start another after 09:10.", await RefusedAsync(() => code.StartRun(Ct)));
        Assert.Empty(codeStarts.Starts);
        Assert.Single(await StartRowsAsync());

        _time.Advance(TimeSpan.FromMinutes(1));
        var second = await code.StartRun(Ct);

        Assert.Equal("2026-12-10 09:10", second.StartedAt);
        Assert.Single(codeStarts.Starts);
        Assert.Single(desktopStarts.Starts);
        Assert.Equal(2, (await StartRowsAsync()).Count);
    }

    [Fact]
    public async Task Cooldown_counts_start_run_rows_whatever_tool_name_a_caller_passes()
    {
        await Tools().StartRun(Ct);
        _time.Advance(TimeSpan.FromMinutes(1));

        var ex = await Assert.ThrowsAsync<JobRadar.App.Applications.TrackerRuleException>(() => Starter().StartAsync("other_caller", Ct));

        Assert.Equal("A run was started at 09:00; start another after 09:10.", ex.Message);
        Assert.Single(_starter.Starts);
    }

    [Fact]
    public async Task Start_is_refused_when_the_worker_uses_another_database()
    {
        var target = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.ConnectionString);
        var other = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.ConnectionString) { InitialCatalog = "InventedOtherDb" };

        var message = await RefusedAsync(() => Tools(Starter(workerConnection: other.ConnectionString)).StartRun(Ct));

        Assert.Equal(
            $"The installed worker is set up for a different database than the connector (worker: InventedOtherDb on {target.DataSource}; "
            + $"connector: {target.InitialCatalog} on {target.DataSource}). Fix ConnectionStrings:JobRadar in the worker's settings; nothing was started.",
            message);
        Assert.Contains("worker: (none) on (none);", await RefusedAsync(() => Tools(Starter(workerConnection: null)).StartRun(Ct)), StringComparison.Ordinal);
        Assert.Empty(_starter.Starts);
        Assert.Empty(await StartRowsAsync());
    }

    [Fact]
    public async Task Start_is_refused_when_the_worker_is_missing()
    {
        File.Delete(Install.WorkerExe);

        Assert.Equal(
            $"The worker is not installed at {Install.WorkerExe}. Run scripts/publish.ps1; nothing was started.",
            await RefusedAsync(() => Tools().StartRun(Ct)));
        Assert.Empty(_starter.Starts);
        Assert.Empty(await StartRowsAsync());
    }

    [Fact]
    public async Task A_failed_start_leaves_no_log_row()
    {
        var message = await RefusedAsync(() => Tools(Starter(new ThrowingStarter())).StartRun(Ct));

        Assert.StartsWith("The worker could not be started: ", message, StringComparison.Ordinal);
        Assert.Empty(await StartRowsAsync());

        // No cooldown either: a working start goes ahead at once.
        await Tools().StartRun(Ct);
        Assert.Single(_starter.Starts);
    }

    [Theory]
    [InlineData("Server=(localdb)\\MSSQLLocalDB;Database=Invented", "server=(LocalDB)\\mssqllocaldb;Initial Catalog=invented;Trusted_Connection=True", true)]
    [InlineData("Server=a;Database=One", "Server=a;Database=Two", false)]
    [InlineData("Server=a;Database=One", "Server=b;Database=One", false)]
    [InlineData("Server=a;Database=One", null, false)]
    [InlineData("Server=a;Database=One", "  ", false)]
    [InlineData("Server=a;Database=One", "not a connection string", false)]
    [InlineData(null, null, false)]
    public void Same_database_compares_server_and_database_ignoring_case(string? a, string? b, bool same)
    {
        Assert.Equal(same, RunStarter.SameDatabase(a, b));
        Assert.Equal(same, RunStarter.SameDatabase(b, a));
    }

    [Fact]
    public async Task Run_status_lists_the_latest_runs_in_local_time_and_ignores_a_stale_running_row()
    {
        await using (var context = db.NewContext())
        {
            for (var i = 1; i <= 6; i++)
            {
                context.Runs.Add(Run(Start.AddDays(-i), RunValues.StateSucceeded, finished: Start.AddDays(-i).AddMinutes(20), counts: $$"""{"kept":{{i}}}"""));
            }

            // A row left running by a crashed worker: display only.
            context.Runs.Add(Run(Start.AddHours(-2), RunValues.StateRunning, error: new string('e', 600)));
            await context.SaveChangesAsync(Ct);
        }

        var status = await Tools().RunStatus(Ct);

        Assert.Equal(TodayText, status.Today);
        Assert.False(status.InProgress);
        Assert.Null(status.LastConnectorStart);
        Assert.Equal(5, status.Runs.Count);
        var stale = status.Runs[0];
        Assert.Equal("running", stale.State);
        Assert.Equal("2026-12-10 07:00", stale.StartedAt);
        Assert.Null(stale.FinishedAt);
        Assert.Null(stale.Counts);
        Assert.Equal(500, stale.Error!.Length);
        var latest = status.Runs[1];
        Assert.Equal("succeeded", latest.State);
        Assert.Equal("on_demand", latest.Kind);
        Assert.Equal("on_demand", latest.Trigger);
        Assert.Equal("2026-12-09 09:00", latest.StartedAt);
        Assert.Equal("2026-12-09 09:20", latest.FinishedAt);
        Assert.Equal(1, latest.Counts!.Value.GetProperty("kept").GetInt32());
        Assert.Null(latest.Error);
        Assert.Equal(["2026-12-06 09:00"], status.Runs.Skip(4).Select(r => r.StartedAt));

        await Tools().StartRun(Ct);
        await using (var held = await RunLock.TryAcquireAsync(db.ConnectionString, Ct))
        {
            Assert.NotNull(held);
            var busy = await Tools().RunStatus(Ct);
            Assert.True(busy.InProgress);
            Assert.Equal("2026-12-10 09:00", busy.LastConnectorStart);
        }

        var json = JsonSerializer.Serialize(await Tools().RunStatus(Ct));
        Assert.Contains("\"in_progress\":false", json, StringComparison.Ordinal);
        Assert.Contains("\"last_connector_start\":\"2026-12-10 09:00\"", json, StringComparison.Ordinal);
        // Run errors and counts can hold outside text (fetched pages, model replies): they come under untrusted_ names.
        Assert.Contains("\"untrusted_counts\":{\"kept\":1}", json, StringComparison.Ordinal);
        Assert.Contains("\"untrusted_error\":\"eee", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"counts\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"error\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_status_shows_the_screening_error_of_a_succeeded_run_as_its_error()
    {
        await using (var context = db.NewContext())
        {
            context.Runs.Add(Run(Start.AddDays(-2), RunValues.StateSucceeded, finished: Start.AddDays(-2).AddMinutes(5),
                counts: """{"screening":{"failedCalls":1},"screeningError":"the Anthropic API key was refused (HTTP 401)"}"""));
            context.Runs.Add(Run(Start.AddDays(-1), RunValues.StateFailed, finished: Start.AddDays(-1).AddMinutes(5),
                counts: """{"screeningError":"key refused"}""", error: "schema: columns changed"));
            await context.SaveChangesAsync(Ct);
        }

        var runs = (await Tools().RunStatus(Ct)).Runs;

        Assert.Equal("schema: columns changed", runs[0].Error);
        Assert.Equal("screening failed: the Anthropic API key was refused (HTTP 401)", runs[1].Error);
    }

    private static RunRow Run(DateTimeOffset startedAt, string state, DateTimeOffset? finished = null, string? counts = null, string? error = null) => new()
    {
        Kind = RunValues.KindOnDemand, Trigger = RunValues.TriggerOnDemand, StartedAt = startedAt, FinishedAt = finished, State = state,
        ManifestCountsJson = "{}", SchemaVersion = "1", SchemaColumnsJson = "[]", CountsJson = counts, Error = error,
    };

    private sealed class ThrowingStarter : IRunProcessStarter
    {
        public IStartedProcess Start(RunStartRequest request) => throw new Win32Exception(2);
    }
}

/// <summary>A clock the test moves by hand, six hours behind UTC like <see cref="McpClock"/>.</summary>
internal sealed class MovableClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now;

    public override TimeZoneInfo LocalTimeZone => McpClock.Zone;
}
