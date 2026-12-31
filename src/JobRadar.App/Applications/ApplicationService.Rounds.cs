using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Applications;

public sealed partial class ApplicationService
{
    private const int RoundTextMax = 200_000;
    private const int MaxLengthMinutes = 1440;

    /// <summary>
    /// Adds an interview round. A round not cancelled with the same date, time and kind is returned instead with <c>Created</c> false.
    /// A new round on an applied or lead application moves it to interviewing in the same transaction, with the status note dated
    /// today. A scheduled round cannot be dated before today; done and cancelled ones can.
    /// </summary>
    public async Task<AddRoundResult> AddRoundAsync(long id, RoundInput input, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        var kind = OneOf(input.Kind, "Kind", RoundKinds.All);
        var format = input.Format is null ? null : OneOf(input.Format, "Format", RoundFormats.All);
        var length = CleanLength(input.LengthMinutes);
        var status = input.Status is null ? RoundStatuses.Scheduled : OneOf(input.Status, "Status", RoundStatuses.All);
        var title = Optional(input.Title, "Title", 300);
        var prep = Optional(input.PrepNotes, "Prep notes", RoundTextMax);
        var questions = Optional(input.QuestionsAsked, "Questions asked", RoundTextMax);
        var wentWell = Optional(input.WentWell, "Went well", RoundTextMax);
        var weakSpots = Optional(input.WeakSpots, "Weak spots", RoundTextMax);
        var read = Optional(input.Read, "Read", RoundTextMax);
        var outcome = input.Outcome is null ? null : OneOf(input.Outcome, "Outcome", RoundOutcomes.All);
        var with = (input.With ?? []).Distinct().ToList();
        if (status == RoundStatuses.Scheduled && input.On < today)
            throw new ArgumentException($"A scheduled round cannot be dated before today ({today:yyyy-MM-dd}).");

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var app = await db.Applications.SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        var existing = await db.InterviewRounds.AsNoTracking()
            .Where(r => r.ApplicationId == id && r.On == input.On && r.At == input.At && r.Kind == kind && r.Status != RoundStatuses.Cancelled)
            .OrderBy(r => r.Id).FirstOrDefaultAsync(ct);
        if (existing is not null)
        {
            var same = await DetailOfAsync(db, existing, ct);
            await tx.CommitAsync(ct);
            return new AddRoundResult(same, false, null);
        }
        await EnsureContactsAsync(db, id, with, ct);

        var row = new InterviewRoundRow
        {
            ApplicationId = id, On = input.On, At = input.At, Kind = kind, Format = format, LengthMinutes = length, Status = status, Title = title,
            PrepNotes = prep, QuestionsAsked = questions, WentWell = wentWell, WeakSpots = weakSpots, Read = read, Outcome = outcome,
            CreatedAt = now, UpdatedAt = now,
        };
        db.InterviewRounds.Add(row);
        await db.SaveChangesAsync(ct);
        foreach (var contact in with) db.InterviewRoundContacts.Add(new InterviewRoundContactRow { RoundId = row.Id, ContactId = contact });
        StatusChange? change = null;
        Dictionary<string, object?>? previous = null;
        var undo = "update_round (status cancelled)";
        if (app.Status is ApplicationStatus.Applied or ApplicationStatus.Lead)
        {
            // The status values the move overwrites, as set_status logs them, so the move can be undone by hand.
            previous = StatusValues(app);
            undo = app.Status == ApplicationStatus.Lead
                ? $"{undo}; set_status lead (on the previous status_changed_on), then correct_application clear_applied_on"
                : $"{undo}; set_status applied (on the previous status_changed_on)";
            change = new StatusChange(app.Status, ApplicationStatus.Interviewing, true);
            ApplyStatus(db, app, ApplicationStatus.Interviewing, today, now);
        }
        await db.SaveChangesAsync(ct);
        var moved = change is null ? "" : $"; status {ApplicationStatusNames.Of(change.From)} to {ApplicationStatusNames.Of(change.To)}";
        await LogAsync(db, tool, id, app.JobId, $"Added round {row.Id} ({kind}, {status}, {input.On:yyyy-MM-dd}) to application {id}{moved}",
            undo, previous, ct);
        var detail = await DetailOfAsync(db, row, ct);
        await tx.CommitAsync(ct);
        return new AddRoundResult(detail, true, change);
    }

