namespace JobRadar.Data.Entities;

/// <summary>Values of <see cref="JobActionRow.Action"/>.</summary>
public static class JobActionKinds
{
    public const string Interested = "interested";
    public const string Passed = "passed";

    public static IReadOnlyList<string> All { get; } = [Interested, Passed];
}

/// <summary>
/// The user's mark on one job (Interested or Pass). The copy key (CompanyNorm, TitleNorm, DescriptionHash) is stored at
/// mark time, so the mark covers true copies of the posting without reading live posting groups. A null hash covers
/// only the row's own job.
/// </summary>
public class JobActionRow
{
    public long JobId { get; set; }
    public string Action { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string CompanyNorm { get; set; } = "";
    public string TitleNorm { get; set; } = "";
    public string? DescriptionHash { get; set; }
    /// <summary>The posting copy captured when the job was marked Interested.</summary>
    public long? PostingCopyId { get; set; }
    /// <summary>The company-exclude decision a pass created ("never show this company"), so undo removes only that one.</summary>
    public long? DecisionId { get; set; }
    /// <summary>
    /// On a pass that replaced an interested mark: when the job was marked interested, so undo of the pass restores that mark.
    /// Null on any other row.
    /// </summary>
    public DateTimeOffset? InterestedAt { get; set; }
    /// <summary>
    /// The token of the action that last wrote this row (returned to the app for its undo); null on rows an undo restored or that
    /// no action of this build wrote. Undo touches only the rows that carry its token.
    /// </summary>
    public Guid? UndoToken { get; set; }
}
