using System.Data;
using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Profiles;
using JobRadar.Core.Ranking;
using JobRadar.Core.Reporting;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest.Reporting;

/// <summary>
/// Reads the report model from the database: the run's CountsJson, the current verdicts and scores, and
/// <see cref="AiVerdicts.DecideAsync"/> (free) for the removal quotes. No clock read: spend windows and ages come from the
/// run's start and the latest snapshot time, so the same data gives the same model.
/// </summary>
public static class ReportReader
{
    private const string Bin2 = JobRadarDbContext.BinaryCollation;
    private const string StillCheckingRule = "still checking a rule";
    private static readonly string[] AgencyTypes = ["agency_named_client", "agency_unnamed_client"];

    /// <summary>
    /// The model for run <paramref name="runId"/> (the latest run when null), with at most <paramref name="top"/> ranked rows;
    /// null when there is no such run. <paramref name="audit"/> is the prefilter audit's rates (empty when not given).
    /// </summary>
    public static async Task<ReportModel?> ReadAsync(
        SqlConnection conn, Profile profile, ScreeningInputs inputs, ReportBudget budget, long? runId, int top, CancellationToken ct,
        IReadOnlyList<AuditRate>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(budget);
        if (await RunAsync(conn, runId, ct) is not { } run) return null;
        var (counts, runSpent) = ParseCounts(run.CountsJson);

        var outcomes = await AiVerdicts.DecideAsync(conn, null, profile, inputs, ct);
        var snapshotNow = await RankStep.SnapshotNowAsync(conn, null, ct);
        var verdicts = await VerdictsAsync(conn, ct);

        var stillChecking = 0;
        var notScreened = 0;
        var ranked = new List<VerdictLine>();
        var removed = new List<VerdictLine>();
        foreach (var v in verdicts)
        {
            outcomes.TryGetValue(v.JobId, out var o);
            switch (v.State)
            {
                case VerdictValues.StateNotScreened:
                    notScreened++;
                    break;
                case VerdictValues.StatePendingRecheck when !RankStep.CountsAsKept(v.State, o.Role):
                    stillChecking++;
                    break;
                case VerdictValues.StateRemoved when v.PrefilterRemovedBy is null && v.OverrideState == VerdictValues.StateRemoved:
                    removed.Add(v);
                    break;
            }
            if (v.Score is not null) ranked.Add(v);
        }

        var ordered = ranked.OrderByDescending(v => v.Score).ThenByDescending(v => v.PostedAt ?? v.FirstSeen).ThenBy(v => v.JobId).ToList();
        var rows = ordered.Take(Math.Max(0, top)).Select((v, i) =>
        {
            outcomes.TryGetValue(v.JobId, out var o);
            var job = new RankJob(v.PostedAt, v.FirstSeen, v.AgeUnknown, v.SalaryPublished, false, false);
            return new RankedJob(i + 1, v.Score!.Value, v.Title, v.Company, v.Location, Rank.AgeDays(job, snapshotNow),
                v.State == VerdictValues.StatePendingRecheck ? StillCheckingRule : v.State,
                KeyFacts(o.Facts, v.SalaryPublished), Flags(v), ReadStrings(v.ScoreReasonsJson), v.Url);
        }).ToList();

        var (removals, agency) = await RemovalsAsync(conn, inputs, removed, outcomes, ct);
        var today = await SpentSinceAsync(conn, SpendDays.RunDayStart(run.StartedAt), ct);
        var month = await SpentSinceAsync(conn, SpendDays.MonthStart(run.StartedAt), ct);
        return new ReportModel(
            new ReportRun(run.Id, run.State, run.StartedAt, run.SnapshotGeneratedAt),
            counts with { StillChecking = stillChecking, NotScreened = notScreened },
            rows, ordered.Count, removals, agency,
            new ReportSpend(runSpent, today, month, budget.DailyUsd, budget.MonthlyUsd),
            audit ?? []);
    }

    private sealed record RunLine(long Id, string State, DateTimeOffset StartedAt, DateTimeOffset? SnapshotGeneratedAt, string? CountsJson);

