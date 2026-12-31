using System.Data;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using JobRadar.Core.Ingest;
using JobRadar.Core.Text;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>A staged row skipped because a value does not fit its column (or repeats an id). Listed in the Runs row.</summary>
public sealed record SkippedRow(string Ats, string AtsIdPrefix, string Column);

/// <summary>
/// Bulk-copies survivors and presence into the run-scoped <c>IngestStage*</c> tables, outside any transaction
/// (stage A). A row with a value longer than its column is skipped and listed in <see cref="SkippedRows"/>, never
/// truncated: ids and tenants are UTF-8 <c>varchar</c>, measured in bytes; <c>nvarchar</c> columns in UTF-16 units.
/// A skipped survivor whose id fits is staged as presence, so it still counts as seen (it is still in the slice).
/// Ids repeated within the run keep the first row. One instance per run.
/// </summary>
public sealed class Staging(string connectionString)
{
    public const string DuplicateColumn = "AtsId (duplicate)";

    /// <summary>Characters of the id kept in <see cref="SkippedRow.AtsIdPrefix"/>.</summary>
    public const int AtsIdPrefixLength = 40;

    private const int BatchSize = 10_000;

    public enum Measure { Utf16, Utf8Bytes }

    /// <summary>Column limits, the same as the IngestStage* columns (JobRadarDbContext); a test checks them against the model.</summary>
    public static readonly IReadOnlyList<(string Column, int Max, Measure By)> Limits =
    [
        ("AtsType", 30, Measure.Utf16),
        ("AtsId", 900, Measure.Utf8Bytes),
        ("Tenant", 1600, Measure.Utf8Bytes),
        ("Url", 2000, Measure.Utf16),
        ("ApplyUrl", 2000, Measure.Utf16),
        ("Company", 500, Measure.Utf16),
        ("CompanyNorm", 500, Measure.Utf16),
        ("Title", 1000, Measure.Utf16),
        ("TitleNorm", 1000, Measure.Utf16),
        ("Location", 2000, Measure.Utf16),
        ("CountryIso", 10, Measure.Utf16),
        ("RequisitionId", 300, Measure.Utf16),
        ("InternalJobId", 50, Measure.Utf16),
        ("SalaryCurrency", 20, Measure.Utf16),
        ("SalaryPeriod", 20, Measure.Utf16),
        ("SalarySummary", 1000, Measure.Utf16),
        ("DescriptionMd5", 32, Measure.Utf16),
    ];

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly List<SkippedRow> _skipped = [];
    private readonly HashSet<(string, string)> _stagedJobs = [];
    private readonly HashSet<(string, string)> _stagedPresence = [];

    public IReadOnlyList<SkippedRow> SkippedRows => _skipped;

    /// <summary>Whether a survivor row was staged by this instance (false for skipped over-length or repeated rows).</summary>
    public bool IsStaged(string ats, string atsId) => _stagedJobs.Contains((ats, atsId));

    /// <summary>Presence ids too long for the id column. Not survivors, so not listed in <see cref="SkippedRows"/>.</summary>
    public int SkippedPresenceIds { get; private set; }

    /// <summary>Stages survivor rows with their norms and RowHash. Returns the number written.</summary>
    public async Task<int> WriteRowsAsync(long runId, IEnumerable<StapplyRow> rows, CancellationToken ct = default)
    {
        var table = NewJobTable();
        var presence = new List<(string, string)>();
        var written = 0;
        await using var conn = await OpenAsync(ct);
        foreach (var r in rows)
        {
            ct.ThrowIfCancellationRequested();
            var companyNorm = Normalize.Company(r.Company);
            var titleNorm = Normalize.Title(r.Title);
            var values = new (string Column, string? Value)[]
            {
                ("AtsType", r.AtsType), ("AtsId", r.AtsId), ("Tenant", r.Tenant), ("Url", r.Url), ("ApplyUrl", r.ApplyUrl),
                ("Company", r.Company), ("CompanyNorm", companyNorm), ("Title", r.Title), ("TitleNorm", titleNorm),
                ("Location", r.Location), ("CountryIso", r.CountryIso), ("RequisitionId", r.RequisitionId),
                ("InternalJobId", r.InternalJobId), ("SalaryCurrency", r.SalaryCurrency), ("SalaryPeriod", r.SalaryPeriod),
                ("SalarySummary", r.SalarySummary), ("DescriptionMd5", r.DescriptionMd5),
            };
            if (Overflow(values) is { } column)
            {
                Skip(r.AtsType, r.AtsId, column);
                // Still in the slice: when the id fits, stage it as presence so a stored job stays seen
                // (it is not updated, and a new one is not inserted).
                if (column is not ("AtsType" or "AtsId")) presence.Add((r.AtsType, r.AtsId));
                continue;
            }
            if (!_stagedJobs.Add((r.AtsType, r.AtsId)))
            {
                Skip(r.AtsType, r.AtsId, DuplicateColumn);
                continue;
            }

            table.Rows.Add(
                runId, r.AtsType, r.AtsId, (object?)r.Tenant ?? DBNull.Value, r.Url, Db(r.ApplyUrl), r.Company, companyNorm,
                r.Title, titleNorm, Db(r.Location), JsonSerializer.Serialize(r.LocationLabels, Json),
                JsonSerializer.Serialize(r.LocationCountries, Json), Db(r.CountryIso), r.Workplace.ToString(),
                Db(r.PostedAt), Db(r.SourceUpdatedAt), Db(r.FetchedAt), r.IsStale, Db(r.RequisitionId), Db(r.InternalJobId),
                Db(r.SalaryMin), Db(r.SalaryMax), Db(r.SalaryCurrency), Db(r.SalaryPeriod), Db(r.SalarySummary),
                Db(r.DescriptionMd5), r.DescriptionLength, RowHash.Compute(r));
            written++;
            if (table.Rows.Count >= BatchSize)
            {
                await CopyAsync(conn, "IngestStageJobs", table, ct);
                table.Clear();
            }
        }
        if (table.Rows.Count > 0) await CopyAsync(conn, "IngestStageJobs", table, ct);
        if (presence.Count > 0) await WritePresenceAsync(runId, presence, ct);
        return written;
    }

