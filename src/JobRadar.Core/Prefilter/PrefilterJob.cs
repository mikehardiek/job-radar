using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;

namespace JobRadar.Core.Prefilter;

/// <summary>One job as the prefilter sees it: staged or stored fields plus persisted description signals.</summary>
/// <param name="DescriptionState">ok|none|failed|empty (the slice description was null or empty)</param>
public sealed record PrefilterJob(
    long JobId,
    string AtsType,
    string Company,
    string CompanyNorm,
    string Title,
    string TitleNorm,
    string? Location,
    string? CountryIso,
    IReadOnlyList<string?> LocationCountries,
    IReadOnlyList<string> LocationLabels,
    Workplace Workplace,
    bool IsStale,
    DateTimeOffset? PostedAt,
    string ProvisionalKey,
    long? PostingGroupId,
    bool IsGroupKeeper,
    int DescriptionLength,
    bool RemotePhraseHit,
    string DescriptionState,
    double? SalaryMin,
    double? SalaryMax,
    string? SalaryCurrency,
    string? SalaryPeriod,
    string? SalarySummary)
{
    /// <summary>The ATS id (binary, case-sensitive), matched against <see cref="PrefilterContext.FilteredButPresent"/>.</summary>
    public string AtsId { get; init; } = "";

    /// <summary>Structured facts read from the description; null until they are extracted.</summary>
    public JobFacts? Facts { get; init; }

    /// <summary>The provisional group key: <c>company_norm|title_norm|reqKey</c> (reqKey empty when absent).</summary>
    public static string ProvisionalKeyFor(string companyNorm, string titleNorm, string? reqKey)
        => $"{companyNorm}|{titleNorm}|{reqKey}";
}

/// <param name="RemovedBy">One of the closed set in the design (null when kept).</param>
public sealed record StepResult(bool Removed, string? RemovedBy, string? Reason, IReadOnlyList<string> Flags)
{
    public static StepResult Keep(params string[] flags) => new(false, null, null, flags);
    public static StepResult Remove(string by, string reason, IReadOnlyList<string>? flags = null)
        => new(true, by, reason, flags ?? []);
}
