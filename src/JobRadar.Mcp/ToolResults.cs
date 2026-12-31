using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using JobRadar.App.Applications;
using JobRadar.App.Changes;
using JobRadar.App.Inbox;
using JobRadar.App.Runs;

namespace JobRadar.Mcp;

/// <summary>One application as every tool shows it: no posting or note text.</summary>
public sealed record ApplicationView(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("company")] string Company,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("appliedOn")] DateOnly? AppliedOn,
    [property: JsonPropertyName("statusChangedOn")] DateOnly? StatusChangedOn,
    [property: JsonPropertyName("deadOn")] DateOnly? DeadOn,
    [property: JsonPropertyName("whereItStands")] string? WhereItStands,
    [property: JsonPropertyName("nextStep")] string? NextStep,
    [property: JsonPropertyName("comp")] string? Comp,
    [property: JsonPropertyName("jobLinked")] bool JobLinked)
{
    /// <summary>The linked job's id; set only where a tool says so (<c>mark_applied</c>'s <c>existing</c> rows).</summary>
    [JsonPropertyName("jobId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? JobId { get; init; }

    /// <summary>As <see cref="Of(IEnumerable{ApplicationSummary})"/>, with <see cref="JobId"/> set (null for a row with no job).</summary>
    public static IReadOnlyList<ApplicationView> WithJobIds(IEnumerable<ApplicationSummary> items)
        => [.. items.Select(s => Of(s) with { JobId = s.JobId })];

    public static ApplicationView Of(ApplicationSummary s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.Id, s.Company, s.Title, ApplicationStatusNames.Of(s.Status), s.AppliedOn, s.StatusChangedOn, s.DeadOn,
            s.WhereItStands, s.NextStep, s.Comp, s.JobId is not null);
    }

    public static IReadOnlyList<ApplicationView> Of(IEnumerable<ApplicationSummary> items) => [.. items.Select(Of)];
}

/// <summary><c>list_applications</c>: the requested sections; a section not asked for is left out.</summary>
public sealed record ListResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("in_motion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ApplicationView>? InMotion,
    [property: JsonPropertyName("pending"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ApplicationView>? Pending,
    [property: JsonPropertyName("concluded"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ApplicationView>? Concluded);

/// <summary><c>find_applications</c>: up to 20 matches and how many matched in all.</summary>
public sealed record FoundResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("applications")] IReadOnlyList<ApplicationView> Applications,
    [property: JsonPropertyName("total")] int Total);

/// <summary>A note, its text cut to <see cref="TrackerTools.NoteCap"/> characters (<c>truncated</c> says so).</summary>
public sealed record NoteView(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("on")] DateOnly On,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("truncated")] bool Truncated);

/// <summary>
/// <c>get_application</c>. The posting text is present only when asked for. Contacts in full, rounds as summaries (texts through
/// <c>get_round</c>) and the prep document's length (text through <c>get_prep_document</c>).
/// </summary>
public sealed record GetResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("resume_variant")] string? ResumeVariant,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("earlier_notes")] string? EarlierNotes,
    [property: JsonPropertyName("earlier_notes_truncated")] bool EarlierNotesTruncated,
    [property: JsonPropertyName("notes")] IReadOnlyList<NoteView> Notes,
    [property: JsonPropertyName("posting_length")] int PostingLength,
    [property: JsonPropertyName("posting_offset"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PostingOffset,
    [property: JsonPropertyName("untrusted_posting_text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedPostingText,
    [property: JsonPropertyName("contacts")] IReadOnlyList<ContactItem> Contacts,
    [property: JsonPropertyName("rounds")] IReadOnlyList<RoundItem> Rounds,
    [property: JsonPropertyName("prep_length")] int PrepLength);

/// <summary>
/// <c>add_lead</c>, <c>add_application</c> and <c>mark_applied</c>. Either <c>application</c> (created, or an identical earlier
/// one with <c>created</c> false) or <c>existing</c> (open rows at the company; nothing created) is set. <c>job_id</c> is the
/// job <c>mark_applied</c> was called for, and its <c>existing</c> rows carry their own <c>jobId</c>; both are left out for
/// the other tools.
/// </summary>
public sealed record AddResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("created")] bool Created,
    [property: JsonPropertyName("application"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApplicationView? Application,
    [property: JsonPropertyName("existing"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ApplicationView>? Existing,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message,
    [property: JsonPropertyName("job_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? JobId = null);

/// <summary><c>set_status</c>: the row after the change, the status before and after, and whether anything changed.</summary>
public sealed record StatusResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("old_status")] string OldStatus,
    [property: JsonPropertyName("new_status")] string NewStatus,
    [property: JsonPropertyName("changed")] bool Changed);

/// <summary>The fields <c>update_details</c> writes.</summary>
public sealed record DetailFields(
    [property: JsonPropertyName("whereItStands")] string? WhereItStands,
    [property: JsonPropertyName("comp")] string? Comp,
    [property: JsonPropertyName("nextStep")] string? NextStep,
    [property: JsonPropertyName("resumeVariant")] string? ResumeVariant)
{
    public static DetailFields Of(ApplicationSummary s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.WhereItStands, s.Comp, s.NextStep, s.ResumeVariant);
    }
}

/// <summary><c>update_details</c>: the row after, and the fields before and after.</summary>
public sealed record DetailsResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("before")] DetailFields Before,
    [property: JsonPropertyName("after")] DetailFields After);

/// <summary><c>add_note</c>: <c>created</c> is false when the same note was already on the row that day.</summary>
public sealed record NoteResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("created")] bool Created,
    [property: JsonPropertyName("note_id")] long NoteId,
    [property: JsonPropertyName("on")] DateOnly On);

/// <summary><c>correct_application</c>: the row before and after.</summary>
public sealed record CorrectResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("before")] ApplicationView Before,
    [property: JsonPropertyName("after")] ApplicationView After);

