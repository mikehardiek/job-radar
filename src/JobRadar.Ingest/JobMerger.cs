using System.Data;
using System.Data.Common;
using System.Text;
using JobRadar.Core.Ingest;
using JobRadar.Data;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// Inputs of one merge. Keys of <see cref="TenantStatus"/> and <see cref="TenantTotals"/> are (ats, tenant key) as
/// <see cref="TenantKeys"/> builds them: the derived tenant, or <c>company:&lt;company_norm&gt;</c> for jobs without one.
/// </summary>
public sealed record MergeContext(
    long RunId,
    DateTimeOffset SnapshotAt,
    IReadOnlySet<string> OkSources,
    IReadOnlySet<string> ReadSources,
    IReadOnlyDictionary<(string Ats, string Key), string> TenantStatus,
    IReadOnlyDictionary<(string Ats, string Key), long> TenantTotals,
    int UnconfirmedCloseDays);

/// <summary>
/// Row counts of one merge. <see cref="SeenUpdated"/> counts seen jobs whose seen fields changed (not every seen job).
/// A repeated merge of the same snapshot gives zeros except <see cref="TenantCountRows"/>.
/// </summary>
public sealed record MergeResult(
    int Inserted,
    int Updated,
    int Reopened,
    int SeenUpdated,
    int MissesCounted,
    int ClosedMissing,
    int ClosedUnconfirmed,
    int HeldTenants,
    int TenantCountRows);

/// <summary>
/// Stage B's job merge: set-based SQL from the run's staging rows into Jobs and TenantCounts, inside the caller's
/// transaction. Survivors are inserted or updated (when RowHash differs); survivors and presence rows count as seen;
/// unseen open jobs count a miss only for an ok, read source, a tenant whose status is <c>ok</c> or <c>empty</c>
/// and a tenant the drop guard does not hold (Workable: the source-level status row, with the drop guard per company), once per snapshot, closing at 2. Jobs unseen for
/// <see cref="MergeContext.UnconfirmedCloseDays"/> close whatever their board status (U2).
/// Non-ASCII ids and keys reach SQL only through staging tables and bulk copy, never as literals.
/// </summary>
public static class JobMerger
{
    public const int CommandTimeoutSeconds = 600;
    public const int ClosesAtMisses = 2;
    public const string ClosedMissingReason = "missing from 2 snapshots";
    public const int PredecessorWindowDays = 7;

    private const string Utf8 = JobRadarDbContext.BinaryUtf8Collation;
    private const int KeyMaxBytes = 1600;
    private const int StatusMaxChars = 100;

    /// <summary>The job key over a Jobs or IngestStageJobs alias, in the binary UTF-8 collation of Jobs.Tenant.</summary>
    private static string Key(string alias)
        => $"COALESCE({alias}.Tenant, CAST((N'{TenantKeys.CompanyKeyPrefix}' + {alias}.CompanyNorm) COLLATE {Utf8} AS varchar(2100)) COLLATE {Utf8})";

    /// <summary>The tenant_status key a job reads (<see cref="TenantKeys.StatusKey"/>): Workable reads its source-level row.</summary>
    private static string StatusKey(string alias)
        => $"CASE WHEN {alias}.AtsType = 'workable' THEN CAST('{TenantKeys.WorkableStatusKey}' AS varchar(2100)) COLLATE {Utf8} ELSE {Key(alias)} END";

    private const string Bin2 = JobRadarDbContext.BinaryCollation;

    private static string Host(string tenant) => $"LEFT({tenant}, CHARINDEX('/', {tenant} + '/') - 1)";

