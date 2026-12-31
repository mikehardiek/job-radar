using JobRadar.Data.Entities;

namespace JobRadar.App.Applications;

/// <summary>Settings of the applications tracker.</summary>
public sealed class ApplicationOptions
{
    /// <summary>Days after the applied date at which an application with no outcome is considered dead.</summary>
    public int DeadAfterDays { get; init; } = 21;
}

public sealed record AppliedInput(string? ResumeVariant, DateOnly AppliedOn);

public sealed record ManualApplicationInput(string Company, string Title, string? Url, string? ResumeVariant, DateOnly AppliedOn, string PostingText);

/// <summary>A role a recruiter brought before anything was applied to; <c>ContactedOn</c> is the first contact.</summary>
public sealed record LeadInput(string Company, string Title, string? Url, DateOnly ContactedOn, string? PostingText, string? RecruiterDetails);

/// <summary>An application made by hand; <c>Created</c> is false when an identical earlier one was returned instead.</summary>
public sealed record CreateResult(ApplicationSummary Application, bool Created);

/// <summary>
/// A field-only update: a null or blank value leaves the field as it is; <c>Clear</c> names fields to empty
/// (<c>whereItStands</c>, <c>comp</c>, <c>nextStep</c>, <c>resumeVariant</c>).
/// </summary>
public sealed record FieldUpdate(string? WhereItStands, string? Comp, string? NextStep, string? ResumeVariant, IReadOnlyCollection<string> Clear)
{
    public const string WhereItStandsField = "whereItStands";
    public const string CompField = "comp";
    public const string NextStepField = "nextStep";
    public const string ResumeVariantField = "resumeVariant";

    /// <summary>The names <c>Clear</c> may hold.</summary>
    public static IReadOnlyList<string> ClearNames { get; } = [WhereItStandsField, CompField, NextStepField, ResumeVariantField];
}

/// <summary>A row before and after a write.</summary>
public sealed record Changed(ApplicationSummary Before, ApplicationSummary After);

/// <summary>
/// Corrections of a row's company, title and applied date; null leaves the value as it is. <c>ClearAppliedOn</c> removes the
/// applied date of a lead (only a lead has none).
/// </summary>
public sealed record Correction(string? Company, string? Title, DateOnly? AppliedOn, bool ClearAppliedOn = false);

/// <summary>What a link or unlink did: the application after, the job it was linked to (or unlinked from), and whether anything changed.</summary>
public sealed record LinkOutcome(ApplicationSummary Application, long? JobId, bool Changed);

/// <summary>Applications matching a search: at most the requested number, newest status date first, and how many matched in all.</summary>
public sealed record FindResult(IReadOnlyList<ApplicationSummary> Items, int Total);

/// <summary>One line of the tracker. <c>DeadOn</c> is the applied date plus the setting; <c>ManualNeeded</c> is true when no posting text was captured.</summary>
public sealed record ApplicationSummary(
    long Id, long? JobId, string Company, string Title, ApplicationStatus Status, DateOnly? AppliedOn, DateOnly? StatusChangedOn, string? ResumeVariant,
    string? WhereItStands, string? Comp, string? NextStep, DateOnly? DeadOn, bool ManualNeeded)
{
    /// <summary>Where the row came from: "ui" (made in the app) or "tracker-import" (the tracker doc's cutover).</summary>
    public string Source { get; init; } = "";
}

/// <summary>The tracker in its three sections: in motion (lead, interviewing, offer), pending (applied) and concluded (the rest).</summary>
public sealed record ApplicationSections(
    IReadOnlyList<ApplicationSummary> InMotion, IReadOnlyList<ApplicationSummary> Pending, IReadOnlyList<ApplicationSummary> Concluded);

/// <summary>What <see cref="ApplicationService.SetStatusAsync"/> did: the status before and after, and whether anything changed.</summary>
public sealed record StatusChange(ApplicationStatus From, ApplicationStatus To, bool Changed);