    /// <summary>
    /// Changes the given fields of a round of application <paramref name="id"/>; <c>Clear</c> empties the named optional fields and a
    /// non-null <c>With</c> replaces its contacts. Any status can be set, cancelled included; the application's status never changes.
    /// A new date before today is refused when the round ends up scheduled.
    /// </summary>
    public async Task<RoundDetail> UpdateRoundAsync(long id, long roundId, RoundUpdate update, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        var clear = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in update.Clear ?? [])
        {
            if (!RoundUpdate.Clearable.Contains(c)) throw new ArgumentException($"Cannot clear \"{c}\"; clearable: {string.Join(", ", RoundUpdate.Clearable)}.");
            clear.Add(c);
        }
        var kind = update.Kind is null ? null : OneOf(update.Kind, "Kind", RoundKinds.All);
        var format = update.Format is null ? null : OneOf(update.Format, "Format", RoundFormats.All);
        var length = CleanLength(update.LengthMinutes);
        var status = update.Status is null ? null : OneOf(update.Status, "Status", RoundStatuses.All);
        var title = Optional(update.Title, "Title", 300);
        var prep = Optional(update.PrepNotes, "Prep notes", RoundTextMax);
        var questions = Optional(update.QuestionsAsked, "Questions asked", RoundTextMax);
        var wentWell = Optional(update.WentWell, "Went well", RoundTextMax);
        var weakSpots = Optional(update.WeakSpots, "Weak spots", RoundTextMax);
        var read = Optional(update.Read, "Read", RoundTextMax);
        var outcome = update.Outcome is null ? null : OneOf(update.Outcome, "Outcome", RoundOutcomes.All);
        var with = update.With?.Distinct().ToList();
        BothSetAndCleared(update.At, "at");
        BothSetAndCleared(format, "format");
        BothSetAndCleared(length, "length_minutes");
        BothSetAndCleared(title, "title");
        BothSetAndCleared(prep, "prep_notes");
        BothSetAndCleared(questions, "questions_asked");
        BothSetAndCleared(wentWell, "went_well");
        BothSetAndCleared(weakSpots, "weak_spots");
        BothSetAndCleared(read, "read");
        BothSetAndCleared(outcome, "outcome");

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var row = await db.InterviewRounds.SingleOrDefaultAsync(r => r.Id == roundId && r.ApplicationId == id, ct) ?? throw RoundNotFound(id, roundId);
        var oldWith = await db.InterviewRoundContacts.AsNoTracking().Where(l => l.RoundId == roundId).Select(l => l.ContactId).OrderBy(c => c).ToListAsync(ct);
        var previous = RoundValues(row, oldWith);
        if (update.On is { } on) row.On = on;
        if (kind is not null) row.Kind = kind;
        if (status is not null) row.Status = status;
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        // As when adding; a round already in the past may still have its status set back to scheduled where it stands.
        if (update.On is not null && row.Status == RoundStatuses.Scheduled && row.On < today)
            throw new ArgumentException($"A scheduled round cannot be dated before today ({today:yyyy-MM-dd}).");
        row.At = clear.Contains("at") ? null : update.At ?? row.At;
        row.Format = clear.Contains("format") ? null : format ?? row.Format;
        row.LengthMinutes = clear.Contains("length_minutes") ? null : length ?? row.LengthMinutes;
        row.Title = clear.Contains("title") ? null : title ?? row.Title;
        row.PrepNotes = clear.Contains("prep_notes") ? null : prep ?? row.PrepNotes;
        row.QuestionsAsked = clear.Contains("questions_asked") ? null : questions ?? row.QuestionsAsked;
        row.WentWell = clear.Contains("went_well") ? null : wentWell ?? row.WentWell;
        row.WeakSpots = clear.Contains("weak_spots") ? null : weakSpots ?? row.WeakSpots;
        row.Read = clear.Contains("read") ? null : read ?? row.Read;
        row.Outcome = clear.Contains("outcome") ? null : outcome ?? row.Outcome;
        row.UpdatedAt = time.GetUtcNow();
        if (with is not null)
        {
            await EnsureContactsAsync(db, id, with, ct);
            // A changed list replaces the links unfiltered: a hidden link to a removed contact goes too, so restoring the contact
            // does not put them back on a round whose contacts were reset meanwhile. The same list again leaves every link.
            if (!with.Order().SequenceEqual(oldWith))
            {
                // The log keeps the hidden links it drops, so it shows every contact the round had.
                var hidden = await db.InterviewRoundContacts.IgnoreQueryFilters().AsNoTracking()
                    .Where(l => l.RoundId == roundId && !oldWith.Contains(l.ContactId)).Select(l => l.ContactId).OrderBy(c => c).ToListAsync(ct);
                if (hidden.Count > 0) previous["with_hidden"] = hidden;
                await db.InterviewRoundContacts.IgnoreQueryFilters().Where(l => l.RoundId == roundId).ExecuteDeleteAsync(ct);
                foreach (var contact in with) db.InterviewRoundContacts.Add(new InterviewRoundContactRow { RoundId = roundId, ContactId = contact });
            }
        }
        await db.SaveChangesAsync(ct);
        var after = RoundValues(row, with is null ? oldWith : with.Order().ToList());
        if (!SameValues(previous, after))
        {
            await LogAsync(db, tool, id, null, $"Updated round {roundId} ({row.Kind}, {row.Status}, {row.On:yyyy-MM-dd}) of application {id}",
                "update_round", previous, ct);
        }
        var detail = await DetailOfAsync(db, row, ct);
        await tx.CommitAsync(ct);
        return detail;

