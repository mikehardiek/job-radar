using System.Data;
using System.Data.Common;
using System.Text.Encodings.Web;
using System.Text.Json;
using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Core.Titles;
using JobRadar.Core.Workday;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// Inputs of one prefilter pass besides the database: the profile (title rules, salary, remote lexicon, metro), the
/// (ats_type, ats_id) pairs still in their slice that the ingest filter no longer passes (the run supplies them), and
/// the clock for UpdatedAt and VerdictChanges.ChangedAt. <see cref="ReadSources"/>, when given, lists the sources read in
/// this run: an open job of any other source that already has a verdict keeps its stored prefilter columns and keeper
/// flag (no recompute), because its stored row may be stale; its effective columns still follow the
/// precedence rule against the AI overrides rebuilt in the same pass. Null means every source.
/// <see cref="Screening"/> names the model whose stored answers count and the attempts after which a missing second
/// check is given up on; null means <see cref="ScreeningInputs.Default"/>.
/// </summary>
public sealed record PrefilterRunInputs(
    Profile Profile, IReadOnlySet<(string Ats, string AtsId)> FilteredButPresent, DateTimeOffset Now,
    IReadOnlySet<string>? ReadSources = null, ScreeningInputs? Screening = null);

/// <summary>
/// Counts of one pass. <see cref="VerdictsUpdated"/> counts rows whose stored columns changed (a flag change counts;
/// an unchanged row is not touched). <see cref="VerdictChanges"/> counts change-log rows (effective state, by or reason).
/// <see cref="KeepersChanged"/> counts open jobs whose IsGroupKeeper flipped. <see cref="Survivors"/> counts prefilter
/// survivors. <see cref="RoleOutcomes"/> counts the AI role outcome of each open job with usable text that survives the
/// prefilter in this pass (a job the prefilter removed is not counted, whatever its stored answer);
/// <see cref="FactOutcomes"/> counts how far the facts were read, over only those of the same jobs whose role outcome
/// is <see cref="RoleOutcomeKind.Pass"/> or <see cref="RoleOutcomeKind.FlaggedUnsure"/> (the jobs that get facts);
/// and <see cref="OverridesUpdated"/>
/// the verdict rows whose override columns the rebuild changed.
/// </summary>
public sealed record PrefilterRunResult(
    int OpenJobs,
    int Survivors,
    IReadOnlyDictionary<string, int> RemovedBy,
    int VerdictsInserted,
    int VerdictsUpdated,
    int VerdictChanges,
    int KeepersChanged,
    int Frozen = 0)
{
    public IReadOnlyDictionary<RoleOutcomeKind, int> RoleOutcomes { get; init; } = new Dictionary<RoleOutcomeKind, int>();
    public IReadOnlyDictionary<FactsSummary, int> FactOutcomes { get; init; } = new Dictionary<FactsSummary, int>();
    public int OverridesUpdated { get; init; }

    /// <summary>The verdict rows whose score columns the rank step changed (0 when the pass did not rebuild the AI verdicts).</summary>
    public int Ranked { get; init; }

    /// <summary>The count of each prune rule outcome per rule name, over the same jobs as <see cref="FactOutcomes"/>.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<RuleOutcomeKind, int>> RuleOutcomes { get; init; } = new Dictionary<string, IReadOnlyDictionary<RuleOutcomeKind, int>>();
}

