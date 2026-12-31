namespace JobRadar.App.Inbox;

/// <summary>One row of the inbox or shortlist. <c>Action</c> is "interested" or "passed" for a marked job, else null.</summary>
public sealed record InboxItem(
    long JobId, int Score, string Title, string Company, string? Location, string? Pay, int? AgeDays,
    IReadOnlyList<string> StackHits, IReadOnlyList<string> Flags, bool IsNew, bool Closed, string? Action)
{
    /// <summary>When the latest listing check found the posting taken down; null when it is listed or was never checked.</summary>
    public DateTimeOffset? TakenDownAt { get; init; }
}

/// <summary>The inbox filters; <c>Flags</c> must all be present on a job.</summary>
public sealed record InboxFilter(bool NewOnly, bool HasPay, bool StackHit, string? EmployerType, IReadOnlyList<string> Flags);

/// <summary>
/// One page of the inbox; <c>EndCursor</c> is passed back as <c>after</c> for the next page (null on the last page).
/// <c>Cursors</c> holds each item's own cursor, in order, for clients that resume after any item (Relay edges).
/// </summary>
public sealed record InboxPage(IReadOnlyList<InboxItem> Items, string? EndCursor, bool HasMore)
{
    public IReadOnlyList<string> Cursors { get; init; } = [];
}

/// <summary>One line of a score's reasons, with its points when the text ends in one ("(+24)").</summary>
public sealed record ScoreReason(string Text, int? Points);

/// <summary>One labelled fact shown under the posting.</summary>
public sealed record FactLine(string Label, string Value);

/// <summary>Where a job stands for the user, as the inbox, shortlist and tracker treat it (true copies included).</summary>
public enum JobState
{
    /// <summary>Not marked, not applied: an inbox job.</summary>
    New,
    /// <summary>On the shortlist: an interested mark on it or on a true copy.</summary>
    Interested,
    /// <summary>Passed (and no interested mark covers it).</summary>
    Passed,
    /// <summary>An application exists for it or for a true copy.</summary>
    Applied,
}

public sealed record JobDetail(
    InboxItem Item, string DescriptionHtml, IReadOnlyList<ScoreReason> Reasons, IReadOnlyList<FactLine> Facts, string Url, string? ApplyUrl)
{
    /// <summary>Where the job stands (see <see cref="JobState"/>).</summary>
    public JobState State { get; init; }

    /// <summary>The application when <see cref="State"/> is Applied.</summary>
    public long? ApplicationId { get; init; }

    /// <summary>The job's resolved pay, structured; null when the job has no pay row yet.</summary>
    public PayDetail? PayDetail { get; init; }
}

/// <summary>
/// A job's resolved pay as stored (<c>JobPay</c>): <c>Status</c> is <c>ok</c>, <c>none</c> or <c>unreadable</c>; the yearly
/// bounds are in <c>Currency</c> as stated; <c>Text</c> is the same line the inbox shows (null unless ok).
/// </summary>
public sealed record PayDetail(
    string Status, string? UnreadableWhy, int? YearMin, int? YearMax, string? Currency, string? Shape, string? Kind, string? Source,
    string? Choice, string? ChoiceDetail, double? StatedMin, double? StatedMax, string? StatedPeriod, bool HasBonus, bool HasEquity,
    IReadOnlyList<PayExtraLine> Extras, bool Conflict, string? Text);

/// <summary>One pay extra mentioned (<c>annual_bonus</c>, <c>signing_bonus</c>, <c>commission</c> or <c>equity</c>), from <c>text</c> or <c>ai</c>.</summary>
public sealed record PayExtraLine(string Type, double? Percent, double? Amount, string Source);
