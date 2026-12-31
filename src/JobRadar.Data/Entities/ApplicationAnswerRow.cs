namespace JobRadar.Data.Entities;

/// <summary>A question from an application form and the answer given, in form order.</summary>
public class ApplicationAnswerRow
{
    public long Id { get; set; }
    public long ApplicationId { get; set; }
    public int Position { get; set; }
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>When the row was removed (UTC); null while it is present. Removed rows are hidden by the query filters.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}
