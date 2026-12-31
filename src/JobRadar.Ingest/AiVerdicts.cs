using System.Data;
using System.Text.Encodings.Web;
using System.Text.Json;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// The AI verdict of every open job, rebuilt from stored <c>Screenings</c> rows and the current profile (no model call).
/// A stored answer counts only for the current key: the job's current <c>JobDescriptions.DescriptionHash</c> (never
/// <c>Jobs.DescriptionMd5</c>), a description that did not fail to fetch, the configured model and the current prompt
/// versions. The latest <c>ok</c> row of a key (highest Id) is the answer. A second check, ok or failed, counts only
/// when its Id is above the role answer's. A role check that cannot be read flags the job: its latest ok row no
/// longer parses, or it has no ok row and its counted attempts reached the limit. So a changed text, a failed fetch, a
/// new model or a new prompt drops the old answer, and the job goes back to awaiting the role check instead of keeping a
/// stale removal.
/// The facts of requests A and B (kinds <c>screen_a</c> and <c>screen_b</c>) follow the same key, with B's prompt version
/// taken from the profile's stack names, so a renamed stack item drops B and an alias change only changes the hits. A fact
/// kind that cannot be read is exhausted: its latest ok row's answer or checks no longer parse, its checks
/// have another version, or it has no ok row and its counted failed attempts reached the limit.
/// A prune rule's second checks (kind <c>verify</c>, <c>Rule</c> the rule name) follow the same key with the rule's own prompt
/// version; which of them counts for the current candidate is chosen in code.
/// The field rules (<see cref="PruneRules.FieldRules"/>) also read the ATS header lines, so their candidates count only while
/// request A's <c>FieldsHash</c> equals the hash of the job's current fields, and only second checks written
/// under those fields count.
/// The override columns are owned by this rebuild: a future writer of <c>kept</c> (or any override) must go through it.
/// </summary>
public static class AiVerdicts
{
    private const string CannotTell = "cannot tell:";

    private static readonly string[] MissingText =
        ["cannot tell: no description yet", "cannot tell: description fetch failed", "cannot tell: empty description"];

    /// <summary>A description is usable for AI screening: fetched, with text, and not given up (see <see cref="DescriptionFetchSet.MaxFetchFailures"/>).</summary>
    public static readonly string UsableDescription =
        $"d.FetchFailed = 0 AND d.DescriptionHash IS NOT NULL AND d.FetchFailures < {DescriptionFetchSet.MaxFetchFailures}";

    /// <summary>
    /// True when the prefilter flags (a JSON array) hold a <c>cannot tell:</c> flag and none of them is a metro place
    /// named without its state (<c>cannot tell: &lt;place&gt; without state</c>) or the metro check's timeout: the prefilter
    /// found no location signal at all. Null or unreadable JSON is false.
    /// </summary>
    public static bool LocationUnknown(string? prefilterFlagsJson)
    {
        if (string.IsNullOrEmpty(prefilterFlagsJson)) return false;
        List<string?> flags;
        try
        {
            flags = JsonSerializer.Deserialize<List<string?>>(prefilterFlagsJson) ?? [];
        }
        catch (JsonException)
        {
            return false;
        }
        // A missing text (none yet, a failed fetch, an empty one) says nothing about whether the posting states a location.
        var cannotTell = flags.Where(f => f is not null && f.StartsWith(CannotTell, StringComparison.Ordinal) && !MissingText.Contains(f))
            .Select(f => f!).ToList();
        return cannotTell.Count > 0
               && !cannotTell.Any(f => f.EndsWith(" without state", StringComparison.Ordinal)
                                       || string.Equals(f, JobRadar.Core.Locations.MetroMatcher.TimeoutFlag, StringComparison.Ordinal));
    }

