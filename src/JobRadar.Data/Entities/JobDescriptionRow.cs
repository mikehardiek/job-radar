namespace JobRadar.Data.Entities;

/// <summary>
/// The stored description of one job (1:1 with <see cref="JobRow"/>) and the signals derived from it when stored,
/// so nightly recomputes never read the text. Not backed up: the next run refetches.
/// </summary>
public class JobDescriptionRow
{
    public long JobId { get; set; }
    /// <summary>The text, <c>COMPRESS</c>ed. Null after a failed fetch or once retention has dropped it.</summary>
    public byte[]? Compressed { get; set; }
    /// <summary>SHA-256 (hex) of the normalized text. Null when the fetch failed.</summary>
    public string? DescriptionHash { get; set; }
    public int Length { get; set; }
    /// <summary>128 little-endian uint32 values. Null when the text is too short for a signature.</summary>
    public byte[]? MinHash { get; set; }
    public bool RemotePhraseHit { get; set; }
    /// <summary>Hash of the phrase list RemotePhraseHit was computed with. Null when the fetch failed.</summary>
    public string? LexiconHash { get; set; }
    /// <summary>The slice's MD5 of the text stored here (the change trigger for a refetch). Null when the fetch failed.</summary>
    public string? SourceMd5 { get; set; }
    /// <summary>The text facts (<c>JobFacts</c> JSON) read from this text. Null when the fetch failed or not yet computed.</summary>
    public string? FactsJson { get; set; }
    /// <summary>The facts version <see cref="FactsJson"/> was computed with. Null when there are no facts.</summary>
    public int? FactsVersion { get; set; }
    public bool FetchFailed { get; set; }
    /// <summary>
    /// Fetches in a row that failed or came back empty; a usable text resets it to 0. At
    /// <c>DescriptionFetchSet.MaxFetchFailures</c> the job is given up: never fetched again.
    /// </summary>
    public int FetchFailures { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}
