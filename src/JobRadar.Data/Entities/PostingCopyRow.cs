namespace JobRadar.Data.Entities;

/// <summary>Values of <see cref="PostingCopyRow.Source"/>.</summary>
public static class PostingCopySources
{
    public const string Job = "job";
    public const string Tracker = "tracker";
    public const string Manual = "manual";

    public static IReadOnlyList<string> All { get; } = [Job, Tracker, Manual];
}

/// <summary>
/// A posting kept as it read when the user marked it Interested or applied, so it survives the job closing or changing.
/// </summary>
public class PostingCopyRow
{
    public long Id { get; set; }
    /// <summary>The job it was copied from; null for tracker or manual copies, or once the job row is gone.</summary>
    public long? JobId { get; set; }
    public string Title { get; set; } = "";
    public string Company { get; set; } = "";
    public string CompanyNorm { get; set; } = "";
    public string TitleNorm { get; set; } = "";
    public string? Location { get; set; }
    public string? PaySummary { get; set; }
    public string Url { get; set; } = "";
    public string? ApplyUrl { get; set; }
    /// <summary>Sanitized HTML; null when only text was captured.</summary>
    public string? DescriptionHtml { get; set; }
    public string DescriptionText { get; set; } = "";
    /// <summary>The normalized-text hash the screening keys on; null when the job had no stored description.</summary>
    public string? DescriptionHash { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    /// <summary>"job", "tracker" or "manual".</summary>
    public string Source { get; set; } = "";
}
