namespace JobRadar.Data.Backup;

/// <summary>
/// AppVersion is the informational version (including the git sha) of the code that wrote the
/// backup. Restore only reports it, so the matching code can be checked out for an older backup.
/// </summary>
public sealed record BackupManifest(DateTime CreatedAtUtc, string SchemaMigration, IReadOnlyList<BackupTable> Tables, string? AppVersion = null);

public sealed record BackupTable(string Name, int Rows, string Sha256);

/// <summary>A backup or restore failed validation; every problem found is listed.</summary>
public sealed class BackupException(IReadOnlyList<string> errors) : Exception(string.Join("; ", errors))
{
    public BackupException(string error) : this([error]) { }

    public IReadOnlyList<string> Errors { get; } = errors;
}