    public static async Task<MergeResult> MergeAsync(DbConnection connection, DbTransaction transaction, MergeContext ctx, CancellationToken ct = default)
    {
        var conn = connection as SqlConnection ?? throw new ArgumentException("A SqlConnection is required.", nameof(connection));
        var tx = transaction as SqlTransaction ?? throw new ArgumentException("A SqlTransaction is required.", nameof(transaction));

        var (prev, prevPrev) = await PriorCountsAsync(conn, tx, ctx, ct);
        var (held, counts) = GuardAndCounts(ctx, prev, prevPrev);

        await ExecAsync(conn, tx, $"""
            DROP TABLE IF EXISTS #status; DROP TABLE IF EXISTS #held; DROP TABLE IF EXISTS #counts; DROP TABLE IF EXISTS #sources;
            CREATE TABLE #status (AtsType varchar(30) COLLATE DATABASE_DEFAULT NOT NULL, TenantKey varchar({KeyMaxBytes}) COLLATE {Utf8} NOT NULL,
                Status nvarchar({StatusMaxChars}) NOT NULL, CountsMisses bit NOT NULL);
            CREATE TABLE #held (AtsType varchar(30) COLLATE DATABASE_DEFAULT NOT NULL, TenantKey varchar({KeyMaxBytes}) COLLATE {Utf8} NOT NULL);
            CREATE TABLE #counts (AtsType varchar(30) COLLATE DATABASE_DEFAULT NOT NULL, TenantKey varchar({KeyMaxBytes}) COLLATE {Utf8} NOT NULL, JobCount bigint NOT NULL);
            CREATE TABLE #sources (AtsType varchar(30) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, IsOk bit NOT NULL, IsRead bit NOT NULL);
            """, ct);

        var status = NewTable(("AtsType", typeof(string)), ("TenantKey", typeof(string)), ("Status", typeof(string)), ("CountsMisses", typeof(bool)));
        foreach (var ((ats, key), raw) in ctx.TenantStatus)
        {
            if (!Fits(ats, key)) continue;
            var s = Clean(raw);
            status.Rows.Add(ats, key, s.Length > StatusMaxChars ? s[..StatusMaxChars] : s, TenantKeys.CountsMisses(s));
        }
        var heldTable = NewTable(("AtsType", typeof(string)), ("TenantKey", typeof(string)));
        foreach (var (ats, key) in held) heldTable.Rows.Add(ats, key);
        var countTable = NewTable(("AtsType", typeof(string)), ("TenantKey", typeof(string)), ("JobCount", typeof(long)));
        foreach (var ((ats, key), count) in counts) countTable.Rows.Add(ats, key, count);
        var sources = NewTable(("AtsType", typeof(string)), ("IsOk", typeof(bool)), ("IsRead", typeof(bool)));
        foreach (var ats in ctx.OkSources.Union(ctx.ReadSources, StringComparer.Ordinal).Where(a => a.Length <= 30))
            sources.Rows.Add(ats, ctx.OkSources.Contains(ats), ctx.ReadSources.Contains(ats));

        await CopyAsync(conn, tx, "#status", status, ct);
        await CopyAsync(conn, tx, "#held", heldTable, ct);
        await CopyAsync(conn, tx, "#counts", countTable, ct);
        await CopyAsync(conn, tx, "#sources", sources, ct);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.CommandText = MergeSql;
        cmd.Parameters.Add("@run", SqlDbType.BigInt).Value = ctx.RunId;
        cmd.Parameters.Add("@snap", SqlDbType.DateTimeOffset).Value = ctx.SnapshotAt;
        cmd.Parameters.Add("@days", SqlDbType.Int).Value = ctx.UnconfirmedCloseDays;

        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("The merge returned no counts.");
        return new MergeResult(
            Inserted: r.GetInt32(0), Updated: r.GetInt32(1), Reopened: r.GetInt32(2), SeenUpdated: r.GetInt32(3),
            MissesCounted: r.GetInt32(4), ClosedMissing: r.GetInt32(5), ClosedUnconfirmed: r.GetInt32(6),
            HeldTenants: held.Count, TenantCountRows: r.GetInt32(7));
    }

