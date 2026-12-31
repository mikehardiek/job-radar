using JobRadar.Core.Text;

namespace JobRadar.Core.Ingest;

/// <summary>
/// Keys for tenant status, tenant totals and the drop guard. A job's key is its Tenant, or
/// <c>company:&lt;company_norm&gt;</c> when it has none (Workable, which has no tenant in its URLs).
/// </summary>
public static class TenantKeys
{
    public const string CompanyKeyPrefix = "company:";

    /// <summary>Workable's only tenant_status slug: one status row for the whole source.</summary>
    public const string WorkableStatusKey = "workable";

    /// <summary>
    /// The tenant_status key a job's status is read from. Workable jobs all read the source-level row; every other job
    /// reads the row of its own key. The drop guard and TenantCounts always use the job key itself.
    /// </summary>
    public static string StatusKey(string ats, string jobKey) => HasSourceLevelStatus(ats) ? WorkableStatusKey : jobKey;

    /// <summary>Whether a source's status is one source-level row rather than one row per tenant.</summary>
    public static bool HasSourceLevelStatus(string ats) => ats == "workable";

    public static string CompanyKey(string? company) =>CompanyKeyPrefix + Normalize.Company(company);

    /// <summary>The key of a job: its tenant, else <c>company:</c> plus its company norm.</summary>
    public static string JobKey(string? tenant, string companyNorm) => tenant ?? CompanyKeyPrefix + companyNorm;

    /// <summary>
    /// Totals from <c>SliceReader.TenantTotalsAsync</c>, with Greenhouse <c>name:</c> keys resolved through the name
    /// map and summed per resolved slug. Unresolvable names are dropped.
    /// </summary>
    public static IReadOnlyDictionary<string, long> ResolveTotals(
        IReadOnlyDictionary<string, long> sqlKeyTotals, IReadOnlyDictionary<string, string> greenhouseNameToSlug)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, count) in sqlKeyTotals)
        {
            if (TenantDeriver.ResolveSqlKey(key, greenhouseNameToSlug) is not { } resolved) continue;
            totals[resolved] = totals.GetValueOrDefault(resolved) + count;
        }
        return totals;
    }

    /// <summary>
    /// Workable totals keyed <c>company:&lt;Normalize.Company(company)&gt;</c>, from counts grouped by
    /// <c>lower(trim(company))</c> (<c>SliceReader.CompanyTotalsAsync</c>), normalized and summed.
    /// </summary>
    public static IReadOnlyDictionary<string, long> CompanyTotals(IReadOnlyDictionary<string, long> companyTotals)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (company, count) in companyTotals)
        {
            var key = CompanyKey(company);
            totals[key] = totals.GetValueOrDefault(key) + count;
        }
        return totals;
    }

    /// <summary>
    /// The status map the merge reads, keyed (ats, normalized slug). Workable's single source-level row (slug
    /// <c>workable</c>) applies to every Workable job through <see cref="StatusKey"/>.
    /// When two rows share a key with different statuses, a status that never counts a miss wins, so an ambiguous
    /// board never closes jobs by misses (it reaches the unconfirmed close instead).
    /// </summary>
    public static IReadOnlyDictionary<(string Ats, string Key), string> StatusMap(IEnumerable<TenantStatusRow> rows)
    {
        var map = new Dictionary<(string, string), string>();
        foreach (var r in rows)
        {
            var key = r.Tenant;
            if (key.Length == 0) continue;
            var status = r.Status.Trim().ToLowerInvariant();
            if (!map.TryGetValue((r.Ats, key), out var existing) || (CountsMisses(existing) && !CountsMisses(status)))
                map[(r.Ats, key)] = status;
        }
        return map;
    }

    /// <summary><c>ok</c> and <c>empty</c> count misses; any other status never does.</summary>
    public static bool CountsMisses(string? status) => status is "ok" or "empty";
}
