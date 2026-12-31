namespace JobRadar.Data.Entities;

/// <summary>
/// Rejected: the employer said no. NoResponse: the waiting window passed with no reply.
/// JobFilled: the posting closed, so the application is dead. Lead: a recruiter reached out first, so there is no applied date yet.
/// NotSubmitted: a recruiter chose not to submit the user (closed, but not an employer rejection). Interested is not a status: it is a
/// <see cref="JobActionRow"/> mark on a job.
/// </summary>
public enum ApplicationStatus { Applied, Interviewing, Offer, Rejected, NoResponse, JobFilled, Withdrawn, Lead, NotSubmitted }

public class ApplicationRow
{
    public long Id { get; set; }
    /// <summary>The job it was applied to, when known. Foreign key to Jobs, no cascade.</summary>
    public long? JobId { get; set; }
    public string Company { get; set; } = "";
    public string CompanyNorm { get; set; } = "";
    public string Title { get; set; } = "";
    public string TitleNorm { get; set; } = "";
    public ApplicationStatus Status { get; set; }
    /// <summary>Free text, for example Backend or Platform.</summary>
    public string? ResumeVariant { get; set; }
    public DateOnly? AppliedOn { get; set; }
    public DateOnly? StatusChangedOn { get; set; }
    public string? Url { get; set; }
    public string? Notes { get; set; }
    /// <summary>One line on where things stand with the employer.</summary>
    public string? WhereItStands { get; set; }
    /// <summary>Compensation as discussed, free text.</summary>
    public string? Comp { get; set; }
    public string? NextStep { get; set; }
    /// <summary>The posting as it read when applied; unique among applications.</summary>
    public long? PostingCopyId { get; set; }
    /// <summary>"tracker-import" or "ui".</summary>
    public string Source { get; set; } = "";
    /// <summary>When the row was removed (UTC); null while it is present. Removed rows are hidden by the query filters.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}