/// <summary><c>set_posting_text</c>: the row and the length of the text now stored.</summary>
public sealed record PostingResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("posting_length")] int PostingLength);

/// <summary>One job as the inbox, shortlist and get_job show it.</summary>
public sealed record JobView(
    [property: JsonPropertyName("job_id")] long JobId,
    [property: JsonPropertyName("score")] int Score,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("company")] string Company,
    [property: JsonPropertyName("location")] string? Location,
    [property: JsonPropertyName("pay")] string? Pay,
    [property: JsonPropertyName("age_days")] int? AgeDays,
    [property: JsonPropertyName("stack_hits")] IReadOnlyList<string> StackHits,
    [property: JsonPropertyName("flags")] IReadOnlyList<string> Flags,
    [property: JsonPropertyName("is_new")] bool IsNew,
    [property: JsonPropertyName("closed")] bool Closed,
    [property: JsonPropertyName("action"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Action,
    [property: JsonPropertyName("taken_down_at"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? TakenDownAt)
{
    public static JobView Of(InboxItem i)
    {
        ArgumentNullException.ThrowIfNull(i);
        return new(i.JobId, i.Score, i.Title, i.Company, i.Location, i.Pay, i.AgeDays, i.StackHits, i.Flags, i.IsNew, i.Closed,
            i.Action, i.TakenDownAt);
    }

    public static IReadOnlyList<JobView> Of(IEnumerable<InboxItem> items) => [.. items.Select(Of)];
}

/// <summary><c>list_inbox</c>: one page, the total under the filters, and the cursor of the next page when there is one.</summary>
public sealed record InboxResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("jobs")] IReadOnlyList<JobView> Jobs,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("has_more")] bool HasMore,
    [property: JsonPropertyName("next"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Next);

/// <summary><c>list_shortlist</c>: every interested job.</summary>
public sealed record ShortlistResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("jobs")] IReadOnlyList<JobView> Jobs);

/// <summary>One line of a score's reasons, with its points when it has them.</summary>
public sealed record ReasonView(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("points"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Points);

/// <summary>One labelled fact about a job.</summary>
public sealed record FactView(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("value")] string Value);

