namespace JobRadar.Ingest;

/// <summary>Bound from configuration section "Ingest".</summary>
public sealed class IngestOptions
{
    public const string SectionName = "Ingest";

    public string ManifestUrl { get; set; } = "https://storage.stapply.ai/jobs/v1/manifest.json";
    public int StaleSnapshotHours { get; set; } = 36;
    public int UnconfirmedCloseDays { get; set; } = 14;
    public int ArchiveDays { get; set; } = 90;
    public string DuckDbMemoryLimit { get; set; } = "2GB";
    public int DuckDbThreads { get; set; } = 4;
    public string DuckDbTempDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JobRadar", "duckdb-tmp");
    public int HttpRetries { get; set; } = 3;
    public int HttpTimeoutSeconds { get; set; } = 120;

    /// <summary>When set, the run reads manifest.json and slices from this folder (<see cref="FolderStapplySource"/>) instead of HTTP.</summary>
    public string? SourceFolder { get; set; }

    /// <summary>The root of the file store that holds <c>archive/&lt;generated_at&gt;/</c>.</summary>
    public string ArchiveFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JobRadar");
}