    private const string Bin2 = JobRadarDbContext.BinaryCollation;
    private const int BatchSize = 10_000;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The current role outcome, facts and prune rule outcomes of every open job with usable text (a JobDescriptions row
    /// with FetchFailed = 0 and a DescriptionHash). Jobs without usable text are absent. Each candidate of
    /// <see cref="FactsOutcome.Candidates"/> gets one rule outcome from <see cref="RuleDecision.ForCandidate"/>, enforcing when
    /// the rule is in <c>rules.enabled</c>. Reads only; no model call.
    /// </summary>
    public static async Task<IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)>> DecideAsync(
        SqlConnection conn, SqlTransaction? tx, Profile profile, ScreeningInputs inputs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(inputs);
        var live = profile.Rules.Enabled.Contains("role");
        var result = new Dictionary<long, (RoleOutcome, FactsOutcome, IReadOnlyList<RuleOutcome>)>();
        var fieldsHashes = new Dictionary<long, string?>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        // Exact (binary) matches on the key columns, so a hash or version differing only in case or padding is a miss.
        cmd.CommandText = $"""
            SELECT j.Id, role.Id, role.ResultJson, role.QuoteVerified, ver.ResultJson, ver.QuoteVerified,
                   (SELECT COUNT(*) FROM Screenings s
                    WHERE s.JobId = j.Id AND s.Kind = @verify AND s.[Rule] = @rule
                      AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                      AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @verifyVersion
                      AND s.State = @retry AND s.CountsAsAttempt = 1 AND s.Id > role.Id) AS FailedVerifies,
                   (SELECT COUNT(*) FROM Screenings s
                    WHERE s.JobId = j.Id AND s.Kind = @role AND s.[Rule] IS NULL
                      AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                      AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @roleVersion
                      AND s.CountsAsAttempt = 1) AS RoleAttempts,
                   fa.Id, fa.ResultJson, fa.ChecksJson,
                   (SELECT COUNT(*) FROM Screenings s
                    WHERE s.JobId = j.Id AND s.Kind = @screenA AND s.[Rule] IS NULL
                      AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                      AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @aVersion
                      AND s.State = @retry AND s.CountsAsAttempt = 1) AS FailedA,
                   fb.Id, fb.ResultJson, fb.ChecksJson,
                   (SELECT COUNT(*) FROM Screenings s
                    WHERE s.JobId = j.Id AND s.Kind = @screenB AND s.[Rule] IS NULL
                      AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                      AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @bVersion
                      AND s.State = @retry AND s.CountsAsAttempt = 1) AS FailedB,
                   fa.FieldsHash,
                   (SELECT COUNT(*) FROM Screenings s
                    WHERE s.JobId = j.Id AND s.Kind = @screenA AND s.[Rule] IS NULL
                      AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                      AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @aVersion
                      AND s.State = @retry AND s.CountsAsAttempt = 1 AND s.Id > fa.Id) AS FailedAAfter,
                   {PostingFieldsReader.Columns},
                   v.GroupLocation, v.PayBasis,
                   CASE WHEN d.FactsVersion = @facts THEN d.FactsJson END AS FactsJson,
                   v.PrefilterFlagsJson
            FROM Jobs j
            JOIN JobDescriptions d ON d.JobId = j.Id
            {PostingFieldsReader.WorkdayJoin}
            LEFT JOIN Verdicts v ON v.JobId = j.Id
            OUTER APPLY (
                SELECT TOP (1) s.Id, s.ResultJson, s.QuoteVerified FROM Screenings s
                WHERE s.JobId = j.Id AND s.Kind = @role AND s.[Rule] IS NULL
                  AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                  AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @roleVersion AND s.State = @ok
                ORDER BY s.Id DESC) role
            OUTER APPLY (
                SELECT TOP (1) s.ResultJson, s.QuoteVerified FROM Screenings s
                WHERE s.JobId = j.Id AND s.Kind = @verify AND s.[Rule] = @rule
                  AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                  AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @verifyVersion AND s.State = @ok
                  AND s.Id > role.Id
                ORDER BY s.Id DESC) ver
            OUTER APPLY (
                SELECT TOP (1) s.Id, s.ResultJson, s.ChecksJson, s.FieldsHash FROM Screenings s
                WHERE s.JobId = j.Id AND s.Kind = @screenA AND s.[Rule] IS NULL
                  AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                  AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @aVersion AND s.State = @ok
                ORDER BY s.Id DESC) fa
            OUTER APPLY (
                SELECT TOP (1) s.Id, s.ResultJson, s.ChecksJson FROM Screenings s
                WHERE s.JobId = j.Id AND s.Kind = @screenB AND s.[Rule] IS NULL
                  AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                  AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @bVersion AND s.State = @ok
                ORDER BY s.Id DESC) fb
            WHERE j.Status = 'open' AND {UsableDescription}
            ORDER BY j.Id;
            """;
        cmd.Parameters.Add("@role", SqlDbType.VarChar, 20).Value = ScreeningKinds.Role;
        cmd.Parameters.Add("@verify", SqlDbType.VarChar, 20).Value = ScreeningKinds.Verify;
        cmd.Parameters.Add("@rule", SqlDbType.VarChar, 40).Value = "role";
        cmd.Parameters.Add("@model", SqlDbType.VarChar, 50).Value = inputs.Model;
        cmd.Parameters.Add("@roleVersion", SqlDbType.VarChar, 30).Value = ScreeningKey.RolePromptVersion;
        cmd.Parameters.Add("@verifyVersion", SqlDbType.VarChar, 30).Value = ScreeningKey.RoleVerifyPromptVersion;
        cmd.Parameters.Add("@screenA", SqlDbType.VarChar, 20).Value = ScreeningKinds.ScreenA;
        cmd.Parameters.Add("@screenB", SqlDbType.VarChar, 20).Value = ScreeningKinds.ScreenB;
        cmd.Parameters.Add("@aVersion", SqlDbType.VarChar, 30).Value = ScreeningKey.ScreenAPromptVersion;
        cmd.Parameters.Add("@bVersion", SqlDbType.VarChar, 30).Value = ScreeningKey.ScreenBPromptVersion(profile.Stack);
        cmd.Parameters.Add("@ok", SqlDbType.VarChar, 20).Value = ScreeningStates.Ok;
        cmd.Parameters.Add("@retry", SqlDbType.VarChar, 20).Value = ScreeningStates.Retry;
        cmd.Parameters.Add("@facts", SqlDbType.Int).Value = JobRadar.Core.Facts.JobFacts.CurrentVersion;

        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var hasRoleRow = !r.IsDBNull(1);
            RoleAnswer? role = null;
            if (!r.IsDBNull(2) && RoleAnswer.TryParse(r.GetString(2), out var ra)) role = ra;
            RoleVerifierAnswer? verifier = null;
            if (!r.IsDBNull(4) && RoleVerifierAnswer.TryParse(r.GetString(4), out var b)) verifier = b;
            var roleQuoteOk = role is not null && !r.IsDBNull(3) && r.GetBoolean(3);
            var verifierQuoteOk = verifier is not null && !r.IsDBNull(5) && r.GetBoolean(5);
            var verifierExhausted = r.GetInt32(6) >= inputs.MaxAttempts;
            // Attempts used up with no answer, or a latest answer that no longer parses.
            var roleExhausted = hasRoleRow ? role is null : r.GetInt32(7) >= inputs.MaxAttempts;
            var outcome = RoleDecision.Decide(
                role, roleQuoteOk, roleExhausted, verifier, verifierQuoteOk, verifierExhausted, profile.Roles, live);
            var fieldsHash = CurrentFieldsHash(r, 18);
            var a = Stored(r, 8) with { FieldsHash = r.IsDBNull(16) ? null : r.GetString(16), FailedAfterOk = r.GetInt32(17) };
            // The prefilter's inputs for the location and salary rules, written before this rebuild.
            const int inputsAt = 18 + PostingFieldsReader.ColumnCount;
            var context = new RuleContext(profile.Metro, profile.Salary,
                r.IsDBNull(inputsAt) ? null : r.GetString(inputsAt), r.IsDBNull(inputsAt + 1) ? null : r.GetString(inputsAt + 1))
            {
                RemoteTerms = profile.Remote.LocationTerms,
                LocationUnknown = LocationUnknown(r.IsDBNull(inputsAt + 3) ? null : r.GetString(inputsAt + 3)),
                BoardPay = BoardPayOf(r, 18),
                TextPay = JobRadar.Core.Facts.JobFacts.FromJson(r.IsDBNull(inputsAt + 2) ? null : r.GetString(inputsAt + 2)) is { } jf
                    ? JobRadar.Core.Pay.TextPay.Items(jf.Pay) : null,
            };
            var facts = FactsOutcome.From(a, Stored(r, 12), inputs.MaxAttempts, profile.Stack, profile.Prune, fieldsHash, context);
            result[r.GetInt64(0)] = (outcome, facts, []);
            fieldsHashes[r.GetInt64(0)] = fieldsHash;
        }
        await r.CloseAsync();

