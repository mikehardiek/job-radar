namespace JobRadar.Data.Entities;

/// <summary>
/// A job drawn into the prefilter audit: membership only, so a job is audited once. The answers are ordinary
/// <c>Screenings</c> rows and the outcome is computed live. Backed up, since the rows point at paid calls.
/// </summary>
public class PrefilterAuditRow
{
    public long Id { get; set; }
    public long JobId { get; set; }
    /// <summary>The run that drew it, or null for <c>audit prefilter</c>. Not a foreign key.</summary>
    public long? RunId { get; set; }
    /// <summary>The prefilter reason the job was removed for when drawn (one of the audited reasons).</summary>
    public string RemovedBy { get; set; } = "";
    public DateTimeOffset SampledAt { get; set; }
}