/// <summary>
/// Stage B's prefilter, after grouping, inside the caller's transaction. Loads every open job as a
/// <see cref="PrefilterJob"/> in one set-based query (persisted description signals only, never the text), runs
/// <see cref="Prefilter.EvaluateDetailed"/>, and writes one verdict per open job through a bulk-copied temp table. A job
/// without a verdict row gets one first (from the prefilter result); then the AI override columns of every open job are
/// rebuilt from stored answers and the current profile (<see cref="AiVerdicts.RebuildAsync"/>), and a set-based MERGE
/// writes the rest:
/// <list type="bullet">
/// <item>The prefilter columns (PrefilterRemovedBy, PrefilterReason, PrefilterFlagsJson) are always written.</item>
/// <item>The effective columns (State, NotScreenedReason, RemovedBy, RemovedReason) follow one rule. A prefilter removal
/// wins: <c>removed</c> with the step's by and reason, whatever the override says. Else an override shows: State is
/// OverrideState, RemovedBy and RemovedReason are the override's when it is <c>removed</c> (else null), and
/// NotScreenedReason is null. Else the job is a prefilter survivor: <c>not_screened</c> with <c>awaiting_screen</c>.</item>
/// <item>The MERGE never writes the override columns. A verdict created by this pass already shows its AI outcome.</item>
/// <item>UpdatedAt moves only when a written column changes, so an identical pass touches nothing.</item>
/// <item>A VerdictChanges row is written only when the effective state, by or reason of an existing row changes
/// (compared case-sensitively); creating a verdict is not logged, even when its AI outcome is applied in the same pass.</item>
/// <item>A job of an unread source (see <see cref="PrefilterRunInputs.ReadSources"/>) takes part with its stored
/// prefilter columns, so only its effective columns can change.</item>
/// <item>The AI rules' inputs (GroupLocation and PayBasis) are written for every evaluated open job by one UPDATE
/// before the override rebuild, so the rebuild of this pass reads them. That UPDATE moves no UpdatedAt and writes no
/// VerdictChanges row; a job of an unread source keeps its stored inputs.</item>
/// </list>
/// A Workday job with a cached <c>ok</c> detail is seen through <see cref="WorkdayOverlay.Apply"/> (only while its stored
/// location still equals the detail's <c>SourceLocation</c>); one whose detail is <c>gone</c> gets the flag
/// <see cref="WorkdayOverlay.PostingNotFoundFlag"/> and is otherwise evaluated as it is.
/// Jobs.IsGroupKeeper is set for each posting group's dedupe keeper and cleared for every other job (closed jobs
/// included), so the next pass keeps the keeper sticky. Verdicts of closed jobs are left as they are.
/// </summary>
public static class PrefilterService
{
    public const string AwaitingScreen = "awaiting_screen";
    private const int ReasonMaxLength = 2000;
    private const int BatchSize = 10_000;
    private const string Bin2 = JobRadarDbContext.BinaryCollation;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Task<PrefilterRunResult> RunAsync(
        DbConnection connection, DbTransaction transaction, long? runId, PrefilterRunInputs inputs, CancellationToken ct = default)
        => RunCoreAsync(connection, transaction, runId, inputs, rebuildAiVerdicts: true, ct);