        // The prune rules: each candidate is decided from all its rule's verify rows of the current key; a field
        // rule's candidate from a request A read under other ATS fields needs a re-read first.
        var candidateRules = result.Values.SelectMany(o => o.Item2.Candidates).Select(c => c.Rule)
            .Where(rule => PruneRules.All.Contains(rule, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
        if (candidateRules.Count == 0) return result;
        var checkedRules = candidateRules.Where(rule => PruneRules.Checked.Contains(rule, StringComparer.Ordinal)).ToList();
        var verifyRows = checkedRules.Count == 0
            ? new Dictionary<(long, string), List<VerifyRow>>()
            : await RuleVerifyRowsAsync(conn, tx, checkedRules, inputs, ct);
        foreach (var jobId in result.Keys.ToList())
        {
            var (role, facts, _) = result[jobId];
            if (facts.Candidates.Count == 0) continue;
            var rules = new List<RuleOutcome>();
            foreach (var c in facts.Candidates)
            {
                var rows = verifyRows.TryGetValue((jobId, c.Rule), out var list) ? list : [];
                var enforcing = profile.Rules.Enabled.Contains(c.Rule) && profile.Prune.Rules.Contains(c.Rule, StringComparer.Ordinal);
                // No read fact row: no rule outcome, so nothing to remove.
                var limits = new RuleLimits(profile.Metro, profile.Salary, facts.Context?.PayBasis) { RemoteTerms = profile.Remote.LocationTerms };
                if (RuleDecision.ForCandidate(c, facts, rows, inputs.MaxAttempts, profile.Prune, enforcing, fieldsHashes[jobId], limits) is { } o)
                    rules.Add(o);
            }
            result[jobId] = (role, facts, rules);
        }
        return result;

        // One fact kind's Id, ResultJson, ChecksJson and failed attempt count, from column `first` on.
        static StoredFacts Stored(SqlDataReader r, int first) => new(
            r.IsDBNull(first) ? null : r.GetInt64(first),
            r.IsDBNull(first + 1) ? null : r.GetString(first + 1),
            r.IsDBNull(first + 2) ? null : r.GetString(first + 2),
            !r.IsDBNull(first),
            r.GetInt32(first + 3));

        // The job's board pay from its posting fields (an empty list when the board gives none).
        static IReadOnlyList<JobRadar.Core.Pay.PayItem> BoardPayOf(SqlDataReader r, int first)
        {
            var f = PostingFieldsReader.Read(r, first, "");
            return JobRadar.Core.Pay.BoardPay.Items(
                new JobRadar.Core.Prefilter.SalaryFields(f.SalaryMin, f.SalaryMax, f.SalaryCurrency, f.SalaryPeriod, f.SalarySummary));
        }

        // The hash of the job's current ATS fields; null (no request A answer is then fields-current) when building fails.
        static string? CurrentFieldsHash(SqlDataReader r, int first)
        {
            try
            {
                return PostingBlock.FieldsHash(PostingFieldsReader.Read(r, first, ""));
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Every verify row of the prune rules <paramref name="rules"/> for each open job with usable text, of the job's current
    /// key: its description hash, the configured model and the rule's current prompt version (exact, binary matches on the
    /// rule, hash, model and version). Role second checks (<c>Rule</c> = <c>role</c>) are never read here. Newest first per job
    /// and rule; <see cref="RuleDecision.Decide"/> picks the row that counts.
    /// </summary>
    private static async Task<Dictionary<(long JobId, string Rule), List<VerifyRow>>> RuleVerifyRowsAsync(
        SqlConnection conn, SqlTransaction? tx, IReadOnlyList<string> rules, ScreeningInputs inputs, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        var keys = new List<string>();
        for (var i = 0; i < rules.Count; i++)
        {
            keys.Add($"(@r{i}, @v{i})");
            cmd.Parameters.Add($"@r{i}", SqlDbType.VarChar, 40).Value = rules[i];
            cmd.Parameters.Add($"@v{i}", SqlDbType.VarChar, 30).Value = ScreeningKey.RuleVerifyPromptVersion(rules[i]);
        }
        cmd.CommandText = $"""
            SELECT s.JobId, k.[Rule], s.Id, s.State, s.CountsAsAttempt, s.ResultJson, s.ChecksJson, s.FieldsHash
            FROM Jobs j
            JOIN JobDescriptions d ON d.JobId = j.Id
            JOIN Screenings s ON s.JobId = j.Id
            JOIN (VALUES {string.Join(", ", keys)}) AS k([Rule], PromptVersion)
              ON s.[Rule] COLLATE {Bin2} = k.[Rule] COLLATE {Bin2} AND s.PromptVersion COLLATE {Bin2} = k.PromptVersion COLLATE {Bin2}
            WHERE j.Status = 'open' AND {UsableDescription}
              AND s.Kind = @verify
              AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
              AND s.Model COLLATE {Bin2} = @model
            ORDER BY s.JobId, k.[Rule], s.Id DESC;
            """;
        cmd.Parameters.Add("@verify", SqlDbType.VarChar, 20).Value = ScreeningKinds.Verify;
        cmd.Parameters.Add("@model", SqlDbType.VarChar, 50).Value = inputs.Model;

        var rows = new Dictionary<(long, string), List<VerifyRow>>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var key = (r.GetInt64(0), r.GetString(1));
            if (!rows.TryGetValue(key, out var list)) rows[key] = list = [];
            list.Add(new VerifyRow(
                r.GetInt64(2), r.GetString(3), r.GetBoolean(4),
                r.IsDBNull(5) ? null : r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7)));
        }
        return rows;
    }

    /// <summary>The count of each rule outcome kind per rule name over <paramref name="outcomes"/> (each job's rule outcomes).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<RuleOutcomeKind, int>> Count(IEnumerable<IReadOnlyList<RuleOutcome>> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        var counts = new Dictionary<string, Dictionary<RuleOutcomeKind, int>>(StringComparer.Ordinal);
        foreach (var o in outcomes.SelectMany(x => x))
        {
            if (!counts.TryGetValue(o.Rule, out var perKind)) counts[o.Rule] = perKind = [];
            perKind[o.Kind] = perKind.GetValueOrDefault(o.Kind) + 1;
        }
        return counts.ToDictionary(kv => kv.Key, kv => (IReadOnlyDictionary<RuleOutcomeKind, int>)kv.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Writes the override columns of every open job's verdict from <see cref="DecideAsync"/> through
    /// <see cref="AiOutcome.Combine"/>, with the flags as a JSON array (null when there are none); a job without usable
    /// text has none. Only rows that differ are written, and their UpdatedAt moves to <paramref name="now"/>. Returns the
    /// count of each role outcome.
    /// </summary>
    public static async Task<IReadOnlyDictionary<RoleOutcomeKind, int>> RebuildAsync(
        SqlConnection conn, SqlTransaction? tx, Profile profile, ScreeningInputs inputs, DateTimeOffset now, CancellationToken ct)
        => Count((await RebuildCoreAsync(conn, tx, profile, inputs, now, ct)).Outcomes.Values.Select(o => o.Role));

    /// <summary>The count of each facts summary in <paramref name="outcomes"/>.</summary>
    public static IReadOnlyDictionary<FactsSummary, int> Count(IEnumerable<FactsOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        var counts = new Dictionary<FactsSummary, int>();
        foreach (var o in outcomes) counts[o.Summary] = counts.GetValueOrDefault(o.Summary) + 1;
        return counts;
    }

    /// <summary>The count of each outcome kind in <paramref name="outcomes"/>.</summary>
    public static IReadOnlyDictionary<RoleOutcomeKind, int> Count(IEnumerable<RoleOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        var counts = new Dictionary<RoleOutcomeKind, int>();
        foreach (var o in outcomes) counts[o.Kind] = counts.GetValueOrDefault(o.Kind) + 1;
        return counts;
    }

    /// <summary><see cref="RebuildAsync"/>, returning each job's outcome and how many verdict rows it wrote.</summary>
    internal static async Task<(IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)> Outcomes, int Written)> RebuildCoreAsync(
        SqlConnection conn, SqlTransaction? tx, Profile profile, ScreeningInputs inputs, DateTimeOffset now, CancellationToken ct)
    {
        var outcomes = await DecideAsync(conn, tx, profile, inputs, ct);

        // The CREATE batch goes without parameters (a parameterized batch would drop the temp table on return).
        await ExecAsync(conn, tx, $"""
            DROP TABLE IF EXISTS #ai;
            CREATE TABLE #ai (
                JobId bigint NOT NULL PRIMARY KEY,
                OverrideState varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
                OverrideReason nvarchar(2000) COLLATE DATABASE_DEFAULT NULL,
                OverrideRemovedBy varchar(20) COLLATE DATABASE_DEFAULT NULL,
                OverrideFlagsJson nvarchar(max) COLLATE DATABASE_DEFAULT NULL);
            """, ct);

        var table = new DataTable();
        table.Columns.Add("JobId", typeof(long));
        table.Columns.Add("OverrideState", typeof(string));
        table.Columns.Add("OverrideReason", typeof(string));
        table.Columns.Add("OverrideRemovedBy", typeof(string));
        table.Columns.Add("OverrideFlagsJson", typeof(string));
        using (var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx)
               { DestinationTableName = "#ai", BulkCopyTimeout = 0, BatchSize = BatchSize })
        {
            foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            foreach (var (jobId, o) in outcomes)
            {
                if (AiOutcome.Combine(o.Role, o.Facts, o.Rules) is not { } t) continue;
                object flags = t.Flags.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(t.Flags, Json);
                table.Rows.Add(jobId, t.State, (object?)t.Reason ?? DBNull.Value, (object?)t.RemovedBy ?? DBNull.Value, flags);
                if (table.Rows.Count < BatchSize) continue;
                await bulk.WriteToServerAsync(table, ct);
                table.Clear();
            }
            if (table.Rows.Count > 0) await bulk.WriteToServerAsync(table, ct);
        }

        const string cols = "OverrideState, OverrideReason, OverrideRemovedBy, OverrideFlagsJson";
        static string Bin(string alias) => string.Join(", ", cols.Split(", ").Select(c => $"{alias}.{c} COLLATE {Bin2}"));
        var written = await ExecAsync(conn, tx, $"""
            UPDATE t SET
                OverrideState = a.OverrideState,
                OverrideReason = a.OverrideReason,
                OverrideRemovedBy = a.OverrideRemovedBy,
                OverrideFlagsJson = a.OverrideFlagsJson,
                UpdatedAt = @now
            FROM Verdicts t
            JOIN Jobs j ON j.Id = t.JobId AND j.Status = 'open'
            LEFT JOIN #ai a ON a.JobId = t.JobId
            WHERE EXISTS (SELECT {Bin("t")} EXCEPT SELECT {Bin("a")});
            """, ct, now);
        await ExecAsync(conn, tx, "DROP TABLE #ai;", ct);
        return (outcomes, written);
    }

    private static async Task<int> ExecAsync(SqlConnection conn, SqlTransaction? tx, string sql, CancellationToken ct, DateTimeOffset? now = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        if (now is { } n) cmd.Parameters.Add("@now", SqlDbType.DateTimeOffset).Value = n;
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
