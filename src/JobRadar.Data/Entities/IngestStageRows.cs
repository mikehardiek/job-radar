using JobRadar.Core.Ingest;

namespace JobRadar.Data.Entities;

// Permanent, run-scoped staging tables, truncated at run start. Columns carry the same types and
// collations as their targets, so set-based merges compare exactly as the target indexes do.

/// <summary>A staged survivor row: the mapped <see cref="StapplyRow"/> fields plus norms and RowHash.</summary>
public class IngestStageJobRow
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public string AtsType { get; set; } = "";
    public string AtsId { get; set; } = "";
    public string? Tenant { get; set; }
    public string Url { get; set; } = "";
    public string? ApplyUrl { get; set; }
    public string Company { get; set; } = "";
    public string CompanyNorm { get; set; } = "";
    public string Title { get; set; } = "";
    public string TitleNorm { get; set; } = "";
    public string? Location { get; set; }
    public string LocationLabelsJson { get; set; } = "[]";
    public string LocationCountriesJson { get; set; } = "[]";
    public string? CountryIso { get; set; }
    public Workplace Workplace { get; set; }
    public DateTimeOffset? PostedAt { get; set; }
    public DateTimeOffset? SourceUpdatedAt { get; set; }
    public DateTimeOffset? FetchedAt { get; set; }
    public bool IsStale { get; set; }
    public string? RequisitionId { get; set; }
    public string? InternalJobId { get; set; }
    public double? SalaryMin { get; set; }
    public double? SalaryMax { get; set; }
    public string? SalaryCurrency { get; set; }
    public string? SalaryPeriod { get; set; }
    public string? SalarySummary { get; set; }
    public string? DescriptionMd5 { get; set; }
    public int DescriptionLength { get; set; }
    public string RowHash { get; set; } = "";
}

/// <summary>
/// A staged fetched description, already compressed in C# (<see cref="DescriptionCompression"/>, readable by SQL
/// <c>DECOMPRESS</c>) so the stage-B merge only copies bytes, or a failed fetch (Compressed null).
/// </summary>
public class IngestStageDescriptionRow
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public string AtsType { get; set; } = "";
    public string AtsId { get; set; } = "";
    public byte[]? Compressed { get; set; }
    public string? DescriptionMd5 { get; set; }
    public string? DescriptionHash { get; set; }
    public int Length { get; set; }
    public byte[]? MinHash { get; set; }
    public bool RemotePhraseHit { get; set; }
    public string? LexiconHash { get; set; }
    public string? FactsJson { get; set; }
    public int? FactsVersion { get; set; }
    public bool FetchFailed { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}

/// <summary>A job still in its slice but filtered out: it counts as seen.</summary>
public class IngestStagePresenceRow
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public string AtsType { get; set; } = "";
    public string AtsId { get; set; } = "";
}
