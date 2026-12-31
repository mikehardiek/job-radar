namespace JobRadar.Data.Entities;

/// <summary>Links a round to a contact who was on it.</summary>
public class InterviewRoundContactRow
{
    public long RoundId { get; set; }
    public long ContactId { get; set; }
}
