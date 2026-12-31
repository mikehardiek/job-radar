namespace JobRadar.Data.Entities;

/// <summary>
/// The single backup status row (Id 1): when the last successful <c>backup export</c> finished and the folder it wrote. The
/// export records it after the manifest is written, so a failed or partial backup never updates it. Not backed up itself.
/// </summary>
public class BackupStatusRow
{
    public int Id { get; set; }
    public DateTimeOffset LastBackupAt { get; set; }
    public string LastBackupFolder { get; set; } = "";
}
