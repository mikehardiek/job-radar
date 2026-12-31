using System.Security.Cryptography;
using JobRadar.App.Changes;
using JobRadar.App.Postings;
using JobRadar.Core.Text;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Applications;

/// <summary>
/// The applications tracker. Marking a job applied takes the same application lock as the marks on that job, so a double tap or
/// a retried mutation leaves one application and one posting copy. Writes only the application tables and PostingCopies; never a verdict.
/// </summary>
public sealed partial class ApplicationService(string connectionString, TimeProvider time, ApplicationOptions options)
{
    private const string Bin = JobRadarDbContext.BinaryCollation;

    private JobRadarDbContext NewContext() =>
        new(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connectionString).Options);

    // ---- creating applications ----

    /// <summary>
    /// Records that the job was applied to, with a frozen copy of the posting: the interested copy when there is one and it still
    /// stands for the job (the job closed, or its text did not change), else a fresh capture. When the job already had an application
    /// it is returned unchanged, the input is ignored, and <c>Created</c> is false. When the job's application was removed it is
    /// refused with <see cref="RemovedApplicationMessage"/>.
    /// </summary>
    public async Task<CreateResult> ApplyToJobAsync(long jobId, AppliedInput input, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var variant = CleanVariant(input.ResumeVariant);
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-action:{jobId}", ct);

        // Unfiltered: a removed application still holds the job (JobId is unique), so none is created; the caller is told to restore it.
        var existing = await db.Applications.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(a => a.JobId == jobId, ct);
        if (existing is not null)
        {
            if (existing.DeletedAt is not null) throw new TrackerRuleException(RemovedApplicationMessage(jobId, existing.Id));
            var summary = await SummaryOfAsync(db, existing, ct);
            await tx.CommitAsync(ct);
            return new CreateResult(summary, false);
        }

        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new KeyNotFoundException($"Job {jobId} does not exist.");
        var copy = await JobCopyAsync(db, job, ct);

        var row = new ApplicationRow
        {
            JobId = jobId, Company = Cut(job.Company, 200), CompanyNorm = Cut(job.CompanyNorm, 200), Title = Cut(job.Title, 300),
            TitleNorm = Cut(job.TitleNorm, 300), Status = ApplicationStatus.Applied, ResumeVariant = variant, AppliedOn = input.AppliedOn,
            StatusChangedOn = input.AppliedOn, Url = Cut(job.ApplyUrl ?? job.Url, 2000), PostingCopyId = copy.Id, Source = "ui",
        };
        db.Applications.Add(row);
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, row.Id, jobId, $"Marked job {jobId} applied as application {row.Id}, applied {input.AppliedOn:yyyy-MM-dd}",
            "delete_application", null, ct);
        var result = Summarize(row, copy.DescriptionText.Length == 0);
        await tx.CommitAsync(ct);
        return new CreateResult(result, true);
    }

    /// <summary>The application already made for the job, or null when there is none.</summary>
    public async Task<ApplicationSummary?> ApplicationForJobAsync(long jobId, CancellationToken ct)
    {
        await using var db = NewContext();
        var row = await db.Applications.AsNoTracking().FirstOrDefaultAsync(a => a.JobId == jobId, ct);
        return row is null ? null : await SummaryOfAsync(db, row, ct);
    }

    /// <summary>The company and title of a job, for confirming which posting an id names.</summary>
    public async Task<JobCompany> JobCompanyAsync(long jobId, CancellationToken ct)
    {
        await using var db = NewContext();
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new KeyNotFoundException($"Job {jobId} does not exist.");
        return new JobCompany(job.Id, job.Company, job.Title);
    }

    /// <summary>
    /// An application for a posting that is not in the radar: the pasted text becomes the posting copy. A double submit or a retry
    /// after a lost response returns the existing manual application with the same company, title, applied date and posting text
    /// (under an application lock on the company and title), so there is never a second one to delete; <c>Created</c> is then false.
    /// </summary>
    public async Task<CreateResult> CreateManualAsync(ManualApplicationInput input, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var company = Required(input.Company, "Company", 200);
        var title = Required(input.Title, "Title", 300);
        var url = CleanUrl(input.Url);
        var variant = CleanVariant(input.ResumeVariant);
        var text = input.PostingText ?? "";
        var html = PostingCopies.SafeHtml(text, out _);
        var companyNorm = CompanyNormOf(company);
        var titleNorm = Cut(Normalize.Title(title), 300);
        var plain = PostingCopies.PlainText(text);

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ManualLockName(companyNorm, titleNorm), ct);
        var same = await (
            from a in db.Applications.AsNoTracking()
            join c in db.PostingCopies.AsNoTracking() on a.PostingCopyId equals c.Id
            where a.Source == "ui" && a.JobId == null && a.CompanyNorm == companyNorm && a.TitleNorm == titleNorm && a.AppliedOn == input.AppliedOn
            orderby a.Id
            select new { App = a, c.DescriptionText }).ToListAsync(ct);
        if (same.FirstOrDefault(x => string.Equals(x.DescriptionText, plain, StringComparison.Ordinal)) is { } existing)
        {
            var found = Summarize(existing.App, existing.DescriptionText.Length == 0);
            await tx.CommitAsync(ct);
            return new CreateResult(found, false);
        }

        var copy = NewManualCopy(company, companyNorm, title, titleNorm, url, html, plain);
        db.PostingCopies.Add(copy);
        await db.SaveChangesAsync(ct);
        var row = new ApplicationRow
        {
            Company = company, CompanyNorm = copy.CompanyNorm, Title = title, TitleNorm = copy.TitleNorm, Status = ApplicationStatus.Applied,
            ResumeVariant = variant, AppliedOn = input.AppliedOn, StatusChangedOn = input.AppliedOn, Url = url, PostingCopyId = copy.Id, Source = "ui",
        };
        db.Applications.Add(row);
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, row.Id, null, $"Added application {row.Id}, applied {input.AppliedOn:yyyy-MM-dd}", "delete_application", null, ct);
        var result = Summarize(row, copy.DescriptionText.Length == 0);
        await tx.CommitAsync(ct);
        return new CreateResult(result, true);
    }

    /// <summary>
    /// A recruiter lead: in motion, not applied, with a posting copy (empty when no text was given) and a first note dated the contact
    /// date. Takes the same lock as <see cref="CreateManualAsync"/>; a retry with the same company, title, contact date, text and
    /// recruiter details (compared with the contact note's) returns the existing lead with <c>Created</c> false and writes no second
    /// note. A second lead that day for the same title from another recruiter is a new row.
    /// </summary>
    public async Task<CreateResult> CreateLeadAsync(LeadInput input, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var company = Required(input.Company, "Company", 200);
        var title = Required(input.Title, "Title", 300);
        var url = CleanUrl(input.Url);
        var details = Optional(input.RecruiterDetails, "Recruiter details", 2000);
        var text = input.PostingText ?? "";
        var html = PostingCopies.SafeHtml(text, out _);
        var companyNorm = CompanyNormOf(company);
        var titleNorm = Cut(Normalize.Title(title), 300);
        var plain = PostingCopies.PlainText(text);
        var noteText = $"{LeadNotePrefix}{input.ContactedOn:yyyy-MM-dd}" + (details is null ? "" : "\n" + details);

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ManualLockName(companyNorm, titleNorm), ct);
        var same = await (
            from a in db.Applications.AsNoTracking()
            join c in db.PostingCopies.AsNoTracking() on a.PostingCopyId equals c.Id
            where a.Source == "ui" && a.JobId == null && a.CompanyNorm == companyNorm && a.TitleNorm == titleNorm
                && a.Status == ApplicationStatus.Lead && a.StatusChangedOn == input.ContactedOn
            orderby a.Id
            select new { App = a, c.DescriptionText }).ToListAsync(ct);
        var contact = await ContactDetailsAsync(db, same.Select(x => x.App.Id).ToList(), ct);
        if (same.FirstOrDefault(x => string.Equals(x.DescriptionText, plain, StringComparison.Ordinal)
                && string.Equals(contact[x.App.Id], details, StringComparison.Ordinal)) is { } existing)
        {
            var found = Summarize(existing.App, existing.DescriptionText.Length == 0);
            await tx.CommitAsync(ct);
            return new CreateResult(found, false);
        }

        var copy = NewManualCopy(company, companyNorm, title, titleNorm, url, html, plain);
        db.PostingCopies.Add(copy);
        await db.SaveChangesAsync(ct);
        var row = new ApplicationRow
        {
            Company = company, CompanyNorm = copy.CompanyNorm, Title = title, TitleNorm = copy.TitleNorm, Status = ApplicationStatus.Lead,
            AppliedOn = null, StatusChangedOn = input.ContactedOn, Url = url, PostingCopyId = copy.Id, Source = "ui",
        };
        db.Applications.Add(row);
        await db.SaveChangesAsync(ct);
        var now = time.GetUtcNow();
        db.ApplicationNotes.Add(new ApplicationNoteRow { ApplicationId = row.Id, On = input.ContactedOn, Text = noteText, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, row.Id, null, $"Added lead {row.Id}, contacted {input.ContactedOn:yyyy-MM-dd}", "delete_application", null, ct);
        var result = Summarize(row, copy.DescriptionText.Length == 0);
        await tx.CommitAsync(ct);
        return new CreateResult(result, true);
    }

    /// <summary>
    /// Whether a repeated add for application <paramref name="id"/> brings nothing the row lacks: the posting text, recruiter details
    /// and resume variant are each blank or equal to the row's (its posting copy text, its lead contact note's details, its variant).
    /// </summary>
    public async Task<bool> CarriesNothingNewAsync(long id, string? postingText, string? recruiterDetails, string? resumeVariant, CancellationToken ct)
    {
        var plain = PostingCopies.PlainText(postingText ?? "");
        var details = Optional(recruiterDetails, "Recruiter details", 2000);
        var variant = CleanVariant(resumeVariant);
        await using var db = NewContext();
        var row = await db.Applications.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        if (variant is not null && !string.Equals(variant, row.ResumeVariant, StringComparison.Ordinal)) return false;
        if (plain.Trim().Length > 0)
        {
            var stored = row.PostingCopyId is { } copyId
                ? await db.PostingCopies.AsNoTracking().Where(c => c.Id == copyId).Select(c => c.DescriptionText).SingleOrDefaultAsync(ct)
                : null;
            if (!string.Equals(plain, stored, StringComparison.Ordinal)) return false;
        }
        if (details is not null)
        {
            var contact = await ContactDetailsAsync(db, [id], ct);
            if (!string.Equals(details, contact[id], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private const string LeadNotePrefix = "Recruiter lead, contacted ";

    /// <summary>
    /// The recruiter details of each application's lead contact note (its earliest note starting "Recruiter lead, contacted"): the
    /// text after the note's first line, or null when the note has none or there is no such note.
    /// </summary>
    private static async Task<Dictionary<long, string?>> ContactDetailsAsync(JobRadarDbContext db, List<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var notes = await db.ApplicationNotes.AsNoTracking()
            .Where(n => ids.Contains(n.ApplicationId) && n.Text.StartsWith(LeadNotePrefix))
            .OrderBy(n => n.Id)
            .Select(n => new { n.ApplicationId, n.Text })
            .ToListAsync(ct);
        return ids.Distinct().ToDictionary(id => id, id => DetailsOf(notes.FirstOrDefault(n => n.ApplicationId == id)?.Text));

        static string? DetailsOf(string? note)
        {
            var newline = note?.IndexOf('\n', StringComparison.Ordinal) ?? -1;
            return newline < 0 ? null : Optional(note![(newline + 1)..], "Recruiter details", int.MaxValue);
        }
    }

    private static string CompanyNormOf(string company)
    {
        var norm = Cut(Normalize.Company(company), 200);
        if (!norm.Any(char.IsLetterOrDigit)) throw new TrackerRuleException("Company must contain letters or digits.");
        return norm;
    }

    // sp_getapplock names are at most 255 characters, so the key is hashed.
    private static string ManualLockName(string companyNorm, string titleNorm) =>
        "jr-manual:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(companyNorm + "\n" + titleNorm)));

    private PostingCopyRow NewManualCopy(string company, string companyNorm, string title, string titleNorm, string? url, string html, string plain) => new()
    {
        JobId = null, Title = title, Company = company, CompanyNorm = companyNorm, TitleNorm = titleNorm,
        Url = url ?? "", DescriptionHtml = html.Length == 0 ? null : html, DescriptionText = plain,
        DescriptionHash = null, CapturedAt = time.GetUtcNow(), Source = PostingCopySources.Manual,
    };

    // ---- editing ----

    /// <summary>
    /// Writes only the given fields under the application lock: a null or blank value leaves the field, a name in <c>Clear</c>
    /// empties it. Returns the row before and after.
    /// </summary>
    public async Task<Changed> UpdateFieldsAsync(long id, FieldUpdate update, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        var clear = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in update.Clear ?? [])
        {
            if (!FieldUpdate.ClearNames.Contains(name, StringComparer.Ordinal))
            {
                throw new ArgumentException($"Unknown field to clear: \"{name}\". Valid names: {string.Join(", ", FieldUpdate.ClearNames)}.");
            }
            clear.Add(name);
        }
        var where = Optional(update.WhereItStands, "Where it stands", 500);
        var comp = Optional(update.Comp, "Comp", 200);
        var next = Optional(update.NextStep, "Next step", 500);
        var variant = CleanVariant(update.ResumeVariant);
        BothSetAndCleared(where, FieldUpdate.WhereItStandsField);
        BothSetAndCleared(comp, FieldUpdate.CompField);
        BothSetAndCleared(next, FieldUpdate.NextStepField);
        BothSetAndCleared(variant, FieldUpdate.ResumeVariantField);

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await db.Applications.SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        var before = await SummaryOfAsync(db, row, ct);
        row.WhereItStands = clear.Contains(FieldUpdate.WhereItStandsField) ? null : where ?? row.WhereItStands;
        row.Comp = clear.Contains(FieldUpdate.CompField) ? null : comp ?? row.Comp;
        row.NextStep = clear.Contains(FieldUpdate.NextStepField) ? null : next ?? row.NextStep;
        row.ResumeVariant = clear.Contains(FieldUpdate.ResumeVariantField) ? null : variant ?? row.ResumeVariant;
        var fields = new List<string>();
        if (!string.Equals(before.WhereItStands, row.WhereItStands, StringComparison.Ordinal)) fields.Add("where_it_stands");
        if (!string.Equals(before.Comp, row.Comp, StringComparison.Ordinal)) fields.Add("comp");
        if (!string.Equals(before.NextStep, row.NextStep, StringComparison.Ordinal)) fields.Add("next_step");
        if (!string.Equals(before.ResumeVariant, row.ResumeVariant, StringComparison.Ordinal)) fields.Add("resume_variant");
        await db.SaveChangesAsync(ct);
        if (fields.Count > 0)
        {
            await LogAsync(db, tool, id, row.JobId, $"Updated {string.Join(", ", fields)} of application {id}", "update_details",
                new Dictionary<string, object?>
                {
                    ["where_it_stands"] = before.WhereItStands, ["comp"] = before.Comp, ["next_step"] = before.NextStep, ["resume_variant"] = before.ResumeVariant,
                }, ct);
        }
        await tx.CommitAsync(ct);
        return new Changed(before, before with
        {
            WhereItStands = row.WhereItStands, Comp = row.Comp, NextStep = row.NextStep, ResumeVariant = row.ResumeVariant,
        });

        void BothSetAndCleared(string? value, string name)
        {
            if (value is not null && clear.Contains(name)) throw new ArgumentException($"\"{name}\" is both given and cleared.");
        }
    }

    /// <summary>
    /// Sets the status and writes a note "Status: old to new" dated <paramref name="on"/>. The same status again changes nothing.
    /// Applied, interviewing and offer set the applied date to <paramref name="on"/> when the row has none. A row linked to a radar
    /// job cannot go back to lead (the inbox treats any linked row as applied).
    /// </summary>
    public async Task<StatusChange> SetStatusAsync(long id, ApplicationStatus status, DateOnly on, string tool, CancellationToken ct)
    {
        if (!Enum.IsDefined(status)) throw new ArgumentOutOfRangeException(nameof(status));
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await db.Applications.SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        var from = row.Status;
        if (from == status)
        {
            await tx.CommitAsync(ct);
            return new StatusChange(from, status, false);
        }
        if (status == ApplicationStatus.Lead && row.JobId is not null)
        {
            throw new TrackerRuleException("A row linked to a radar job cannot go back to lead.");
        }
        var previous = StatusValues(row);
        ApplyStatus(db, row, status, on, time.GetUtcNow());
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, row.JobId,
            $"Status of application {id}: {ApplicationStatusNames.Of(from)} to {ApplicationStatusNames.Of(status)} on {on:yyyy-MM-dd}",
            "set_status, then correct_application", previous, ct);
        await tx.CommitAsync(ct);
        return new StatusChange(from, status, true);
    }

    /// <summary>The status values a status change overwrites, for the change log.</summary>
    private static Dictionary<string, object?> StatusValues(ApplicationRow row) => new()
    {
        ["status"] = ApplicationStatusNames.Of(row.Status), ["status_changed_on"] = row.StatusChangedOn, ["applied_on"] = row.AppliedOn,
    };

    /// <summary>
    /// The row change of a status change: the note "Status: old to new" dated <paramref name="on"/>, the status and its date, and the
    /// applied date when the row has none and the new status is applied, interviewing or offer. The caller holds the application lock and saves.
    /// </summary>
    private void ApplyStatus(JobRadarDbContext db, ApplicationRow row, ApplicationStatus status, DateOnly on, DateTimeOffset now)
    {
        db.ApplicationNotes.Add(new ApplicationNoteRow
        {
            ApplicationId = row.Id, On = on, Text = ApplicationStatusNames.Note(row.Status, status), CreatedAt = now, UpdatedAt = now,
        });
        row.Status = status;
        row.StatusChangedOn = on;
        if (row.AppliedOn is null && status is ApplicationStatus.Applied or ApplicationStatus.Interviewing or ApplicationStatus.Offer) row.AppliedOn = on;
    }

    /// <summary>
    /// Corrects the company, title or applied date (null leaves a value). Company and title are refused on a row linked to a radar
    /// job (it takes them from the job); they are renormalized and copied to the row's own posting copy (source manual or tracker).
    /// The applied date is refused when the row has none; the status date moves with it when no status change came since. Clearing
    /// the applied date is for a lead only (the status date stays); a lead with none to clear changes nothing. One note dated today
    /// records every change; a correction that changes nothing writes nothing.
    /// </summary>
    public async Task<Changed> CorrectAsync(long id, Correction correction, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(correction);
        if (correction.AppliedOn is not null && correction.ClearAppliedOn) throw new ArgumentException("Give applied_on or clear_applied_on, not both.");
        var company = correction.Company is null ? null : Required(correction.Company, "Company", 200);
        var title = correction.Title is null ? null : Required(correction.Title, "Title", 300);
        var companyNorm = company is null ? null : CompanyNormOf(company);

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await db.Applications.SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        var copy = row.PostingCopyId is { } copyId ? await db.PostingCopies.SingleOrDefaultAsync(c => c.Id == copyId, ct) : null;
        var before = Summarize(row, copy is null || copy.DescriptionText.Length == 0);
        var changeCompany = company is not null && !string.Equals(company, row.Company, StringComparison.Ordinal);
        var changeTitle = title is not null && !string.Equals(title, row.Title, StringComparison.Ordinal);
        if ((changeCompany || changeTitle) && row.JobId is not null)
        {
            throw new TrackerRuleException("A row linked to a radar job takes its company and title from the job; they cannot be corrected.");
        }
        if (correction.AppliedOn is not null && row.AppliedOn is null)
        {
            throw new TrackerRuleException("The row has no applied date to correct.");
        }
        if (correction.ClearAppliedOn && row.Status != ApplicationStatus.Lead)
        {
            throw new TrackerRuleException("Only a lead has no applied date; set the status to lead first.");
        }
        var changeApplied = correction.AppliedOn is { } newApplied && newApplied != row.AppliedOn;
        var clearApplied = correction.ClearAppliedOn && row.AppliedOn is not null;

        var lines = new List<string>();
        var owned = copy is not null && copy.Source is PostingCopySources.Manual or PostingCopySources.Tracker ? copy : null;
        var previous = new Dictionary<string, object?>
        {
            ["company"] = row.Company, ["title"] = row.Title, ["applied_on"] = row.AppliedOn, ["status_changed_on"] = row.StatusChangedOn,
            ["posting_copy_company"] = copy?.Company, ["posting_copy_title"] = copy?.Title,
        };
        var corrected = new List<string>();
        if (changeCompany)
        {
            lines.Add($"Corrected company: {row.Company} to {company}");
            corrected.Add("company");
            row.Company = company!;
            row.CompanyNorm = companyNorm!;
            if (owned is not null)
            {
                owned.Company = company!;
                owned.CompanyNorm = companyNorm!;
            }
        }
        if (changeTitle)
        {
            var titleNorm = Cut(Normalize.Title(title), 300);
            lines.Add($"Corrected title: {row.Title} to {title}");
            corrected.Add("title");
            row.Title = title!;
            row.TitleNorm = titleNorm;
            if (owned is not null)
            {
                owned.Title = title!;
                owned.TitleNorm = titleNorm;
            }
        }
        if (changeApplied)
        {
            var old = row.AppliedOn!.Value;
            var to = correction.AppliedOn!.Value;
            lines.Add($"Corrected applied date: {old:yyyy-MM-dd} to {to:yyyy-MM-dd}");
            corrected.Add($"applied date {old:yyyy-MM-dd} to {to:yyyy-MM-dd}");
            if (row.StatusChangedOn == old) row.StatusChangedOn = to;
            row.AppliedOn = to;
        }
        if (clearApplied)
        {
            var old = row.AppliedOn!.Value;
            lines.Add($"Corrected applied date: {old:yyyy-MM-dd} to none");
            corrected.Add($"applied date {old:yyyy-MM-dd} to none");
            row.AppliedOn = null;
        }
        if (lines.Count > 0)
        {
            var now = time.GetUtcNow();
            db.ApplicationNotes.Add(new ApplicationNoteRow
            {
                ApplicationId = id, On = DateOnly.FromDateTime(time.GetLocalNow().DateTime), Text = string.Join("\n", lines), CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync(ct);
            // correct_application refuses applied_on on a row with none, so a cleared applied date is put back through set_status.
            const string restoreApplied = "set_status applied (on the previous applied_on), then set_status lead (on the previous status_changed_on)";
            var undo = !clearApplied ? "correct_application"
                : changeCompany || changeTitle ? $"correct_application, then {restoreApplied}"
                : restoreApplied;
            await LogAsync(db, tool, id, row.JobId, $"Corrected {string.Join(", ", corrected)} of application {id}", undo, previous, ct);
        }
        await tx.CommitAsync(ct);
        return new Changed(before, Summarize(row, before.ManualNeeded));
    }

    /// <summary>
    /// Adds posting text to a row that has none: a row with no copy (a tracker import) gets a new manual copy; an empty copy of its
    /// own (manual or tracker) gets the text. A copy captured from a radar job is refused (the job's text is the record), and so is
    /// a row that already has text.
    /// </summary>
    public async Task SetPostingTextAsync(long id, string text, string tool, CancellationToken ct)
    {
        var raw = text ?? "";
        var plain = PostingCopies.PlainText(raw);
        if (plain.Trim().Length == 0) throw new ArgumentException("Posting text is required.");
        var html = PostingCopies.SafeHtml(raw, out _);

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await db.Applications.SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        var copy = row.PostingCopyId is { } copyId ? await db.PostingCopies.SingleOrDefaultAsync(c => c.Id == copyId, ct) : null;
        if (copy is null)
        {
            copy = NewManualCopy(row.Company, row.CompanyNorm, row.Title, row.TitleNorm, row.Url, html, plain);
            db.PostingCopies.Add(copy);
            await db.SaveChangesAsync(ct);
            row.PostingCopyId = copy.Id;
        }
        else if (copy.Source is not (PostingCopySources.Manual or PostingCopySources.Tracker))
        {
            throw new TrackerRuleException("The posting copy was captured from the radar job, so its text cannot be set; add the text as a note instead.");
        }
        else if (copy.DescriptionText.Length > 0)
        {
            throw new TrackerRuleException("The application already has posting text.");
        }
        else
        {
            copy.DescriptionHtml = html.Length == 0 ? null : html;
            copy.DescriptionText = plain;
            copy.CapturedAt = time.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, row.JobId, $"Set the posting text of application {id} (copy {copy.Id})", null, null, ct);
        await tx.CommitAsync(ct);
    }

    // ---- reading ----

    public async Task<ApplicationSections> ListAsync(CancellationToken ct)
    {
        await using var db = NewContext();
        var rows = await (
            from a in db.Applications.AsNoTracking()
            join c in db.PostingCopies.AsNoTracking() on a.PostingCopyId equals c.Id into copies
            from c in copies.DefaultIfEmpty()
            select new { App = a, Empty = c == null || c.DescriptionText == "" }).ToListAsync(ct);
        var all = rows.Select(r => Summarize(r.App, r.Empty)).ToList();
        var inMotion = all.Where(a => a.Status is ApplicationStatus.Lead or ApplicationStatus.Interviewing or ApplicationStatus.Offer)
            .OrderByDescending(a => a.StatusChangedOn).ThenByDescending(a => a.Id).ToList();
        var pending = all.Where(a => a.Status == ApplicationStatus.Applied)
            .OrderBy(a => a.DeadOn ?? DateOnly.MaxValue).ThenBy(a => a.Id).ToList();
        var concluded = all.Where(a => a.Status is not (ApplicationStatus.Lead or ApplicationStatus.Interviewing or ApplicationStatus.Offer or ApplicationStatus.Applied))
            .OrderByDescending(a => a.StatusChangedOn).ThenByDescending(a => a.Id).ToList();
        return new ApplicationSections(inMotion, pending, concluded);
    }

    /// <summary>
    /// Applications of any status whose normalized company contains the normalized text, or whose normalized title does (accents
    /// ignored on both sides), newest status date first; at most <paramref name="max"/>, with the total count.
    /// </summary>
    public async Task<FindResult> FindAsync(string text, int max, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(max);
        var company = Fold(Normalize.Company(text));
        var title = Fold(Normalize.Title(text));
        if (!company.Any(char.IsLetterOrDigit) && !title.Any(char.IsLetterOrDigit))
        {
            throw new ArgumentException("Search text must contain letters or digits.");
        }

        await using var db = NewContext();
        var rows = await SummariesAsync(db.Applications.AsNoTracking(), db, ct);
        var hits = rows
            .Where(r => (company.Length > 0 && Fold(r.App.CompanyNorm).Contains(company, StringComparison.Ordinal))
                || (title.Length > 0 && Fold(r.App.TitleNorm).Contains(title, StringComparison.Ordinal)))
            .Select(r => r.Summary)
            .OrderByDescending(a => a.StatusChangedOn).ThenByDescending(a => a.Id)
            .ToList();
        return new FindResult(hits.Take(max).ToList(), hits.Count);
    }

    /// <summary>
    /// Open applications (lead, applied, interviewing, offer) at the same company by <see cref="SameCompany"/>, linked to a job or
    /// not, newest status date first. Open rows are few, so they are compared in memory.
    /// </summary>
    public async Task<IReadOnlyList<ApplicationSummary>> OpenAtCompanyAsync(string company, CancellationToken ct)
    {
        _ = CompanyNormOf(company ?? "");
        await using var db = NewContext();
        var query = db.Applications.AsNoTracking().Where(a =>
            a.Status == ApplicationStatus.Lead || a.Status == ApplicationStatus.Applied
            || a.Status == ApplicationStatus.Interviewing || a.Status == ApplicationStatus.Offer);
        var rows = await SummariesAsync(query, db, ct);
        return rows.Where(r => SameCompany(r.App.Company, company)).Select(r => r.Summary)
            .OrderByDescending(a => a.StatusChangedOn).ThenByDescending(a => a.Id).ToList();
    }

    /// <summary>
    /// Whether two company names are the same company: <see cref="Normalize.Company"/> on both sides, accents removed, then ordinal
    /// equality ("Café Corp, Inc." and "cafe corp" are the same). A name with no letters or digits matches nothing. Find,
    /// open-at-company and the tools' company guard all use this comparison.
    /// </summary>
    public static bool SameCompany(string? a, string? b)
    {
        var x = Fold(Normalize.Company(a));
        var y = Fold(Normalize.Company(b));
        return x.Any(char.IsLetterOrDigit) && string.Equals(x, y, StringComparison.Ordinal);
    }

    private async Task<List<(ApplicationRow App, ApplicationSummary Summary)>> SummariesAsync(
        IQueryable<ApplicationRow> apps, JobRadarDbContext db, CancellationToken ct)
    {
        var rows = await (
            from a in apps
            join c in db.PostingCopies.AsNoTracking() on a.PostingCopyId equals c.Id into copies
            from c in copies.DefaultIfEmpty()
            select new { App = a, Empty = c == null || c.DescriptionText == "" }).ToListAsync(ct);
        return rows.Select(r => (r.App, Summarize(r.App, r.Empty))).ToList();
    }

    /// <summary>The text with accents removed ("café" reads as "cafe"), for comparing only; stored norms keep their accents.</summary>
    private static string Fold(string text)
    {
        var decomposed = text.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(c);
        }
        return sb.ToString().Normalize(System.Text.NormalizationForm.FormC);
    }

    public async Task<ApplicationDetail> GetAsync(long id, CancellationToken ct)
    {
        await using var db = NewContext();
        var row = await db.Applications.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        var copy = row.PostingCopyId is { } copyId
            ? await db.PostingCopies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == copyId, ct)
            : null;
        var files = await db.ApplicationFiles.AsNoTracking().Where(f => f.ApplicationId == id).OrderBy(f => f.Id)
            .Select(f => new ApplicationFileInfo(f.Id, f.Kind, f.FileName, f.ContentType, f.SizeBytes, f.Sha256, f.UploadedAt)).ToListAsync(ct);
        var answers = await db.ApplicationAnswers.AsNoTracking().Where(a => a.ApplicationId == id).OrderBy(a => a.Position).ThenBy(a => a.Id)
            .Select(a => new ApplicationAnswer(a.Id, a.Position, a.Question, a.Answer)).ToListAsync(ct);
        var notes = await db.ApplicationNotes.AsNoTracking().Where(n => n.ApplicationId == id).OrderByDescending(n => n.On).ThenByDescending(n => n.Id)
            .Select(n => new ApplicationNote(n.Id, n.On, n.Text)).ToListAsync(ct);
        var posting = copy is null ? null : new PostingCopyView(
            copy.Id, copy.Title, copy.Company, copy.Location, copy.PaySummary, copy.Url, copy.ApplyUrl, ShownHtml(copy), copy.DescriptionText,
            copy.CapturedAt, copy.Source);
        var reposted = copy is null || row.AppliedOn is not { } applied ? null : await RepostedOnAsync(db, copy, applied, ct);
        var contacts = await ContactsAsync(id, ct);
        var rounds = await RoundsAsync(id, ct);
        var prepLength = await PrepLengthAsync(id, ct);
        return new ApplicationDetail(
            Summarize(row, copy is null || copy.DescriptionText.Length == 0), row.Url, row.Notes, posting, files, answers, notes, reposted,
            contacts, rounds, prepLength);
    }

    /// <summary>The application's summary alone (no posting copy, files, notes, rounds or prep document), for checks before a write.</summary>
    public async Task<ApplicationSummary> SummaryAsync(long id, CancellationToken ct)
    {
        await using var db = NewContext();
        var row = await db.Applications.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) ?? throw NotFound(id);
        return await SummaryOfAsync(db, row, ct);
    }

    /// <summary>
    /// The stored copy HTML sanitized again on every read, so a restored or hand-edited row, or a copy stored before a sanitizer fix,
    /// never renders old markup. HTML over <see cref="PostingCopies.MaxRichLength"/> falls back to the plain text.
    /// </summary>
    private static string? ShownHtml(PostingCopyRow copy)
    {
        if (copy.DescriptionHtml is not { Length: > 0 } stored) return null;
        if (stored.Length > PostingCopies.MaxRichLength) return PostingHtml.FromPlainText(copy.DescriptionText);
        var html = PostingHtml.Sanitize(stored);
        return html.Length == 0 ? null : html;
    }

    /// <summary>
    /// The earliest first-seen date of an open true copy (same company, title and description hash as the stored posting copy)
    /// first seen after the applied date, else null.
    /// </summary>
    private static async Task<DateOnly?> RepostedOnAsync(JobRadarDbContext db, PostingCopyRow copy, DateOnly applied, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(copy.DescriptionHash)) return null;
        var from = new DateTimeOffset(applied.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var sql = $"""
            SELECT TOP 1 j.FirstSeen AS Value
            FROM Jobs j JOIN JobDescriptions d ON d.JobId = j.Id
            WHERE j.Status = 'open' AND j.FirstSeen >= @from
              AND j.CompanyNorm COLLATE {Bin} = @company COLLATE {Bin}
              AND j.TitleNorm COLLATE {Bin} = @title COLLATE {Bin}
              AND d.DescriptionHash COLLATE {Bin} = @hash COLLATE {Bin}
            ORDER BY j.FirstSeen
            """;
        var first = await db.Database.SqlQueryRaw<DateTimeOffset>(
            sql, new SqlParameter("@from", from), new SqlParameter("@company", copy.CompanyNorm), new SqlParameter("@title", copy.TitleNorm),
            new SqlParameter("@hash", copy.DescriptionHash)).ToListAsync(ct);
        return first.Count == 0 ? null : DateOnly.FromDateTime(first[0].UtcDateTime);
    }

    // ---- answers ----

    /// <summary>
    /// Adds 1 to 50 answers in one transaction, after the existing ones. A pair equal (question trimmed, both ordinal) to an answer that
    /// existed before the call is skipped and returned in <c>Skipped</c>, so a retried batch adds nothing; repeats inside the batch are all added.
    /// </summary>
    public async Task<AnswersAdded> AddAnswersAsync(long id, IReadOnlyList<AnswerPair> pairs, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        if (pairs.Count is < 1 or > 50) throw new ArgumentException("Give 1 to 50 answers.");
        var clean = pairs.Select(p => (Question: Required(p.Question, "Question", 1000), Answer: CleanAnswer(p.Answer))).ToList();
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var before = await db.ApplicationAnswers.AsNoTracking().Where(a => a.ApplicationId == id).OrderBy(a => a.Position).ThenBy(a => a.Id).ToListAsync(ct);
        var next = (before.Count == 0 ? -1 : before.Max(a => a.Position)) + 1;
        var now = time.GetUtcNow();
        var added = new List<ApplicationAnswerRow>();
        var skipped = new List<ApplicationAnswer>();
        foreach (var (question, answer) in clean)
        {
            var same = before.FirstOrDefault(b => string.Equals(b.Question, question, StringComparison.Ordinal)
                && string.Equals(b.Answer, answer, StringComparison.Ordinal));
            if (same is not null)
            {
                skipped.Add(new ApplicationAnswer(same.Id, same.Position, same.Question, same.Answer));
                continue;
            }
            var row = new ApplicationAnswerRow
            {
                ApplicationId = id, Position = next++, Question = question, Answer = answer, CreatedAt = now, UpdatedAt = now,
            };
            db.ApplicationAnswers.Add(row);
            added.Add(row);
        }
        await db.SaveChangesAsync(ct);
        if (added.Count > 0)
        {
            await LogAsync(db, tool, id, null, $"Added answers {string.Join(", ", added.Select(r => r.Id))} to application {id}", "remove_answer", null, ct);
        }
        await tx.CommitAsync(ct);
        return new AnswersAdded(added.Select(r => new ApplicationAnswer(r.Id, r.Position, r.Question, r.Answer)).ToList(), skipped);
    }

    /// <summary>Changes the question, the answer or both of an answer; null leaves a part as it is and an empty answer clears it.</summary>
    public async Task<ApplicationAnswer> UpdateAnswerPartsAsync(long id, long answerId, string? question, string? answer, string tool, CancellationToken ct)
    {
        if (question is null && answer is null) throw new ArgumentException("Give question or answer.");
        var q = question is null ? null : Required(question, "Question", 1000);
        var a = answer is null ? null : CleanAnswer(answer);
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await db.ApplicationAnswers.SingleOrDefaultAsync(x => x.Id == answerId && x.ApplicationId == id, ct)
            ?? throw new KeyNotFoundException($"Answer {answerId} does not exist on application {id}.");
        var previous = new Dictionary<string, object?> { ["question"] = row.Question, ["answer"] = row.Answer };
        var changed = (q is not null && !string.Equals(q, row.Question, StringComparison.Ordinal))
            || (a is not null && !string.Equals(a, row.Answer, StringComparison.Ordinal));
        if (q is not null) row.Question = q;
        if (a is not null) row.Answer = a;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        if (changed) await LogAsync(db, tool, id, null, $"Updated answer {answerId} of application {id}", "update_answer", previous, ct);
        await tx.CommitAsync(ct);
        return new ApplicationAnswer(row.Id, row.Position, row.Question, row.Answer);
    }

    /// <summary>One answer of application <paramref name="id"/>; null when there is no such answer on it.</summary>
    public async Task<ApplicationAnswer?> GetAnswerAsync(long id, long answerId, CancellationToken ct)
    {
        await using var db = NewContext();
        var a = await db.ApplicationAnswers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == answerId && x.ApplicationId == id, ct);
        return a is null ? null : new ApplicationAnswer(a.Id, a.Position, a.Question, a.Answer);
    }

    /// <summary>The answers of an application in position order.</summary>
    public async Task<IReadOnlyList<ApplicationAnswer>> AnswersAsync(long id, CancellationToken ct)
    {
        await using var db = NewContext();
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        return await db.ApplicationAnswers.AsNoTracking().Where(a => a.ApplicationId == id).OrderBy(a => a.Position).ThenBy(a => a.Id)
            .Select(a => new ApplicationAnswer(a.Id, a.Position, a.Question, a.Answer)).ToListAsync(ct);
    }

    private static string CleanAnswer(string? answer)
    {
        var v = answer ?? "";
        if (v.Length > 20000) throw new ArgumentException("Answer is longer than 20000 characters.");
        return v;
    }

    /// <summary>Puts the answers in the given order; the list must name every answer of the application exactly once.</summary>
    public async Task ReorderAnswersAsync(long id, IReadOnlyList<long> answerIds, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(answerIds);
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var rows = await db.ApplicationAnswers.Where(a => a.ApplicationId == id).ToListAsync(ct);
        if (answerIds.Count != rows.Count || answerIds.Distinct().Count() != rows.Count || rows.Any(r => !answerIds.Contains(r.Id)))
        {
            throw new ArgumentException("The order must list every answer of the application exactly once.", nameof(answerIds));
        }
        var oldOrder = rows.OrderBy(r => r.Position).ThenBy(r => r.Id).Select(r => r.Id).ToList();
        var now = time.GetUtcNow();
        var moved = false;
        for (var i = 0; i < answerIds.Count; i++)
        {
            var row = rows.Single(r => r.Id == answerIds[i]);
            if (row.Position == i) continue;
            row.Position = i;
            row.UpdatedAt = now;
            moved = true;
        }
        await db.SaveChangesAsync(ct);
        if (moved)
        {
            await LogAsync(db, tool, id, null, $"Reordered the answers of application {id}", "reorder_answers",
                new Dictionary<string, object?> { ["answer_ids"] = oldOrder }, ct);
        }
        await tx.CommitAsync(ct);
    }

    // ---- notes ----

    /// <summary>
    /// Adds a note unless the application already has one with the same text (exact, after trimming) on the same date; then that
    /// note is returned with <c>Created</c> false. Takes the application lock, so two identical calls at once add one note.
    /// </summary>
    public async Task<(ApplicationNote Note, bool Created)> AddNoteOnceAsync(long id, DateOnly on, string text, string tool, CancellationToken ct)
    {
        var t = Required(text, "Note", 20000);
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var sameDay = await db.ApplicationNotes.AsNoTracking().Where(n => n.ApplicationId == id && n.On == on).OrderBy(n => n.Id).ToListAsync(ct);
        if (sameDay.FirstOrDefault(n => string.Equals(n.Text, t, StringComparison.Ordinal)) is { } existing)
        {
            await tx.CommitAsync(ct);
            return (new ApplicationNote(existing.Id, existing.On, existing.Text), false);
        }
        var now = time.GetUtcNow();
        var row = new ApplicationNoteRow { ApplicationId = id, On = on, Text = t, CreatedAt = now, UpdatedAt = now };
        db.ApplicationNotes.Add(row);
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, null, $"Added note {row.Id} dated {on:yyyy-MM-dd} to application {id}", "remove_note", null, ct);
        await tx.CommitAsync(ct);
        return (new ApplicationNote(row.Id, row.On, row.Text), true);
    }

    /// <summary>
    /// Changes the date, the text or both of a note under the application lock; null leaves a part as it is. Values equal to the
    /// note's change nothing and log nothing. A removed note, or a note of another application, is not found.
    /// </summary>
    public async Task<(ApplicationNote Note, bool Changed)> UpdateNotePartsAsync(
        long id, long noteId, DateOnly? on, string? text, string tool, CancellationToken ct)
    {
        if (on is null && text is null) throw new ArgumentException("Give on or text.");
        var t = text is null ? null : Required(text, "Note", 20000);
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        var row = await db.ApplicationNotes.SingleOrDefaultAsync(n => n.Id == noteId && n.ApplicationId == id, ct)
            ?? throw new KeyNotFoundException($"Note {noteId} does not exist on application {id}.");
        var changed = (on is { } day && day != row.On) || (t is not null && !string.Equals(t, row.Text, StringComparison.Ordinal));
        if (!changed)
        {
            await tx.CommitAsync(ct);
            return (new ApplicationNote(row.Id, row.On, row.Text), false);
        }
        var previous = new Dictionary<string, object?> { ["on"] = row.On, ["text"] = row.Text };
        if (on is { } newOn) row.On = newOn;
        if (t is not null) row.Text = t;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, null, $"Updated note {noteId} of application {id}", "update_note", previous, ct);
        await tx.CommitAsync(ct);
        return (new ApplicationNote(row.Id, row.On, row.Text), true);
    }

    // ---- files ----

    /// <summary>
    /// Stores a PDF, DOCX, or UTF-8 text file of at most 10 MB (a refused file leaves no row and the result carries the reason), and
    /// nothing when the application already has a file with the same SHA-256: that file is returned with <c>Created</c> false. Takes the application lock, so two identical uploads at once store one file.
    /// </summary>
    public async Task<FileAdded> AddFileOnceAsync(long id, string kind, string fileName, Stream content, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!ApplicationFileKinds.All.Contains(kind)) return new FileAdded(null, false, "Unknown file kind.");
        var name = Path.GetFileName(fileName ?? "").Trim();
        if (name.Length > 260) name = name[^260..];
        var bytes = await ReadLimitedAsync(content, FileRules.MaxBytes + 1, ct);
        var error = FileRules.Check(name, bytes, bytes.Length);
        if (error is not null) return new FileAdded(null, false, error);

        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var existing = await db.ApplicationFiles.AsNoTracking().Where(f => f.ApplicationId == id && f.Sha256 == sha).OrderBy(f => f.Id)
            .Select(f => new ApplicationFileInfo(f.Id, f.Kind, f.FileName, f.ContentType, f.SizeBytes, f.Sha256, f.UploadedAt)).FirstOrDefaultAsync(ct);
        if (existing is not null)
        {
            await tx.CommitAsync(ct);
            return new FileAdded(existing, false, null);
        }
        var row = new ApplicationFileRow
        {
            ApplicationId = id, Kind = kind, FileName = name, ContentType = FileRules.ContentTypeOf(name)!, SizeBytes = bytes.Length,
            Sha256 = sha, Content = bytes, UploadedAt = time.GetUtcNow(),
        };
        db.ApplicationFiles.Add(row);
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, null, $"Attached file {row.Id} ({kind}, {row.SizeBytes} bytes) to application {id}", "remove_file", null, ct);
        await tx.CommitAsync(ct);
        return new FileAdded(new ApplicationFileInfo(row.Id, row.Kind, row.FileName, row.ContentType, row.SizeBytes, row.Sha256, row.UploadedAt), true, null);
    }

    /// <summary>The files of an application (metadata only) in upload order.</summary>
    public async Task<IReadOnlyList<ApplicationFileInfo>> FilesAsync(long id, CancellationToken ct)
    {
        await using var db = NewContext();
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        return await db.ApplicationFiles.AsNoTracking().Where(f => f.ApplicationId == id).OrderBy(f => f.Id)
            .Select(f => new ApplicationFileInfo(f.Id, f.Kind, f.FileName, f.ContentType, f.SizeBytes, f.Sha256, f.UploadedAt)).ToListAsync(ct);
    }

    /// <summary>A file of application <paramref name="id"/> with its bytes; null when there is no such file on it.</summary>
    public async Task<StoredFile?> GetFileAsync(long id, long fileId, CancellationToken ct)
    {
        await using var db = NewContext();
        var f = await db.ApplicationFiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == fileId && x.ApplicationId == id, ct);
        return f is null ? null : new StoredFile(f.Id, f.ApplicationId, f.FileName, f.ContentType, f.Content);
    }

    // ---- helpers ----

    /// <summary>Whether two sets of logged values are equal key by key; id lists compare by their items.</summary>
    private static bool SameValues(IReadOnlyDictionary<string, object?> a, IReadOnlyDictionary<string, object?> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var other)
            && (kv.Value is IEnumerable<long> x && other is IEnumerable<long> y ? x.SequenceEqual(y) : Equals(kv.Value, other)));

    /// <summary>Adds and saves one change-log row in the caller's transaction, stamped now.</summary>
    private async Task LogAsync(
        JobRadarDbContext db, string tool, long? applicationId, long? jobId, string summary, string? undoWith,
        IReadOnlyDictionary<string, object?>? previous, CancellationToken ct)
    {
        ChangeLogs.Add(db, time.GetUtcNow(), tool, applicationId, jobId, summary, undoWith, previous);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream s, int limit, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        while (ms.Length < limit)
        {
            var read = await s.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - ms.Length)), ct);
            if (read == 0) break;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private ApplicationSummary Summarize(ApplicationRow a, bool manualNeeded) => new(
        a.Id, a.JobId, a.Company, a.Title, a.Status, a.AppliedOn, a.StatusChangedOn, a.ResumeVariant, a.WhereItStands, a.Comp, a.NextStep,
        a.Status == ApplicationStatus.Applied ? a.AppliedOn?.AddDays(options.DeadAfterDays) : null, manualNeeded) { Source = a.Source };

    private async Task<ApplicationSummary> SummaryOfAsync(JobRadarDbContext db, ApplicationRow a, CancellationToken ct)
    {
        var empty = a.PostingCopyId is not { } id
            || await db.PostingCopies.AsNoTracking().Where(c => c.Id == id).Select(c => c.DescriptionText.Length == 0).SingleOrDefaultAsync(ct);
        return Summarize(a, empty);
    }

    private static KeyNotFoundException NotFound(long id) => new($"Application {id} does not exist.");

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    private static string Required(string? value, string what, int max)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0) throw new ArgumentException($"{what} is required.");
        if (v.Length > max) throw new ArgumentException($"{what} is longer than {max} characters.");
        return v;
    }

    private static string? Optional(string? value, string what, int max)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0) return null;
        if (v.Length > max) throw new ArgumentException($"{what} is longer than {max} characters.");
        return v;
    }

    private static string? CleanVariant(string? value) => Optional(value, "Resume variant", 50);

    private static string? CleanUrl(string? value)
    {
        var v = Optional(value, "Url", 2000);
        if (v is null) return null;
        if (!Uri.TryCreate(v, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException("Url must be an http or https address.");
        return v;
    }

    private static async Task LockAsync(JobRadarDbContext db, string resource, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync(
            $"DECLARE @r int; EXEC @r = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000; IF @r < 0 THROW 50001, 'Could not lock the application.', 1;",
            ct);
    }
}
