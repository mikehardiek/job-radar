namespace JobRadar.Data.Entities;

/// <summary>
/// Slice rows per tenant per snapshot, for the drop guard. TenantKey is never null (Workable uses the
/// pseudo-key company:&lt;company_norm&gt;). Upserted; only the last 3 snapshots are kept.
/// </summary>
public class TenantCountRow
{
    public string AtsType { get; set; } = "";
    public string TenantKey { get; set; } = "";
    public DateTimeOffset SnapshotGeneratedAt { get; set; }
    public long JobCount { get; set; }
}
