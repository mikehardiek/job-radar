using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace JobRadar.Core.Ingest;

/// <summary>
/// SHA-256 (lowercase hex) over every mapped field of a <see cref="StapplyRow"/> that is stored on the job, including
/// the derived Tenant and Workplace. Fields are written in invariant culture and joined with U+001F; a null is
/// written as U+0000 so it differs from an empty string. <see cref="StapplyRow.FetchedAt"/> is left out: it is the
/// scrape time, not posting data, and including it would rewrite every job on every snapshot.
/// </summary>
public static class RowHash
{
    private const char Separator = '\u001f';
    private const char ListSeparator = '\u001e';
    private const string Null = "\u0000";

    public static string Compute(StapplyRow r)
    {
        var sb = new StringBuilder(512);
        Add(sb, r.AtsType);
        Add(sb, r.AtsId);
        Add(sb, r.Tenant);
        Add(sb, r.Url);
        Add(sb, r.ApplyUrl);
        Add(sb, r.Company);
        Add(sb, r.Title);
        Add(sb, r.Location);
        Add(sb, r.CountryIso);
        Add(sb, List(r.LocationLabels));
        Add(sb, List(r.LocationCountries));
        Add(sb, r.Workplace.ToString());
        Add(sb, Date(r.PostedAt));
        Add(sb, Date(r.SourceUpdatedAt));
        Add(sb, r.IsStale ? "1" : "0");
        Add(sb, r.RequisitionId);
        Add(sb, r.InternalJobId);
        Add(sb, Number(r.SalaryMin));
        Add(sb, Number(r.SalaryMax));
        Add(sb, r.SalaryCurrency);
        Add(sb, r.SalaryPeriod);
        Add(sb, r.SalarySummary);
        Add(sb, r.DescriptionMd5);
        Add(sb, r.DescriptionLength.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static void Add(StringBuilder sb, string? value) => sb.Append(value ?? Null).Append(Separator);

    // Count, then each item length-prefixed, so items containing the separators cannot collide.
    private static string List(IReadOnlyCollection<string?> items)
        => items.Count.ToString(CultureInfo.InvariantCulture) + ListSeparator
           + string.Concat(items.Select(i => i is null ? Null + ListSeparator : $"{i.Length}:{i}{ListSeparator}"));

    // Offset included: a stored datetimeoffset keeps it, so a changed offset is a changed value.
    private static string? Date(DateTimeOffset? d) => d?.ToString("O", CultureInfo.InvariantCulture);

    private static string? Number(double? d) => d?.ToString("R", CultureInfo.InvariantCulture);
}