    /// <summary>
    /// <see cref="RunAsync"/>; <paramref name="rebuildAiVerdicts"/> false skips the override rebuild, so a test can pin
    /// the effective rule against override columns it wrote itself.
    /// </summary>
    internal static async Task<PrefilterRunResult> RunCoreAsync(
        DbConnection connection, DbTransaction transaction, long? runId, PrefilterRunInputs inputs, bool rebuildAiVerdicts,
        CancellationToken ct)
    {
        var conn = connection as SqlConnection ?? throw new ArgumentException("A SqlConnection is required.", nameof(connection));
        var tx = transaction as SqlTransaction ?? throw new ArgumentException("A SqlTransaction is required.", nameof(transaction));

        var (jobs, gone) = await LoadJobsAsync(conn, tx, ct);
        var decisions = await LoadDecisionsAsync(conn, tx, ct);
        var ctx = new PrefilterContext(
            new TitleRules(inputs.Profile.Titles, inputs.Profile.HardwareCompanies), inputs.Profile, decisions, inputs.FilteredButPresent)
        {
            AsOf = inputs.Now,
        };
        var outcome = Prefilter.EvaluateDetailed(jobs, ctx);
        // Jobs of unread sources still take part in the evaluation (grouping, dedupe), but their stored prefilter columns stand.
        var unread = inputs.ReadSources is { } read
            ? jobs.Select(j => j.AtsType).Where(a => !read.Contains(a)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
            : [];
        var frozen = await FrozenJobIdsAsync(conn, tx, unread, ct);

        await ExecAsync(conn, tx, $"""
            DROP TABLE IF EXISTS #verdicts;
            CREATE TABLE #verdicts (
                JobId bigint NOT NULL PRIMARY KEY,
                State varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
                NotScreenedReason nvarchar(200) COLLATE DATABASE_DEFAULT NULL,
                PrefilterRemovedBy varchar(20) COLLATE DATABASE_DEFAULT NULL,
                PrefilterReason nvarchar(2000) COLLATE DATABASE_DEFAULT NULL,
                PrefilterFlagsJson nvarchar(max) COLLATE DATABASE_DEFAULT NULL,
                RemovedBy varchar(20) COLLATE DATABASE_DEFAULT NULL,
                RemovedReason nvarchar(2000) COLLATE DATABASE_DEFAULT NULL,
                IsKeeper bit NOT NULL,
                GroupLocation varchar(12) COLLATE DATABASE_DEFAULT NULL,
                PayBasis varchar(12) COLLATE DATABASE_DEFAULT NULL);
            DROP TABLE IF EXISTS #actions;
            CREATE TABLE #actions (Action nvarchar(10) NOT NULL, JobId bigint NOT NULL);
            DROP TABLE IF EXISTS #new;
            CREATE TABLE #new (JobId bigint NOT NULL PRIMARY KEY);
            """, ct);

        var removedBy = new Dictionary<string, int>(StringComparer.Ordinal);
        var survivors = 0;
        await BulkCopyAsync(conn, tx, jobs.Where(j => !frozen.Contains(j.JobId)).Select(j =>
        {
            var r = outcome.Results[j.JobId];
            if (gone.Contains(j.JobId)) r = r with { Flags = [.. r.Flags, WorkdayOverlay.PostingNotFoundFlag] };
            if (r.Removed) removedBy[r.RemovedBy!] = removedBy.GetValueOrDefault(r.RemovedBy!) + 1;
            else survivors++;
            return (j.JobId, r, outcome.Keepers.Contains(j.JobId), outcome.AiInputs.GetValueOrDefault(j.JobId));
        }), ct);
        await AddFrozenAsync(conn, tx, unread, ct);

        // New verdict rows first, from the prefilter result, so the AI rebuild below covers them in this same pass.
        var inserted = await ExecAsync(conn, tx, """
            INSERT INTO Verdicts (JobId, State, NotScreenedReason, PrefilterRemovedBy, PrefilterReason, PrefilterFlagsJson, RemovedBy, RemovedReason,
                GroupLocation, PayBasis, UpdatedAt)
            OUTPUT inserted.JobId INTO #new (JobId)
            SELECT v.JobId, v.State, v.NotScreenedReason, v.PrefilterRemovedBy, v.PrefilterReason, v.PrefilterFlagsJson, v.RemovedBy, v.RemovedReason,
                v.GroupLocation, v.PayBasis, @now
            FROM #verdicts v
            WHERE NOT EXISTS (SELECT 1 FROM Verdicts t WITH (UPDLOCK, HOLDLOCK) WHERE t.JobId = v.JobId);
            """, ct, runId, inputs.Now);

        // The AI rules' inputs, before the rebuild reads them: inputs, not outcomes, so UpdatedAt stays and nothing is logged.
        await ExecAsync(conn, tx, $"""
            UPDATE t SET GroupLocation = v.GroupLocation, PayBasis = v.PayBasis
            FROM Verdicts t
            JOIN #verdicts v ON v.JobId = t.JobId
            WHERE EXISTS (SELECT t.GroupLocation COLLATE {Bin2}, t.PayBasis COLLATE {Bin2}
                          EXCEPT SELECT v.GroupLocation COLLATE {Bin2}, v.PayBasis COLLATE {Bin2});
            """, ct);

        var (aiOutcomes, overridesUpdated) = rebuildAiVerdicts
            ? await AiVerdicts.RebuildCoreAsync(conn, tx, inputs.Profile, inputs.Screening ?? ScreeningInputs.Default, inputs.Now, ct)
            : (new Dictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)>(), 0);

        static string Cols(string alias, params string[] cols) => string.Join(", ", cols.Select(c => $"{alias}.{c} COLLATE {Bin2}"));
        static string Differs(params string[] cols) => $"EXISTS (SELECT {Cols("t", cols)} EXCEPT SELECT {Cols("v", cols)})";
        string[] effective = ["State", "RemovedBy", "RemovedReason"];

        // #verdicts holds the prefilter result; turn it into the effective target. A prefilter removal stays as it is;
        // otherwise a stored override shows.
        await ExecAsync(conn, tx, """
            UPDATE v SET
                State = t.OverrideState,
                NotScreenedReason = NULL,
                RemovedBy = CASE WHEN t.OverrideState = 'removed' THEN t.OverrideRemovedBy END,
                RemovedReason = CASE WHEN t.OverrideState = 'removed' THEN t.OverrideReason END
            FROM #verdicts v
            JOIN Verdicts t ON t.JobId = v.JobId
            WHERE v.PrefilterRemovedBy IS NULL AND t.OverrideState IS NOT NULL;
            """, ct);

        var changes = await ExecAsync(conn, tx, $"""
            INSERT INTO VerdictChanges (JobId, RunId, ChangedAt, FromState, FromRemovedBy, FromReason, ToState, ToRemovedBy, ToReason)
            SELECT v.JobId, @run, @now, t.State, t.RemovedBy, t.RemovedReason, v.State, v.RemovedBy, v.RemovedReason
            FROM #verdicts v
            JOIN Verdicts t ON t.JobId = v.JobId
            WHERE {Differs(effective)} AND NOT EXISTS (SELECT 1 FROM #new n WHERE n.JobId = v.JobId);
            """, ct, runId, inputs.Now);

        await ExecAsync(conn, tx, $"""
            MERGE Verdicts WITH (HOLDLOCK) AS t
            USING #verdicts AS v ON t.JobId = v.JobId
            WHEN MATCHED AND {Differs("PrefilterRemovedBy", "PrefilterReason", "PrefilterFlagsJson", "State", "NotScreenedReason", "RemovedBy", "RemovedReason")}
                THEN UPDATE SET
                    PrefilterRemovedBy = v.PrefilterRemovedBy,
                    PrefilterReason = v.PrefilterReason,
                    PrefilterFlagsJson = v.PrefilterFlagsJson,
                    State = v.State,
                    NotScreenedReason = v.NotScreenedReason,
                    RemovedBy = v.RemovedBy,
                    RemovedReason = v.RemovedReason,
                    UpdatedAt = @now
            OUTPUT $action, inserted.JobId INTO #actions (Action, JobId);
            """, ct, runId, inputs.Now);

        var keepersChanged = await ExecAsync(conn, tx, """
            UPDATE j SET IsGroupKeeper = v.IsKeeper
            FROM Jobs j JOIN #verdicts v ON v.JobId = j.Id
            WHERE j.IsGroupKeeper <> v.IsKeeper;
            """, ct);
        // A closed job is nobody's keeper, so a reopened old keeper cannot outrank the group's current one.
        await ExecAsync(conn, tx, "UPDATE Jobs SET IsGroupKeeper = 0 WHERE Status = 'closed' AND IsGroupKeeper = 1;", ct);

        // A row created in this pass and then given its AI outcome counts as inserted, not updated.
        int updated;
        await using (var cmd = Command(conn, tx, """
            SELECT COUNT(*) FROM #actions a WHERE a.Action = 'UPDATE' AND NOT EXISTS (SELECT 1 FROM #new n WHERE n.JobId = a.JobId);
            """))
        {
            updated = (int)(await cmd.ExecuteScalarAsync(ct))!;
        }
        await ExecAsync(conn, tx, "DROP TABLE #verdicts; DROP TABLE #actions; DROP TABLE #new;", ct);

        // The pay first (the rank counts a readable pay as published), then the rank, which reads the effective states the
        // MERGE just wrote; a pass without a rebuild leaves both alone.
        if (rebuildAiVerdicts) await PayStep.ApplyAsync(conn, tx, inputs.Profile, inputs.Screening ?? ScreeningInputs.Default, jobs, aiOutcomes, ct);
        var ranked = rebuildAiVerdicts ? await RankStep.ApplyAsync(conn, tx, inputs.Profile, aiOutcomes, ct) : 0;

        // The reported outcomes cover only the jobs that survive the prefilter after the MERGE: a prefilter removal wins.
        var counted = aiOutcomes.Count == 0
            ? []
            : (await PrefilterSurvivorIdsAsync(conn, tx, ct)).Where(aiOutcomes.ContainsKey).Select(id => aiOutcomes[id]).ToList();

        return new PrefilterRunResult(jobs.Count, survivors, removedBy, inserted, updated, changes, keepersChanged, frozen.Count)
        {
            RoleOutcomes = AiVerdicts.Count(counted.Select(o => o.Role)),
            FactOutcomes = AiVerdicts.Count(counted
                .Where(o => o.Role.Kind is RoleOutcomeKind.Pass or RoleOutcomeKind.FlaggedUnsure).Select(o => o.Facts)),
            OverridesUpdated = overridesUpdated,
            Ranked = ranked,
            RuleOutcomes = AiVerdicts.Count(counted
                .Where(o => o.Role.Kind is RoleOutcomeKind.Pass or RoleOutcomeKind.FlaggedUnsure).Select(o => o.Rules)),
        };
    }

