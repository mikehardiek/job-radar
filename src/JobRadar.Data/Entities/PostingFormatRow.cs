namespace JobRadar.Data.Entities;

/// <summary>
/// The posting as its source formats it (1:1 with <see cref="JobRow"/>), kept by the still-listed check for sources whose
/// snapshot text loses its structure (Rippling). Display only: the stored description, its hash and the screening never
/// read it. Shown only while <see cref="DescriptionHash"/> is the job's current description hash. Not backed up: the next
/// check fetches it again.
/// </summary>
public class PostingFormatRow
{
    public long JobId { get; set; }
    /// <summary>The source's HTML as sent (unsanitized): it is sanitized every time it is shown.</summary>
    public string Html { get; set; } = "";
    /// <summary>The job's description hash when this was fetched; null when the job had no description then.</summary>
    public string? DescriptionHash { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}
