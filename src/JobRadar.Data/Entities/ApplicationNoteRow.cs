namespace JobRadar.Data.Entities;

/// <summary>A dated note on an application. Status changes write one automatically.</summary>
public class ApplicationNoteRow
{
    public long Id { get; set; }
    public long ApplicationId { get; set; }
    public DateOnly On { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>When the row was removed (UTC); null while it is present. Removed rows are hidden by the query filters.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}