    /// <summary>Open jobs whose verdict the prefilter did not remove.</summary>
    private static async Task<List<long>> PrefilterSurvivorIdsAsync(SqlConnection conn, SqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = Command(conn, tx,
            "SELECT v.JobId FROM Verdicts v JOIN Jobs j ON j.Id = v.JobId WHERE j.Status = 'open' AND v.PrefilterRemovedBy IS NULL;");
        var ids = new List<long>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        return ids;
    }

    private const string FrozenWhere = "j.Status = 'open' AND j.AtsType IN ({0})";

    /// <summary>Open jobs of the given (unread) sources that already have a verdict.</summary>
    private static async Task<HashSet<long>> FrozenJobIdsAsync(SqlConnection conn, SqlTransaction tx, IReadOnlyList<string> unread, CancellationToken ct)
    {
        var ids = new HashSet<long>();
        if (unread.Count == 0) return ids;
        await using var cmd = Command(conn, tx, $"""
            SELECT j.Id FROM Jobs j JOIN Verdicts v ON v.JobId = j.Id
            WHERE {string.Format(FrozenWhere, SourceParams(cmd: null, unread))};
            """);
        SourceParams(cmd, unread);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Adds the frozen jobs (open, of an unread source, with a verdict) to #verdicts from their stored prefilter columns
    /// and keeper flag (and their stored AI inputs), so only their effective columns can change: a stored prefilter removal stays removed, a stored
    /// survivor is <c>not_screened</c> with <c>awaiting_screen</c> before the override rule applies.
    /// </summary>
    private static async Task AddFrozenAsync(SqlConnection conn, SqlTransaction tx, IReadOnlyList<string> unread, CancellationToken ct)
    {
        if (unread.Count == 0) return;
        await using var cmd = Command(conn, tx, $"""
            INSERT INTO #verdicts (JobId, State, NotScreenedReason, PrefilterRemovedBy, PrefilterReason, PrefilterFlagsJson, RemovedBy, RemovedReason, IsKeeper,
                GroupLocation, PayBasis)
            SELECT t.JobId,
                   CASE WHEN t.PrefilterRemovedBy IS NULL THEN @survivor ELSE @removed END,
                   CASE WHEN t.PrefilterRemovedBy IS NULL THEN @awaiting END,
                   t.PrefilterRemovedBy, t.PrefilterReason, t.PrefilterFlagsJson,
                   t.PrefilterRemovedBy, CASE WHEN t.PrefilterRemovedBy IS NOT NULL THEN t.PrefilterReason END,
                   j.IsGroupKeeper, t.GroupLocation, t.PayBasis
            FROM Jobs j JOIN Verdicts t ON t.JobId = j.Id
            WHERE {string.Format(FrozenWhere, SourceParams(cmd: null, unread))};
            """);
        SourceParams(cmd, unread);
        cmd.Parameters.Add("@survivor", SqlDbType.VarChar, 20).Value = VerdictValues.StateNotScreened;
        cmd.Parameters.Add("@removed", SqlDbType.VarChar, 20).Value = VerdictValues.StateRemoved;
        cmd.Parameters.Add("@awaiting", SqlDbType.NVarChar, 200).Value = AwaitingScreen;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The parameter list for the source names; adds the parameters when <paramref name="cmd"/> is given.</summary>
    private static string SourceParams(SqlCommand? cmd, IReadOnlyList<string> names)
    {
        for (var i = 0; cmd is not null && i < names.Count; i++) cmd.Parameters.Add($"@s{i}", SqlDbType.VarChar, 30).Value = names[i];
        return string.Join(", ", names.Select((_, i) => $"@s{i}"));
    }

    /// <summary>Every open job, with its Workday detail laid over when it has an ok one; and the jobs whose detail is gone.</summary>
    private static async Task<(List<PrefilterJob> Jobs, HashSet<long> Gone)> LoadJobsAsync(SqlConnection conn, SqlTransaction tx, CancellationToken ct)
    {
        var jobs = new List<PrefilterJob>();
        var gone = new HashSet<long>();
        await using var cmd = Command(conn, tx, """
            SELECT j.Id, j.AtsType, j.AtsId, j.Company, j.CompanyNorm, j.Title, j.TitleNorm, j.Location, j.CountryIso,
                   j.LocationCountriesJson, j.LocationLabelsJson, j.Workplace, j.IsStale, j.PostedAt, j.RequisitionId,
                   j.InternalJobId, j.PostingGroupId, j.IsGroupKeeper, j.SalaryMin, j.SalaryMax, j.SalaryCurrency,
                   j.SalaryPeriod, j.SalarySummary,
                   CASE WHEN d.JobId IS NULL THEN 'none' WHEN d.FetchFailed = 1 THEN 'failed'
                        WHEN d.Compressed IS NULL THEN 'none' WHEN d.Length = 0 THEN 'empty' ELSE 'ok' END AS DescriptionState,
                   ISNULL(d.Length, 0) AS Length, ISNULL(d.RemotePhraseHit, CAST(0 AS bit)) AS RemotePhraseHit,
                   CASE WHEN d.FetchFailed = 0 AND d.FactsVersion = @facts THEN d.FactsJson END AS FactsJson,
                   w.Status AS WorkdayStatus, w.LocationsJson AS WorkdayLocationsJson, w.RemoteType AS WorkdayRemoteType,
                   w.PostedOn AS WorkdayPostedOn, w.SourceLocation AS WorkdaySourceLocation
            FROM Jobs j
            LEFT JOIN JobDescriptions d ON d.JobId = j.Id
            LEFT JOIN WorkdayDetails w ON w.JobId = j.Id
            WHERE j.Status = 'open'
            ORDER BY j.Id;
            """);
        cmd.Parameters.Add("@facts", SqlDbType.Int).Value = JobFacts.CurrentVersion;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            double? D(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

            var atsType = r.GetString(1);
            var companyNorm = r.GetString(4);
            var titleNorm = r.GetString(6);
            var reqKey = GroupCandidate.ReqKeyFor(atsType, S(14), S(15));
            var job = new PrefilterJob(
                JobId: r.GetInt64(0),
                AtsType: atsType,
                Company: r.GetString(3),
                CompanyNorm: companyNorm,
                Title: r.GetString(5),
                TitleNorm: titleNorm,
                Location: S(7),
                CountryIso: S(8),
                LocationCountries: ReadList<string?>(r.GetString(9)),
                LocationLabels: ReadList<string>(r.GetString(10)),
                Workplace: Enum.TryParse<Workplace>(r.GetString(11), out var wp) ? wp : Workplace.Unknown,
                IsStale: r.GetBoolean(12),
                PostedAt: r.IsDBNull(13) ? null : r.GetFieldValue<DateTimeOffset>(13),
                ProvisionalKey: PrefilterJob.ProvisionalKeyFor(companyNorm, titleNorm, reqKey),
                PostingGroupId: r.IsDBNull(16) ? null : r.GetInt64(16),
                IsGroupKeeper: r.GetBoolean(17),
                DescriptionLength: r.GetInt32(24),
                RemotePhraseHit: r.GetBoolean(25),
                DescriptionState: r.GetString(23),
                SalaryMin: D(18),
                SalaryMax: D(19),
                SalaryCurrency: S(20),
                SalaryPeriod: S(21),
                SalarySummary: S(22)) { AtsId = r.GetString(2), Facts = JobFacts.FromJson(S(26)) };

            switch (S(27))
            {
                case WorkdayDetailStatus.Ok:
                    var detail = new WorkdayDetail(
                        ReadList<string>(r.GetString(28)), S(29), r.IsDBNull(30) ? null : DateOnly.FromDateTime(r.GetDateTime(30)));
                    job = WorkdayOverlay.Apply(job, detail, S(31));
                    break;
                case WorkdayDetailStatus.Gone:
                    gone.Add(job.JobId);
                    break;
            }
            jobs.Add(job);
        }
        return (jobs, gone);
    }

    private static IReadOnlyList<T> ReadList<T>(string json)
    {
        try { return JsonSerializer.Deserialize<List<T>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static async Task<List<Decision>> LoadDecisionsAsync(SqlConnection conn, SqlTransaction tx, CancellationToken ct)
    {
        var list = new List<Decision>();
        await using var cmd = Command(conn, tx, "SELECT Scope, Kind, CompanyNorm, TitleNorm, Reason FROM Decisions ORDER BY Id;");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new Decision(
                r.GetString(0).ToLowerInvariant(), r.GetString(1).ToLowerInvariant(), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4)));
        }
        return list;
    }

    private static async Task BulkCopyAsync(
        SqlConnection conn, SqlTransaction tx, IEnumerable<(long JobId, StepResult Result, bool IsKeeper, AiInputs? Inputs)> rows,
        CancellationToken ct)
    {
        var table = new DataTable();
        table.Columns.Add("JobId", typeof(long));
        table.Columns.Add("State", typeof(string));
        table.Columns.Add("NotScreenedReason", typeof(string));
        table.Columns.Add("PrefilterRemovedBy", typeof(string));
        table.Columns.Add("PrefilterReason", typeof(string));
        table.Columns.Add("PrefilterFlagsJson", typeof(string));
        table.Columns.Add("RemovedBy", typeof(string));
        table.Columns.Add("RemovedReason", typeof(string));
        table.Columns.Add("IsKeeper", typeof(bool));
        table.Columns.Add("GroupLocation", typeof(string));
        table.Columns.Add("PayBasis", typeof(string));

        using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx)
        { DestinationTableName = "#verdicts", BulkCopyTimeout = 0, BatchSize = BatchSize };
        foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);