public sealed record PostingCopyView(
    long Id, string Title, string Company, string? Location, string? PaySummary, string Url, string? ApplyUrl, string? DescriptionHtml,
    string DescriptionText, DateTimeOffset CapturedAt, string Source);

public sealed record ApplicationAnswer(long Id, int Position, string Question, string Answer);

public sealed record ApplicationNote(long Id, DateOnly On, string Text);

public sealed record ApplicationFileInfo(long Id, string Kind, string FileName, string ContentType, int SizeBytes, string Sha256, DateTimeOffset UploadedAt);

/// <summary>An application with its posting copy, files (metadata only), answers by position, notes newest first, contacts, interview rounds (soonest first) and the prep document's length (its HTML is <see cref="ApplicationService.PrepHtmlAsync"/>). <c>RepostedOn</c> is the earliest first-seen date of an open true copy seen after the applied date.</summary>
public sealed record ApplicationDetail(
    ApplicationSummary Summary, string? Url, string? LegacyNotes, PostingCopyView? Posting, IReadOnlyList<ApplicationFileInfo> Files,
    IReadOnlyList<ApplicationAnswer> Answers, IReadOnlyList<ApplicationNote> NoteList, DateOnly? RepostedOn,
    IReadOnlyList<ContactView> Contacts, IReadOnlyList<RoundDetail> Rounds, int PrepLength);

/// <summary>The outcome of a once-only file add: the file, whether it was just stored, or the reason it was refused.</summary>
public sealed record FileAdded(ApplicationFileInfo? File, bool Created, string? Error);

/// <summary>A job's company and title.</summary>
public sealed record JobCompany(long JobId, string Company, string Title);

/// <summary>One question and its answer, as given in a batch.</summary>
public sealed record AnswerPair(string Question, string Answer);

/// <summary>What a batch of answers did: the rows added, and the existing rows for pairs that were skipped as already there.</summary>
public sealed record AnswersAdded(IReadOnlyList<ApplicationAnswer> Added, IReadOnlyList<ApplicationAnswer> Skipped);

/// <summary>A stored file with its bytes.</summary>
public sealed record StoredFile(long Id, long ApplicationId, string FileName, string ContentType, byte[] Content);

/// <summary>A person on an application: a recruiter, hiring manager, interviewer or referral.</summary>
public sealed record ContactView(long Id, string Name, string? Role, string Relationship, string? Email, string? LinkedInUrl, string? Note);

/// <summary>A new contact. Relationship is one of <c>ContactRelationships.All</c>.</summary>
public sealed record ContactInput(string Name, string? Role, string Relationship, string? Email, string? LinkedInUrl, string? Note);

/// <summary>Changes to a contact: null leaves a field as it is; <see cref="Clear"/> names the optional fields to empty.</summary>
public sealed record ContactUpdate(string? Name, string? Role, string? Relationship, string? Email, string? LinkedInUrl, string? Note, IReadOnlyCollection<string> Clear)
{
    /// <summary>The fields <see cref="Clear"/> may name.</summary>
    public static IReadOnlyList<string> Clearable { get; } = ["role", "email", "linkedin_url", "note"];
}

/// <summary>An interview round without its long texts. <c>On</c> and <c>At</c> are local time; <c>With</c> is the contacts on it, by name.</summary>
public sealed record RoundSummary(
    long Id, long ApplicationId, DateOnly On, TimeOnly? At, string Kind, string? Format, int? LengthMinutes, string Status, string? Title, string? Outcome,
    IReadOnlyList<ContactView> With);

/// <summary>An interview round with every text in full.</summary>
public sealed record RoundDetail(RoundSummary Summary, string? PrepNotes, string? QuestionsAsked, string? WentWell, string? WeakSpots, string? Read);

