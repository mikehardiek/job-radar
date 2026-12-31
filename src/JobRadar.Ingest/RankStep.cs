using System.Data;
using System.Text.Encodings.Web;
using System.Text.Json;
using JobRadar.Core.Profiles;
using JobRadar.Core.Ranking;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// Writes <c>Verdicts.Score</c> and <c>ScoreReasonsJson</c> after a prefilter pass's MERGE and <see cref="PayStep"/>, in its transaction.
/// A job gets a score only when it counts as kept: an open job whose effective state is <c>kept</c> or <c>flagged</c>, or
/// <c>pending_recheck</c> while its role outcome is Pass or FlaggedUnsure (pending only because of a rule). Every other
/// row with a score is nulled. Age is measured against the latest snapshot time, never the clock. Writing a score never
/// moves UpdatedAt and never changes a state. "Salary published" is the job's resolved pay being readable (<c>JobPay.Status</c>
/// <c>ok</c>), whichever source it came from; the pay points read only USD base pay.
/// </summary>
public static class RankStep
{
    private const string Bin2 = JobRadarDbContext.BinaryCollation;
    private const string CannotTell = "cannot tell:";
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>True when a job in <paramref name="state"/> with role outcome <paramref name="role"/> counts as kept.</summary>
    public static bool CountsAsKept(string state, RoleOutcome? role) => state switch
    {
        VerdictValues.StateKept or VerdictValues.StateFlagged => true,
        VerdictValues.StatePendingRecheck => role?.Kind is RoleOutcomeKind.Pass or RoleOutcomeKind.FlaggedUnsure,
        _ => false,
    };

    /// <summary>The largest snapshot time of any run, or null when there is none.</summary>
    public static async Task<DateTimeOffset?> SnapshotNowAsync(SqlConnection conn, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT MAX(SnapshotGeneratedAt) FROM Runs;";
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is DateTimeOffset d ? d : null;
    }

    /// <summary>True when the prefilter flags (a JSON array) hold a <c>cannot tell:</c> flag.</summary>
    public static bool HasCannotTellFlag(string? prefilterFlagsJson)
    {
        if (string.IsNullOrEmpty(prefilterFlagsJson)) return false;
        try
        {
            var flags = JsonSerializer.Deserialize<List<string?>>(prefilterFlagsJson) ?? [];
            return flags.Any(f => f is not null && f.StartsWith(CannotTell, StringComparison.Ordinal));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Scores the kept jobs and writes both columns set-based; returns the rows whose score columns changed.</summary>
    public static async Task<int> ApplyAsync(
        SqlConnection conn, SqlTransaction tx, Profile profile,
        IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)> outcomes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(outcomes);
        var now = await SnapshotNowAsync(conn, tx, ct);

        var table = new DataTable();
        table.Columns.Add("JobId", typeof(long));
        table.Columns.Add("Score", typeof(int));
        table.Columns.Add("ScoreReasonsJson", typeof(string));
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
            cmd.CommandText = """
                SELECT v.JobId, v.State, v.PrefilterFlagsJson, j.PostedAt, j.FirstSeen, j.AgeUnknown,
                       CASE WHEN p.Status = 'ok' THEN 1 ELSE 0 END,
                       CASE WHEN j.RepostOfId IS NOT NULL THEN 1 ELSE 0 END,
                       CASE WHEN p.Status = 'ok' AND p.Currency = 'USD' AND p.Kind = 'base' THEN p.YearMin END,
                       CASE WHEN p.Status = 'ok' AND p.Currency = 'USD' AND p.Kind = 'base' THEN p.YearMax END,
                       CASE WHEN p.Shape = 'up_to' THEN 1 ELSE 0 END
                FROM Verdicts v JOIN Jobs j ON j.Id = v.JobId
                LEFT JOIN JobPay p ON p.JobId = j.Id
                WHERE j.Status = 'open' AND v.State IN ('kept', 'flagged', 'pending_recheck')
                ORDER BY v.JobId;
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var jobId = r.GetInt64(0);
                var has = outcomes.TryGetValue(jobId, out var o);
                if (!CountsAsKept(r.GetString(1), has ? o.Role : null)) continue;
                var job = new RankJob(
                    r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3),
                    r.GetFieldValue<DateTimeOffset>(4),
                    r.GetBoolean(5),
                    r.GetInt32(6) == 1,
                    r.GetInt32(7) == 1,
                    HasCannotTellFlag(r.IsDBNull(2) ? null : r.GetString(2)),
                    r.IsDBNull(8) ? null : r.GetInt32(8),
                    r.IsDBNull(9) ? null : r.GetInt32(9),
                    r.GetInt32(10) == 1);
                var result = Rank.Score(has ? o.Facts.RankFacts : RankFacts.None, job, now, profile.Rank, profile.Stack);
                table.Rows.Add(jobId, result.Score, JsonSerializer.Serialize(result.Reasons, Json));
            }
        }

        // The CREATE batch goes without parameters (a parameterized batch would drop the temp table on return).
        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS #rank;
            CREATE TABLE #rank (
                JobId bigint NOT NULL PRIMARY KEY,
                Score int NOT NULL,
                ScoreReasonsJson nvarchar(max) COLLATE DATABASE_DEFAULT NOT NULL);
            """, ct);
        if (table.Rows.Count > 0)
        {
            using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#rank", BulkCopyTimeout = 0 };
            foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            await bulk.WriteToServerAsync(table, ct);
        }
        var written = await ExecAsync(conn, tx, $"""
            UPDATE t SET Score = r.Score, ScoreReasonsJson = r.ScoreReasonsJson
            FROM Verdicts t
            LEFT JOIN #rank r ON r.JobId = t.JobId
            WHERE (r.JobId IS NOT NULL OR t.Score IS NOT NULL OR t.ScoreReasonsJson IS NOT NULL)
              AND EXISTS (SELECT t.Score, t.ScoreReasonsJson COLLATE {Bin2}
                          EXCEPT SELECT r.Score, r.ScoreReasonsJson COLLATE {Bin2});
            DROP TABLE #rank;
            """, ct);
        return written;
    }

    private static async Task<int> ExecAsync(SqlConnection conn, SqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
