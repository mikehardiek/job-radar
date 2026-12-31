using JobRadar.Core.Ingest;

namespace JobRadar.Data.Entities;

/// <summary>Values of <see cref="JobRow.Status"/>.</summary>
public static class JobStatus
{
    public const string Open = "open";
    public const string Closed = "closed";
}

/// <summary>
/// One posting, identified by (AtsType, AtsId) with a binary collation on AtsId. The mapped columns mirror
/// <see cref="StapplyRow"/>; RowHash covers all of them. Description text lives in <see cref="JobDescriptionRow"/>.
/// </summary>
public class JobRow
{
    public long Id { get; set; }
    public string AtsType { get; set; } = "";
    public string AtsId { get; set; } = "";
    /// <summary>Re-derived every run; null when the URL gives none (Workable).</summary>
    public string? Tenant { get; set; }
    public string Url { get; set; } = "";
    public string? ApplyUrl { get; set; }
    public string Company { get; set; } = "";
    public string CompanyNorm { get; set; } = "";
    public string Title { get; set; } = "";
    public string TitleNorm { get; set; } = "";
    public string? Location { get; set; }
    /// <summary>JSON array of strings.</summary>
    public string LocationLabelsJson { get; set; } = "[]";
    /// <summary>JSON array of strings or nulls, one per locations item.</summary>
    public string LocationCountriesJson { get; set; } = "[]";
    public string? CountryIso { get; set; }
    public Workplace Workplace { get; set; }
    public string? RequisitionId { get; set; }
    public string? InternalJobId { get; set; }
    public double? SalaryMin { get; set; }
    public double? SalaryMax { get; set; }
    public string? SalaryCurrency { get; set; }
    public string? SalaryPeriod { get; set; }
    public string? SalarySummary { get; set; }
    public DateTimeOffset? PostedAt { get; set; }
    public DateTimeOffset? SourceUpdatedAt { get; set; }
    public bool IsStale { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    public bool AgeUnknown { get; set; }
    /// <summary>The Workday job this one replaced (same host and requisition). Not a foreign key.</summary>
    public long? PredecessorJobId { get; set; }
    public DateTimeOffset StapplyLastSeen { get; set; }
    /// <summary>The snapshot generated_at in which the job was last seen.</summary>
    public DateTimeOffset StapplyLastSeenSnapshot { get; set; }
    public int StapplyMisses { get; set; }
    public DateTimeOffset? LastMissSnapshot { get; set; }
    /// <summary><see cref="JobStatus"/>: open or closed.</summary>
    public string Status { get; set; } = JobStatus.Open;
    public DateTimeOffset? ClosedAt { get; set; }
    public string? ClosedReason { get; set; }
    public long? PostingGroupId { get; set; }
    public bool IsGroupKeeper { get; set; }
    /// <summary>Not a foreign key.</summary>
    public long? RepostOfId { get; set; }
    /// <summary>SHA-256 (hex) over every mapped field.</summary>
    public string RowHash { get; set; } = "";
    /// <summary>The slice's description MD5, the change trigger for a refetch. Not backed up (restored as null).</summary>
    public string? DescriptionMd5 { get; set; }
}
