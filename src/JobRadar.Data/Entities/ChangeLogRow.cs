namespace JobRadar.Data.Entities;

/// <summary>
/// One connector write that changed something, saved in the same transaction as the change. No foreign keys: the row outlives
/// the application or job it names.
/// </summary>
public class ChangeLogRow
{
    public long Id { get; set; }
    /// <summary>When the write happened (UTC); shown in local time.</summary>
    public DateTimeOffset At { get; set; }
    /// <summary>The tool that made the write, for example "set_status", "web" or "cli".</summary>
    public string Tool { get; set; } = "";
    public long? ApplicationId { get; set; }
    public long? JobId { get; set; }
    /// <summary>Ids, kinds, statuses and dates only, never stored free text.</summary>
    public string Summary { get; set; } = "";
    /// <summary>The tool that reverses the write; null when none does.</summary>
    public string? UndoWith { get; set; }
    /// <summary>The values before the write, whole, as JSON; null when there were none.</summary>
    public string? PreviousJson { get; set; }
}