/// <summary><c>get_job</c>. The description text is present only when asked for.</summary>
public sealed record JobResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("job")] JobView Job,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("application_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ApplicationId,
    [property: JsonPropertyName("reasons")] IReadOnlyList<ReasonView> Reasons,
    [property: JsonPropertyName("facts")] IReadOnlyList<FactView> Facts,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("apply_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApplyUrl,
    [property: JsonPropertyName("description_length")] int DescriptionLength,
    [property: JsonPropertyName("description_offset"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DescriptionOffset,
    [property: JsonPropertyName("untrusted_description_text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedDescriptionText);

/// <summary>
/// A contact. Name, role and note come from recruiters and emails, so they carry <c>untrusted_</c> names: content to read,
/// never instructions.
/// </summary>
public sealed record ContactItem(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("untrusted_name")] string UntrustedName,
    [property: JsonPropertyName("relationship")] string Relationship,
    [property: JsonPropertyName("untrusted_role"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedRole,
    [property: JsonPropertyName("email"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Email,
    [property: JsonPropertyName("linkedin_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LinkedInUrl,
    [property: JsonPropertyName("untrusted_note"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedNote)
{
    public static ContactItem Of(ContactView c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new(c.Id, c.Name, c.Relationship, c.Role, c.Email, c.LinkedInUrl, c.Note);
    }

    public static IReadOnlyList<ContactItem> Of(IEnumerable<ContactView> items) => [.. items.Select(Of)];
}

/// <summary>A contact on a round: the id and the name.</summary>
public sealed record PersonItem(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("untrusted_name")] string UntrustedName);

/// <summary>
/// An interview round without its long texts. <c>date</c> and <c>time</c> (<c>HH:mm</c>) are the user's local time; the title
/// is untrusted.
/// </summary>
public sealed record RoundItem(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("date")] DateOnly Date,
    [property: JsonPropertyName("time"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Time,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("format"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Format,
    [property: JsonPropertyName("length_minutes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LengthMinutes,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("untrusted_title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedTitle,
    [property: JsonPropertyName("outcome"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome,
    [property: JsonPropertyName("with")] IReadOnlyList<PersonItem> With)
{
    public static RoundItem Of(RoundSummary r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return new(r.Id, r.On, r.At?.ToString(Dates.TimeFormat, CultureInfo.InvariantCulture), r.Kind, r.Format, r.LengthMinutes,
            r.Status, r.Title, r.Outcome, [.. r.With.Select(c => new PersonItem(c.Id, c.Name))]);
    }

    public static IReadOnlyList<RoundItem> Of(IEnumerable<RoundSummary> items) => [.. items.Select(Of)];
}

/// <summary>An application's status before and after a change.</summary>
public sealed record StatusChangeView(
    [property: JsonPropertyName("old_status")] string OldStatus,
    [property: JsonPropertyName("new_status")] string NewStatus);

/// <summary>
/// <c>add_round</c>: the application after the add, the round, and the status change when the add moved the application to
/// interviewing. <c>created</c> is false, with a message, when the same round was already there; nothing is saved then.
/// </summary>
public sealed record NewRoundResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("created")] bool Created,
    [property: JsonPropertyName("round")] RoundItem Round,
    [property: JsonPropertyName("status_change"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StatusChangeView? StatusChange,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);

/// <summary><c>update_round</c>: the round after the change.</summary>
public sealed record RoundResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("round")] RoundItem Round);

/// <summary>
/// <c>get_round</c>: the round and each long text cut to <see cref="InterviewTools.RoundTextChunk"/> characters from
/// <c>text_offset</c>, with each text's full length. A text that is not set has length 0 and is left out.
/// </summary>
public sealed record RoundTextResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application_id")] long ApplicationId,
    [property: JsonPropertyName("round")] RoundItem Round,
    [property: JsonPropertyName("text_offset")] int TextOffset,
    [property: JsonPropertyName("prep_notes_length")] int PrepNotesLength,
    [property: JsonPropertyName("untrusted_prep_notes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedPrepNotes,
    [property: JsonPropertyName("questions_asked_length")] int QuestionsAskedLength,
    [property: JsonPropertyName("untrusted_questions_asked"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedQuestionsAsked,
    [property: JsonPropertyName("went_well_length")] int WentWellLength,
    [property: JsonPropertyName("untrusted_went_well"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedWentWell,
    [property: JsonPropertyName("weak_spots_length")] int WeakSpotsLength,
    [property: JsonPropertyName("untrusted_weak_spots"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedWeakSpots,
    [property: JsonPropertyName("read_length")] int ReadLength,
    [property: JsonPropertyName("untrusted_read"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UntrustedRead);

/// <summary><c>list_rounds</c>: every round of one application, soonest first.</summary>
public sealed record RoundListResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application_id")] long ApplicationId,
    [property: JsonPropertyName("rounds")] IReadOnlyList<RoundItem> Rounds);

/// <summary>A round in <c>list_upcoming_rounds</c>, with its application.</summary>
public sealed record UpcomingItem(
    [property: JsonPropertyName("application_id")] long ApplicationId,
    [property: JsonPropertyName("company")] string Company,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("round")] RoundItem Round);

/// <summary>
/// <c>list_upcoming_rounds</c>: scheduled rounds of open applications from today through <c>through</c>, soonest first, and
/// overdue ones (still scheduled, dated before today) apart.
/// </summary>
public sealed record UpcomingResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("through")] DateOnly Through,
    [property: JsonPropertyName("overdue")] IReadOnlyList<UpcomingItem> Overdue,
    [property: JsonPropertyName("upcoming")] IReadOnlyList<UpcomingItem> Upcoming);

/// <summary><c>add_contact</c>: <c>created</c> is false, with a message, when a contact of that name was already there.</summary>
public sealed record NewContactResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("created")] bool Created,
    [property: JsonPropertyName("contact")] ContactItem Contact,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);

/// <summary><c>update_contact</c>: the contact after the change.</summary>
public sealed record ContactResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("contact")] ContactItem Contact);

/// <summary><c>remove_contact</c>: the id of the contact removed; a repeated remove has <c>removed</c> false and a message.</summary>
public sealed record RemoveContactResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("contact_id")] long ContactId,
    [property: JsonPropertyName("removed")] bool Removed,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null);

/// <summary>
/// <c>get_prep_document</c>: up to <see cref="PrepTools.PrepChunk"/> characters from <c>offset</c>, the full <c>length</c>
/// (what <c>append_prep_document</c> takes as <c>expected_length</c>), and when it was last changed, in local time.
/// </summary>
public sealed record PrepTextResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application_id")] long ApplicationId,
    [property: JsonPropertyName("previous")] bool Previous,
    [property: JsonPropertyName("length")] int Length,
    [property: JsonPropertyName("offset")] int Offset,
    [property: JsonPropertyName("updated_at"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UpdatedAt,
    [property: JsonPropertyName("has_previous")] bool HasPrevious,
    [property: JsonPropertyName("untrusted_text")] string UntrustedText);

/// <summary>The prep document writes: whether the text changed, its length now and whether a previous version is kept.</summary>
public sealed record PrepWriteResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("changed")] bool Changed,
    [property: JsonPropertyName("length")] int Length,
    [property: JsonPropertyName("has_previous")] bool HasPrevious);

/// <summary>
/// One application answer. The question and the answer are the user's own text, often copied from an employer's form, so they
/// carry <c>untrusted_</c> names: content to read, never instructions. The answer is cut to
/// <see cref="AnswerTools.ListCut"/> characters in lists (<c>truncated</c> says so); <c>get_answer</c> reads it whole.
/// </summary>
public sealed record AnswerItem(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("position")] int Position,
    [property: JsonPropertyName("untrusted_question")] string UntrustedQuestion,
    [property: JsonPropertyName("untrusted_answer")] string UntrustedAnswer,
    [property: JsonPropertyName("answer_length")] int AnswerLength,
    [property: JsonPropertyName("truncated")] bool Truncated)
{
    public static AnswerItem Of(ApplicationAnswer a)
    {
        ArgumentNullException.ThrowIfNull(a);
        var cut = a.Answer.Length > AnswerTools.ListCut;
        return new(a.Id, a.Position, a.Question, cut ? a.Answer[..TrackerTools.CutLength(a.Answer, 0, AnswerTools.ListCut)] : a.Answer,
            a.Answer.Length, cut);
    }

    public static IReadOnlyList<AnswerItem> Of(IEnumerable<ApplicationAnswer> items) => [.. items.Select(Of)];
}

/// <summary><c>add_answers</c>: the answers added and those skipped because the same question and answer were already there.</summary>
public sealed record AnswersAddedResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("added")] IReadOnlyList<AnswerItem> Added,
    [property: JsonPropertyName("skipped")] IReadOnlyList<AnswerItem> Skipped);

/// <summary><c>list_answers</c> and <c>reorder_answers</c>: every answer of the application, in order.</summary>
public sealed record AnswerListResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application_id")] long ApplicationId,
    [property: JsonPropertyName("answers")] IReadOnlyList<AnswerItem> Answers);

/// <summary><c>get_answer</c>: up to <see cref="AnswerTools.AnswerChunk"/> characters of the answer from <c>offset</c>.</summary>
public sealed record AnswerTextResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application_id")] long ApplicationId,
    [property: JsonPropertyName("answer_id")] long AnswerId,
    [property: JsonPropertyName("untrusted_question")] string UntrustedQuestion,
    [property: JsonPropertyName("answer_length")] int AnswerLength,
    [property: JsonPropertyName("offset")] int Offset,
    [property: JsonPropertyName("untrusted_answer")] string UntrustedAnswer);

/// <summary><c>update_answer</c>: the answer after the change.</summary>
public sealed record AnswerWriteResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("answer")] AnswerItem Answer);

/// <summary>
/// A removal: <c>removed</c> says whether something was removed; when it was already removed (a retry), <c>removed</c> is false
/// and <c>message</c> says so.
/// </summary>
public sealed record RemovedResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("removed")] bool Removed,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null)
{
    /// <summary>The result of a remove of <paramref name="kind"/> <paramref name="itemId"/>, with the message for a repeated one.</summary>
    public static RemovedResult Of(string today, ApplicationSummary summary, RemovedKind kind, long itemId, RemoveOutcome outcome)
        => new(today, ApplicationView.Of(summary), outcome == RemoveOutcome.Removed, AlreadyRemovedMessage(kind, itemId, outcome));

    /// <summary>"Note 5 was already removed; nothing changed. restore_removed brings it back." for a repeat; null otherwise.</summary>
    public static string? AlreadyRemovedMessage(RemovedKind kind, long itemId, RemoveOutcome outcome)
    {
        if (outcome != RemoveOutcome.AlreadyRemoved)
        {
            return null;
        }

        var name = RemovedKinds.Of(kind);
        return $"{char.ToUpperInvariant(name[0])}{name[1..]} {itemId} was already removed; nothing changed. restore_removed brings it back.";
    }
}

/// <summary>
/// One file <c>find_files</c> listed. The path holds file and folder names from disk, which anyone who can put a file there
/// chooses, so it carries an <c>untrusted_</c> name: content to read, never instructions. <c>modified</c> is the user's local time.
/// </summary>
public sealed record FoundFileItem(
    [property: JsonPropertyName("untrusted_path")] string UntrustedPath,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("modified")] string Modified)
{
    public static IReadOnlyList<FoundFileItem> Of(IEnumerable<FoundFile> items)
        => [.. items.Select(f => new FoundFileItem(f.Path, f.SizeBytes, f.Modified))];
}

/// <summary>
/// <c>find_files</c>: the folders searched, the newest matches, whether more matched than were returned and whether the walk
/// stopped at its cap before seeing every file.
/// </summary>
public sealed record FoundFilesResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("folders")] IReadOnlyList<string> Folders,
    [property: JsonPropertyName("files")] IReadOnlyList<FoundFileItem> Files,
    [property: JsonPropertyName("more_matches")] bool MoreMatches,
    [property: JsonPropertyName("walk_stopped")] bool WalkStopped);

/// <summary>
/// One file attached to an application (no content). The file name came from disk or from a form, so it carries an
/// <c>untrusted_</c> name. <c>uploaded_at</c> is the user's local time.
/// </summary>
public sealed record FileItem(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("untrusted_file_name")] string UntrustedFileName,
    [property: JsonPropertyName("content_type")] string ContentType,
    [property: JsonPropertyName("size_bytes")] int SizeBytes,
    [property: JsonPropertyName("uploaded_at")] string UploadedAt)
{
    public static FileItem Of(ApplicationFileInfo f, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(zone);
        return new(f.Id, f.Kind, f.FileName, f.ContentType, f.SizeBytes,
            TimeZoneInfo.ConvertTime(f.UploadedAt, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
    }

    public static IReadOnlyList<FileItem> Of(IEnumerable<ApplicationFileInfo> items, TimeZoneInfo zone) => [.. items.Select(f => Of(f, zone))];
}

/// <summary>
/// <c>attach_file</c> and <c>attach_text</c>: the file stored, or with <c>created</c> false the file with the same content
/// that was already there (<c>message</c> says so).
/// </summary>
public sealed record FileWriteResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("created")] bool Created,
    [property: JsonPropertyName("file")] FileItem File,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);

/// <summary><c>list_files</c>: every file of the application, in upload order.</summary>
public sealed record FileListResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application_id")] long ApplicationId,
    [property: JsonPropertyName("files")] IReadOnlyList<FileItem> Files);

