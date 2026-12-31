using System.Data;
using System.Globalization;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Ingest;
using JobRadar.Ingest.Reporting;
using Microsoft.Data.SqlClient;

namespace JobRadar.Screening.Eval;

/// <summary>What an eval run produced: one outcome per case, the money spent and notes for the report.</summary>
public sealed record EvalRunResult(IReadOnlyList<EvalOutcome> Outcomes, decimal SpentUsd, IReadOnlyList<string> Notes);

/// <summary>The dry-run price of an eval: cases, linked cases, those that need no call, calls, expected and at-most cost.</summary>
public sealed record EvalEstimate(int Cases, int Linked, int Free, int Calls, decimal Expected, decimal AtMost);

/// <summary>
/// Runs an eval over both paths: a case linked to an open job with usable text is screened by the live service with
/// an explicit job set and every pass (stored rows reused, the budget applied), then decided by
/// <see cref="AiVerdicts.DecideAsync"/>; every other case goes through <see cref="EvalPipeline"/> in memory. One cap of
/// <c>maxUsd</c> covers both: the in-memory part gets what the linked part left, within the daily and monthly budget, and
/// its spend is recorded in <c>EvalSpend</c> so the budget counts it. A linked job that is closed or has no
/// usable text falls back to the line's own text, with a note. The caller holds the run lock when any case is linked.
/// </summary>
public static class EvalRunner
{
    /// <summary>The <c>EvalSpend.Command</c> of the in-memory calls.</summary>
    public const string EvalSpendCommand = "eval screen";

    public static async Task<EvalRunResult> RunAsync(
        string connectionString, IReadOnlyList<EvalCase> cases, IScreeningModel model, Profile profile, ScreeningOptions options, decimal maxUsd,
        EvalCache? cache, TimeProvider time, CancellationToken ct, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);
        if (!ModelPricing.TryGet(options.Model, out _)) throw new ArgumentException(ModelPricing.UnpricedMessage(options.Model), nameof(options));
        var usable = await UsableJobsAsync(connectionString, cases, ct);
        var notes = FallbackNotes(cases, usable);
        var linked = cases.Where(c => c.JobId is { } id && usable.Contains(id)).ToList();
        var outcomes = new Dictionary<string, EvalOutcome>(StringComparer.Ordinal);
        var spent = 0m;

        if (linked.Count > 0)
        {
            var ids = linked.Select(c => c.JobId!.Value).Distinct().ToList();
            var before = await MaxScreeningIdAsync(connectionString, ct);
            var screening = await new ScreeningService(connectionString, model, options, time, delay)
                .RunAsync(profile, null, new ScreeningLimits(maxUsd, null, ScreeningPasses.All, OnlyJobs: ids), ct);
            spent += screening.SpentUsd;
            foreach (var o in await DecideLinkedAsync(connectionString, linked, profile, options, before, ct)) outcomes[o.CaseId] = o;
        }