    /// <summary>Stages ids still in their slice but filtered out; they count as seen. Returns the number written.</summary>
    public async Task<int> WritePresenceAsync(long runId, IEnumerable<(string Ats, string AtsId)> ids, CancellationToken ct = default)
    {
        var table = new DataTable();
        table.Columns.Add("RunId", typeof(long));
        table.Columns.Add("AtsType", typeof(string));
        table.Columns.Add("AtsId", typeof(string));
        var written = 0;
        await using var conn = await OpenAsync(ct);
        foreach (var (ats, atsId) in ids)
        {
            ct.ThrowIfCancellationRequested();
            if (Overflow([("AtsType", ats), ("AtsId", atsId)]) is not null)
            {
                SkippedPresenceIds++;
                continue;
            }
            if (!_stagedPresence.Add((ats, atsId))) continue;
            table.Rows.Add(runId, ats, atsId);
            written++;
            if (table.Rows.Count >= BatchSize)
            {
                await CopyAsync(conn, "IngestStagePresence", table, ct);
                table.Clear();
            }
        }
        if (table.Rows.Count > 0) await CopyAsync(conn, "IngestStagePresence", table, ct);
        return written;
    }

    /// <summary>Deletes the run's rows from every staging table.</summary>
    public async Task ClearRunAsync(long runId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = """
            DELETE FROM IngestStageJobs WHERE RunId = @run;
            DELETE FROM IngestStagePresence WHERE RunId = @run;
            DELETE FROM IngestStageDescriptions WHERE RunId = @run;
            """;
        cmd.Parameters.Add("@run", SqlDbType.BigInt).Value = runId;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Empties every staging table (run start).</summary>
    public async Task TruncateAllAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = "TRUNCATE TABLE IngestStageJobs; TRUNCATE TABLE IngestStagePresence; TRUNCATE TABLE IngestStageDescriptions;";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string? Overflow(IEnumerable<(string Column, string? Value)> values)
    {
        foreach (var (column, value) in values)
        {
            if (value is null) continue;
            var limit = Limits.First(l => l.Column == column);
            var length = limit.By == Measure.Utf8Bytes ? Encoding.UTF8.GetByteCount(value) : value.Length;
            if (length > limit.Max) return column;
        }
        return null;
    }

    private void Skip(string ats, string atsId, string column)
    {
        var prefix = atsId.Length <= AtsIdPrefixLength ? atsId : atsId[..AtsIdPrefixLength];
        if (prefix.Length > 0 && char.IsHighSurrogate(prefix[^1])) prefix = prefix[..^1];
        _skipped.Add(new SkippedRow(ats, prefix, column));
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static async Task CopyAsync(SqlConnection conn, string destination, DataTable table, CancellationToken ct)
    {
        using var bulk = new SqlBulkCopy(conn)
        {
            DestinationTableName = destination,
            BulkCopyTimeout = 0,
            BatchSize = BatchSize,
        };
        foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(table, ct);
    }

    private static DataTable NewJobTable()
    {
        var t = new DataTable();
        void Col<T>(string name) => t.Columns.Add(name, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
        Col<long>("RunId");
        Col<string>("AtsType");
        Col<string>("AtsId");
        Col<string>("Tenant");
        Col<string>("Url");
        Col<string>("ApplyUrl");
        Col<string>("Company");
        Col<string>("CompanyNorm");
        Col<string>("Title");
        Col<string>("TitleNorm");
        Col<string>("Location");
        Col<string>("LocationLabelsJson");
        Col<string>("LocationCountriesJson");
        Col<string>("CountryIso");
        Col<string>("Workplace");
        Col<DateTimeOffset>("PostedAt");
        Col<DateTimeOffset>("SourceUpdatedAt");
        Col<DateTimeOffset>("FetchedAt");
        Col<bool>("IsStale");
        Col<string>("RequisitionId");
        Col<string>("InternalJobId");
        Col<double>("SalaryMin");
        Col<double>("SalaryMax");
        Col<string>("SalaryCurrency");
        Col<string>("SalaryPeriod");
        Col<string>("SalarySummary");
        Col<string>("DescriptionMd5");
        Col<int>("DescriptionLength");
        Col<string>("RowHash");
        return t;
    }

    private static object Db(string? v) => (object?)v ?? DBNull.Value;
    private static object Db(DateTimeOffset? v) => v is { } d ? d : DBNull.Value;
    private static object Db(double? v) => v is { } d ? d : DBNull.Value;
}
