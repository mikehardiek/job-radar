using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace JobRadar.App.Applications;

/// <summary>
/// Soft removes and restore. A remove stamps <c>DeletedAt</c> on the one row named, never anything under it: the query filters
/// hide a removed application's children, so restoring the application brings back exactly what was visible before. A repeated
/// remove is <see cref="RemoveOutcome.AlreadyRemoved"/> and writes nothing; posting copies are never touched.
/// </summary>
public sealed partial class ApplicationService
{
    /// <summary>The application's summary whether or not it is removed, with when it was removed.</summary>
    public async Task<RemovableSummary> SummaryAnyAsync(long id, CancellationToken ct)
    {
        await using var db = NewContext();
        var row = await db.Applications.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        return new RemovableSummary(await SummaryOfAsync(db, row, ct), row.DeletedAt);
    }

    /// <summary>
    /// Removes the application: stamps it alone, under its job's action lock then the application lock (as Mark applied and the
    /// child edits take them; the job is read again under the locks, see <see cref="BeginWithJobLockAsync"/>). Its posting copy, notes, answers, contacts, files, rounds and prep document stay as they are.
    /// </summary>
    public async Task<RemoveOutcome> DeleteApplicationAsync(long id, string tool, CancellationToken ct)
    {
        await using var db = NewContext();
        var (tx, _) = await BeginWithJobLockAsync(db, id, ct);
        await using var held = tx;
        var row = await db.Applications.IgnoreQueryFilters().SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        if (row.DeletedAt is not null)
        {
            await tx.CommitAsync(ct);
            return RemoveOutcome.AlreadyRemoved;
        }
        row.DeletedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, row.JobId, $"Removed application {id}", "restore_removed", null, ct);
        await tx.CommitAsync(ct);
        return RemoveOutcome.Removed;
    }

    public Task<RemoveOutcome> RemoveNoteAsync(long id, long noteId, string tool, CancellationToken ct) =>
        RemoveChildAsync(id, RemovedKind.Note, noteId, tool,
            db => db.ApplicationNotes.IgnoreQueryFilters().SingleOrDefaultAsync(n => n.Id == noteId && n.ApplicationId == id, ct),
            n => n.DeletedAt, (n, at) => n.DeletedAt = at, $"Note {noteId} does not exist on application {id}.", null, ct);

    public Task<RemoveOutcome> RemoveAnswerAsync(long id, long answerId, string tool, CancellationToken ct) =>
        RemoveChildAsync(id, RemovedKind.Answer, answerId, tool,
            db => db.ApplicationAnswers.IgnoreQueryFilters().SingleOrDefaultAsync(a => a.Id == answerId && a.ApplicationId == id, ct),
            a => a.DeletedAt, (a, at) => a.DeletedAt = at, $"Answer {answerId} does not exist on application {id}.", null, ct);

    /// <summary>
    /// Removes a contact. Refused for a contact who was on a round that is not cancelled (the round keeps who was there). Links to
    /// cancelled rounds stay, hidden while the contact is removed, so a restore puts them back on those rounds.
    /// </summary>
    public Task<RemoveOutcome> RemoveContactAsync(long id, long contactId, string tool, CancellationToken ct) =>
        RemoveChildAsync(id, RemovedKind.Contact, contactId, tool,
            db => db.ApplicationContacts.IgnoreQueryFilters().SingleOrDefaultAsync(c => c.Id == contactId && c.ApplicationId == id, ct),
            c => c.DeletedAt, (c, at) => c.DeletedAt = at, ContactNotFound(id, contactId).Message,
            async db =>
            {
                var onLiveRound = await (from l in db.InterviewRoundContacts.IgnoreQueryFilters()
                                         join r in db.InterviewRounds.IgnoreQueryFilters() on l.RoundId equals r.Id
                                         where l.ContactId == contactId && r.Status != RoundStatuses.Cancelled
                                         select l).AnyAsync(ct);
                if (onLiveRound) throw new TrackerRuleException($"Contact {contactId} was on a round that is not cancelled, so they stay on the record.");
            }, ct);

    public Task<RemoveOutcome> RemoveFileAsync(long id, long fileId, string tool, CancellationToken ct) =>
        RemoveChildAsync(id, RemovedKind.File, fileId, tool,
            db => db.ApplicationFiles.IgnoreQueryFilters().SingleOrDefaultAsync(f => f.Id == fileId && f.ApplicationId == id, ct),
            f => f.DeletedAt, (f, at) => f.DeletedAt = at, $"File {fileId} does not exist on application {id}.", null, ct);

    /// <summary>
    /// The shared remove of a child row under the application lock: the application must be visible, the row is found unfiltered
    /// on it, a stamped row is already removed, else <paramref name="check"/> may refuse and the row is stamped and logged.
    /// </summary>
    private async Task<RemoveOutcome> RemoveChildAsync<T>(
        long id, RemovedKind kind, long itemId, string tool, Func<JobRadarDbContext, Task<T?>> find, Func<T, DateTimeOffset?> removedAt,
        Action<T, DateTimeOffset> stamp, string missing, Func<JobRadarDbContext, Task>? check, CancellationToken ct)
        where T : class
    {
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var row = await find(db) ?? throw new KeyNotFoundException(missing);
        if (removedAt(row) is not null)
        {
            await tx.CommitAsync(ct);
            return RemoveOutcome.AlreadyRemoved;
        }
        if (check is not null) await check(db);
        stamp(row, time.GetUtcNow());
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, null, $"Removed {RemovedKinds.Of(kind)} {itemId} of application {id}", "restore_removed", null, ct);
        await tx.CommitAsync(ct);
        return RemoveOutcome.Removed;
    }

    /// <summary>
    /// With no id, the removed applications; with an application id (visible or removed), its removed notes, answers, contacts and
    /// files. Newest removal first.
    /// </summary>
    public async Task<IReadOnlyList<RemovedItem>> RemovedAsync(long? applicationId, CancellationToken ct)
    {
        await using var db = NewContext();
        if (applicationId is not { } id)
        {
            var apps = await db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.DeletedAt != null)
                .Select(a => new { a.Id, a.Company, a.Title, a.DeletedAt }).ToListAsync(ct);
            return Newest(apps.Select(a => new RemovedItem(RemovedKind.Application, a.Id, a.Id, $"{a.Company}, {a.Title}", a.DeletedAt!.Value)));
        }

        if (!await db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var notes = await db.ApplicationNotes.IgnoreQueryFilters().AsNoTracking().Where(n => n.ApplicationId == id && n.DeletedAt != null)
            .Select(n => new { n.Id, n.Text, n.DeletedAt }).ToListAsync(ct);
        var answers = await db.ApplicationAnswers.IgnoreQueryFilters().AsNoTracking().Where(a => a.ApplicationId == id && a.DeletedAt != null)
            .Select(a => new { a.Id, a.Question, a.DeletedAt }).ToListAsync(ct);
        var contacts = await db.ApplicationContacts.IgnoreQueryFilters().AsNoTracking().Where(c => c.ApplicationId == id && c.DeletedAt != null)
            .Select(c => new { c.Id, c.Name, c.DeletedAt }).ToListAsync(ct);
        var files = await db.ApplicationFiles.IgnoreQueryFilters().AsNoTracking().Where(f => f.ApplicationId == id && f.DeletedAt != null)
            .Select(f => new { f.Id, f.FileName, f.DeletedAt }).ToListAsync(ct);
        return Newest(
            notes.Select(n => new RemovedItem(RemovedKind.Note, n.Id, id, n.Text.Length <= 100 ? n.Text : n.Text[..100], n.DeletedAt!.Value))
                .Concat(answers.Select(a => new RemovedItem(RemovedKind.Answer, a.Id, id, a.Question, a.DeletedAt!.Value)))
                .Concat(contacts.Select(c => new RemovedItem(RemovedKind.Contact, c.Id, id, c.Name, c.DeletedAt!.Value)))
                .Concat(files.Select(f => new RemovedItem(RemovedKind.File, f.Id, id, f.FileName, f.DeletedAt!.Value))));

        static List<RemovedItem> Newest(IEnumerable<RemovedItem> items) =>
            items.OrderByDescending(i => i.RemovedAt).ThenBy(i => i.Kind).ThenByDescending(i => i.ItemId).ToList();
    }

    /// <summary>
    /// Brings a removed row back. A row that is not removed is left as it is (<c>Restored</c> false, nothing logged). A child of a
    /// removed application is refused until the application is restored; a given application id must be the row's. A restored
    /// answer goes back to its old position, or last when fewer answers are left, and the answers are renumbered from 0.
    /// </summary>
    public async Task<RestoreOutcome> RestoreAsync(RemovedKind kind, long itemId, long? applicationId, string tool, CancellationToken ct)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        var name = RemovedKinds.Of(kind);
        await using var db = NewContext();

        long app;
        IDbContextTransaction tx;
        if (kind == RemovedKind.Application)
        {
            if (!await db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == itemId, ct)) throw new KeyNotFoundException($"{name} {itemId} does not exist.");
            app = itemId;
            CheckGiven(app);
            (tx, _) = await BeginWithJobLockAsync(db, app, ct);
        }
        else
        {
            app = await OwnerAsync(db, kind, itemId, ct) ?? throw new KeyNotFoundException($"{name} {itemId} does not exist.");
            CheckGiven(app);
            tx = await db.Database.BeginTransactionAsync(ct);
        }
        await using var held = tx;
        if (kind != RemovedKind.Application)
        {
            await LockAsync(db, $"jr-app:{app}", ct);
            var appRemoved = await db.Applications.IgnoreQueryFilters().Where(a => a.Id == app).Select(a => a.DeletedAt).SingleAsync(ct);
            if (appRemoved is not null)
            {
                throw new TrackerRuleException($"Application {app} is removed; restore it first (kind application, item_id {app}).");
            }
        }

        DateTimeOffset? removedAt;
        long? jobId = null;
        switch (kind)
        {
            case RemovedKind.Application:
                var a = await db.Applications.IgnoreQueryFilters().SingleAsync(x => x.Id == itemId, ct);
                removedAt = a.DeletedAt;
                a.DeletedAt = null;
                jobId = a.JobId;
                break;
            case RemovedKind.Note:
                var n = await db.ApplicationNotes.IgnoreQueryFilters().SingleAsync(x => x.Id == itemId, ct);
                removedAt = n.DeletedAt;
                n.DeletedAt = null;
                break;
            case RemovedKind.Answer:
                var answer = await db.ApplicationAnswers.IgnoreQueryFilters().SingleAsync(x => x.Id == itemId, ct);
                removedAt = answer.DeletedAt;
                if (removedAt is not null) await PlaceRestoredAnswerAsync(db, answer, ct);
                break;
            case RemovedKind.Contact:
                var c = await db.ApplicationContacts.IgnoreQueryFilters().SingleAsync(x => x.Id == itemId, ct);
                removedAt = c.DeletedAt;
                c.DeletedAt = null;
                break;
            default:
                var f = await db.ApplicationFiles.IgnoreQueryFilters().SingleAsync(x => x.Id == itemId, ct);
                removedAt = f.DeletedAt;
                f.DeletedAt = null;
                break;
        }

        if (removedAt is null)
        {
            await tx.CommitAsync(ct);
            return new RestoreOutcome(kind, itemId, app, false);
        }
        await db.SaveChangesAsync(ct);
        // Stored with the local offset: get_change and the CLI print the previous values as they are, and stamps are shown local.
        var undo = kind == RemovedKind.Application ? "delete_application" : $"remove_{name}";
        await LogAsync(db, tool, app, jobId, $"Restored {name} {itemId} of application {app}", undo,
            new Dictionary<string, object?> { ["removed_at"] = TimeZoneInfo.ConvertTime(removedAt.Value, time.LocalTimeZone) }, ct);
        await tx.CommitAsync(ct);
        return new RestoreOutcome(kind, itemId, app, true);

        void CheckGiven(long actual)
        {
            if (applicationId is { } given && given != actual)
            {
                throw new TrackerRuleException($"{name} {itemId} is on application {actual}, not {given}.");
            }
        }
    }

    /// <summary>The application a child row belongs to, removed or not; null when there is no such row.</summary>
    private static async Task<long?> OwnerAsync(JobRadarDbContext db, RemovedKind kind, long itemId, CancellationToken ct) => kind switch
    {
        RemovedKind.Note => await db.ApplicationNotes.IgnoreQueryFilters().Where(x => x.Id == itemId).Select(x => (long?)x.ApplicationId).SingleOrDefaultAsync(ct),
        RemovedKind.Answer => await db.ApplicationAnswers.IgnoreQueryFilters().Where(x => x.Id == itemId).Select(x => (long?)x.ApplicationId).SingleOrDefaultAsync(ct),
        RemovedKind.Contact => await db.ApplicationContacts.IgnoreQueryFilters().Where(x => x.Id == itemId).Select(x => (long?)x.ApplicationId).SingleOrDefaultAsync(ct),
        RemovedKind.File => await db.ApplicationFiles.IgnoreQueryFilters().Where(x => x.Id == itemId).Select(x => (long?)x.ApplicationId).SingleOrDefaultAsync(ct),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// Clears the answer's stamp and puts it at index min(old position, visible count) among the visible answers in position order,
    /// then numbers them all 0..n-1. The caller holds the application lock and saves.
    /// </summary>
    private async Task PlaceRestoredAnswerAsync(JobRadarDbContext db, ApplicationAnswerRow answer, CancellationToken ct)
    {
        var visible = await db.ApplicationAnswers.Where(x => x.ApplicationId == answer.ApplicationId).OrderBy(x => x.Position).ThenBy(x => x.Id).ToListAsync(ct);
        visible.Insert(Math.Min(Math.Max(answer.Position, 0), visible.Count), answer);
        answer.DeletedAt = null;
        var now = time.GetUtcNow();
        for (var i = 0; i < visible.Count; i++)
        {
            if (visible[i].Position == i && !ReferenceEquals(visible[i], answer)) continue;
            visible[i].Position = i;
            visible[i].UpdatedAt = now;
        }
    }
}
