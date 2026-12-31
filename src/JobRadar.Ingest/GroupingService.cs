using System.Data;
using System.Data.Common;
using JobRadar.Core.Ingest;
using JobRadar.Core.Text;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>A partition over <see cref="GroupingLimits"/>, grouped by exact description text only.</summary>
public sealed record DegradedPartition(string CompanyNorm, string TitleNorm, int OpenJobs);

/// <summary>
/// Counts of one recompute: open jobs, distinct groups among them, Jobs rows written, open jobs linked as reposts after
/// the recompute, and the partitions that were grouped by exact text only (for the Runs row).
/// </summary>
public sealed record GroupingResult(int OpenJobs, int Groups, int Updated, int Reposts, IReadOnlyList<DegradedPartition> DegradedPartitions);

/// <summary>
/// Stage B's grouping: recomputes PostingGroupId over every open job and RepostOfId for open jobs first seen within
/// <see cref="PostingGrouper.RepostWindowDays"/> days, inside the caller's transaction, after the job and description
/// merges. One ordered streaming query reads the (company_norm, title_norm) partitions with description signals only
/// (MinHash bytes, hash, length; never the text), one partition in memory at a time, plus jobs closed within
/// <see cref="PostingGrouper.RepostTargetClosedDays"/> days as repost targets where the partition has a recent open job.
/// Each partition is clustered as it is read; group ids are assigned once over every partition's components
/// (<see cref="PostingGrouper.AssignIds"/>), so a retitled member never takes an id from the members left behind.
/// Only changed rows are written, set-based from a bulk-copied temp table. Closed jobs keep their values (their group
/// ids may be stale; only open jobs' group ids are meaningful); open jobs outside the repost window keep their stored
/// link (and are still never grouped with its target). PostingGroupId is an opaque key: usually a member's job id, but
/// sometimes a fresh id above every job id (<see cref="PostingGrouper.AssignIds"/>), so it never joins to Jobs.Id.
/// A partition over <see cref="GroupingLimits"/> groups only by equal hash and is listed in the result.
/// </summary>
public static class GroupingService
{
    private const string Bin2 = JobRadarDbContext.BinaryCollation;
    private const int BatchSize = 10_000;

