using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using DuckDB.NET.Data;
using JobRadar.Core.Ingest;
using JobRadar.Data.Files;

namespace JobRadar.Ingest;

/// <summary>
/// Stage C: the snapshot archive for future backtests, keyed by generated_at:
/// <c>archive/&lt;generated_at:yyyyMMddTHHmmssZ&gt;/</c> holds <c>rows.parquet</c> (the mapped ingest-filter survivors,
/// without descriptions), <c>tenant_status.parquet</c> and <c>manifest.json</c>. Parquet files are written from memory
/// through the DuckDB appender with zstd compression. Folders older than the retention are pruned.
/// </summary>
public static class Archive
{
    public const string Root = "archive";
    public const string RowsFile = "rows.parquet";
    public const string TenantStatusFile = "tenant_status.parquet";
    public const string ManifestFile = "manifest.json";
    public const string FolderFormat = "yyyyMMdd'T'HHmmss'Z'";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Folder(DateTimeOffset generatedAt)
        => $"{Root}/{generatedAt.UtcDateTime.ToString(FolderFormat, CultureInfo.InvariantCulture)}";

    /// <summary>True when every archive file of the snapshot exists.</summary>
    public static async Task<bool> ExistsAsync(IFileStore store, DateTimeOffset generatedAt, CancellationToken ct = default)
    {
        var folder = Folder(generatedAt);
        foreach (var file in new[] { RowsFile, TenantStatusFile, ManifestFile })
            if (!await store.ExistsAsync($"{folder}/{file}", ct)) return false;
        return true;
    }

    /// <summary>Writes the snapshot's archive, then deletes folders whose snapshot is more than <paramref name="archiveDays"/> older.</summary>
    public static async Task WriteAsync(
        IFileStore store, DateTimeOffset generatedAt, IEnumerable<StapplyRow> survivors,
        IEnumerable<TenantStatusRow> tenantStatusRows, string manifestJson, CancellationToken ct = default, int archiveDays = 90)
    {
        var folder = Folder(generatedAt);
        // The manifest goes last, so a folder with a manifest was written completely.
        await WriteParquetAsync(store, $"{folder}/{RowsFile}", RowsTable, conn => AppendRows(conn, survivors, ct), ct);
        await WriteParquetAsync(store, $"{folder}/{TenantStatusFile}", TenantStatusTable, conn =>
        {
            using var appender = conn.CreateAppender("t");
            foreach (var r in tenantStatusRows)
                appender.CreateRow().AppendValue(r.Ats).AppendValue(r.Tenant).AppendValue(r.Name).AppendValue(r.Status).EndRow();
        }, ct);
        await using (var manifest = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(manifestJson)))
            await store.WriteAsync($"{folder}/{ManifestFile}", manifest, ct);

        await PruneAsync(store, generatedAt, archiveDays, ct);
    }

    /// <summary>Deletes the files of every archive folder whose snapshot is more than <paramref name="archiveDays"/> before <paramref name="newest"/>.</summary>
    public static async Task<int> PruneAsync(IFileStore store, DateTimeOffset newest, int archiveDays, CancellationToken ct = default)
    {
        var cutoff = newest.UtcDateTime.AddDays(-Math.Max(0, archiveDays));
        var deleted = 0;
        foreach (var path in await store.ListAsync(Root, ct))
        {
            var parts = path.Split('/');
            if (parts.Length != 3 || parts[0] != Root) continue;
            if (!DateTime.TryParseExact(parts[1], FolderFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)) continue;
            if (at >= cutoff) continue;
            await store.DeleteAsync(path, ct);
            deleted++;
        }
        return deleted;
    }

    private const string RowsTable = """
        CREATE TABLE t (
            ats_type VARCHAR, ats_id VARCHAR, tenant VARCHAR, url VARCHAR, apply_url VARCHAR, company VARCHAR, title VARCHAR,
            location VARCHAR, country_iso VARCHAR, location_labels VARCHAR, location_countries VARCHAR, workplace VARCHAR,
            posted_at TIMESTAMP, source_updated_at TIMESTAMP, fetched_at TIMESTAMP, is_stale BOOLEAN, requisition_id VARCHAR,
            internal_job_id VARCHAR, salary_min DOUBLE, salary_max DOUBLE, salary_currency VARCHAR, salary_period VARCHAR,
            salary_summary VARCHAR, description_md5 VARCHAR, description_length INTEGER)
        """;

    private const string TenantStatusTable = "CREATE TABLE t (ats VARCHAR, slug VARCHAR, name VARCHAR, status VARCHAR)";

    private static void AppendRows(DuckDBConnection conn, IEnumerable<StapplyRow> rows, CancellationToken ct)
    {
        using var appender = conn.CreateAppender("t");
        foreach (var r in rows)
        {
            ct.ThrowIfCancellationRequested();
            appender.CreateRow()
                .AppendValue(r.AtsType).AppendValue(r.AtsId).AppendValue(r.Tenant).AppendValue(r.Url).AppendValue(r.ApplyUrl)
                .AppendValue(r.Company).AppendValue(r.Title).AppendValue(r.Location).AppendValue(r.CountryIso)
                .AppendValue(JsonSerializer.Serialize(r.LocationLabels, Json))
                .AppendValue(JsonSerializer.Serialize(r.LocationCountries, Json))
                .AppendValue(r.Workplace.ToString())
                .AppendValue(r.PostedAt?.UtcDateTime).AppendValue(r.SourceUpdatedAt?.UtcDateTime).AppendValue(r.FetchedAt?.UtcDateTime)
                .AppendValue(r.IsStale).AppendValue(r.RequisitionId).AppendValue(r.InternalJobId)
                .AppendValue(r.SalaryMin).AppendValue(r.SalaryMax).AppendValue(r.SalaryCurrency).AppendValue(r.SalaryPeriod)
                .AppendValue(r.SalarySummary).AppendValue(r.DescriptionMd5).AppendValue(r.DescriptionLength)
                .EndRow();
        }
    }

    private static async Task WriteParquetAsync(
        IFileStore store, string path, string createTable, Action<DuckDBConnection> fill, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"jobradar-archive-{Guid.NewGuid():N}.parquet");
        try
        {
            await using (var conn = new DuckDBConnection("Data Source=:memory:"))
            {
                await conn.OpenAsync(ct);
                await ExecAsync(conn, createTable, ct);
                fill(conn);
                await ExecAsync(conn, $"COPY t TO '{temp.Replace("'", "''")}' (FORMAT parquet, COMPRESSION zstd)", ct);
            }
            await using var file = File.OpenRead(temp);
            await store.WriteAsync(path, file, ct);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private static async Task ExecAsync(DuckDBConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
