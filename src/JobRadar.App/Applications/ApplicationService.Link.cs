using JobRadar.App.Postings;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace JobRadar.App.Applications;

/// <summary>
/// Linking an application to a radar job and unlinking it. Both take the job's action lock then the application lock, as Mark
/// applied and delete do, so a job never gets two applications and the inbox sees the change whole.
/// </summary>
public sealed partial class ApplicationService
{
    /// <summary>The refusal when a job's application was removed: restore it, do not make a second one.</summary>
    public static string RemovedApplicationMessage(long jobId, long applicationId) =>
        $"Job {jobId} belongs to application {applicationId}, which was removed. Restore it with restore_removed (kind application, item_id {applicationId}), then change it; nothing was marked.";

    /// <summary>The id of the job's application when that application is removed; null when the job has none or it is visible.</summary>
    public async Task<long?> RemovedApplicationForJobAsync(long jobId, CancellationToken ct)
    {
        await using var db = NewContext();
        return await db.Applications.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.JobId == jobId && a.DeletedAt != null).Select(a => (long?)a.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Links a visible, unlinked, non-lead application to a job at the same company that has no application (visible or removed).
    /// An application with no posting text, or holding a copy captured from another job (left by unlink_job), gets the job's copy
    /// (as Mark applied picks it) and its old copy is deleted when nothing else uses it. Company and title stay as they are. Linking to the job it already has changes nothing.
    /// </summary>
    public async Task<LinkOutcome> LinkJobAsync(long id, long jobId, string tool, CancellationToken ct)
    {
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-action:{jobId}", ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await db.Applications.IgnoreQueryFilters().SingleOrDefaultAsync(a => a.Id == id, ct);
        if (row is null || row.DeletedAt is not null) throw NotFound(id);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new KeyNotFoundException($"Job {jobId} does not exist.");
        if (row.JobId == jobId)
        {
            var same = await SummaryOfAsync(db, row, ct);
            await tx.CommitAsync(ct);
            return new LinkOutcome(same, jobId, false);
        }
        if (row.JobId is { } other) throw new TrackerRuleException($"Application {id} is already linked to job {other}. Call unlink_job first.");
        if (row.Status == ApplicationStatus.Lead) throw new TrackerRuleException($"Application {id} is a lead. Set its status first; a lead has no applied date.");
        if (!SameCompany(job.Company, row.Company))
        {
            throw new TrackerRuleException($"Job {jobId} is at {job.Company}, not {row.Company}; only a job at the application's company can be linked.");
        }
        var holder = await db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.JobId == jobId)
            .Select(a => new { a.Id, a.DeletedAt }).FirstOrDefaultAsync(ct);
        if (holder is { DeletedAt: null })
        {
            throw new TrackerRuleException($"Job {jobId} already has application {holder.Id}. If that one is a duplicate, delete it with delete_application first.");
        }
        if (holder is not null) throw new TrackerRuleException(RemovedApplicationMessage(jobId, holder.Id));

        var oldCopyId = row.PostingCopyId;
        var oldCopy = oldCopyId is { } copyId ? await db.PostingCopies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == copyId, ct) : null;
        var previous = new Dictionary<string, object?> { ["job_id"] = null, ["posting_copy_id"] = oldCopyId };
        row.JobId = jobId;
        var empty = oldCopy is null || oldCopy.DescriptionText.Length == 0;
        // A copy captured from another job (kept by unlink_job) is that job's posting, not this one's: it is replaced too, so
        // the wrong job stops counting as applied and the application shows the posting it is now linked to.
        var otherJobCopy = oldCopy is { Source: PostingCopySources.Job } && oldCopy.JobId != jobId;
        if (empty || otherJobCopy)
        {
            var copy = await JobCopyAsync(db, job, ct);
            row.PostingCopyId = copy.Id;
            empty = copy.DescriptionText.Length == 0;
        }
        await db.SaveChangesAsync(ct);
        if (oldCopyId is { } dropped && row.PostingCopyId != dropped)
        {
            // Unfiltered: a removed application still holds its copy.
            await db.PostingCopies
                .Where(p => p.Id == dropped && !db.Applications.IgnoreQueryFilters().Any(a => a.PostingCopyId == dropped)
                    && !db.JobActions.Any(a => a.PostingCopyId == dropped))
                .ExecuteDeleteAsync(ct);
        }
        await LogAsync(db, tool, id, jobId, $"Linked application {id} to job {jobId}", "unlink_job", previous, ct);
        var result = Summarize(row, empty);
        await tx.CommitAsync(ct);
        return new LinkOutcome(result, jobId, true);
    }

    /// <summary>
    /// Takes the job off a visible application: the posting copy stays, so the record of what was applied to is kept, and the job
    /// counts as not applied again. An application with no job changes nothing. <c>JobId</c> in the result is the job it had.
    /// </summary>
    public async Task<LinkOutcome> UnlinkJobAsync(long id, string tool, CancellationToken ct)
    {
        await using var db = NewContext();
        var (tx, jobId) = await BeginWithJobLockAsync(db, id, ct);
        await using var held = tx;
        var row = await db.Applications.SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        if (jobId is not { } job)
        {
            var same = await SummaryOfAsync(db, row, ct);
            await tx.CommitAsync(ct);
            return new LinkOutcome(same, null, false);
        }
        row.JobId = null;
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, job, $"Unlinked application {id} from job {job}", "link_job",
            new Dictionary<string, object?> { ["job_id"] = job }, ct);
        var result = await SummaryOfAsync(db, row, ct);
        await tx.CommitAsync(ct);
        return new LinkOutcome(result, job, true);
    }

    /// <summary>
    /// The posting copy that stands for a job when it is applied to: the interested mark's copy when it still stands (the job
    /// closed, or its text did not change) and no application holds it, else a fresh capture, saved.
    /// </summary>
    private async Task<PostingCopyRow> JobCopyAsync(JobRadarDbContext db, JobRow job, CancellationToken ct)
    {
        var jobId = job.Id;
        var description = await db.JobDescriptions.AsNoTracking().SingleOrDefaultAsync(d => d.JobId == jobId, ct);
        var hash = string.IsNullOrEmpty(description?.DescriptionHash) ? null : description.DescriptionHash;
        var mark = await db.JobActions.AsNoTracking().SingleOrDefaultAsync(a => a.JobId == jobId, ct);
        // Unfiltered: an unlinked or removed application keeps the mark's copy, and a copy belongs to one application only.
        if (mark is { Action: JobActionKinds.Interested, PostingCopyId: { } markCopy }
            && !await db.Applications.IgnoreQueryFilters().AnyAsync(a => a.PostingCopyId == markCopy, ct))
        {
            var candidate = await db.PostingCopies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == markCopy, ct);
            if (candidate is not null
                && (job.Status != JobStatus.Open || hash is null || string.Equals(hash, candidate.DescriptionHash, StringComparison.Ordinal)))
            {
                return candidate;
            }
        }
        var copy = PostingCopies.Capture(job, PostingCopies.TextOf(description), hash, time.GetUtcNow(),
            await PostingCopies.FormattedHtmlAsync(db, jobId, description?.DescriptionHash, ct));
        db.PostingCopies.Add(copy);
        await db.SaveChangesAsync(ct);
        return copy;
    }

    /// <summary>
    /// Begins a transaction holding the action lock of the application's job (when it has one) then the application lock. The job
    /// is read before locking, so it is read again under the locks: when a link or unlink moved the row meanwhile, the transaction
    /// is rolled back and the locks are taken again, so the job lock held always matches the row's job. Returns the job held.
    /// </summary>
    private static async Task<(IDbContextTransaction Tx, long? JobId)> BeginWithJobLockAsync(JobRadarDbContext db, long id, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var jobId = await JobIdOfAsync(db, id, ct);
                if (jobId is { } job) await LockAsync(db, $"jr-action:{job}", ct);
                await LockAsync(db, $"jr-app:{id}", ct);
                if (await JobIdOfAsync(db, id, ct) == jobId) return (tx, jobId);
                await tx.RollbackAsync(ct);
            }
            catch
            {
                await tx.DisposeAsync();
                throw;
            }
            await tx.DisposeAsync();
            if (attempt == 5) throw new TrackerRuleException($"Application {id} kept changing jobs while it was being changed; try again.");
        }
    }

    /// <summary>The application's job, removed or not; null when it has none or there is no such row.</summary>
    private static Task<long?> JobIdOfAsync(JobRadarDbContext db, long id, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.Id == id).Select(a => a.JobId).FirstOrDefaultAsync(ct);
}
