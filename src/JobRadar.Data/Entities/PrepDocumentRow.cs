namespace JobRadar.Data.Entities;

/// <summary>The one markdown prep document of an application, with the version before the last change.</summary>
public class PrepDocumentRow
{
    public long ApplicationId { get; set; }
    public string Text { get; set; } = "";
    public string? PreviousText { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
