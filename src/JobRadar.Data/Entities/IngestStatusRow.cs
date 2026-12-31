namespace JobRadar.Data.Entities;

/// <summary>The single ingest status row (Id 1). Hourly no-op checks update it instead of adding Runs rows.</summary>
public class IngestStatusRow
{
    public int Id { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset? LastManifestGeneratedAt { get; set; }
    /// <summary>The snapshot generated_at that last produced a stale-snapshot failure (once per snapshot).</summary>
    public DateTimeOffset? LastStaleFailureFor { get; set; }
    /// <summary>The snapshot generated_at of the last refused run (guard Fail or us-eng), so a refusal is recorded once per snapshot and reason.</summary>
    public DateTimeOffset? LastRefusalFor { get; set; }
    /// <summary>The reason of the last refused run.</summary>
    public string? LastRefusalReason { get; set; }
    /// <summary>When the last refusal was recorded (a guard accept after it lifts a us-eng refusal).</summary>
    public DateTimeOffset? LastRefusalAt { get; set; }
}