        void BothSetAndCleared(object? value, string name)
        {
            if (value is not null && clear.Contains(name)) throw new ArgumentException($"\"{name}\" is both given and cleared.");
        }
    }

    /// <summary>Every round field plus its contact ids, for the change log.</summary>
    private static Dictionary<string, object?> RoundValues(InterviewRoundRow r, List<long> with) => new()
    {
        ["on"] = r.On, ["at"] = r.At, ["kind"] = r.Kind, ["format"] = r.Format, ["length_minutes"] = r.LengthMinutes, ["status"] = r.Status,
        ["title"] = r.Title, ["prep_notes"] = r.PrepNotes, ["questions_asked"] = r.QuestionsAsked, ["went_well"] = r.WentWell,
        ["weak_spots"] = r.WeakSpots, ["read"] = r.Read, ["outcome"] = r.Outcome, ["with"] = with,
    };

    /// <summary>One round of application <paramref name="id"/> with every text in full; a round of another application is not found.</summary>
    public async Task<RoundDetail> GetRoundAsync(long id, long roundId, CancellationToken ct)
    {
        await using var db = NewContext();
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var row = await db.InterviewRounds.AsNoTracking().SingleOrDefaultAsync(r => r.Id == roundId && r.ApplicationId == id, ct)
            ?? throw RoundNotFound(id, roundId);
        return await DetailOfAsync(db, row, ct);
    }

    /// <summary>The application's rounds, soonest first (date, then time with no time first, then id).</summary>
    public async Task<IReadOnlyList<RoundDetail>> RoundsAsync(long id, CancellationToken ct)
    {
        await using var db = NewContext();
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var rows = await db.InterviewRounds.AsNoTracking().Where(r => r.ApplicationId == id).ToListAsync(ct);
        var with = await WithOfAsync(db, rows.Select(r => r.Id).ToList(), ct);
        return Soonest(rows).Select(r => Detail(r, with)).ToList();
    }

    /// <summary>
    /// Scheduled rounds of open applications (lead, applied, interviewing, offer) dated today through today plus <paramref name="days"/>,
    /// and overdue ones (still scheduled, dated before today). Overdue first, then soonest; today is the local date.
    /// </summary>
    public async Task<IReadOnlyList<UpcomingRound>> UpcomingAsync(int days, CancellationToken ct)
    {
        if (days is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(days), days, "Days must be from 1 to 60.");
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        var last = today.AddDays(days);
        ApplicationStatus[] open = [ApplicationStatus.Lead, ApplicationStatus.Applied, ApplicationStatus.Interviewing, ApplicationStatus.Offer];
        await using var db = NewContext();
        var found = await (from r in db.InterviewRounds.AsNoTracking()
                           join a in db.Applications.AsNoTracking() on r.ApplicationId equals a.Id
                           where r.Status == RoundStatuses.Scheduled && r.On <= last && open.Contains(a.Status)
                           select new { Round = r, a.Company, a.Title }).ToListAsync(ct);
        var with = await WithOfAsync(db, found.Select(f => f.Round.Id).ToList(), ct);
        var byRound = found.ToDictionary(f => f.Round.Id);
        // Overdue rounds are dated before today, so soonest first puts them first.
        return Soonest(found.Select(f => f.Round))
            .Select(r => new UpcomingRound(Summary(r, with), byRound[r.Id].Company, byRound[r.Id].Title, r.On < today))
            .ToList();
    }

    private static IEnumerable<InterviewRoundRow> Soonest(IEnumerable<InterviewRoundRow> rows) =>
        rows.OrderBy(r => r.On).ThenBy(r => r.At).ThenBy(r => r.Id);

    private static async Task<RoundDetail> DetailOfAsync(JobRadarDbContext db, InterviewRoundRow row, CancellationToken ct) =>
        Detail(row, await WithOfAsync(db, [row.Id], ct));

    /// <summary>The contacts on each of the rounds, by name.</summary>
    private static async Task<ILookup<long, ContactView>> WithOfAsync(JobRadarDbContext db, List<long> roundIds, CancellationToken ct)
    {
        if (roundIds.Count == 0) return Array.Empty<ContactView>().ToLookup(_ => 0L);
        var links = await (from l in db.InterviewRoundContacts.AsNoTracking()
                           join c in db.ApplicationContacts.AsNoTracking() on l.ContactId equals c.Id
                           where roundIds.Contains(l.RoundId)
                           select new { l.RoundId, Contact = c }).ToListAsync(ct);
        return links.OrderBy(l => l.Contact.Name, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Contact.Id)
            .ToLookup(l => l.RoundId, l => ToView(l.Contact));
    }

    private static RoundSummary Summary(InterviewRoundRow r, ILookup<long, ContactView> with) =>
        new(r.Id, r.ApplicationId, r.On, r.At, r.Kind, r.Format, r.LengthMinutes, r.Status, r.Title, r.Outcome, with[r.Id].ToList());

    private static RoundDetail Detail(InterviewRoundRow r, ILookup<long, ContactView> with) =>
        new(Summary(r, with), r.PrepNotes, r.QuestionsAsked, r.WentWell, r.WeakSpots, r.Read);

    /// <summary>Refuses any id that is not a contact of application <paramref name="id"/>.</summary>
    private static async Task EnsureContactsAsync(JobRadarDbContext db, long id, List<long> contactIds, CancellationToken ct)
    {
        if (contactIds.Count == 0) return;
        var mine = await db.ApplicationContacts.Where(c => c.ApplicationId == id && contactIds.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
        foreach (var c in contactIds)
        {
            if (!mine.Contains(c)) throw ContactNotFound(id, c);
        }
    }

    private static KeyNotFoundException RoundNotFound(long id, long roundId) => new($"Round {roundId} is not on application {id}.");

    private static string OneOf(string value, string what, IReadOnlyList<string> all)
    {
        var v = value.Trim();
        if (!all.Contains(v, StringComparer.Ordinal)) throw new ArgumentException($"{what} must be one of: {string.Join(", ", all)}.");
        return v;
    }

    private static int? CleanLength(int? minutes)
    {
        if (minutes is < 1 or > MaxLengthMinutes) throw new ArgumentException($"Length must be from 1 to {MaxLengthMinutes} minutes.");
        return minutes;
    }
}