        foreach (var (jobId, r, isKeeper, ai) in rows)
        {
            object by = r.Removed ? r.RemovedBy! : DBNull.Value;
            object reason = r.Removed ? Truncate(r.Reason!) : DBNull.Value;
            table.Rows.Add(
                jobId,
                r.Removed ? VerdictValues.StateRemoved : VerdictValues.StateNotScreened,
                r.Removed ? DBNull.Value : AwaitingScreen,
                by, reason,
                JsonSerializer.Serialize(r.Flags, Json),
                by, reason,
                isKeeper,
                (object?)ai?.GroupLocation ?? DBNull.Value,
                (object?)ai?.PayBasis ?? DBNull.Value);
            if (table.Rows.Count < BatchSize) continue;
            await bulk.WriteToServerAsync(table, ct);
            table.Clear();
        }
        if (table.Rows.Count > 0) await bulk.WriteToServerAsync(table, ct);
    }

    /// <summary>Reasons embed source text (a location, a decision reason); the column holds 2,000 characters.</summary>
    private static string Truncate(string s)
    {
        if (s.Length <= ReasonMaxLength) return s;
        var keep = ReasonMaxLength - 1;
        if (char.IsHighSurrogate(s[keep - 1])) keep--;   // never split a surrogate pair
        return s[..keep] + "…";
    }

    private static SqlCommand Command(SqlConnection conn, SqlTransaction tx, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        return cmd;
    }

    private static async Task<int> ExecAsync(
        SqlConnection conn, SqlTransaction tx, string sql, CancellationToken ct, long? runId = null, DateTimeOffset? now = null)
    {
        await using var cmd = Command(conn, tx, sql);
        // A parameterized batch runs through sp_executesql, which would drop a temp table created in it, so the
        // CREATE batch goes without parameters.
        if (now is { } n)
        {
            cmd.Parameters.Add("@run", SqlDbType.BigInt).Value = (object?)runId ?? DBNull.Value;
            cmd.Parameters.Add("@now", SqlDbType.DateTimeOffset).Value = n;
        }
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
