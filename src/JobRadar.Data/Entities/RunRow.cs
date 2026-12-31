namespace JobRadar.Data.Entities;

/// <summary>Values of the <see cref="RunRow"/> text columns.</summary>
public static class RunValues
{
    public const string KindNightly = "nightly";
    public const string KindOnDemand = "on_demand";

    public const string TriggerSchedule = "schedule";
    public const string TriggerOnDemand = "on_demand";

    public const string StateRunning = "running";
    public const string StateSucceeded = "succeeded";
    public const string StateFailed = "failed";
    public const string StateAlreadyProcessed = "already_processed";
    public const string StateNoNewSnapshot = "no_new_snapshot";
}

/// <summary>One ingest run. Every run stores the manifest counts and the schema it saw.</summary>
public class RunRow
{
    public long Id { get; set; }
    // Required with no defaults, so a run cannot be saved without saying what it was and what it saw:
    // Explicit placeholders are stored when a run fails before the manifest is read.
    public required string Kind { get; set; }
    public required string Trigger { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string State { get; set; } = RunValues.StateRunning;
    public DateTimeOffset? SnapshotGeneratedAt { get; set; }
    public string? SliceETagsJson { get; set; }
    /// <summary>Per-source manifest row counts.</summary>
    public required string ManifestCountsJson { get; set; }
    public required string SchemaVersion { get; set; }
    public required string SchemaColumnsJson { get; set; }
    public string? SourcesWarnedJson { get; set; }
    public string? CountsJson { get; set; }
    public string? FilterSamplesJson { get; set; }
    public string? SkippedRowsJson { get; set; }
    public bool ArchivePending { get; set; }
    public decimal? DataSizeMb { get; set; }
    public string? Error { get; set; }
}