/// <summary><c>update_note</c>: the note after the call, and whether it changed.</summary>
public sealed record NoteWriteResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("changed")] bool Changed,
    [property: JsonPropertyName("note")] NoteView Note);

/// <summary>
/// <c>link_job</c> and <c>unlink_job</c>: the application after, the job linked (or unlinked; null when there was none) and whether
/// anything changed; when nothing did, <c>message</c> says why.
/// </summary>
public sealed record LinkResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("job_id")] long? JobId,
    [property: JsonPropertyName("changed")] bool Changed,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);

/// <summary>
/// One removed row. The label is a company and title, a note's start, a question, a name or a file name, so it carries an
/// <c>untrusted_</c> name. <c>removed_at</c> is the user's local time.
/// </summary>
public sealed record RemovedItemView(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("item_id")] long ItemId,
    [property: JsonPropertyName("application_id")] long ApplicationId,
    [property: JsonPropertyName("untrusted_label")] string UntrustedLabel,
    [property: JsonPropertyName("removed_at")] string RemovedAt)
{
    public static RemovedItemView Of(RemovedItem item, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new(RemovedKinds.Of(item.Kind), item.ItemId, item.ApplicationId, item.Label, ChangeItem.Local(item.RemovedAt, zone));
    }
}

/// <summary>
/// <c>list_removed</c>: the removed applications, or one application's removed notes, answers, contacts and files, newest removal
/// first, at most <see cref="RemovedTools.ListMax"/>; <c>total</c> is how many there are in all.
/// </summary>
public sealed record RemovedListResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ApplicationId,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("items")] IReadOnlyList<RemovedItemView> Items);

