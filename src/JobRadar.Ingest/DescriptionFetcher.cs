using System.Data;
using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Text;
using JobRadar.Data;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// Rows staged by one fetch: descriptions with signals, ids the slice did not return (staged as failed), and ids whose
/// slice description is null or empty (staged as an empty description: not failed, so not retried every run).
/// </summary>
public sealed record FetchResult(int Staged, int Failed, int Empty = 0);

/// <summary>
/// Stage A: streams descriptions per slice and bulk-copies them, with their derived signals, into
/// <c>IngestStageDescriptions</c> (compressed in C#, so stage B only copies bytes). No step holds all descriptions
/// in memory: rows are copied in batches. Ids a slice does not return are staged as <c>FetchFailed</c>.
/// </summary>
public sealed class DescriptionFetcher(string connectionString, IReadOnlyList<string> phrases, TimeProvider? clock = null)
{
    private const int BatchRows = 200;
    private readonly string _lexiconHash = RemoteSignals.LexiconHash(phrases);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<FetchResult> FetchAsync(
        SliceReader reader, IReadOnlyDictionary<string, SliceInfo> slices,
        IReadOnlyCollection<(string Ats, string AtsId)> set, long runId, CancellationToken ct = default)
    {
        var staged = 0;
        var failed = 0;
        var empty = 0;
        await using var conn = await OpenAsync(ct);
        var table = NewTable();
        var now = _clock.GetUtcNow();

        foreach (var group in set.Distinct().GroupBy(s => s.Ats, StringComparer.Ordinal))
        {
            var pending = new HashSet<string>(group.Select(g => g.AtsId), StringComparer.Ordinal);
            if (slices.TryGetValue(group.Key, out var slice))
            {
                await foreach (var (id, text) in reader.ReadDescriptionsAsync(slice, pending.ToList(), ct))
                {
                    if (!pending.Remove(id)) continue; // repeated in the slice: the first copy wins
                    if (text.Length == 0)
                    {
                        // A null or empty description is a fact about the posting, not a failed read: store it as an
                        // empty description (Length 0), refetched only when the slice's md5 changes.
                        AddFetched(table, runId, group.Key, id, "", now);
                        empty++;
                    }
                    else
                    {
                        AddFetched(table, runId, group.Key, id, text, now);
                        staged++;
                    }
                    if (table.Rows.Count >= BatchRows) await FlushAsync(conn, table, ct);
                }
            }
            foreach (var id in pending)
            {
                AddFailed(table, runId, group.Key, id, now);
                failed++;
                if (table.Rows.Count >= BatchRows) await FlushAsync(conn, table, ct);
            }
        }
        if (table.Rows.Count > 0) await FlushAsync(conn, table, ct);
        return new FetchResult(staged, failed, empty);
    }

    /// <summary>
    /// For jobs whose stored signals used another phrase list: decompresses the stored text one row at a time and
    /// stages it again with the signals for the current list. Nothing is fetched.
    /// </summary>
    public async Task<int> RecomputeAsync(
        IReadOnlyCollection<(string Ats, string AtsId)> set, long runId, CancellationToken ct = default)
    {
        if (set.Count == 0) return 0;
        var staged = 0;
        await using var read = await OpenAsync(ct);
        await using var write = await OpenAsync(ct);
        var table = NewTable();

        await using (var create = read.CreateCommand())
        {
            create.CommandTimeout = JobMerger.CommandTimeoutSeconds;
            create.CommandText = $"CREATE TABLE #recompute (AtsType varchar(30) COLLATE DATABASE_DEFAULT NOT NULL, AtsId varchar(900) COLLATE {JobRadarDbContext.BinaryUtf8Collation} NOT NULL, PRIMARY KEY (AtsType, AtsId))";
            await create.ExecuteNonQueryAsync(ct);
        }
        var ids = new DataTable();
        ids.Columns.Add("AtsType", typeof(string));
        ids.Columns.Add("AtsId", typeof(string));
        foreach (var (ats, id) in set.Distinct()) ids.Rows.Add(ats, id);
        using (var bulk = new SqlBulkCopy(read) { DestinationTableName = "#recompute", BulkCopyTimeout = 0 })
        {
            bulk.ColumnMappings.Add("AtsType", "AtsType");
            bulk.ColumnMappings.Add("AtsId", "AtsId");
            await bulk.WriteToServerAsync(ids, ct);
        }

        await using var cmd = read.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = """
            SELECT j.AtsType, j.AtsId, d.Compressed, d.FetchedAt
            FROM #recompute r
            JOIN Jobs j ON j.AtsType = r.AtsType AND j.AtsId = r.AtsId
            JOIN JobDescriptions d ON d.JobId = j.Id
            WHERE d.Compressed IS NOT NULL
            """;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var text = DescriptionCompression.Decompress((byte[])rd.GetValue(2));
            AddFetched(table, runId, rd.GetString(0), rd.GetString(1), text, rd.GetFieldValue<DateTimeOffset>(3));
            staged++;
            if (table.Rows.Count >= BatchRows) await FlushAsync(write, table, ct);
        }
        if (table.Rows.Count > 0) await FlushAsync(write, table, ct);
        await rd.CloseAsync();
        await using var drop = read.CreateCommand();
        drop.CommandText = "DROP TABLE #recompute";
        await drop.ExecuteNonQueryAsync(ct);
        return staged;
    }

    private void AddFetched(DataTable table, long runId, string ats, string id, string text, DateTimeOffset fetchedAt)
    {
        var signature = MinHash.Compute(text);
        table.Rows.Add(runId, ats, id, DescriptionCompression.Compress(text), DescriptionHash.Compute(text), text.Length,
            signature is null ? DBNull.Value : MinHash.ToBytes(signature),
            RemoteSignals.DescriptionHasRemotePhrase(text, phrases), _lexiconHash,
            TextFacts.From(text).ToJson(), JobFacts.CurrentVersion, false, fetchedAt);
    }

    private static void AddFailed(DataTable table, long runId, string ats, string id, DateTimeOffset fetchedAt)
        => table.Rows.Add(runId, ats, id, DBNull.Value, DBNull.Value, 0, DBNull.Value, false, DBNull.Value, DBNull.Value, DBNull.Value, true, fetchedAt);

    private static DataTable NewTable()
    {
        var t = new DataTable();
        t.Columns.Add("RunId", typeof(long));
        t.Columns.Add("AtsType", typeof(string));
        t.Columns.Add("AtsId", typeof(string));
        t.Columns.Add("Compressed", typeof(byte[]));
        t.Columns.Add("DescriptionHash", typeof(string));
        t.Columns.Add("Length", typeof(int));
        t.Columns.Add("MinHash", typeof(byte[]));
        t.Columns.Add("RemotePhraseHit", typeof(bool));
        t.Columns.Add("LexiconHash", typeof(string));
        t.Columns.Add("FactsJson", typeof(string));
        t.Columns.Add("FactsVersion", typeof(int));
        t.Columns.Add("FetchFailed", typeof(bool));
        t.Columns.Add("FetchedAt", typeof(DateTimeOffset));
        return t;
    }

    private static async Task FlushAsync(SqlConnection conn, DataTable table, CancellationToken ct)
    {
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "IngestStageDescriptions", BulkCopyTimeout = 0 };
        foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(table, ct);
        table.Clear();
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
}
