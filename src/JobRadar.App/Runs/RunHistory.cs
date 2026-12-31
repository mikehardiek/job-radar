using JobRadar.App.Changes;
using JobRadar.Data;
using JobRadar.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Runs;

/// <summary>One <c>Runs</c> row as the connector shows it.</summary>
public sealed record RunSummary(
    long Id, string Kind, string Trigger, string State, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string? CountsJson, string? Error);

/// <summary>Whether a run holds the run lock now, when the connector last started one, and the latest runs.</summary>
public sealed record RunsNow(bool InProgress, DateTimeOffset? LastConnectorStart, IReadOnlyList<RunSummary> Runs);

/// <summary>Reads run state for the connector's <c>run_status</c>. Read only; never takes the run lock.</summary>
public sealed class RunHistory(string connectionString)
{
    private JobRadarDbContext NewContext() =>
        new(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connectionString).Options);

    /// <summary>
    /// The newest <paramref name="count"/> runs by start time. <c>InProgress</c> comes from the run lock alone: a <c>running</c>
    /// row left by a worker that crashed is shown as it is, but does not make a run in progress.
    /// </summary>
    public async Task<RunsNow> LatestAsync(int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        await using var db = NewContext();
        var inProgress = await InProgressAsync(db, ct);
        var runs = await db.Runs.AsNoTracking()
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).Take(count)
            .Select(r => new RunSummary(r.Id, r.Kind, r.Trigger, r.State, r.StartedAt, r.FinishedAt, r.CountsJson, r.Error))
            .ToListAsync(ct);
        var lastStart = await new ChangeLogService(connectionString).LastAtAsync(RunStarter.ToolName, ct);
        return new RunsNow(inProgress, lastStart, runs);
    }

    /// <summary>
    /// True when another session holds the run lock (<c>APPLOCK_TEST</c> says it could not be granted). Tests the lock without
    /// taking it: a scheduled run that finds the lock busy exits, so the connector must never hold it.
    /// </summary>
    internal static async Task<bool> InProgressAsync(JobRadarDbContext db, CancellationToken ct)
    {
        var free = await db.Database
            .SqlQuery<int>($"SELECT APPLOCK_TEST('public', {RunLock.Resource}, 'Exclusive', 'Session') AS [Value]")
            .ToListAsync(ct);
        return free.Single() == 0;
    }
}