    /// <summary>
    /// TenantCounts of the two latest snapshots before this one, per source: the latest snapshots in which that source
    /// was read (has rows), not the global latest two, so a night a source was not read does not switch its drop guard
    /// off. A repeated merge of the same snapshot sees the same history after pruning.
    /// </summary>
    private static async Task<(Dictionary<(string, string), long> Prev, Dictionary<(string, string), long> PrevPrev)> PriorCountsAsync(
        SqlConnection conn, SqlTransaction tx, MergeContext ctx, CancellationToken ct)
    {
        var prev = new Dictionary<(string, string), long>();
        var prevPrev = new Dictionary<(string, string), long>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.CommandText = """
            WITH snaps AS (
                SELECT AtsType, SnapshotGeneratedAt,
                       ROW_NUMBER() OVER (PARTITION BY AtsType ORDER BY SnapshotGeneratedAt DESC) AS Recency
                FROM (SELECT DISTINCT AtsType, SnapshotGeneratedAt FROM TenantCounts WHERE SnapshotGeneratedAt < @snap) d)
            SELECT c.AtsType, CAST(c.TenantKey AS nvarchar(1600)), c.JobCount, s.Recency
            FROM TenantCounts c JOIN snaps s ON s.AtsType = c.AtsType AND s.SnapshotGeneratedAt = c.SnapshotGeneratedAt
            WHERE s.Recency <= 2
            """;
        cmd.Parameters.Add("@snap", SqlDbType.DateTimeOffset).Value = ctx.SnapshotAt;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            (r.GetInt64(3) == 1 ? prev : prevPrev)[(r.GetString(0), r.GetString(1))] = r.GetInt64(2);
        return (prev, prevPrev);
    }

    /// <summary>
    /// The drop guard and this snapshot's TenantCounts rows, both keyed by job key (tenant, or <c>company:</c> key).
    /// <list type="bullet">
    /// <item>Guarded keys: every key whose status counts misses. For a source with one source-level status row
    /// (Workable), every company key in this snapshot's totals or the previous snapshot's counts, when that row counts
    /// misses.</item>
    /// <item>Held: <see cref="DropGuard.ShouldHold"/> with a one-step lookback for "held last snapshot".</item>
    /// <item>Counts: the totals, plus zero rows for guarded keys with no slice rows, only for sources both ok and read
    /// this snapshot (an unread source's 0 would be a fake drop). A vanished Workable company gets a zero row only when
    /// its previous count was above 0, so the drop is persisted once without keeping every company ever seen.</item>
    /// </list>
    /// </summary>
    private static (HashSet<(string, string)> Held, Dictionary<(string, string), long> Counts) GuardAndCounts(
        MergeContext ctx, Dictionary<(string, string), long> prev, Dictionary<(string, string), long> prevPrev)
    {
        bool StatusCounts(string ats, string key)
            => ctx.TenantStatus.TryGetValue((ats, TenantKeys.StatusKey(ats, key)), out var raw) && TenantKeys.CountsMisses(Clean(raw));
        bool OkAndRead(string ats) => ctx.OkSources.Contains(ats) && ctx.ReadSources.Contains(ats);

        var guarded = new HashSet<(string Ats, string Key)>();
        foreach (var (ats, key) in ctx.TenantStatus.Keys)
            if (!TenantKeys.HasSourceLevelStatus(ats) && StatusCounts(ats, key)) guarded.Add((ats, key));
        foreach (var (ats, key) in ctx.TenantTotals.Keys.Concat(prev.Keys))
            if (TenantKeys.HasSourceLevelStatus(ats) && StatusCounts(ats, key)) guarded.Add((ats, key));

        var held = new HashSet<(string, string)>();
        var counts = new Dictionary<(string, string), long>();
        foreach (var (key, count) in ctx.TenantTotals)
            if (Fits(key.Ats, key.Key)) counts[key] = count;

        foreach (var key in guarded)
        {
            long? p = prev.TryGetValue(key, out var pv) ? pv : null;
            long? pp = prevPrev.TryGetValue(key, out var ppv) ? ppv : null;
            var current = ctx.TenantTotals.GetValueOrDefault(key);
            if (Fits(key.Ats, key.Key) && DropGuard.ShouldHold(p, current, pp, DropGuard.HeldLastSnapshot(p, pp))) held.Add(key);

            if (counts.ContainsKey(key) || !OkAndRead(key.Ats) || !Fits(key.Ats, key.Key)) continue;
            if (TenantKeys.HasSourceLevelStatus(key.Ats) && !(p > 0)) continue;
            counts[key] = 0;
        }
        return (held, counts);
    }

