using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using DuckDB.NET.Data;
using JobRadar.Core.Ingest;

namespace JobRadar.Ingest;

/// <summary>
/// Reads Stapply slices with DuckDB, remotely over httpfs or from local files, pulling only the needed columns.
/// Description text is read only by <see cref="ReadDescriptionsAsync"/>, streamed.
/// </summary>
public sealed class SliceReader
{
    private static readonly IReadOnlyDictionary<string, string> TenantStatusColumns = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ats"] = "VARCHAR",
        ["slug"] = "VARCHAR",
        ["name"] = "VARCHAR",
        ["status"] = "VARCHAR",
    };

    private readonly IStapplySource _source;
    private readonly IngestOptions _options;

    public SliceReader(IStapplySource source, IngestOptions options)
    {
        _source = source;
        _options = options;
    }

    /// <summary>
    /// How far a streamed result may run ahead of the reader. The buffer appears to be measured without string payloads,
    /// so DuckDB's default (and even 1 MB) let a 30,000-row result of 5 KB strings complete before the first row was
    /// handed out (measured on 1.5.6.1), which is materializing in effect. 32 KB keeps it to about one chunk.
    /// </summary>
    internal const string StreamingBufferSetting = "SET streaming_buffer_size = '32KB'";

    /// <summary>
    /// A command whose result DuckDB streams chunk by chunk instead of materializing it whole before the first row
    /// (DuckDB.NET defaults to materializing). Used by the row-by-row readers of candidates and descriptions, on a
    /// connection with <see cref="StreamingBufferSetting"/>.
    /// </summary>
    internal static DuckDBCommand StreamingCommand(DuckDBConnection conn, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.UseStreamingMode = true;
        cmd.CommandText = sql;
        return cmd;
    }

    /// <summary>
    /// Rows whose title contains any of the terms (pushed down to DuckDB). The caller applies
    /// <see cref="IngestFilter"/>, which is authoritative for both title and country.
    /// </summary>
    public async IAsyncEnumerable<StapplyRow> ReadCandidatesAsync(
        SliceInfo s, IReadOnlyList<string> titleTerms, IReadOnlyDictionary<string, string> nameMap,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var terms = titleTerms.Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        if (terms.Count == 0) yield break;

        await using var conn = await OpenAsync(s, ct);
        var from = Parquet(s);
        await CheckSchemaAsync(conn, from, StapplyRow.MappedColumns, ct);

        await using var cmd = StreamingCommand(conn, $"""
            SELECT ats_type, ats_id, url, apply_url, company, title, location, country_iso, locations,
                   workplace_type, is_remote, posted_at, source_updated_at, fetched_at, is_stale, requisition_id,
                   salary_min, salary_max, salary_currency, salary_period, salary_summary,
                   md5(description), coalesce(length(description), 0), raw
            FROM {from}
            WHERE ats_id IS NOT NULL AND ({string.Join(" OR ", terms.Select(_ => "contains(lower(title), ?)"))})
            """);
        foreach (var t in terms) cmd.Parameters.Add(new DuckDBParameter(t));

        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var columns = new StapplyColumns(
                AtsType: Str(r, 0) ?? s.Ats,
                AtsId: r.GetString(1),
                Url: Str(r, 2),
                ApplyUrl: Str(r, 3),
                Company: Str(r, 4),
                Title: Str(r, 5),
                Location: Str(r, 6),
                CountryIso: Str(r, 7),
                Locations: Str(r, 8),
                WorkplaceType: Str(r, 9),
                IsRemote: r.IsDBNull(10) ? null : r.GetBoolean(10),
                PostedAt: Str(r, 11),
                SourceUpdatedAt: Str(r, 12),
                FetchedAt: Str(r, 13),
                IsStale: r.IsDBNull(14) ? null : r.GetBoolean(14),
                RequisitionId: Str(r, 15),
                SalaryMin: r.IsDBNull(16) ? null : r.GetDouble(16),
                SalaryMax: r.IsDBNull(17) ? null : r.GetDouble(17),
                SalaryCurrency: Str(r, 18),
                SalaryPeriod: Str(r, 19),
                SalarySummary: Str(r, 20),
                DescriptionMd5: Str(r, 21),
                DescriptionLength: Convert.ToInt64(r.GetValue(22), CultureInfo.InvariantCulture),
                Raw: Str(r, 23));
            yield return StapplyRow.FromColumns(columns, nameMap);
        }
    }

    /// <summary>
    /// Up to <paramref name="limit"/> rows whose title contains none of the terms (the rows the title pushdown never
    /// reads), chosen by <c>md5(ats_id || seed)</c> so the sample is stable for a snapshot. For the Runs row only.
    /// </summary>
    public async Task<IReadOnlyList<(string AtsId, string? Title, string? Location)>> SampleOutsideTitleTermsAsync(
        SliceInfo s, IReadOnlyList<string> titleTerms, string seed, int limit, CancellationToken ct)
    {
        var terms = titleTerms.Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        var result = new List<(string, string?, string?)>();
        if (limit <= 0) return result;

        await using var conn = await OpenAsync(s, ct);
        var from = Parquet(s);
        await CheckSchemaAsync(conn, from, Only("ats_id", "title", "location"), ct);

        await using var cmd = conn.CreateCommand();
        var outside = terms.Count == 0 ? "TRUE" : $"NOT coalesce({string.Join(" OR ", terms.Select(_ => "contains(lower(title), ?)"))}, FALSE)";
        cmd.CommandText = $"""
            SELECT ats_id, title, location FROM {from}
            WHERE ats_id IS NOT NULL AND {outside}
            ORDER BY md5(ats_id || ?), ats_id LIMIT {limit}
            """;
        foreach (var t in terms) cmd.Parameters.Add(new DuckDBParameter(t));
        cmd.Parameters.Add(new DuckDBParameter(seed));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add((r.GetString(0), Str(r, 1), Str(r, 2)));
        return result;
    }

    /// <summary>Which of the given ids exist anywhere in the slice.</summary>
    public async Task<IReadOnlySet<string>> PresentIdsAsync(SliceInfo s, IReadOnlyCollection<string> atsIds, CancellationToken ct)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        if (atsIds.Count == 0) return present;

        await using var conn = await OpenAsync(s, ct);
        var from = Parquet(s);
        await CheckSchemaAsync(conn, from, Only("ats_id"), ct);
        await RegisterIdsAsync(conn, atsIds, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT DISTINCT p.ats_id FROM {from} p SEMI JOIN wanted_ids w ON p.ats_id = w.id";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) present.Add(r.GetString(0));
        return present;
    }

    /// <summary>
    /// Row count per tenant key over the whole slice, keyed by <see cref="TenantDeriver.SqlTenantKeyExpression"/>
    /// (Greenhouse custom domains give <c>name:</c> keys; resolve them with <see cref="TenantDeriver.ResolveSqlKey"/>).
    /// Rows without a key are not counted.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, long>> TenantTotalsAsync(SliceInfo s, CancellationToken ct)
    {
        await using var conn = await OpenAsync(s, ct);
        var from = Parquet(s);
        await CheckSchemaAsync(conn, from, Only("url", "company"), ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT tenant_key, count(*) FROM (SELECT {TenantDeriver.SqlTenantKeyExpression(s.Ats)} AS tenant_key FROM {from})
            WHERE tenant_key IS NOT NULL GROUP BY tenant_key
            """;
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            totals[r.GetString(0)] = Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture);
        return totals;
    }

    /// <summary>
    /// Row count per <c>lower(trim(company))</c> over the whole slice, for sources without a tenant (Workable).
    /// Normalize and sum the keys with <see cref="TenantKeys.CompanyTotals"/>. Rows without a company are not counted.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, long>> CompanyTotalsAsync(SliceInfo s, CancellationToken ct)
    {
        await using var conn = await OpenAsync(s, ct);
        var from = Parquet(s);
        await CheckSchemaAsync(conn, from, Only("company"), ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT company_key, count(*) FROM (SELECT lower(trim(company)) AS company_key FROM {from})
            WHERE company_key IS NOT NULL AND company_key <> '' GROUP BY company_key
            """;
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            totals[r.GetString(0)] = Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture);
        return totals;
    }

    public async Task<(long Rows, long DistinctIds)> UniquenessAsync(SliceInfo s, CancellationToken ct)
    {
        await using var conn = await OpenAsync(s, ct);
        var from = Parquet(s);
        await CheckSchemaAsync(conn, from, Only("ats_id"), ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT count(*), count(DISTINCT ats_id) FROM {from}";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return (Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture),
                Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture));
    }

    /// <summary>Descriptions of the given ids, streamed one row at a time (a null description comes back empty).</summary>
    public async IAsyncEnumerable<(string AtsId, string Description)> ReadDescriptionsAsync(
        SliceInfo s, IReadOnlyCollection<string> atsIds, [EnumeratorCancellation] CancellationToken ct)
    {
        if (atsIds.Count == 0) yield break;

        await using var conn = await OpenAsync(s, ct);
        var from = Parquet(s);
        await CheckSchemaAsync(conn, from, Only("ats_id", "description"), ct);
        await RegisterIdsAsync(conn, atsIds, ct);

        // Streamed: DuckDB hands out chunks as the scan produces them, so a slice's descriptions are never held whole.
        await using var cmd = StreamingCommand(conn,
            $"SELECT p.ats_id, coalesce(p.description, '') FROM {from} p SEMI JOIN wanted_ids w ON p.ats_id = w.id");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            yield return (r.GetString(0), r.GetString(1));
    }

    /// <summary>tenant_status rows with the slug normalized to the derived tenant key.</summary>
    public async Task<IReadOnlyList<TenantStatusRow>> ReadTenantStatusAsync(SliceInfo s, CancellationToken ct)
    {
        await using var conn = await OpenAsync(s, ct);
        var from = Parquet(s);
        await CheckSchemaAsync(conn, from, TenantStatusColumns, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT ats, slug, name, status FROM {from} WHERE ats IS NOT NULL AND slug IS NOT NULL";
        var rows = new List<TenantStatusRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var ats = r.GetString(0);
            rows.Add(new TenantStatusRow(ats, TenantDeriver.NormalizeStatusSlug(ats, r.GetString(1)),
                Str(r, 2) ?? "", Str(r, 3) ?? ""));
        }
        return rows;
    }

    private async Task<DuckDBConnection> OpenAsync(SliceInfo s, CancellationToken ct)
    {
        var conn = new DuckDBConnection("Data Source=:memory:");
        try
        {
            await conn.OpenAsync(ct);
            var settings = new List<string>
            {
                $"SET memory_limit = {Lit(_options.DuckDbMemoryLimit)}",
                $"SET threads = {Math.Max(1, _options.DuckDbThreads)}",
                $"SET temp_directory = {Lit(_options.DuckDbTempDirectory)}",
                StreamingBufferSetting,
            };
            if (IsRemote(_source.ParquetLocation(s)))
            {
                // httpfs is needed (and its settings exist) only for remote reads; tests never load it.
                settings.Insert(0, "INSTALL httpfs");
                settings.Insert(1, "LOAD httpfs");
                settings.Add($"SET http_retries = {Math.Max(0, _options.HttpRetries)}");
                settings.Add($"SET http_timeout = {Math.Max(1, _options.HttpTimeoutSeconds)}");
            }
            foreach (var sql in settings)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static async Task CheckSchemaAsync(DuckDBConnection conn, string from,
        IReadOnlyDictionary<string, string> expected, CancellationToken ct)
    {
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT column_name, column_type FROM (DESCRIBE SELECT * FROM {from})";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) actual[r.GetString(0)] = r.GetString(1);
        }
        foreach (var (column, type) in expected)
        {
            if (!actual.TryGetValue(column, out var found))
                throw new SchemaMismatchException(column, "is missing from the slice");
            if (!string.Equals(found, type, StringComparison.OrdinalIgnoreCase))
                throw new SchemaMismatchException(column, $"has type {found}, expected {type}");
        }
    }

    private static async Task RegisterIdsAsync(DuckDBConnection conn, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TEMP TABLE wanted_ids (id VARCHAR)";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        using var appender = conn.CreateAppender("wanted_ids");
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            appender.CreateRow().AppendValue(id).EndRow();
        }
    }

    private string Parquet(SliceInfo s) => $"read_parquet({Lit(_source.ParquetLocation(s))})";

    private static IReadOnlyDictionary<string, string> Only(params string[] columns)
        => columns.ToDictionary(c => c, c => StapplyRow.MappedColumns[c], StringComparer.Ordinal);

    private static bool IsRemote(string location)
        => location.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || location.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
           || location.StartsWith("s3://", StringComparison.OrdinalIgnoreCase);

    private static string Lit(string s) => "'" + s.Replace("'", "''") + "'";

    private static string? Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