    private sealed record VerdictLine(
        long JobId, string State, int? Score, string? ScoreReasonsJson, string? PrefilterFlagsJson, string? OverrideFlagsJson,
        string? PrefilterRemovedBy, string? OverrideState, string? RemovedBy, string? RemovedReason, string Title, string Company,
        string? Location, string Url, DateTimeOffset? PostedAt, DateTimeOffset FirstSeen, bool AgeUnknown, bool SalaryPublished);

    private static async Task<RunLine?> RunAsync(SqlConnection conn, long? runId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = runId is null
            ? "SELECT TOP (1) Id, State, StartedAt, SnapshotGeneratedAt, CountsJson FROM Runs ORDER BY Id DESC;"
            : "SELECT Id, State, StartedAt, SnapshotGeneratedAt, CountsJson FROM Runs WHERE Id = @id;";
        if (runId is { } id) cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new RunLine(r.GetInt64(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2),
            r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetString(4));
    }

    /// <summary>The counts of the last prefilter entry present and the screening entry, and the run's spend; zeros when absent.</summary>
    internal static (ReportCounts Counts, decimal RunSpent) ParseCounts(string? countsJson)
    {
        var removedBy = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var calls = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var rules = new SortedDictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
        var open = 0;
        var spent = 0m;
        if (!string.IsNullOrWhiteSpace(countsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(countsJson);
                var root = doc.RootElement;
                JsonElement prefilter = default;
                var found = root.ValueKind == JsonValueKind.Object &&
                            (root.TryGetProperty(IngestRun.PrefilterAfterScreeningKey, out prefilter)
                             || root.TryGetProperty(IngestRun.PrefilterAfterLookupKey, out prefilter)
                             || root.TryGetProperty("prefilter", out prefilter));
                if (found && prefilter.ValueKind == JsonValueKind.Object)
                {
                    if (prefilter.TryGetProperty("openJobs", out var o) && o.TryGetInt32(out var n)) open = n;
                    if (prefilter.TryGetProperty("removedBy", out var by)) Ints(by, removedBy);
                    if (prefilter.TryGetProperty("ruleOutcomes", out var ro) && ro.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var rule in ro.EnumerateObject())
                        {
                            var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
                            Ints(rule.Value, kinds);
                            rules[rule.Name] = kinds;
                        }
                    }
                }
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(IngestRun.ScreeningCountsKey, out var screening)
                    && screening.ValueKind == JsonValueKind.Object)
                {
                    Ints(screening, calls);
                    if (screening.TryGetProperty("spentUsd", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetDecimal(out var d)) spent = d;
                }
            }
            catch (JsonException)
            {
                // A CountsJson that does not parse shows zeros.
            }
        }
        return (new ReportCounts(open, removedBy, calls, rules, 0, 0), spent);

