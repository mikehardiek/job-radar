using System.ComponentModel;
using System.Globalization;
using JobRadar.App.Applications;
using JobRadar.App.Changes;
using JobRadar.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Runs;

/// <summary>
/// Where the installed worker is and where its run-now logs go. <c>scripts/publish.ps1</c> lays out the app folder with
/// <c>worker\</c> beside <c>mcp\</c>, so the worker is found from the connector's own app folder.
/// </summary>
public sealed record RunInstall(string WorkerExe, string LogsDirectory)
{
    /// <summary><c>&lt;appDir&gt;\worker\jobradar.exe</c>, logs under <c>%LOCALAPPDATA%\job-radar\logs</c> (where the nightly logs are).</summary>
    public static RunInstall For(string appDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDir);
        return new RunInstall(
            Path.Combine(appDir, "worker", "jobradar.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "job-radar", "logs"));
    }
}

/// <summary>The run-now log file names.</summary>
public static class RunLogs
{
    /// <summary><c>run-now-yyyyMMdd-HHmmss.log</c> (local time, like the nightly logs) under the logs folder.</summary>
    public static string PathFor(string logsDirectory, DateTimeOffset localNow)
        => Path.Combine(logsDirectory, string.Create(CultureInfo.InvariantCulture, $"run-now-{localNow:yyyyMMdd-HHmmss}.log"));
}

/// <summary>A run the connector started: when (UTC) and the log file its output goes to.</summary>
public sealed record RunStarted(DateTimeOffset StartedAt, string LogPath);

/// <summary>
/// Starts the installed worker as <c>jobradar run --trigger on_demand</c> for the connector's <c>start_run</c>. Refuses when the
/// worker is missing or set up for another database, while a run holds the run lock (tested with <c>APPLOCK_TEST</c>, never
/// taken, so a scheduled run is never turned away), and within <see cref="Cooldown"/> of the last start. The cooldown is the
/// last <c>start_run</c> change-log row, read and written under the <c>jr-start-run</c> app lock, so every connector process
/// (Claude Desktop's and Claude Code's) shares it. The row is saved in the same transaction as the start: a start that fails
/// leaves none.
/// </summary>
public sealed class RunStarter(string connectionString, RunInstall install, Func<string?> workerConnection, IRunProcessStarter starter, TimeProvider time)
{
    public const string Arguments = "run --trigger on_demand";

    /// <summary>The tool name the starts are logged under.</summary>
    public const string ToolName = "start_run";

    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    private const string StartLock = "jr-start-run";

    private JobRadarDbContext NewContext() =>
        new(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connectionString).Options);

    public async Task<RunStarted> StartAsync(string tool, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        if (!File.Exists(install.WorkerExe))
        {
            throw new TrackerRuleException($"The worker is not installed at {install.WorkerExe}. Run scripts/publish.ps1; nothing was started.");
        }

        var worker = workerConnection();
        if (!SameDatabase(worker, connectionString))
        {
            throw new TrackerRuleException(
                $"The installed worker is set up for a different database than the connector (worker: {Describe(worker)}; connector: "
                + $"{Describe(connectionString)}). Fix ConnectionStrings:JobRadar in the worker's settings; nothing was started.");
        }

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync(
            $"DECLARE @r int; EXEC @r = sp_getapplock @Resource = {StartLock}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000; IF @r < 0 THROW 50001, 'Could not lock the run start.', 1;",
            ct);
        if (await RunHistory.InProgressAsync(db, ct))
        {
            throw new TrackerRuleException("A run is in progress; call run_status. Nothing was started.");
        }

        var now = time.GetUtcNow();
        // Always the start_run rows, whatever tool name the caller logs under, so no caller can step around the cooldown.
        var last = await db.ChangeLog.AsNoTracking().Where(r => r.Tool == ToolName).MaxAsync(r => (DateTimeOffset?)r.At, ct);
        if (last is { } at && now - at < Cooldown)
        {
            throw new TrackerRuleException($"A run was started at {Local(at)}; start another after {Local(at + Cooldown)}.");
        }

        var log = RunLogs.PathFor(install.LogsDirectory, TimeZoneInfo.ConvertTime(now, time.LocalTimeZone));
        ChangeLogs.Add(db, now, tool, null, null, $"Started a run; log {Path.GetFileName(log)}.", null, null);
        await db.SaveChangesAsync(ct);

        try
        {
            Directory.CreateDirectory(install.LogsDirectory);
            using var process = starter.Start(new RunStartRequest(install.WorkerExe, Arguments, WorkerFolder(), log));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
        {
            // Disposing the transaction uncommitted rolls the row back.
            throw new TrackerRuleException($"The worker could not be started: {ex.Message}");
        }

        // The worker is running: keep its row even if the caller cancels now.
        await tx.CommitAsync(CancellationToken.None);
        return new RunStarted(now, log);
    }

    /// <summary>
    /// True when both parse as SQL Server connection strings naming the same server and database (ignoring case); anything blank
    /// or unparseable is false.
    /// </summary>
    public static bool SameDatabase(string? a, string? b)
    {
        if (Parse(a) is not { } x || Parse(b) is not { } y)
        {
            return false;
        }

        return string.Equals(x.DataSource, y.DataSource, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.InitialCatalog, y.InitialCatalog, StringComparison.OrdinalIgnoreCase);
    }

    private string WorkerFolder() => Path.GetDirectoryName(install.WorkerExe) ?? install.WorkerExe;

    private string Local(DateTimeOffset at)
        => TimeZoneInfo.ConvertTime(at, time.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static SqlConnectionStringBuilder? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return new SqlConnectionStringBuilder(value);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>"database on server", with <c>(none)</c> for a missing part; never the whole string.</summary>
    private static string Describe(string? connection)
    {
        var parsed = Parse(connection);
        return $"{Named(parsed?.InitialCatalog)} on {Named(parsed?.DataSource)}";
    }

    private static string Named(string? value) => string.IsNullOrWhiteSpace(value) ? "(none)" : value;
}