/// <summary>A new round. A null <c>Status</c> is scheduled; <c>With</c> names contacts of the same application.</summary>
public sealed record RoundInput(
    DateOnly On, TimeOnly? At, string Kind, string? Format, int? LengthMinutes, string? Status, string? Title, string? PrepNotes, string? QuestionsAsked,
    string? WentWell, string? WeakSpots, string? Read, string? Outcome, IReadOnlyList<long>? With);

/// <summary>
/// Changes to a round: null leaves a field as it is; <see cref="Clear"/> names the optional fields to empty; a non-null
/// <c>With</c> replaces the round's contacts (empty takes them all off).
/// </summary>
public sealed record RoundUpdate(
    DateOnly? On, TimeOnly? At, string? Kind, string? Format, int? LengthMinutes, string? Status, string? Title, string? PrepNotes, string? QuestionsAsked,
    string? WentWell, string? WeakSpots, string? Read, string? Outcome, IReadOnlyList<long>? With, IReadOnlyCollection<string> Clear)
{
    /// <summary>The fields <see cref="Clear"/> may name.</summary>
    public static IReadOnlyList<string> Clearable { get; } =
        ["at", "format", "length_minutes", "title", "prep_notes", "questions_asked", "went_well", "weak_spots", "read", "outcome"];
}

/// <summary>An added round; <c>Created</c> is false when an identical earlier one was returned. <c>Status</c> is set when the add moved the application to interviewing.</summary>
public sealed record AddRoundResult(RoundDetail Round, bool Created, StatusChange? Status);

/// <summary>A scheduled round of an open application in the Upcoming window, or overdue (dated before today).</summary>
public sealed record UpcomingRound(RoundSummary Round, string Company, string Title, bool Overdue);

/// <summary>An application's prep document: <c>Text</c> is "" when none; <c>HasPrevious</c> says a version before the last change exists.</summary>
public sealed record PrepDocument(string Text, DateTimeOffset? UpdatedAt, bool HasPrevious);

/// <summary>What can be removed and restored: an application, or a note, answer, contact or file of one.</summary>
public enum RemovedKind { Application, Note, Answer, Contact, File }

/// <summary>The lower-case names of <see cref="RemovedKind"/>, as the tools take and show them.</summary>
public static class RemovedKinds
{
    public const string Names = "application, note, answer, contact, file";

    public static string Of(RemovedKind kind) => kind switch
    {
        RemovedKind.Application => "application",
        RemovedKind.Note => "note",
        RemovedKind.Answer => "answer",
        RemovedKind.Contact => "contact",
        RemovedKind.File => "file",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The kind a name (any case, surrounding spaces ignored) stands for; false for anything else, numbers included.</summary>
    public static bool TryParse(string? text, out RemovedKind kind)
    {
        foreach (var k in Enum.GetValues<RemovedKind>())
        {
            if (string.Equals(text?.Trim(), Of(k), StringComparison.OrdinalIgnoreCase))
            {
                kind = k;
                return true;
            }
        }
        kind = default;
        return false;
    }
}

/// <summary>What a remove did: stamped the row, or found it already removed (a retry).</summary>
public enum RemoveOutcome { Removed, AlreadyRemoved }

/// <summary>
/// A removed row: its kind, id, application, a label (an application's "Company, Title", a note's first 100 characters, an
/// answer's question, a contact's name, a file's name) and when it was removed (UTC).
/// </summary>
public sealed record RemovedItem(RemovedKind Kind, long ItemId, long ApplicationId, string Label, DateTimeOffset RemovedAt);

/// <summary>What a restore did; <c>Restored</c> is false when the row was not removed.</summary>
public sealed record RestoreOutcome(RemovedKind Kind, long ItemId, long ApplicationId, bool Restored);

/// <summary>An application's summary whether or not it is removed; <c>RemovedAt</c> is set when it is.</summary>
public sealed record RemovableSummary(ApplicationSummary Summary, DateTimeOffset? RemovedAt);
