using System.Data;
using JobRadar.Core.Facts;
using JobRadar.Data;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>Another run (or backfill) holds the run lock.</summary>
public sealed class RunBusyException() : Exception(IngestRun.BusyMessage);

/// <summary>
/// <see cref="Updated"/>: rows whose facts were written. <see cref="Failures"/>: rows whose text could not be read or
/// whose extraction failed or timed out (their facts are stored empty or partial, so they are not read again).
/// </summary>
public sealed record FactsBackfillResult(int Updated, int Failures);

/// <summary>
/// <c>jobradar facts backfill</c>: computes text facts for stored descriptions that have none or have another facts
/// version, without a fetch. Runs under the run lock. It changes no verdicts; the next prefilter pass does.
/// </summary>
public static class FactsBackfill
{
    private const int PageSize = 200;

    /// <summary>The rows updated and the failures among them. Throws <see cref="RunBusyException"/> when the run lock is held.</summary>
    public static async Task<FactsBackfillResult> RunAsync(string connectionString, TimeProvider clock, CancellationToken ct)
    {
        _ = clock;
        await using var runLock = await RunLock.TryAcquireAsync(connectionString, ct) ?? throw new RunBusyException();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using (var create = conn.CreateCommand())
        {
            create.CommandText = "CREATE TABLE #facts (JobId bigint NOT NULL PRIMARY KEY, FactsJson nvarchar(max) NOT NULL, FactsVersion int NOT NULL)";
            await create.ExecuteNonQueryAsync(ct);
        }

        var updated = 0;
        var failures = 0;
        long last = 0;
        while (true)
        {
            var page = new DataTable();
            page.Columns.Add("JobId", typeof(long));
            page.Columns.Add("FactsJson", typeof(string));
            page.Columns.Add("FactsVersion", typeof(int));

            await using (var read = conn.CreateCommand())
            {
                read.CommandTimeout = JobMerger.CommandTimeoutSeconds;
                read.CommandText = $"""
                    SELECT TOP ({PageSize}) JobId, Compressed
                    FROM JobDescriptions
                    WHERE Compressed IS NOT NULL AND FetchFailed = 0 AND (FactsVersion IS NULL OR FactsVersion <> @facts) AND JobId > @last
                    ORDER BY JobId
                    """;
                read.Parameters.Add("@facts", SqlDbType.Int).Value = JobFacts.CurrentVersion;
                read.Parameters.Add("@last", SqlDbType.BigInt).Value = last;
                await using var rd = await read.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    last = rd.GetInt64(0);
                    page.Rows.Add(last, FactsFor((byte[])rd.GetValue(1), ref failures).ToJson(), JobFacts.CurrentVersion);
                }
            }
            if (page.Rows.Count == 0) break;

            using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#facts", BulkCopyTimeout = 0 })
            {
                foreach (DataColumn c in page.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
                await bulk.WriteToServerAsync(page, ct);
            }
            await using (var update = conn.CreateCommand())
            {
                update.CommandTimeout = JobMerger.CommandTimeoutSeconds;
                update.CommandText = """
                    UPDATE d SET FactsJson = f.FactsJson, FactsVersion = f.FactsVersion
                    FROM JobDescriptions d JOIN #facts f ON f.JobId = d.JobId;
                    TRUNCATE TABLE #facts;
                    """;
                updated += await update.ExecuteNonQueryAsync(ct);
            }
        }
        return new FactsBackfillResult(updated, failures);
    }

    // Text that cannot be decompressed gets empty facts at the current version, so it is not retried on every backfill.
    private static JobFacts FactsFor(byte[] compressed, ref int failures)
    {
        string text;
        try { text = DescriptionCompression.Decompress(compressed); }
        catch (Exception)
        {
            failures++;
            return new JobFacts(JobFacts.CurrentVersion, FactsSource.Text, [], null);
        }
        var facts = TextFacts.From(text, out var failed);
        if (failed > 0) failures++;
        return facts;
    }
}
