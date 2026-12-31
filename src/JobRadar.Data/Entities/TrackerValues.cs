namespace JobRadar.Data.Entities;

/// <summary>Values of <see cref="InterviewRoundRow.Kind"/>.</summary>
public static class RoundKinds
{
    public const string RecruiterScreen = "recruiter_screen";
    public const string HiringManager = "hiring_manager";
    public const string Technical = "technical";
    public const string Panel = "panel";
    public const string Executive = "executive";
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [RecruiterScreen, HiringManager, Technical, Panel, Executive, Other];
}

/// <summary>Values of <see cref="InterviewRoundRow.Format"/>.</summary>
public static class RoundFormats
{
    public const string Phone = "phone";
    public const string Video = "video";
    public const string Onsite = "onsite";

    public static IReadOnlyList<string> All { get; } = [Phone, Video, Onsite];
}

/// <summary>Values of <see cref="InterviewRoundRow.Status"/>.</summary>
public static class RoundStatuses
{
    public const string Scheduled = "scheduled";
    public const string Done = "done";
    public const string Cancelled = "cancelled";

    public static IReadOnlyList<string> All { get; } = [Scheduled, Done, Cancelled];
}

/// <summary>Values of <see cref="InterviewRoundRow.Outcome"/>.</summary>
public static class RoundOutcomes
{
    public const string MovingOn = "moving_on";
    public const string Rejected = "rejected";
    public const string Waiting = "waiting";

    public static IReadOnlyList<string> All { get; } = [MovingOn, Rejected, Waiting];
}

/// <summary>Values of <see cref="ApplicationContactRow.Relationship"/>.</summary>
public static class ContactRelationships
{
    public const string Recruiter = "recruiter";
    public const string HiringManager = "hiring_manager";
    public const string Interviewer = "interviewer";
    public const string Referral = "referral";
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [Recruiter, HiringManager, Interviewer, Referral, Other];
}
