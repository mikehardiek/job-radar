using JobRadar.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Changes;

/// <summary>One change-log row without its previous values; <c>PreviousLength</c> is the length of the stored JSON (0 when none).</summary>
public sealed record ChangeEntry(long Id, DateTimeOffset At, string Tool, long? ApplicationId, long? JobId, string Summary, string? UndoWith, int PreviousLength);

/// <summary>One change-log row with its previous values as stored JSON ("" when none).</summary>
public sealed record ChangeDetail(ChangeEntry Entry, string Previous);

/// <summary>Reads the change log written by the connector's writes.</summary>
public sealed class ChangeLogService(string connectionString)
{
    private JobRadarDbContext NewContext() =>
        new(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connectionString).Options);

    /// <summary>The newest <paramref name="limit"/> rows (1 to 200), of one application when <paramref name="applicationId"/> is given.</summary>
    public async Task<IReadOnlyList<ChangeEntry>> ListAsync(long? applicationId, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 200) throw new ArgumentException("limit must be between 1 and 200.");
        await using var db = NewContext();
        var query = db.ChangeLog.AsNoTracking();
        if (applicationId is { } id) query = query.Where(r => r.ApplicationId == id);
        return await query.OrderByDescending(r => r.At).ThenByDescending(r => r.Id).Take(limit)
            .Select(r => new ChangeEntry(r.Id, r.At, r.Tool, r.ApplicationId, r.JobId, r.Summary, r.UndoWith, r.PreviousJson == null ? 0 : r.PreviousJson.Length))
            .ToListAsync(ct);
    }

    /// <summary>One row with its whole previous values; null when there is no such row.</summary>
    public async Task<ChangeDetail?> GetAsync(long changeId, CancellationToken ct)
    {
        await using var db = NewContext();
        var r = await db.ChangeLog.AsNoTracking().SingleOrDefaultAsync(x => x.Id == changeId, ct);
        if (r is null) return null;
        var previous = r.PreviousJson ?? "";
        return new ChangeDetail(new ChangeEntry(r.Id, r.At, r.Tool, r.ApplicationId, r.JobId, r.Summary, r.UndoWith, previous.Length), previous);
    }

    /// <summary>When <paramref name="tool"/> last wrote a row; null when it never has.</summary>
    public async Task<DateTimeOffset?> LastAtAsync(string tool, CancellationToken ct)
    {
        await using var db = NewContext();
        return await db.ChangeLog.AsNoTracking().Where(r => r.Tool == tool).MaxAsync(r => (DateTimeOffset?)r.At, ct);
    }
}
