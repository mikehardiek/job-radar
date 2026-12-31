using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>Row counts of one description merge.</summary>
public sealed record DescriptionMergeResult(int Inserted, int Updated, int Failed, int Expired);

/// <summary>
/// Stage B's description merge: set-based SQL from <c>IngestStageDescriptions</c> into <c>JobDescriptions</c>, inside
/// the caller's transaction, after <see cref="JobMerger"/> (the jobs must exist). Staged bytes are already compressed.
/// A failed fetch keeps any stored text and sets <c>FetchFailed</c> so the next run refetches. Retention then deletes
/// the descriptions of jobs closed more than <see cref="RetentionDays"/> days before <c>asOf</c>.
/// </summary>
public static class DescriptionMerger
{
    public const int RetentionDays = 60;

    public static async Task<DescriptionMergeResult> MergeAsync(
        DbConnection connection, DbTransaction transaction, long runId, DateTimeOffset asOf, CancellationToken ct = default)
    {
        var conn = connection as SqlConnection ?? throw new ArgumentException("A SqlConnection is required.", nameof(connection));
        var tx = transaction as SqlTransaction ?? throw new ArgumentException("A SqlTransaction is required.", nameof(transaction));

        var updated = await ExecAsync(conn, tx, """
            UPDATE d SET Compressed = s.Compressed, DescriptionHash = s.DescriptionHash, Length = s.Length,
                         MinHash = s.MinHash, RemotePhraseHit = s.RemotePhraseHit, LexiconHash = s.LexiconHash,
                         FactsJson = s.FactsJson, FactsVersion = s.FactsVersion, SourceMd5 = sj.DescriptionMd5, FetchFailed = 0, FetchedAt = s.FetchedAt,
                         FetchFailures = CASE WHEN s.Length = 0 THEN d.FetchFailures + 1 ELSE 0 END
            FROM JobDescriptions d
            JOIN Jobs j ON j.Id = d.JobId
            JOIN IngestStageDescriptions s ON s.RunId = @run AND s.AtsType = j.AtsType AND s.AtsId = j.AtsId
            LEFT JOIN IngestStageJobs sj ON sj.RunId = @run AND sj.AtsType = j.AtsType AND sj.AtsId = j.AtsId
            WHERE s.FetchFailed = 0
            """, runId, ct);

        // Every failed fetch of a stored row counts toward giving up, whether or not the last one failed too.
        await ExecAsync(conn, tx, """
            UPDATE d SET FetchFailures = d.FetchFailures + 1
            FROM JobDescriptions d
            JOIN Jobs j ON j.Id = d.JobId
            JOIN IngestStageDescriptions s ON s.RunId = @run AND s.AtsType = j.AtsType AND s.AtsId = j.AtsId
            WHERE s.FetchFailed = 1
            """, runId, ct);

        var failed = await ExecAsync(conn, tx, """
            UPDATE d SET FetchFailed = 1
            FROM JobDescriptions d
            JOIN Jobs j ON j.Id = d.JobId
            JOIN IngestStageDescriptions s ON s.RunId = @run AND s.AtsType = j.AtsType AND s.AtsId = j.AtsId
            WHERE s.FetchFailed = 1 AND d.FetchFailed = 0
            """, runId, ct);

        var inserted = await ExecAsync(conn, tx, """
            INSERT INTO JobDescriptions (JobId, Compressed, DescriptionHash, Length, MinHash, RemotePhraseHit, LexiconHash, FactsJson, FactsVersion, SourceMd5, FetchFailed, FetchedAt, FetchFailures)
            SELECT j.Id, s.Compressed, s.DescriptionHash, s.Length, s.MinHash, s.RemotePhraseHit, s.LexiconHash, s.FactsJson, s.FactsVersion,
                   CASE WHEN s.FetchFailed = 0 THEN sj.DescriptionMd5 END, s.FetchFailed, s.FetchedAt,
                   CASE WHEN s.FetchFailed = 1 OR s.Length = 0 THEN 1 ELSE 0 END
            FROM IngestStageDescriptions s
            JOIN Jobs j ON j.AtsType = s.AtsType AND j.AtsId = s.AtsId
            LEFT JOIN IngestStageJobs sj ON sj.RunId = @run AND sj.AtsType = j.AtsType AND sj.AtsId = j.AtsId
            WHERE s.RunId = @run AND NOT EXISTS (SELECT 1 FROM JobDescriptions d WHERE d.JobId = j.Id)
            """, runId, ct);

        var expired = await ExecAsync(conn, tx, """
            DELETE d
            FROM JobDescriptions d
            JOIN Jobs j ON j.Id = d.JobId
            WHERE j.Status = 'closed' AND j.ClosedAt < @cutoff
            """, runId, ct, asOf.AddDays(-RetentionDays));

        return new DescriptionMergeResult(inserted, updated, failed, expired);
    }

    private static async Task<int> ExecAsync(SqlConnection conn, SqlTransaction tx, string sql, long runId, CancellationToken ct, DateTimeOffset? cutoff = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        cmd.Parameters.Add("@run", SqlDbType.BigInt).Value = runId;
        if (cutoff is { } c) cmd.Parameters.Add("@cutoff", SqlDbType.DateTimeOffset).Value = c;
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
