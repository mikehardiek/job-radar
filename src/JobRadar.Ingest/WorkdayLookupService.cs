using System.Collections.Concurrent;
using System.Data;
using System.Runtime.ExceptionServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using JobRadar.Core.Workday;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <param name="Selected">Jobs the selection returned.</param>
/// <param name="Skipped">Selected jobs not fetched because their host stopped or the time budget ran out. They get no row.
/// A job whose URL does not parse is not fetched either; it gets a terminal failed row and counts in <see cref="Failed"/>.</param>
/// <param name="StoppedHosts">Hosts stopped for this run (429, or three 403/5xx/timeout/network errors in a row), sorted.</param>
public sealed record WorkdayLookupResult(
    int Selected, int Ok, int Gone, int Failed, int Skipped, IReadOnlyList<string> StoppedHosts, bool TimeBudgetHit);

/// <summary>
/// Fetches the Workday detail of open, not-yet-removed Workday jobs whose stored location is only a count or empty,
/// and caches it in <c>WorkdayDetails</c>. Polite: at most <see cref="WorkdayLookupOptions.MaxParallelHosts"/> hosts
/// at once, one request at a time per host, <see cref="WorkdayLookupOptions.PerHostDelayMs"/> between two requests
/// to a host, and no new request after <see cref="WorkdayLookupOptions.TimeBudgetMinutes"/>. Results are upserted in
/// batches while fetching; no transaction spans an HTTP request. A failed lookup only leaves a <c>failed</c> row.
/// An <c>ok</c> row is fetched again once the job's stored count no longer equals its <c>SourceLocation</c>.
/// The caller holds the run lock.
/// </summary>
public sealed class WorkdayLookupService(
    string connectionString,
    HttpMessageHandler handler,
    WorkdayLookupOptions options,
    TimeProvider clock,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private const int BatchRows = 200;
    private const int StopAfterConsecutive = 3;
    private const int GoneAfterNotFound = 2;
    private const int RemoteTypeMax = 100;
    private const int SourceLocationMax = 450;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((t, ct) => Task.Delay(t, ct));

    private sealed record Candidate(long JobId, string Url, string? Location, int Attempts, int NotFoundCount);

    /// <summary>The configured jobs per run (<see cref="WorkdayLookupOptions.MaxPerRun"/>), what a run after an ingest passes.</summary>
    public int MaxPerRun => options.MaxPerRun;

    /// <summary>Looks up at most <paramref name="maxJobs"/> jobs (the caller passes <see cref="WorkdayLookupOptions.MaxPerRun"/>).</summary>
    public async Task<WorkdayLookupResult> RunAsync(int maxJobs, CancellationToken ct)
    {
        if (!options.Enabled || maxJobs <= 0) return new WorkdayLookupResult(0, 0, 0, 0, 0, [], false);

        var start = clock.GetUtcNow();
        var candidates = await SelectAsync(maxJobs, start, ct);

        // Group by host in selection order (newest first within each host).
        var hosts = new List<(string Host, List<(Candidate Job, WorkdayJobRef Ref)> Jobs)>();
        var byHost = new Dictionary<string, List<(Candidate, WorkdayJobRef)>>(StringComparer.Ordinal);
        // A URL that does not parse gets a terminal failed row (Attempts = MaxAttempts) so it is never selected again
        // and cannot take a host's MaxPerHost slots from its readable jobs.
        var unreadable = new List<Candidate>();
        foreach (var c in candidates)
        {
            if (!WorkdayUrl.TryParse(c.Url, out var job))
            {
                unreadable.Add(c);
                continue;
            }
            if (!byHost.TryGetValue(job.Host, out var list))
            {
                byHost[job.Host] = list = [];
                hosts.Add((job.Host, list));
            }
            list.Add((c, job));
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;
        var channel = Channel.CreateUnbounded<WorkdayDetailRow>(new UnboundedChannelOptions { SingleReader = true });
        var writer = WriteAsync(channel.Reader, linked, token);
        foreach (var c in unreadable) channel.Writer.TryWrite(Unreadable(c, start));

        var budget = TimeSpan.FromMinutes(options.TimeBudgetMinutes);
        var budgetHit = 0;
        var attempted = 0;
        var stopped = new ConcurrentBag<string>();
        using var client = new WorkdayClient(handler, options);
        using var gate = new SemaphoreSlim(Math.Max(1, options.MaxParallelHosts));

        async Task RunHostAsync(string host, List<(Candidate Job, WorkdayJobRef Ref)> jobs)
        {
            await gate.WaitAsync(token);
            try
            {
                var consecutive = 0;
                for (var i = 0; i < jobs.Count; i++)
                {
                    if (Volatile.Read(ref budgetHit) == 1) return;
                    if (i > 0 && options.PerHostDelayMs > 0) await _delay(TimeSpan.FromMilliseconds(options.PerHostDelayMs), token);
                    if (Volatile.Read(ref budgetHit) == 1) return;
                    if (clock.GetUtcNow() - start >= budget)
                    {
                        Interlocked.Exchange(ref budgetHit, 1);
                        return;
                    }

                    var (job, reference) = jobs[i];
                    var fetch = await client.FetchAsync(reference, token);
                    Interlocked.Increment(ref attempted);
                    await channel.Writer.WriteAsync(ToRow(job, fetch, clock.GetUtcNow()), token);

                    if (fetch.Kind == WorkdayFetchKind.RateLimited)
                    {
                        stopped.Add(host);
                        return;
                    }
                    consecutive = fetch.Kind == WorkdayFetchKind.Blocked ? consecutive + 1 : 0;
                    if (consecutive >= StopAfterConsecutive)
                    {
                        stopped.Add(host);
                        return;
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }

        ExceptionDispatchInfo? workerError = null;
        try
        {
            await Task.WhenAll(hosts.Select(h => RunHostAsync(h.Host, h.Jobs)));
        }
        catch (Exception e)
        {
            workerError = ExceptionDispatchInfo.Capture(e);
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        // A write failure cancels the workers; surface it rather than their cancellation.
        var (ok, gone, failed) = await writer;
        workerError?.Throw();

        return new WorkdayLookupResult(
            candidates.Count, ok, gone, failed, candidates.Count - attempted - unreadable.Count,
            [.. stopped.Distinct().Order(StringComparer.Ordinal)], budgetHit == 1);
    }

    private static WorkdayDetailRow ToRow(Candidate c, WorkdayFetch fetch, DateTimeOffset now)
    {
        var row = new WorkdayDetailRow
        {
            JobId = c.JobId,
            Status = WorkdayDetailStatus.Failed,
            HttpStatus = fetch.HttpStatus,
            LocationsJson = "[]",
            SourceLocation = Truncate(c.Location, SourceLocationMax),
            Attempts = c.Attempts + 1,
            NotFoundCount = c.NotFoundCount,
            FetchedAt = now,
        };
        switch (fetch.Kind)
        {
            case WorkdayFetchKind.Ok when fetch.Detail is { } d:
                row.Status = WorkdayDetailStatus.Ok;
                row.LocationsJson = JsonSerializer.Serialize(d.Locations, Json);
                row.RemoteType = Truncate(d.RemoteType, RemoteTypeMax);
                row.PostedOn = d.PostedOn;
                break;
            case WorkdayFetchKind.NotFound:
                row.NotFoundCount++;
                if (row.NotFoundCount >= GoneAfterNotFound) row.Status = WorkdayDetailStatus.Gone;
                break;
        }
        return row;
    }

    private WorkdayDetailRow Unreadable(Candidate c, DateTimeOffset now) => new()
    {
        JobId = c.JobId,
        Status = WorkdayDetailStatus.Failed,
        HttpStatus = null,
        LocationsJson = "[]",
        SourceLocation = Truncate(c.Location, SourceLocationMax),
        Attempts = Math.Max(options.MaxAttempts, c.Attempts),
        NotFoundCount = c.NotFoundCount,
        FetchedAt = now,
    };

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    // ------------------------------------------------------------------ selection

    private async Task<List<Candidate>> SelectAsync(int maxJobs, DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        // Host is the part of the Workday tenant key ("host/site") before the slash.
        cmd.CommandText = """
            WITH c AS (
                SELECT j.Id, j.Url, j.Location, j.PostedAt, j.FirstSeen,
                       LEFT(j.Tenant, CHARINDEX('/', j.Tenant + '/') - 1) AS Host,
                       ISNULL(w.Attempts, 0) AS Attempts, ISNULL(w.NotFoundCount, 0) AS NotFoundCount
                FROM Jobs j
                JOIN Verdicts v ON v.JobId = j.Id
                LEFT JOIN WorkdayDetails w ON w.JobId = j.Id
                WHERE j.Status = 'open' AND j.AtsType = 'workday' AND v.PrefilterRemovedBy IS NULL AND v.State <> 'removed'
                  AND j.Tenant IS NOT NULL
                  AND (j.Location LIKE '[0-9]% Locations' OR ISNULL(j.Location, '') = '')
                  AND (w.JobId IS NULL
                       OR (w.Status = 'failed' AND w.Attempts < @maxAttempts AND w.FetchedAt < @retryBefore)
                       -- An ok detail fetched for another count is refetched so the overlay can apply again.
                       OR (w.Status = 'ok' AND ISNULL(w.SourceLocation, N'') COLLATE Latin1_General_100_BIN2
                                               <> ISNULL(j.Location, N'') COLLATE Latin1_General_100_BIN2))
            ), r AS (
                SELECT *, ROW_NUMBER() OVER (
                    PARTITION BY Host
                    ORDER BY CASE WHEN PostedAt IS NULL THEN 1 ELSE 0 END, PostedAt DESC, FirstSeen DESC, Id DESC) AS Rn
                FROM c
            )
            SELECT TOP (@max) Id, Url, Location, Attempts, NotFoundCount
            FROM r
            WHERE Rn <= @maxPerHost
            ORDER BY CASE WHEN PostedAt IS NULL THEN 1 ELSE 0 END, PostedAt DESC, FirstSeen DESC, Id DESC;
            """;
        cmd.Parameters.Add("@max", SqlDbType.Int).Value = maxJobs;
        cmd.Parameters.Add("@maxPerHost", SqlDbType.Int).Value = Math.Max(0, options.MaxPerHost);
        cmd.Parameters.Add("@maxAttempts", SqlDbType.Int).Value = options.MaxAttempts;
        cmd.Parameters.Add("@retryBefore", SqlDbType.DateTimeOffset).Value = now.AddDays(-options.RetryAfterDays);

        var list = new List<Candidate>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new Candidate(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3), r.GetInt32(4)));
        return list;
    }

    // ------------------------------------------------------------------ writes

    private async Task<(int Ok, int Gone, int Failed)> WriteAsync(
        ChannelReader<WorkdayDetailRow> reader, CancellationTokenSource onError, CancellationToken ct)
    {
        int ok = 0, gone = 0, failed = 0;
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using (var create = conn.CreateCommand())
            {
                create.CommandText = """
                    CREATE TABLE #wd (
                        JobId bigint NOT NULL PRIMARY KEY, Status varchar(10) NOT NULL, HttpStatus int NULL,
                        LocationsJson nvarchar(max) NOT NULL, RemoteType nvarchar(100) NULL, PostedOn date NULL,
                        SourceLocation nvarchar(450) NULL, Attempts int NOT NULL, NotFoundCount int NOT NULL,
                        FetchedAt datetimeoffset NOT NULL)
                    """;
                await create.ExecuteNonQueryAsync(ct);
            }

            var table = NewTable();
            await foreach (var row in reader.ReadAllAsync(ct))
            {
                switch (row.Status)
                {
                    case WorkdayDetailStatus.Ok: ok++; break;
                    case WorkdayDetailStatus.Gone: gone++; break;
                    default: failed++; break;
                }
                table.Rows.Add(row.JobId, row.Status, (object?)row.HttpStatus ?? DBNull.Value, row.LocationsJson,
                    (object?)row.RemoteType ?? DBNull.Value, row.PostedOn is { } p ? p.ToDateTime(TimeOnly.MinValue) : DBNull.Value,
                    (object?)row.SourceLocation ?? DBNull.Value, row.Attempts, row.NotFoundCount, row.FetchedAt);
                if (table.Rows.Count >= BatchRows) await FlushAsync(conn, table, ct);
            }
            if (table.Rows.Count > 0) await FlushAsync(conn, table, ct);
            return (ok, gone, failed);
        }
        catch
        {
            await onError.CancelAsync();
            throw;
        }
    }

    private static DataTable NewTable()
    {
        var t = new DataTable();
        t.Columns.Add("JobId", typeof(long));
        t.Columns.Add("Status", typeof(string));
        t.Columns.Add("HttpStatus", typeof(int));
        t.Columns.Add("LocationsJson", typeof(string));
        t.Columns.Add("RemoteType", typeof(string));
        t.Columns.Add("PostedOn", typeof(DateTime));
        t.Columns.Add("SourceLocation", typeof(string));
        t.Columns.Add("Attempts", typeof(int));
        t.Columns.Add("NotFoundCount", typeof(int));
        t.Columns.Add("FetchedAt", typeof(DateTimeOffset));
        return t;
    }

    /// <summary>Upserts one batch in its own transaction. A job deleted since selection is skipped.</summary>
    private static async Task FlushAsync(SqlConnection conn, DataTable table, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        using (var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#wd", BulkCopyTimeout = 0 })
        {
            foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            await bulk.WriteToServerAsync(table, ct);
        }
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
            cmd.CommandText = """
                UPDATE w SET Status = s.Status, HttpStatus = s.HttpStatus, LocationsJson = s.LocationsJson,
                       RemoteType = s.RemoteType, PostedOn = s.PostedOn, SourceLocation = s.SourceLocation,
                       Attempts = s.Attempts, NotFoundCount = s.NotFoundCount, FetchedAt = s.FetchedAt
                FROM WorkdayDetails w JOIN #wd s ON s.JobId = w.JobId;

                INSERT INTO WorkdayDetails (JobId, Status, HttpStatus, LocationsJson, RemoteType, PostedOn, SourceLocation,
                                            Attempts, NotFoundCount, FetchedAt)
                SELECT s.JobId, s.Status, s.HttpStatus, s.LocationsJson, s.RemoteType, s.PostedOn, s.SourceLocation,
                       s.Attempts, s.NotFoundCount, s.FetchedAt
                FROM #wd s
                WHERE NOT EXISTS (SELECT 1 FROM WorkdayDetails w WHERE w.JobId = s.JobId)
                  AND EXISTS (SELECT 1 FROM Jobs j WHERE j.Id = s.JobId);

                TRUNCATE TABLE #wd;
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        table.Clear();
    }
}
