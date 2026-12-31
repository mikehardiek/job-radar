using JobRadar.Core.Ingest;
using JobRadar.Core.Locations;
using JobRadar.Core.Prefilter;

namespace JobRadar.Core.Workday;

/// <summary>
/// Lays a cached Workday detail over a job whose stored location is only a count ("3 Locations") or empty, so the
/// prefilter sees every location, the remote type and the start date. Each location gets a country code only when
/// it alone is non-US and names a known country; any other location stays uncoded, so a list that mixes US (or
/// unclear) and non-US places is never removed as non-US.
/// </summary>
public static class WorkdayOverlay
{
    /// <summary>The prefilter flag of a job whose Workday posting answered 404 twice (detail status <c>gone</c>).</summary>
    public const string PostingNotFoundFlag = "workday posting not found";

    /// <summary>
    /// Applies the detail only while the job's stored location is still a count or empty AND equals the location it
    /// had when the detail was fetched (<paramref name="sourceLocation"/>; null and empty are equal). Otherwise the
    /// job is returned unchanged, so a stale detail never removes a job whose location has since changed.
    /// </summary>
    public static PrefilterJob Apply(PrefilterJob j, WorkdayDetail d, string? sourceLocation)
        => string.Equals(j.Location ?? "", sourceLocation ?? "", StringComparison.Ordinal) ? ApplyUnchecked(j, d) : j;

    private static PrefilterJob ApplyUnchecked(PrefilterJob j, WorkdayDetail d)
    {
        var shape = LocationClassifier.Shape(j.Location);
        if (shape is not (LocationShape.CountOnly or LocationShape.Empty)) return j;

        var overlaid = j with
        {
            Workplace = WorkplaceMapper.FromWorkdayRemoteType(d.RemoteType) ?? j.Workplace,
            PostedAt = d.PostedOn is { } on ? new DateTimeOffset(on.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : j.PostedAt,
        };
        if (d.Locations.Count == 0) return overlaid;

        return overlaid with
        {
            Location = string.Join("; ", d.Locations),
            LocationLabels = [.. d.Locations],
            CountryIso = null,
            LocationCountries = [.. d.Locations.Select(LocationClassifier.NonUsCountryCode)],
        };
    }
}