    private static readonly string MergeSql = $"""
        SET NOCOUNT ON;
        DECLARE @firstRun bit = CASE WHEN EXISTS (SELECT 1 FROM Jobs) THEN 0 ELSE 1 END;
        DECLARE @inserted int, @updated int, @reopened int, @seen int, @missed int, @closedMissing int, @closedUnconfirmed int, @counts int;

        DROP TABLE IF EXISTS #seen; DROP TABLE IF EXISTS #pred; DROP TABLE IF EXISTS #newtenants;

        -- Existing jobs seen in this snapshot: survivors, or still in the slice but filtered out (presence).
        CREATE TABLE #seen (JobId bigint NOT NULL PRIMARY KEY);
        INSERT INTO #seen (JobId)
        SELECT j.Id FROM Jobs j JOIN IngestStageJobs s ON s.RunId = @run AND s.AtsType = j.AtsType AND s.AtsId = j.AtsId
        UNION
        SELECT j.Id FROM Jobs j JOIN IngestStagePresence p ON p.RunId = @run AND p.AtsType = j.AtsType AND p.AtsId = j.AtsId;

        -- Update every mapped column where RowHash differs. A dated job's age rule is re-applied; a dateless one keeps
        -- its flag (the first-run and new-tenant facts exist only at insert).
        UPDATE j SET
            Tenant = s.Tenant, Url = s.Url, ApplyUrl = s.ApplyUrl, Company = s.Company, CompanyNorm = s.CompanyNorm,
            Title = s.Title, TitleNorm = s.TitleNorm, Location = s.Location, LocationLabelsJson = s.LocationLabelsJson,
            LocationCountriesJson = s.LocationCountriesJson, CountryIso = s.CountryIso, Workplace = s.Workplace,
            RequisitionId = s.RequisitionId, InternalJobId = s.InternalJobId, SalaryMin = s.SalaryMin, SalaryMax = s.SalaryMax,
            SalaryCurrency = s.SalaryCurrency, SalaryPeriod = s.SalaryPeriod, SalarySummary = s.SalarySummary,
            PostedAt = s.PostedAt, SourceUpdatedAt = s.SourceUpdatedAt, IsStale = s.IsStale, DescriptionMd5 = s.DescriptionMd5,
            RowHash = s.RowHash,
            AgeUnknown = CASE WHEN s.PostedAt IS NULL THEN j.AgeUnknown
                              WHEN s.PostedAt < DATEADD(day, -{JobDates.PostedBeforeFirstSeenDays}, j.FirstSeen) THEN 1 ELSE 0 END
        FROM Jobs j JOIN IngestStageJobs s ON s.RunId = @run AND s.AtsType = j.AtsType AND s.AtsId = j.AtsId
        WHERE j.RowHash <> s.RowHash;
        SET @updated = @@ROWCOUNT;

        -- Reopen closed jobs that are seen again; FirstSeen is kept.
        UPDATE j SET Status = 'open', ClosedAt = NULL, ClosedReason = NULL
        FROM Jobs j JOIN #seen x ON x.JobId = j.Id
        WHERE j.Status = 'closed';
        SET @reopened = @@ROWCOUNT;

        -- Never backwards (M7): an older snapshot leaves a newer StapplyLastSeen as it is.
        UPDATE j SET StapplyLastSeen = @snap, StapplyLastSeenSnapshot = @snap, StapplyMisses = 0
        FROM Jobs j JOIN #seen x ON x.JobId = j.Id
        WHERE j.StapplyLastSeen <= @snap AND j.StapplyLastSeenSnapshot <= @snap
          AND (j.StapplyLastSeen <> @snap OR j.StapplyLastSeenSnapshot <> @snap OR j.StapplyMisses <> 0);
        SET @seen = @@ROWCOUNT;

        -- D2: Workday predecessors (same host and requisition, compared binary, open or closed within 7 days), earliest FirstSeen first.
        SELECT Host, RequisitionId, Id, FirstSeen INTO #pred
        FROM (SELECT {Host("j.Tenant")} AS Host, j.RequisitionId, j.Id, j.FirstSeen,
                     ROW_NUMBER() OVER (PARTITION BY {Host("j.Tenant")}, j.RequisitionId COLLATE {Bin2} ORDER BY j.FirstSeen, j.Id) AS rn
              FROM Jobs j
              WHERE j.AtsType = 'workday' AND j.Tenant IS NOT NULL AND j.RequisitionId IS NOT NULL
                AND (j.Status = 'open' OR j.ClosedAt >= DATEADD(day, -{PredecessorWindowDays}, @snap))) c
        WHERE rn = 1;

        -- Tenants (or companies) first seen tonight with more than 5 new jobs.
        SELECT s.AtsType, {Key("s")} AS TenantKey INTO #newtenants
        FROM IngestStageJobs s
        WHERE s.RunId = @run AND NOT EXISTS (SELECT 1 FROM Jobs j WHERE j.AtsType = s.AtsType AND j.AtsId = s.AtsId)
        GROUP BY s.AtsType, {Key("s")}
        HAVING COUNT(*) > {JobDates.NewTenantJobThreshold};
        DELETE n FROM #newtenants n WHERE EXISTS (SELECT 1 FROM Jobs j WHERE j.AtsType = n.AtsType AND {Key("j")} = n.TenantKey);

        INSERT INTO Jobs (AtsType, AtsId, Tenant, Url, ApplyUrl, Company, CompanyNorm, Title, TitleNorm, Location,
            LocationLabelsJson, LocationCountriesJson, CountryIso, Workplace, RequisitionId, InternalJobId, SalaryMin, SalaryMax,
            SalaryCurrency, SalaryPeriod, SalarySummary, PostedAt, SourceUpdatedAt, IsStale, FirstSeen, AgeUnknown,
            PredecessorJobId, StapplyLastSeen, StapplyLastSeenSnapshot, StapplyMisses, Status, IsGroupKeeper, RowHash, DescriptionMd5)
        SELECT s.AtsType, s.AtsId, s.Tenant, s.Url, s.ApplyUrl, s.Company, s.CompanyNorm, s.Title, s.TitleNorm, s.Location,
            s.LocationLabelsJson, s.LocationCountriesJson, s.CountryIso, s.Workplace, s.RequisitionId, s.InternalJobId,
            s.SalaryMin, s.SalaryMax, s.SalaryCurrency, s.SalaryPeriod, s.SalarySummary, s.PostedAt, s.SourceUpdatedAt, s.IsStale,
            f.FirstSeen,
            CASE WHEN s.PostedAt IS NOT NULL
                     THEN CASE WHEN s.PostedAt < DATEADD(day, -{JobDates.PostedBeforeFirstSeenDays}, f.FirstSeen) THEN 1 ELSE 0 END
                 WHEN @firstRun = 1 OR n.TenantKey IS NOT NULL THEN 1 ELSE 0 END,
            p.Id, @snap, @snap, 0, 'open', 0, s.RowHash, s.DescriptionMd5
        FROM IngestStageJobs s
        LEFT JOIN #pred p ON s.AtsType = 'workday' AND s.Tenant IS NOT NULL
            AND p.Host = {Host("s.Tenant")} AND p.RequisitionId COLLATE {Bin2} = s.RequisitionId COLLATE {Bin2}
        LEFT JOIN #newtenants n ON n.AtsType = s.AtsType AND n.TenantKey = {Key("s")}
        CROSS APPLY (SELECT COALESCE(s.FetchedAt, @snap) AS Own) o
        CROSS APPLY (SELECT CASE WHEN p.FirstSeen < o.Own THEN p.FirstSeen ELSE o.Own END AS FirstSeen) f
        WHERE s.RunId = @run AND NOT EXISTS (SELECT 1 FROM Jobs j WHERE j.AtsType = s.AtsType AND j.AtsId = s.AtsId);
        SET @inserted = @@ROWCOUNT;

        -- Misses: open, unseen, ok and read source, tenant ok or empty, not held, not already counted for this snapshot.
        UPDATE j SET StapplyMisses = j.StapplyMisses + 1, LastMissSnapshot = @snap
        FROM Jobs j
        JOIN #sources src ON src.AtsType = j.AtsType AND src.IsOk = 1 AND src.IsRead = 1
        JOIN #status t ON t.AtsType = j.AtsType AND t.TenantKey = {StatusKey("j")} AND t.CountsMisses = 1
        WHERE j.Status = 'open' AND j.StapplyLastSeenSnapshot < @snap
          AND NOT EXISTS (SELECT 1 FROM #held h WHERE h.AtsType = j.AtsType AND h.TenantKey = {Key("j")})
          AND (j.LastMissSnapshot IS NULL OR j.LastMissSnapshot <> @snap);
        SET @missed = @@ROWCOUNT;

        UPDATE Jobs SET Status = 'closed', ClosedAt = @snap, ClosedReason = N'{ClosedMissingReason}'
        WHERE Status = 'open' AND StapplyMisses >= {ClosesAtMisses};
        SET @closedMissing = @@ROWCOUNT;

        -- U2: unseen for UnconfirmedCloseDays, whatever the board status.
        UPDATE j SET Status = 'closed', ClosedAt = @snap,
            ClosedReason = CONCAT(N'not seen for ', @days, N' days (board status: ', COALESCE(t.Status, N'unknown'), N')')
        FROM Jobs j
        LEFT JOIN #status t ON t.AtsType = j.AtsType AND t.TenantKey = {StatusKey("j")}
        WHERE j.Status = 'open' AND j.StapplyLastSeen < DATEADD(day, -@days, @snap);
        SET @closedUnconfirmed = @@ROWCOUNT;

        -- TenantCounts for this snapshot (built in C#, with its zero rows). Only the sources read in this run are
        -- replaced: a re-run of the same snapshot without a source keeps that source's rows (M2). Then keep each
        -- source's 3 latest snapshots.
        DELETE c FROM TenantCounts c
        WHERE c.SnapshotGeneratedAt = @snap AND EXISTS (SELECT 1 FROM #sources s WHERE s.AtsType = c.AtsType AND s.IsRead = 1);
        INSERT INTO TenantCounts (AtsType, TenantKey, SnapshotGeneratedAt, JobCount)
        SELECT AtsType, TenantKey, @snap, JobCount FROM #counts;
        SET @counts = @@ROWCOUNT;
        WITH ranked AS (
            SELECT AtsType, SnapshotGeneratedAt,
                   DENSE_RANK() OVER (PARTITION BY AtsType ORDER BY SnapshotGeneratedAt DESC) AS Recency
            FROM TenantCounts)
        DELETE c FROM TenantCounts c
        JOIN ranked r ON r.AtsType = c.AtsType AND r.SnapshotGeneratedAt = c.SnapshotGeneratedAt
        WHERE r.Recency > 3;

        DROP TABLE #seen; DROP TABLE #pred; DROP TABLE #newtenants;
        DROP TABLE #status; DROP TABLE #held; DROP TABLE #counts; DROP TABLE #sources;

        SELECT @inserted, @updated, @reopened, @seen, @missed, @closedMissing, @closedUnconfirmed, @counts;
        """;

    private static bool Fits(string ats, string key) => ats.Length <= 30 && Encoding.UTF8.GetByteCount(key) <= KeyMaxBytes;

    private static string Clean(string? status) => (status ?? "").Trim().ToLowerInvariant();

    private static DataTable NewTable(params (string Name, Type Type)[] columns)
    {
        var t = new DataTable();
        foreach (var (name, type) in columns) t.Columns.Add(name, type);
        return t;
    }

    private static async Task ExecAsync(SqlConnection conn, SqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task CopyAsync(SqlConnection conn, SqlTransaction tx, string table, DataTable rows, CancellationToken ct)
    {
        if (rows.Rows.Count == 0) return;
        using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = table, BulkCopyTimeout = 0 };
        foreach (DataColumn c in rows.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(rows, ct);
    }
}
