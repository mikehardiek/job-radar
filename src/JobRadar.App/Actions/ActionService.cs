using JobRadar.App.Postings;
using JobRadar.Core.Text;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Actions;

/// <summary>What an undo changed: whether a mark was removed, and whether it also removed the exclude decision the mark created.</summary>
public sealed record UndoResult(bool Undone, bool DecisionRemoved);

/// <summary>
/// The user's marks. Each call is one transaction under application locks, so a double tap or a retried mutation leaves one action
/// row and one posting copy, and a repeated undo changes nothing. Each action returns an undo token stored on the rows it wrote.
/// Writes only JobActions, Decisions and PostingCopies; never a verdict. A mark is recorded whether or not the job is still open.
/// </summary>
public sealed class ActionService(string connectionString, TimeProvider time)
{
    private const string Bin = JobRadarDbContext.BinaryCollation;

    private JobRadarDbContext NewContext() =>
        new(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connectionString).Options);

    /// <summary>
    /// Marks the job interested and captures its posting. Returns the undo token of the mark, or null when nothing changed:
    /// the job is already marked interested, or already on the shortlist through a true copy's mark (no second mark is added).
    /// With nothing changed there is nothing to undo, so the app offers no Undo.
    /// </summary>
    public async Task<Guid?> MarkInterestedAsync(long jobId, CancellationToken ct)
    {
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockMarksAsync(db, jobId, ct);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new KeyNotFoundException($"Job {jobId} does not exist.");
        var existing = await db.JobActions.SingleOrDefaultAsync(a => a.JobId == jobId, ct);
        if (existing is { Action: JobActionKinds.Interested })
        {
            await tx.CommitAsync(ct);
            return null;
        }

        if ((await CoveringInterestedAsync(db, jobId, ct)).Count > 0)
        {
            await tx.CommitAsync(ct);
            return null;
        }

        var token = Guid.NewGuid();
        var description = await db.JobDescriptions.AsNoTracking().SingleOrDefaultAsync(d => d.JobId == jobId, ct);
        var hash = HashOf(description);
        var copy = PostingCopies.Capture(job, PostingCopies.TextOf(description), hash, time.GetUtcNow(),
            await PostingCopies.FormattedHtmlAsync(db, jobId, description?.DescriptionHash, ct));
        db.PostingCopies.Add(copy);
        await db.SaveChangesAsync(ct);

        long? staleDecision = null;
        if (existing is null)
        {
            db.JobActions.Add(new JobActionRow
            {
                JobId = jobId, Action = JobActionKinds.Interested, At = time.GetUtcNow(), CompanyNorm = job.CompanyNorm, TitleNorm = job.TitleNorm,
                DescriptionHash = hash, PostingCopyId = copy.Id, UndoToken = token,
            });
        }
        else
        {
            // From a pass: the company exclude that pass created goes with it.
            staleDecision = existing.DecisionId;
            existing.Action = JobActionKinds.Interested;
            existing.At = time.GetUtcNow();
            existing.CompanyNorm = job.CompanyNorm;
            existing.TitleNorm = job.TitleNorm;
            existing.DescriptionHash = hash;
            existing.PostingCopyId = copy.Id;
            existing.DecisionId = null;
            existing.InterestedAt = null;
            existing.UndoToken = token;
        }
        await db.SaveChangesAsync(ct);
        if (staleDecision is { } id) await DeleteDecisionAsync(db, id, ct);
        await tx.CommitAsync(ct);
        return token;
    }

    /// <summary>
    /// Passes on the job. Every interested mark that covers it (its own, and a mark on a true copy, as the shortlist matches them)
    /// becomes a pass that remembers when it was marked interested, so the shortlist entry is gone for good and undo restores the
    /// marks. With no such mark the job gets a pass of its own. Returns the undo token of the rows it changed, or null when
    /// a repeat changed nothing.
    /// </summary>
    public async Task<Guid?> PassAsync(long jobId, bool excludeCompany, CancellationToken ct)
    {
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockMarksAsync(db, jobId, ct);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new KeyNotFoundException($"Job {jobId} does not exist.");
        var own = await db.JobActions.SingleOrDefaultAsync(a => a.JobId == jobId, ct);
        var covering = await CoveringInterestedAsync(db, jobId, ct);
        var now = time.GetUtcNow();
        var copiesToDrop = new List<long>();
        JobActionRow decisionHolder;
        Guid? token;

        if (covering.Count > 0)
        {
            token = Guid.NewGuid();
            var rows = new List<JobActionRow>();
            foreach (var markedJob in covering)
            {
                if (markedJob != jobId) await LockAsync(db, $"jr-action:{markedJob}", ct);
                var row = markedJob == jobId ? own : await db.JobActions.SingleOrDefaultAsync(a => a.JobId == markedJob, ct);
                if (row is not { Action: JobActionKinds.Interested }) continue;
                if (row.PostingCopyId is { } c) copiesToDrop.Add(c);
                row.Action = JobActionKinds.Passed;
                row.InterestedAt = row.At;
                row.At = now;
                row.PostingCopyId = null;
                row.UndoToken = token;
                rows.Add(row);
            }
            decisionHolder = rows.FirstOrDefault() ?? own ?? await AddPassAsync(db, job, jobId, now, token.Value, ct);
        }
        else if (own is null)
        {
            token = Guid.NewGuid();
            decisionHolder = await AddPassAsync(db, job, jobId, now, token.Value, ct);
        }
        else
        {
            // Already passed: a repeat changes nothing; "never show this company" may still be added to it.
            if (!excludeCompany || own.DecisionId is not null)
            {
                await tx.CommitAsync(ct);
                return null;
            }
            own.UndoToken ??= Guid.NewGuid();
            token = own.UndoToken;
            decisionHolder = own;
        }

        if (excludeCompany && decisionHolder.DecisionId is null)
        {
            await LockAsync(db, $"jr-exclude:{job.CompanyNorm}", ct);
            var decision = await db.Decisions.SingleOrDefaultAsync(
                d => d.Scope == DecisionScope.Company && d.Kind == DecisionKind.Exclude && d.CompanyNorm == job.CompanyNorm, ct);
            if (decision is null)
            {
                decision = new DecisionRow
                {
                    Scope = DecisionScope.Company, Kind = DecisionKind.Exclude, Company = job.Company, CompanyNorm = job.CompanyNorm,
                    Reason = "Passed from the inbox", Date = DateOnly.FromDateTime(now.UtcDateTime),
                };
                db.Decisions.Add(decision);
                await db.SaveChangesAsync(ct);
                decisionHolder.DecisionId = decision.Id;
            }
        }
        await db.SaveChangesAsync(ct);
        foreach (var copyId in copiesToDrop) await DeleteCopyIfUnusedAsync(db, copyId, ct);
        await tx.CommitAsync(ct);
        return token;
    }

    private static async Task<JobActionRow> AddPassAsync(
        JobRadarDbContext db, JobRow job, long jobId, DateTimeOffset now, Guid token, CancellationToken ct)
    {
        var description = await db.JobDescriptions.AsNoTracking().SingleOrDefaultAsync(d => d.JobId == jobId, ct);
        var row = new JobActionRow
        {
            JobId = jobId, Action = JobActionKinds.Passed, At = now, CompanyNorm = job.CompanyNorm, TitleNorm = job.TitleNorm,
            DescriptionHash = HashOf(description), UndoToken = token,
        };
        db.JobActions.Add(row);
        return row;
    }

    /// <summary>A pass without excluding the company (see <see cref="PassAsync"/>).</summary>
    public Task<Guid?> NotForMeAsync(long jobId, CancellationToken ct) => PassAsync(jobId, false, ct);

    /// <summary>
    /// Undoes the action that returned <paramref name="undoToken"/>, and only the rows it wrote: a pass that replaced an interested
    /// mark becomes that interested mark again (its original time and a fresh posting copy); a row the action created is deleted;
    /// the company exclude the action created goes with it. Rows written before or since keep their state. A second undo with the
    /// same token finds nothing and changes nothing.
    /// </summary>
    public async Task<UndoResult> UndoAsync(long jobId, Guid? undoToken, CancellationToken ct)
    {
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockMarksAsync(db, jobId, ct);
        if (undoToken is not { } token)
        {
            await tx.CommitAsync(ct);
            return new UndoResult(false, false);
        }

        var marked = await db.JobActions.AsNoTracking().Where(a => a.UndoToken == token).OrderBy(a => a.JobId).Select(a => a.JobId).ToListAsync(ct);
        if (marked.Count == 0)
        {
            await tx.CommitAsync(ct);
            return new UndoResult(false, false);
        }

        var decisions = new List<long>();
        var copies = new List<long>();
        foreach (var markedJob in marked)
        {
            if (markedJob != jobId) await LockAsync(db, $"jr-action:{markedJob}", ct);
            var row = await db.JobActions.SingleOrDefaultAsync(a => a.JobId == markedJob && a.UndoToken == token, ct);
            if (row is null) continue;
            if (row.DecisionId is { } d) decisions.Add(d);
            if (row.PostingCopyId is { } c) copies.Add(c);
            if (row is { Action: JobActionKinds.Passed, InterestedAt: { } interestedAt })
            {
                var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == row.JobId, ct);
                var description = await db.JobDescriptions.AsNoTracking().SingleOrDefaultAsync(x => x.JobId == row.JobId, ct);
                var copy = PostingCopies.Capture(job, PostingCopies.TextOf(description), HashOf(description), time.GetUtcNow(),
                    await PostingCopies.FormattedHtmlAsync(db, row.JobId, description?.DescriptionHash, ct));
                db.PostingCopies.Add(copy);
                await db.SaveChangesAsync(ct);
                row.Action = JobActionKinds.Interested;
                row.At = interestedAt;
                row.InterestedAt = null;
                row.DecisionId = null;
                row.PostingCopyId = copy.Id;
                row.UndoToken = null;
            }
            else
            {
                db.JobActions.Remove(row);
            }
        }
        await db.SaveChangesAsync(ct);
        var decisionRemoved = false;
        foreach (var d in decisions) decisionRemoved |= await DeleteDecisionAsync(db, d, ct);
        foreach (var c in copies) await DeleteCopyIfUnusedAsync(db, c, ct);
        await tx.CommitAsync(ct);
        return new UndoResult(true, decisionRemoved);
    }

    /// <summary>
    /// The jobs whose interested mark covers <paramref name="jobId"/>: its own, and every mark whose stored copy key equals the job's
    /// current company, title and description hash (binary collation), the same relation the shortlist uses. Ordered by job id.
    /// </summary>
    private static async Task<List<long>> CoveringInterestedAsync(JobRadarDbContext db, long jobId, CancellationToken ct)
    {
        var sql = $"""
            SELECT a.JobId AS Value
            FROM Jobs j
            LEFT JOIN JobDescriptions d ON d.JobId = j.Id
            JOIN JobActions a ON a.JobId = j.Id OR (a.DescriptionHash IS NOT NULL AND d.DescriptionHash IS NOT NULL
                AND a.CompanyNorm COLLATE {Bin} = j.CompanyNorm COLLATE {Bin}
                AND a.TitleNorm COLLATE {Bin} = j.TitleNorm COLLATE {Bin}
                AND a.DescriptionHash COLLATE {Bin} = d.DescriptionHash COLLATE {Bin})
            WHERE j.Id = @id AND a.Action = @interested
            ORDER BY a.JobId
            """;
        return await db.Database.SqlQueryRaw<long>(
            sql, new SqlParameter("@id", jobId), new SqlParameter("@interested", JobActionKinds.Interested)).ToListAsync(ct);
    }

    /// <summary>
    /// Every mark write takes one lock for all marks (a pass or undo may change several jobs' rows, so they are serialized), then the
    /// job's own lock, which Mark applied also takes. Further jobs' locks come after these.
    /// </summary>
    private static async Task LockMarksAsync(JobRadarDbContext db, long jobId, CancellationToken ct)
    {
        await LockAsync(db, "jr-marks", ct);
        await LockAsync(db, $"jr-action:{jobId}", ct);
    }

    private static string? HashOf(JobDescriptionRow? description) => string.IsNullOrEmpty(description?.DescriptionHash) ? null : description.DescriptionHash;

    private static async Task LockAsync(JobRadarDbContext db, string resource, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync(
            $"DECLARE @r int; EXEC @r = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000; IF @r < 0 THROW 50001, 'Could not lock the job.', 1;",
            ct);
    }

    /// <summary>Deletes the decision unless another mark still records it.</summary>
    private static async Task<bool> DeleteDecisionAsync(JobRadarDbContext db, long decisionId, CancellationToken ct) =>
        await db.Decisions.Where(d => d.Id == decisionId && !db.JobActions.Any(a => a.DecisionId == decisionId)).ExecuteDeleteAsync(ct) > 0;

    /// <summary>Removed applications still hold their copy (restore brings them back), so the check ignores the query filters.</summary>
    private static async Task DeleteCopyIfUnusedAsync(JobRadarDbContext db, long copyId, CancellationToken ct) =>
        await db.PostingCopies
            .Where(p => p.Id == copyId && !db.Applications.IgnoreQueryFilters().Any(a => a.PostingCopyId == copyId) && !db.JobActions.Any(a => a.PostingCopyId == copyId))
            .ExecuteDeleteAsync(ct);
}
