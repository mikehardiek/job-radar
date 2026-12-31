using System.Data;
using JobRadar.Data;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// What stage A has to do for descriptions: <see cref="Fetch"/> ids are read from their slice, <see cref="Recompute"/>
/// ids only have their derived signals recomputed from the stored text (the phrase list changed).
/// </summary>
public sealed record DescriptionWork(
    IReadOnlyList<(string Ats, string AtsId)> Fetch,
    IReadOnlyList<(string Ats, string AtsId)> Recompute,
    int GivenUp = 0);

/// <summary>
/// Chooses the description work with one read-only query over the staged survivors (<c>IngestStageJobs</c> of the
/// run) restricted to the supplied early-step survivors, keyed by (ats_type, ats_id). A survivor is fetched when it
/// has no stored description, the last fetch failed, or the staged <c>DescriptionMd5</c> differs from the md5 of the
/// stored text, <c>JobDescriptions.SourceMd5</c> (exact change detection; not <c>Jobs.DescriptionMd5</c>, which advances
/// for every staged job); otherwise it is recomputed when the stored <c>LexiconHash</c> is not the current one or the stored facts are not of the
/// current <c>FactsVersion</c>. An empty stored description is fetched again too. A job whose fetches failed or came back empty
/// <see cref="MaxFetchFailures"/> times in a row is given up: no work at all, counted in <see cref="DescriptionWork.GivenUp"/>.
/// </summary>
public static class DescriptionFetchSet
{
    /// <summary>Fetches in a row that may fail or come back empty (the first try and two retries) before a job is given up.</summary>
    public const int MaxFetchFailures = 3;

    public static async Task<DescriptionWork> SelectAsync(
        string connectionString, long runId, IEnumerable<(string Ats, string AtsId)> survivors, string lexiconHash,
        int factsVersion, CancellationToken ct = default)
    {
        const string Utf8 = JobRadarDbContext.BinaryUtf8Collation;
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using (var create = conn.CreateCommand())
        {
            create.CommandTimeout = JobMerger.CommandTimeoutSeconds;
            create.CommandText = $"CREATE TABLE #survivors (AtsType varchar(30) COLLATE DATABASE_DEFAULT NOT NULL, AtsId varchar(900) COLLATE {Utf8} NOT NULL, PRIMARY KEY (AtsType, AtsId))";
            await create.ExecuteNonQueryAsync(ct);
        }

        var table = new DataTable();
        table.Columns.Add("AtsType", typeof(string));
        table.Columns.Add("AtsId", typeof(string));
        foreach (var (ats, id) in survivors.Distinct()) table.Rows.Add(ats, id);
        if (table.Rows.Count > 0)
        {
            using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#survivors", BulkCopyTimeout = 0 };
            bulk.ColumnMappings.Add("AtsType", "AtsType");
            bulk.ColumnMappings.Add("AtsId", "AtsId");
            await bulk.WriteToServerAsync(table, ct);
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = """
            SELECT s.AtsType, s.AtsId,
                   CASE WHEN d.FetchFailures >= @maxFailures THEN 3
                        WHEN j.Id IS NULL OR d.JobId IS NULL OR d.FetchFailed = 1 OR d.Compressed IS NULL OR d.Length = 0
                             OR (s.DescriptionMd5 IS NULL AND d.SourceMd5 IS NOT NULL)
                             OR (s.DescriptionMd5 IS NOT NULL AND d.SourceMd5 IS NULL)
                             OR s.DescriptionMd5 <> d.SourceMd5
                        THEN 1
                        WHEN d.LexiconHash IS NULL OR d.LexiconHash <> @lexicon
                             OR d.FactsVersion IS NULL OR d.FactsVersion <> @facts THEN 2
                        ELSE 0 END AS Work
            FROM IngestStageJobs s
            JOIN #survivors v ON v.AtsType = s.AtsType AND v.AtsId = s.AtsId
            LEFT JOIN Jobs j ON j.AtsType = s.AtsType AND j.AtsId = s.AtsId
            LEFT JOIN JobDescriptions d ON d.JobId = j.Id
            WHERE s.RunId = @run
            """;
        cmd.Parameters.Add("@run", SqlDbType.BigInt).Value = runId;
        cmd.Parameters.Add("@lexicon", SqlDbType.Char, 64).Value = lexiconHash;
        cmd.Parameters.Add("@facts", SqlDbType.Int).Value = factsVersion;
        cmd.Parameters.Add("@maxFailures", SqlDbType.Int).Value = MaxFetchFailures;

        var fetch = new List<(string, string)>();
        var recompute = new List<(string, string)>();
        var givenUp = 0;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            switch (r.GetInt32(2))
            {
                case 1: fetch.Add((r.GetString(0), r.GetString(1))); break;
                case 2: recompute.Add((r.GetString(0), r.GetString(1))); break;
                case 3: givenUp++; break;
            }
        }
        await r.CloseAsync();
        await using var drop = conn.CreateCommand();
        drop.CommandText = "DROP TABLE #survivors";
        await drop.ExecuteNonQueryAsync(ct);
        return new DescriptionWork(fetch, recompute, givenUp);
    }
}