        var inMemory = cases.Where(c => !outcomes.ContainsKey(c.Id)).ToList();
        if (inMemory.Count > 0)
        {
            // The in-memory calls leave no Screenings row: they get what the cap and the budget leave after the linked part,
            // and what they spend is recorded in EvalSpend, also when the run throws, so the budget counts it.
            var (left, _) = await SpendBudget.CapAsync(connectionString, Math.Max(0m, maxUsd - spent), options, time.GetUtcNow(), ct);
            var cap = new SpendCap(left);
            try
            {
                foreach (var c in inMemory) outcomes[c.Id] = await EvalPipeline.RunAsync(c, model, profile, options, cap, cache, ct, delay);
            }
            finally
            {
                await SpendBudget.RecordEvalAsync(connectionString, EvalSpendCommand, cap.Spent, time.GetUtcNow(), CancellationToken.None);
            }
            spent += cap.Spent;
        }
        return new EvalRunResult([.. cases.Select(c => outcomes[c.Id])], spent, notes);
    }

    /// <summary>The dry-run price: no call, no write.</summary>
    public static async Task<EvalEstimate> PriceAsync(
        string connectionString, IReadOnlyList<EvalCase> cases, Profile profile, ScreeningOptions options, EvalCache? cache, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);
        if (!ModelPricing.TryGet(options.Model, out var prices)) throw new ArgumentException(ModelPricing.UnpricedMessage(options.Model), nameof(options));
        var usable = await UsableJobsAsync(connectionString, cases, ct);
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var costs = await EvalPricing.ExpectedCostsAsync(conn, options.Model, ct);
        var decided = usable.Count == 0
            ? new Dictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)>()
            : await AiVerdicts.DecideAsync(conn, null, profile, new ScreeningInputs(options.Model, options.MaxAttempts), ct);
        var active = profile.Prune.Rules.Count;
        // A linked case is priced from the job's stored text, as it will be screened, not from its label line.
        var linkedIds = cases.Select(c => c.JobId).OfType<long>().Where(id => usable.Contains(id) && decided.ContainsKey(id)).Distinct().ToList();
        var stored = linkedIds.Count == 0 ? new Dictionary<long, PostingFields>() : await PrefilterAudit.FieldsAsync(conn, linkedIds, ct);

        var needs = new List<CaseNeeds>();
        var worst = new List<decimal>();
        var linked = 0;
        foreach (var c in cases)
        {
            var isLinked = c.JobId is { } id && usable.Contains(id) && decided.ContainsKey(id);
            CaseNeeds n;
            if (isLinked)
            {
                linked++;
                n = LinkedNeeds(decided[c.JobId!.Value], active);
            }
            else n = InMemoryNeeds(c, profile, options, cache, active);
            needs.Add(n);
            var fields = isLinked && stored.TryGetValue(c.JobId!.Value, out var f) ? f : c.Fields;
            worst.Add(WorstCase(fields, n, profile, options, prices));
        }
        var (expected, _, calls) = EvalPricing.Estimate(needs, costs, _ => 0m);
        var atMost = worst.Sum();
        return new EvalEstimate(cases.Count, linked, needs.Count(n => n.Free), calls, expected, atMost);
    }

    private static CaseNeeds LinkedNeeds((RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules) o, int activeRules)
    {
        var role = o.Role.Kind == RoleOutcomeKind.NeedsRoleCheck;
        var verify = role || o.Role.Kind == RoleOutcomeKind.NeedsVerifier;
        var getsFacts = role || verify || o.Role.Kind is RoleOutcomeKind.Pass or RoleOutcomeKind.FlaggedUnsure;
        var a = getsFacts && o.Facts.A == FactKindState.Missing;
        var b = getsFacts && o.Facts.B == FactKindState.Missing;
        var pending = o.Rules.Count(r => r.Kind == RuleOutcomeKind.Pending);
        var possible = a || b ? activeRules : pending;
        return role || verify || a || b || pending > 0 ? new CaseNeeds(role, verify, a, b, pending, possible) : CaseNeeds.None;
    }

    private static CaseNeeds InMemoryNeeds(EvalCase c, Profile profile, ScreeningOptions options, EvalCache? cache, int activeRules)
    {
        var evidence = ScreeningRequests.Evidence(c.Fields);
        bool Missing(string kind, string? rule, string version) =>
            cache is null || !cache.TryGet(EvalCache.Key(kind, rule, options.Model, version, evidence), out _);
        var role = Missing(Data.Entities.ScreeningKinds.Role, null, ScreeningKey.RolePromptVersion);
        var verify = Missing(Data.Entities.ScreeningKinds.Verify, "role", ScreeningKey.RoleVerifyPromptVersion);
        var a = Missing(Data.Entities.ScreeningKinds.ScreenA, null, ScreeningKey.ScreenAPromptVersion);
        var b = Missing(Data.Entities.ScreeningKinds.ScreenB, null, ScreeningKey.ScreenBPromptVersion(profile.Stack));
        return role || a || b ? new CaseNeeds(role, verify, a, b, 0, activeRules) : CaseNeeds.None;
    }

    /// <summary>The worst-case price of every call the case could still need.</summary>
    private static decimal WorstCase(PostingFields f, CaseNeeds n, Profile profile, ScreeningOptions options, ModelPrices prices)
    {
        if (n.Free) return 0m;
        var total = 0m;
        if (n.Role) total += ModelPricing.WorstCase(prices, ScreeningRequests.Role(f, options));
        if (n.RoleVerify) total += ModelPricing.WorstCase(prices, ScreeningRequests.Verify(f, options));
        if (n.A) total += ModelPricing.WorstCase(prices, ScreeningRequests.ScreenA(f, options));
        if (n.B) total += ModelPricing.WorstCase(prices, ScreeningRequests.ScreenB(f, profile.Stack, options));
        if (n.PossibleRuleChecks > 0)
        {
            var rules = (profile.Prune.Rules.Count > 0 ? profile.Prune.Rules : PruneRules.All)
                .Where(r => PruneRules.Checked.Contains(r, StringComparer.Ordinal)).ToList();
            if (rules.Count > 0) total += n.PossibleRuleChecks * rules.Max(r => ModelPricing.WorstCase(prices, ScreeningRequests.RuleVerify(r, f, options)));
        }
        return total;
    }

    /// <summary>The ids among the cases' <c>jobId</c>s of open jobs with usable stored text.</summary>
    private static async Task<HashSet<long>> UsableJobsAsync(string connectionString, IReadOnlyList<EvalCase> cases, CancellationToken ct)
    {
        var ids = cases.Select(c => c.JobId).OfType<long>().Distinct().ToList();
        var usable = new HashSet<long>();
        if (ids.Count == 0) return usable;
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT j.Id FROM Jobs j JOIN JobDescriptions d ON d.JobId = j.Id
            WHERE j.Status = 'open' AND d.FetchFailed = 0 AND d.Compressed IS NOT NULL AND d.DescriptionHash IS NOT NULL
              AND j.Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@ids, ','));
            """;
        cmd.Parameters.Add("@ids", SqlDbType.VarChar, -1).Value = string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) usable.Add(r.GetInt64(0));
        return usable;
    }

    private static List<string> FallbackNotes(IReadOnlyList<EvalCase> cases, HashSet<long> usable) =>
    [
        .. cases.Where(c => c.JobId is { } id && !usable.Contains(id)).Select(c => string.Create(CultureInfo.InvariantCulture,
            $"case {c.Id}: job {c.JobId} is closed, missing or has no usable text, so the line's own text was used")),
    ];

    private static async Task<long> MaxScreeningIdAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ISNULL(MAX(Id), 0) FROM Screenings;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>Each linked case decided as live from its stored rows, with its prefilter removal and where its answers came from.</summary>
    private static async Task<List<EvalOutcome>> DecideLinkedAsync(
        string connectionString, IReadOnlyList<EvalCase> linked, Profile profile, ScreeningOptions options, long rowsBefore, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var inputs = new ScreeningInputs(options.Model, options.MaxAttempts);
        var decided = await AiVerdicts.DecideAsync(conn, null, profile, inputs, ct);
        var ids = linked.Select(c => c.JobId!.Value).Distinct().ToList();
        var roleQuotes = await ReportReader.RoleQuotesAsync(conn, inputs, ids, ct);
        var factRows = await ReportReader.FactRowsAsync(conn,
            [.. ids.Where(decided.ContainsKey).SelectMany(id => new[] { decided[id].Facts.AId, decided[id].Facts.BId }).OfType<long>()], ct);

        var prefilter = new Dictionary<long, string?>();
        var rowCounts = new Dictionary<long, (int Old, int New)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT j.Id, v.PrefilterRemovedBy,
                       (SELECT COUNT(*) FROM Screenings s WHERE s.JobId = j.Id AND s.Id <= @before),
                       (SELECT COUNT(*) FROM Screenings s WHERE s.JobId = j.Id AND s.Id > @before)
                FROM Jobs j LEFT JOIN Verdicts v ON v.JobId = j.Id
                WHERE j.Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@ids, ','));
                """;
            cmd.Parameters.Add("@before", SqlDbType.BigInt).Value = rowsBefore;
            cmd.Parameters.Add("@ids", SqlDbType.VarChar, -1).Value = string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                prefilter[r.GetInt64(0)] = r.IsDBNull(1) ? null : r.GetString(1);
                rowCounts[r.GetInt64(0)] = (r.GetInt32(2), r.GetInt32(3));
            }
        }

        var outcomes = new List<EvalOutcome>();
        foreach (var c in linked)
        {
            var id = c.JobId!.Value;
            var (old, fresh) = rowCounts.GetValueOrDefault(id);
            var source = fresh == 0 ? "stored" : old == 0 ? "called" : "mixed";
            var removedBy = prefilter.GetValueOrDefault(id);
            if (!decided.TryGetValue(id, out var o))
            {
                outcomes.Add(EvalOutcome.Unchecked(c.Id, source, removedBy, "job not decided"));
                continue;
            }
            string? QuoteOf(RuleCandidate x)
            {
                var found = o.Facts.FactRowId(x) is { } row && factRows.TryGetValue(row, out var fact) ? fact : default;
                return ReportReader.QuoteFor(x, found.Kind, found.Json);
            }
            outcomes.Add(EvalOutcome.From(c.Id, o.Role, o.Facts, o.Rules, source, removedBy, roleQuotes.GetValueOrDefault(id), QuoteOf, profile.Prune.Rules));
        }
        return outcomes;
    }
}