    /// <param name="asOf">The snapshot time: the clock of FirstSeen and ClosedAt.</param>
    /// <param name="limits">Partition size caps; <see cref="GroupingLimits.Default"/> when null.</param>
    public static async Task<GroupingResult> RecomputeAsync(
        DbConnection connection, DbTransaction transaction, DateTimeOffset asOf, CancellationToken ct = default,
        GroupingLimits? limits = null)
    {
        limits ??= GroupingLimits.Default;
        var degraded = new List<DegradedPartition>();
        var conn = connection as SqlConnection ?? throw new ArgumentException("A SqlConnection is required.", nameof(connection));
        var tx = transaction as SqlTransaction ?? throw new ArgumentException("A SqlTransaction is required.", nameof(transaction));

        var components = new List<GroupMember[]>();
        var pending = new List<Pending>();
        var reposts = 0;
        var partition = new List<Row>();

        void Flush()
        {
            if (partition.Count == 0) return;
            reposts += Cluster(partition, asOf, limits, components, pending, degraded);
            partition.Clear();
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
            cmd.CommandText = $"""
                SELECT j.Id, j.CompanyNorm, j.TitleNorm, j.AtsType, j.RequisitionId, j.InternalJobId, j.Status, j.ClosedAt,
                       j.StapplyMisses, j.FirstSeen, j.PostingGroupId, j.RepostOfId,
                       d.MinHash, d.DescriptionHash, ISNULL(d.Length, 0) AS Length
                FROM Jobs j
                LEFT JOIN JobDescriptions d ON d.JobId = j.Id
                WHERE j.Status = 'open'
                   OR (j.Status = 'closed' AND j.ClosedAt >= @closedCutoff
                       AND EXISTS (SELECT 1 FROM Jobs n
                                   WHERE n.Status = 'open' AND n.FirstSeen >= @recentCutoff
                                     AND n.CompanyNorm = j.CompanyNorm AND n.TitleNorm = j.TitleNorm))
                ORDER BY j.CompanyNorm COLLATE {Bin2}, j.TitleNorm COLLATE {Bin2}, j.Id
                """;
            cmd.Parameters.Add("@closedCutoff", SqlDbType.DateTimeOffset).Value = asOf.AddDays(-PostingGrouper.RepostTargetClosedDays);
            cmd.Parameters.Add("@recentCutoff", SqlDbType.DateTimeOffset).Value = asOf.AddDays(-PostingGrouper.RepostWindowDays);

            await using var r = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.GetInt64(0);
                var companyNorm = r.GetString(1);
                var titleNorm = r.GetString(2);
                var atsType = r.GetString(3);
                var req = r.IsDBNull(4) ? null : r.GetString(4);
                var internalId = r.IsDBNull(5) ? null : r.GetString(5);
                var status = r.GetString(6);
                DateTimeOffset? closedAt = r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7);
                var misses = r.GetInt32(8);
                var firstSeen = r.GetFieldValue<DateTimeOffset>(9);
                long? storedGroup = r.IsDBNull(10) ? null : r.GetInt64(10);
                long? storedRepost = r.IsDBNull(11) ? null : r.GetInt64(11);
                var sig = r.IsDBNull(12) ? null : MinHash.FromBytes(r.GetFieldValue<byte[]>(12));
                var hash = r.IsDBNull(13) ? null : r.GetString(13);
                var length = r.GetInt32(14);

                if (partition.Count > 0
                    && (!string.Equals(partition[0].Candidate.CompanyNorm, companyNorm, StringComparison.Ordinal)
                        || !string.Equals(partition[0].Candidate.TitleNorm, titleNorm, StringComparison.Ordinal)))
                    Flush();

                partition.Add(new Row(
                    new GroupCandidate(id, companyNorm, titleNorm, GroupCandidate.ReqKeyFor(atsType, req, internalId), sig, hash,
                        length, storedGroup, firstSeen, status, closedAt, misses),
                    storedGroup, storedRepost));
            }
        }
        Flush();

        var ids = PostingGrouper.AssignIds(components);
        var changes = new List<Change>();
        foreach (var p in pending)
        {
            var group = ids[p.Component];
            if (group != p.StoredGroupId || p.SetRepost) changes.Add(new Change(p.JobId, group, p.SetRepost, p.RepostOfId));
        }
        var updated = changes.Count == 0 ? 0 : await WriteAsync(conn, tx, changes, ct);
        return new GroupingResult(pending.Count, components.Count, updated, reposts, degraded);
    }

    /// <summary>
    /// One partition: repost links first (they keep a repost out of its target's group), then its components, appended
    /// to <paramref name="components"/> with one pending row per open job. Returns the partition's repost links.
    /// </summary>
    private static int Cluster(
        List<Row> rows, DateTimeOffset asOf, GroupingLimits limits, List<GroupMember[]> components, List<Pending> pending,
        List<DegradedPartition> degraded)
    {
        var all = rows.Select(r => r.Candidate).ToList();
        var open = rows.Where(r => r.Candidate.Status == JobStatus.Open).ToList();
        if (open.Count == 0) return 0;

        var windowStart = asOf.AddDays(-PostingGrouper.RepostWindowDays);
        var repostOf = new Dictionary<long, long>();
        var evaluated = new Dictionary<long, long?>();
        foreach (var row in open)
        {
            var c = row.Candidate;
            long? link = c.FirstSeen >= windowStart ? PostingGrouper.FindRepostOf(c, all, asOf) : row.StoredRepostOf;
            if (c.FirstSeen >= windowStart) evaluated[c.JobId] = link;
            if (link is { } t) repostOf[c.JobId] = t;
        }

        var component = new Dictionary<long, int>();
        var clustered = PostingGrouper.Cluster(open.Select(r => r.Candidate).ToList(), repostOf, limits, out var isDegraded);
        if (isDegraded) degraded.Add(new DegradedPartition(open[0].Candidate.CompanyNorm, open[0].Candidate.TitleNorm, open.Count));
        foreach (var members in clustered)
        {
            foreach (var m in members) component[m.JobId] = components.Count;
            components.Add(members);
        }

        foreach (var row in open)
        {
            var id = row.Candidate.JobId;
            var setRepost = evaluated.TryGetValue(id, out var link) && link != row.StoredRepostOf;
            pending.Add(new Pending(id, row.StoredGroupId, component[id], setRepost, setRepost ? link : null));
        }
        return repostOf.Count;
    }

    private static async Task<int> WriteAsync(SqlConnection conn, SqlTransaction tx, List<Change> changes, CancellationToken ct)
    {
        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS #groups;
            CREATE TABLE #groups (JobId bigint NOT NULL PRIMARY KEY, PostingGroupId bigint NOT NULL, SetRepost bit NOT NULL, RepostOfId bigint NULL);
            """, ct);

        var table = new DataTable();
        table.Columns.Add("JobId", typeof(long));
        table.Columns.Add("PostingGroupId", typeof(long));
        table.Columns.Add("SetRepost", typeof(bool));
        table.Columns.Add("RepostOfId", typeof(long));
        using (var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx)
               { DestinationTableName = "#groups", BulkCopyTimeout = 0, BatchSize = BatchSize })
        {
            foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            foreach (var change in changes)
            {
                table.Rows.Add(change.JobId, change.GroupId, change.SetRepost, (object?)change.RepostOfId ?? DBNull.Value);
                if (table.Rows.Count < BatchSize) continue;
                await bulk.WriteToServerAsync(table, ct);
                table.Clear();
            }
            if (table.Rows.Count > 0) await bulk.WriteToServerAsync(table, ct);
        }

        var updated = await ExecAsync(conn, tx, """
            UPDATE j SET PostingGroupId = g.PostingGroupId,
                         RepostOfId = CASE WHEN g.SetRepost = 1 THEN g.RepostOfId ELSE j.RepostOfId END
            FROM Jobs j JOIN #groups g ON g.JobId = j.Id;
            """, ct);
        await ExecAsync(conn, tx, "DROP TABLE #groups;", ct);
        return updated;
    }

    private static async Task<int> ExecAsync(SqlConnection conn, SqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed record Row(GroupCandidate Candidate, long? StoredGroupId, long? StoredRepostOf);

    private readonly record struct Pending(long JobId, long? StoredGroupId, int Component, bool SetRepost, long? RepostOfId);

    private readonly record struct Change(long JobId, long GroupId, bool SetRepost, long? RepostOfId);
}