        static void Ints(JsonElement e, IDictionary<string, int> into)
        {
            if (e.ValueKind != JsonValueKind.Object) return;
            foreach (var p in e.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var n)) into[p.Name] = n;
            }
        }
    }

    private static async Task<List<VerdictLine>> VerdictsAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = """
            SELECT v.JobId, v.State, v.Score, v.ScoreReasonsJson, v.PrefilterFlagsJson, v.OverrideFlagsJson, v.PrefilterRemovedBy,
                   v.OverrideState, v.RemovedBy, v.RemovedReason, j.Title, j.Company, j.Location, j.Url, j.PostedAt, j.FirstSeen,
                   j.AgeUnknown, CASE WHEN p.Status = 'ok' THEN 1 ELSE 0 END
            FROM Verdicts v JOIN Jobs j ON j.Id = v.JobId
            LEFT JOIN JobPay p ON p.JobId = j.Id
            WHERE j.Status = 'open'
            ORDER BY v.JobId;
            """;
        var list = new List<VerdictLine>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            list.Add(new VerdictLine(
                r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt32(2), S(3), S(4), S(5), S(6), S(7), S(8), S(9),
                r.GetString(10), r.GetString(11), S(12), r.GetString(13), r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14),
                r.GetFieldValue<DateTimeOffset>(15), r.GetBoolean(16), r.GetInt32(17) == 1));
        }
        return list;
    }

    /// <summary>The AI removals with their deciding quotes, split into ordinary and agency postings; each in rule order, then job Id.</summary>
    private static async Task<(List<AiRemoval> Removals, List<AiRemoval> Agency)> RemovalsAsync(
        SqlConnection conn, ScreeningInputs inputs, List<VerdictLine> removed,
        IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)> outcomes, CancellationToken ct)
    {
        var roleQuotes = await RoleQuotesAsync(conn, inputs, removed.Where(v => v.RemovedBy == "role").Select(v => v.JobId).ToList(), ct);

        // The candidate that decided each rule removal, and the fact row it came from.
        var deciding = new Dictionary<long, (RuleCandidate Candidate, long? Row)>();
        foreach (var v in removed.Where(v => v.RemovedBy != "role"))
        {
            if (!outcomes.TryGetValue(v.JobId, out var o)) continue;
            var c = o.Facts.Candidates.FirstOrDefault(c => c.Rule == v.RemovedBy && c.Reason == v.RemovedReason)
                    ?? o.Facts.Candidates.FirstOrDefault(c => c.Rule == v.RemovedBy);
            if (c is not null) deciding[v.JobId] = (c, o.Facts.FactRowId(c));
        }
        var factRows = await FactRowsAsync(conn, deciding.Values.Select(d => d.Row).OfType<long>().Distinct().ToList(), ct);

        var removals = new List<AiRemoval>();
        var agency = new List<AiRemoval>();
        foreach (var v in removed.OrderBy(v => RuleOrder(v.RemovedBy)).ThenBy(v => v.JobId))
        {
            string quote;
            if (v.RemovedBy == "role") quote = roleQuotes.GetValueOrDefault(v.JobId) ?? "";
            else if (deciding.TryGetValue(v.JobId, out var d))
            {
                var found = d.Row is { } row && factRows.TryGetValue(row, out var fact) ? fact : default;
                quote = QuoteFor(d.Candidate, found.Kind, found.Json);
            }
            else quote = "";
            var item = new AiRemoval(v.RemovedBy ?? "", v.Title, v.Company, v.RemovedReason ?? "", quote, v.Url);
            var employer = outcomes.TryGetValue(v.JobId, out var o) ? o.Facts.RankFacts.EmployerType : null;
            (employer is not null && AgencyTypes.Contains(employer, StringComparer.Ordinal) ? agency : removals).Add(item);
        }
        return (removals, agency);
    }

    /// <summary>
    /// The quote of a rule removal: the original quote of the candidate's fact row (<paramref name="factKind"/>,
    /// <paramref name="factJson"/>) at its key, else (an unknown key, a missing or unreadable row) the candidate's normalized quote.
    /// </summary>
    public static string QuoteFor(RuleCandidate c, string? factKind, string? factJson)
    {
        ArgumentNullException.ThrowIfNull(c);
        ScreenAAnswer? a = null;
        ScreenBAnswer? b = null;
        if (factJson is not null && factKind == ScreeningKinds.ScreenA && ScreenAAnswer.TryParse(factJson, out var pa)) a = pa;
        if (factJson is not null && factKind == ScreeningKinds.ScreenB && ScreenBAnswer.TryParse(factJson, out var pb)) b = pb;
        return FactQuotes.Of(a, b, c.CandidateKey) ?? c.Quote;
    }

    /// <summary>The quote of the latest <c>ok</c> role row of each job's current key (its description hash, the model, the prompt version).</summary>
    public static async Task<Dictionary<long, string>> RoleQuotesAsync(SqlConnection conn, ScreeningInputs inputs, IReadOnlyList<long> jobs, CancellationToken ct)
    {
        var quotes = new Dictionary<long, string>();
        if (jobs.Count == 0) return quotes;
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = $"""
            SELECT j.Id, role.ResultJson
            FROM Jobs j
            JOIN JobDescriptions d ON d.JobId = j.Id
            CROSS APPLY (
                SELECT TOP (1) s.ResultJson FROM Screenings s
                WHERE s.JobId = j.Id AND s.Kind = @role AND s.[Rule] IS NULL
                  AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                  AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @version AND s.State = @ok
                ORDER BY s.Id DESC) role
            WHERE j.Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@ids, ','));
            """;
        cmd.Parameters.Add("@role", SqlDbType.VarChar, 20).Value = ScreeningKinds.Role;
        cmd.Parameters.Add("@model", SqlDbType.VarChar, 50).Value = inputs.Model;
        cmd.Parameters.Add("@version", SqlDbType.VarChar, 30).Value = ScreeningKey.RolePromptVersion;
        cmd.Parameters.Add("@ok", SqlDbType.VarChar, 20).Value = ScreeningStates.Ok;
        cmd.Parameters.Add("@ids", SqlDbType.VarChar, -1).Value = string.Join(",", jobs.Select(j => j.ToString(CultureInfo.InvariantCulture)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (!r.IsDBNull(1) && RoleAnswer.TryParse(r.GetString(1), out var answer) && answer is not null) quotes[r.GetInt64(0)] = answer.Quote;
        }
        return quotes;
    }

    /// <summary>The kind and answer of each Screenings row in <paramref name="ids"/> that has an answer.</summary>
    public static async Task<Dictionary<long, (string Kind, string Json)>> FactRowsAsync(SqlConnection conn, IReadOnlyList<long> ids, CancellationToken ct)
    {
        var rows = new Dictionary<long, (string, string)>();
        if (ids.Count == 0) return rows;
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = """
            SELECT Id, Kind, ResultJson FROM Screenings
            WHERE ResultJson IS NOT NULL AND Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@ids, ','));
            """;
        cmd.Parameters.Add("@ids", SqlDbType.VarChar, -1).Value = string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) rows[r.GetInt64(0)] = (r.GetString(1), r.GetString(2));
        return rows;
    }

    private static async Task<decimal> SpentSinceAsync(SqlConnection conn, DateTimeOffset since, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT ISNULL(SUM(CostUsd), 0) FROM Screenings WHERE CreatedAt >= @since AND CostUsd IS NOT NULL)
                 + (SELECT ISNULL(SUM(CostUsd), 0) FROM EvalSpend WHERE CreatedAt >= @since);
            """;
        cmd.Parameters.Add("@since", SqlDbType.DateTimeOffset).Value = since;
        return Convert.ToDecimal(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>Stack hit names, agent class, employer type and whether a salary is published.</summary>
    private static List<string> KeyFacts(FactsOutcome? facts, bool salaryPublished)
    {
        var list = new List<string>();
        var f = facts?.RankFacts ?? RankFacts.None;
        if (facts is { StackHits.Count: > 0 }) list.Add("stack: " + string.Join(", ", facts.StackHits.Select(h => h.Name)));
        if (f.AgentClass is { } agent) list.Add("agent: " + agent.Replace('_', ' '));
        if (f.EmployerType is { } employer) list.Add("employer: " + employer.Replace('_', ' '));
        list.Add("salary published: " + (salaryPublished ? "yes" : "no"));
        return list;
    }

    /// <summary>The prefilter flags, then the AI flags, each once.</summary>
    private static List<string> Flags(VerdictLine v) =>
        [.. ReadStrings(v.PrefilterFlagsJson).Concat(ReadStrings(v.OverrideFlagsJson)).Distinct(StringComparer.Ordinal)];

    private static IReadOnlyList<string> ReadStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string?>>(json)?.OfType<string>().ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static int RuleOrder(string? rule)
    {
        if (rule == "role") return -1;
        for (var i = 0; i < PruneRules.All.Count; i++)
        {
            if (string.Equals(PruneRules.All[i], rule, StringComparison.Ordinal)) return i;
        }
        return int.MaxValue;
    }
}
