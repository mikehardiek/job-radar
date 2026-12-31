namespace JobRadar.Data.Entities;

/// <summary>One interview round of an application. <see cref="On"/> and <see cref="At"/> are local time, never UTC.</summary>
public class InterviewRoundRow
{
    public long Id { get; set; }
    public long ApplicationId { get; set; }
    public DateOnly On { get; set; }
    public TimeOnly? At { get; set; }
    /// <summary>One of <see cref="RoundKinds.All"/>.</summary>
    public string Kind { get; set; } = RoundKinds.Other;
    /// <summary>One of <see cref="RoundFormats.All"/>, or null.</summary>
    public string? Format { get; set; }
    public int? LengthMinutes { get; set; }
    /// <summary>One of <see cref="RoundStatuses.All"/>.</summary>
    public string Status { get; set; } = RoundStatuses.Scheduled;
    public string? Title { get; set; }
    public string? PrepNotes { get; set; }
    public string? QuestionsAsked { get; set; }
    public string? WentWell { get; set; }
    public string? WeakSpots { get; set; }
    public string? Read { get; set; }
    /// <summary>One of <see cref="RoundOutcomes.All"/>, or null.</summary>
    public string? Outcome { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
