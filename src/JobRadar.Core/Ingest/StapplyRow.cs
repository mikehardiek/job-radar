using System.Text.Json;

namespace JobRadar.Core.Ingest;

public enum Workplace { Unknown, Onsite, Hybrid, Remote }

/// <summary>
/// One mapped Stapply posting. Description text is never carried here, only its MD5 (over UTF-8 bytes) and
/// <see cref="DescriptionLength"/>, which DuckDB counts in Unicode code points, not UTF-16 chars.
/// <see cref="LocationLabels"/> holds the non-blank labels and <see cref="LocationCountries"/> one entry per
/// <c>locations</c> item, so the two lists are independent and must not be zipped.
/// </summary>
public sealed record StapplyRow(
    string AtsType,
    string AtsId,
    string? Tenant,
    string Url,
    string? ApplyUrl,
    string Company,
    string Title,
    string? Location,
    string? CountryIso,
    IReadOnlyList<string> LocationLabels,
    IReadOnlyList<string?> LocationCountries,
    Workplace Workplace,
    DateTimeOffset? PostedAt,
    DateTimeOffset? SourceUpdatedAt,
    DateTimeOffset? FetchedAt,
    bool IsStale,
    string? RequisitionId,
    string? InternalJobId,
    double? SalaryMin,
    double? SalaryMax,
    string? SalaryCurrency,
    string? SalaryPeriod,
    string? SalarySummary,
    string? DescriptionMd5,
    int DescriptionLength)
{
    /// <summary>
    /// The slice columns this mapping reads, with their schema 2.0 DuckDB types. A missing or retyped
    /// one fails the read (<see cref="SchemaMismatchException"/>); any other column is ignored.
    /// </summary>
    public static IReadOnlyDictionary<string, string> MappedColumns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ats_type"] = "VARCHAR",
        ["ats_id"] = "VARCHAR",
        ["url"] = "VARCHAR",
        ["apply_url"] = "VARCHAR",
        ["company"] = "VARCHAR",
        ["title"] = "VARCHAR",
        ["location"] = "VARCHAR",
        ["country_iso"] = "VARCHAR",
        ["locations"] = "VARCHAR",
        ["workplace_type"] = "VARCHAR",
        ["is_remote"] = "BOOLEAN",
        ["posted_at"] = "VARCHAR",
        ["source_updated_at"] = "VARCHAR",
        ["fetched_at"] = "VARCHAR",
        ["is_stale"] = "BOOLEAN",
        ["requisition_id"] = "VARCHAR",
        ["salary_min"] = "DOUBLE",
        ["salary_max"] = "DOUBLE",
        ["salary_currency"] = "VARCHAR",
        ["salary_period"] = "VARCHAR",
        ["salary_summary"] = "VARCHAR",
        ["description"] = "VARCHAR",
        ["raw"] = "VARCHAR",
    };

    /// <summary>Maps the column values of one slice row. Never throws on odd data.</summary>
    public static StapplyRow FromColumns(StapplyColumns c, IReadOnlyDictionary<string, string> greenhouseNameToSlug)
    {
        var ats = c.AtsType ?? "";
        var url = c.Url ?? "";
        var company = c.Company ?? "";
        var raw = TolerantJson.TryParse(c.Raw);
        var (labels, countries) = ParseLocations(c.Locations);

        string? internalJobId = null;
        if (ats == "greenhouse")
        {
            internalJobId = TolerantJson.GetScalar(raw, "internal_job_id")
                ?? (raw is null ? TolerantJson.ExtractIntegerField(c.Raw, "internal_job_id") : null);
        }

        return new StapplyRow(
            AtsType: ats,
            AtsId: c.AtsId,
            Tenant: TenantDeriver.Derive(ats, url, company, greenhouseNameToSlug),
            Url: url,
            ApplyUrl: Blank(c.ApplyUrl),
            Company: company,
            Title: c.Title ?? "",
            Location: Blank(c.Location),
            CountryIso: Code(c.CountryIso),
            LocationLabels: labels,
            LocationCountries: countries,
            Workplace: WorkplaceMapper.Map(ats, c.WorkplaceType, c.IsRemote, raw),
            PostedAt: TolerantJson.ParseTimestamp(c.PostedAt),
            SourceUpdatedAt: TolerantJson.ParseTimestamp(c.SourceUpdatedAt),
            FetchedAt: TolerantJson.ParseTimestamp(c.FetchedAt),
            IsStale: c.IsStale ?? false,
            RequisitionId: Blank(c.RequisitionId),
            InternalJobId: internalJobId,
            SalaryMin: Finite(c.SalaryMin),
            SalaryMax: Finite(c.SalaryMax),
            SalaryCurrency: Blank(c.SalaryCurrency),
            SalaryPeriod: Blank(c.SalaryPeriod),
            SalarySummary: Blank(c.SalarySummary),
            DescriptionMd5: Blank(c.DescriptionMd5),
            DescriptionLength: (int)Math.Clamp(c.DescriptionLength, 0, int.MaxValue));
    }

    private static (IReadOnlyList<string> Labels, IReadOnlyList<string?> Countries) ParseLocations(string? json)
    {
        var labels = new List<string>();
        var countries = new List<string?>();
        if (TolerantJson.TryParse(json) is { ValueKind: JsonValueKind.Array } arr)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var label = Blank(TolerantJson.GetScalar(item, "label"));
                if (label is not null) labels.Add(label);
                countries.Add(Code(TolerantJson.GetScalar(item, "country_iso")));
            }
        }
        return (labels, countries);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string? Code(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().ToUpperInvariant();

    private static double? Finite(double? d) => d is { } v && double.IsFinite(v) ? v : null;
}

/// <summary>The mapped columns of one slice row as read, before mapping.</summary>
public sealed record StapplyColumns(
    string? AtsType,
    string AtsId,
    string? Url,
    string? ApplyUrl,
    string? Company,
    string? Title,
    string? Location,
    string? CountryIso,
    string? Locations,
    string? WorkplaceType,
    bool? IsRemote,
    string? PostedAt,
    string? SourceUpdatedAt,
    string? FetchedAt,
    bool? IsStale,
    string? RequisitionId,
    double? SalaryMin,
    double? SalaryMax,
    string? SalaryCurrency,
    string? SalaryPeriod,
    string? SalarySummary,
    string? DescriptionMd5,
    long DescriptionLength,
    string? Raw);

/// <summary>A mapped column is missing from a slice or has a different type.</summary>
public sealed class SchemaMismatchException : Exception
{
    public string Column { get; }

    public SchemaMismatchException(string column, string? detail = null)
        : base($"Mapped column '{column}' {detail ?? "does not match the expected schema"}.") => Column = column;
}
