namespace JobRadar.Data.Entities;

/// <summary>Values of <see cref="ApplicationFileRow.Kind"/>.</summary>
public static class ApplicationFileKinds
{
    public const string Resume = "resume";
    public const string CoverLetter = "cover_letter";
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [Resume, CoverLetter, Other];
}

/// <summary>A file attached to an application (a PDF, DOCX, or UTF-8 text file; the app validates type and size before storing).</summary>
public class ApplicationFileRow
{
    public long Id { get; set; }
    public long ApplicationId { get; set; }
    /// <summary>"resume", "cover_letter" or "other".</summary>
    public string Kind { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int SizeBytes { get; set; }
    /// <summary>SHA-256 of <see cref="Content"/>, lowercase hex.</summary>
    public string Sha256 { get; set; } = "";
    public byte[] Content { get; set; } = [];
    public DateTimeOffset UploadedAt { get; set; }
    /// <summary>When the row was removed (UTC); null while it is present. Removed rows are hidden by the query filters.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}
