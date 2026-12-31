namespace JobRadar.Data.Entities;

/// <summary>Values of <see cref="GuardBaselineRow.Kind"/>.</summary>
public static class GuardBaselineKind
{
    public const string Schema = "schema";
    public const string Source = "source";
    /// <summary>A reset point: the us-eng survivor history counts only succeeded runs after it.</summary>
    public const string UsEng = "useng";
}

/// <summary>An accepted guard reference: a schema (version and columns) or a source's row count.</summary>
public class GuardBaselineRow
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    /// <summary>The ATS type, for a source baseline.</summary>
    public string? Source { get; set; }
    public long? RowCount { get; set; }
    public string? SchemaVersion { get; set; }
    public string? SchemaColumnsJson { get; set; }
    public DateTimeOffset AcceptedAt { get; set; }
}
