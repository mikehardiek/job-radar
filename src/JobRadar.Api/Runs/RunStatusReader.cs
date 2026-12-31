using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api.Runs;

/// <summary>One <c>Runs</c> row as the app shows it.</summary>
public sealed record RunInfo(long Id, string State, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt);

/// <summary>The latest run of any outcome, and the latest that succeeded.</summary>
public sealed record LastRuns(RunInfo? Latest, RunInfo? LatestSucceeded);

/// <summary>
/// The last successful backup export: when it finished and the name of the folder it wrote (the leaf only; where backups live
/// on disk is not shown).
/// </summary>
public sealed record BackupInfo(DateTimeOffset At, string Name);

/// <summary>Reads the last runs (the <c>Runs</c> table) and the last backup for the app. Read only.</summary>
public sealed class RunStatusReader(string connectionString)
{
    private JobRadarDbContext NewContext() =>
        new(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connectionString).Options);

    public async Task<LastRuns> LastAsync(CancellationToken ct)
    {
        await using var db = NewContext();
        var runs = db.Runs.AsNoTracking().OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id);
        var latest = await runs.Select(r => new RunInfo(r.Id, r.State, r.StartedAt, r.FinishedAt)).FirstOrDefaultAsync(ct);
        var succeeded = await runs.Where(r => r.State == RunValues.StateSucceeded)
            .Select(r => new RunInfo(r.Id, r.State, r.StartedAt, r.FinishedAt)).FirstOrDefaultAsync(ct);
        return new LastRuns(latest, succeeded);
    }

    public async Task<BackupInfo?> LastBackupAsync(CancellationToken ct)
    {
        await using var db = NewContext();
        var row = await db.BackupStatus.AsNoTracking().Where(r => r.Id == 1)
            .Select(r => new { r.LastBackupAt, r.LastBackupFolder }).SingleOrDefaultAsync(ct);
        return row is null ? null : new BackupInfo(row.LastBackupAt, LeafName(row.LastBackupFolder));
    }

    /// <summary>The last segment of a Windows or POSIX path, whatever OS the API runs on.</summary>
    private static string LeafName(string folder)
    {
        var trimmed = folder.TrimEnd('\\', '/');
        return trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..];
    }
}