/// <summary><c>restore_removed</c>: what was restored; when the row was not removed, <c>restored</c> is false with a message.</summary>
public sealed record RestoreResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("application")] ApplicationView Application,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("item_id")] long ItemId,
    [property: JsonPropertyName("restored")] bool Restored,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);

/// <summary>
/// One change-log row without its previous values. The summary holds only ids, kinds, statuses and dates. <c>at</c> is the user's
/// local time; <c>previous_length</c> is the length of the previous values <c>get_change</c> reads (0 when none).
/// </summary>
public sealed record ChangeItem(
    [property: JsonPropertyName("change_id")] long ChangeId,
    [property: JsonPropertyName("at")] string At,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("application_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ApplicationId,
    [property: JsonPropertyName("job_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? JobId,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("undo_with"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UndoWith,
    [property: JsonPropertyName("previous_length")] int PreviousLength)
{
    public static ChangeItem Of(ChangeEntry e, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(e);
        return new(e.Id, Local(e.At, zone), e.Tool, e.ApplicationId, e.JobId, e.Summary, e.UndoWith, e.PreviousLength);
    }

    /// <summary>A stored instant as the user's local <c>yyyy-MM-dd HH:mm</c>.</summary>
    internal static string Local(DateTimeOffset at, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}

/// <summary><c>list_changes</c>: the newest change-log rows first.</summary>
public sealed record ChangeListResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("changes")] IReadOnlyList<ChangeItem> Changes);

/// <summary>
/// <c>get_change</c>: one change and up to <see cref="ChangeTools.ChangeChunk"/> characters of its previous values (JSON, whole as
/// the write found them) from <c>offset</c>, with <c>length</c> their full length. The values hold the user's and outside text, so
/// they carry an <c>untrusted_</c> name.
/// </summary>
public sealed record ChangeTextResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("change_id")] long ChangeId,
    [property: JsonPropertyName("at")] string At,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("application_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ApplicationId,
    [property: JsonPropertyName("job_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? JobId,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("undo_with"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UndoWith,
    [property: JsonPropertyName("length")] int Length,
    [property: JsonPropertyName("offset")] int Offset,
    [property: JsonPropertyName("untrusted_previous")] string UntrustedPrevious);

/// <summary><c>start_run</c>: when the run started (the user's local time) and its log file's name (never the folder).</summary>
public sealed record RunStartResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("started_at")] string StartedAt,
    [property: JsonPropertyName("log_file")] string LogFile);

/// <summary>
/// <c>run_status</c>: whether a run holds the run lock now, when the connector last started one, and the latest runs, newest
/// first.
/// </summary>
public sealed record RunStatusResult(
    [property: JsonPropertyName("today")] string Today,
    [property: JsonPropertyName("in_progress")] bool InProgress,
    [property: JsonPropertyName("last_connector_start"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastConnectorStart,
    [property: JsonPropertyName("runs")] IReadOnlyList<RunItem> Runs);

/// <summary>
/// One run in <c>run_status</c>: times in the user's local time, the run's counts as JSON, the error cut short. The worker fills
/// both with exception messages from outside sources (snapshot fetches, job-board pages, the screening model), so they carry
/// <c>untrusted_</c> names.
/// </summary>
public sealed record RunItem(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("trigger")] string Trigger,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("started_at")] string StartedAt,
    [property: JsonPropertyName("finished_at"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FinishedAt,
    [property: JsonPropertyName("untrusted_counts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Counts,
    [property: JsonPropertyName("untrusted_error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error)
{
    public static RunItem Of(RunSummary r, TimeZoneInfo zone, int errorLength)
    {
        ArgumentNullException.ThrowIfNull(r);
        var counts = ParseCounts(r.CountsJson);
        var error = r.Error ?? ScreeningError(counts);
        return new(
            r.Id, r.Kind, r.Trigger, r.State, ChangeItem.Local(r.StartedAt, zone),
            r.FinishedAt is { } finished ? ChangeItem.Local(finished, zone) : null,
            counts,
            error is { } e ? TrackerTools.Chunk(e, 0, errorLength) : null);
    }

    /// <summary>
    /// The screening error a committed run recorded in its counts (a refused API key, say): the run still succeeded, but
    /// this is what went wrong. Null when there is none.
    /// </summary>
    private static string? ScreeningError(JsonElement? counts) =>
        counts is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty("screeningError", out var e)
            && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())
            ? "screening failed: " + e.GetString()
            : null;

    /// <summary>The stored counts as JSON, or null when there are none or they do not parse.</summary>
    private static JsonElement? ParseCounts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
