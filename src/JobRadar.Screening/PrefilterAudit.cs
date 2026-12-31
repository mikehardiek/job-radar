using System.Data;
using System.Globalization;
using JobRadar.Core.Profiles;
using JobRadar.Core.Reporting;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Ingest;
using Microsoft.Data.SqlClient;

namespace JobRadar.Screening;

/// <summary>What one audit run did: the jobs drawn, per reason, the money spent and the drawn jobs the screening found without text.</summary>
public sealed record AuditRunResult(int Sampled, IReadOnlyDictionary<string, int> ByReason, decimal SpentUsd, int NoDescription, int Retried = 0);

/// <summary>
/// The prefilter audit: a small, deterministic sample of prefilter-removed open jobs is screened through the live
/// service with an explicit job set (ordinary <c>Screenings</c> rows, reusable later), and the AI's decision is compared
/// with the prefilter's, live, per reason. Membership is recorded in <c>PrefilterAudits</c>. The audit never changes a
/// verdict: a prefilter removal still wins. The caller holds the run lock.
/// </summary>
public static class PrefilterAudit
{
    /// <summary>The audited reasons in round-robin order.</summary>
    public static IReadOnlyList<string> Reasons => AuditOutcome.Reasons;

    /// <summary>The AI rule that judges an audited reason.</summary>
    public static string RuleFor(string reason) => AuditOutcome.RuleFor(reason) ?? throw new ArgumentException($"'{reason}' is not an audited reason", nameof(reason));

    /// <summary>Days of <c>SampledAt</c> the rates cover.</summary>
    public const int RateDays = 30;

    /// <summary>A reason whose lower bound is above this is marked <c>check this step</c>.</summary>
    public const double CheckThreshold = 0.05;

    private const string Newest = "CASE WHEN j.PostedAt IS NULL THEN 1 ELSE 0 END, j.PostedAt DESC, j.FirstSeen DESC, j.Id";

    /// <summary>
    /// Up to <paramref name="size"/> open jobs whose prefilter removal is an audited reason, with usable text and not audited
    /// before: newest first within each reason, taken round-robin over <see cref="Reasons"/> in order. Reads only.
    /// </summary>
    public static async Task<IReadOnlyList<(long JobId, string RemovedBy)>> SampleAsync(SqlConnection conn, int size, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conn);
        var byReason = Reasons.ToDictionary(r => r, _ => new Queue<long>(), StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
            cmd.CommandText = $"""
                SELECT j.Id, v.PrefilterRemovedBy FROM Jobs j
                JOIN Verdicts v ON v.JobId = j.Id
                JOIN JobDescriptions d ON d.JobId = j.Id
                WHERE j.Status = 'open' AND d.Compressed IS NOT NULL AND {JobRadar.Ingest.AiVerdicts.UsableDescription}
                  AND v.PrefilterRemovedBy COLLATE {JobRadarDbContext.BinaryCollation} IN ({string.Join(", ", Reasons.Select(r => $"'{r}'"))})
                  AND NOT EXISTS (SELECT 1 FROM PrefilterAudits a WHERE a.JobId = j.Id)
                ORDER BY {Newest};
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) byReason[r.GetString(1)].Enqueue(r.GetInt64(0));
        }
        var sample = new List<(long, string)>();
        while (sample.Count < size && byReason.Values.Any(q => q.Count > 0))
        {
            foreach (var reason in Reasons)
            {
                if (sample.Count >= size) break;
                if (byReason[reason].TryDequeue(out var id)) sample.Add((id, reason));
            }
        }
        return sample;
    }

    /// <summary>
    /// The open jobs audited in the last <see cref="RateDays"/> days before <paramref name="now"/> whose outcome is still
    /// cannot tell (an earlier audit's cap or budget ran out before their calls). Reads only.
    /// </summary>
    public static async Task<IReadOnlyList<long>> UndecidedAsync(
        SqlConnection conn, Profile profile, ScreeningInputs inputs, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentNullException.ThrowIfNull(profile);
        var rows = new List<(long JobId, string RemovedBy)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT a.JobId, a.RemovedBy FROM PrefilterAudits a JOIN Jobs j ON j.Id = a.JobId
                WHERE j.Status = 'open' AND a.SampledAt >= @since ORDER BY a.Id;
                """;
            cmd.Parameters.Add("@since", SqlDbType.DateTimeOffset).Value = now.AddDays(-RateDays);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetInt64(0), r.GetString(1)));
        }
        if (rows.Count == 0) return [];
        var decided = await AiVerdicts.DecideAsync(conn, null, profile, inputs, ct);
        return [.. rows.Where(x => !decided.TryGetValue(x.JobId, out var o)
                || AuditOutcome.Of(x.RemovedBy, o.Role, o.Facts, o.Rules, profile.Prune) == AuditOutcome.CannotTell)
            .Select(x => x.JobId).Distinct()];
    }

    /// <summary>
    /// Draws the sample, records its membership, and screens it, together with the audited jobs still undecided from the
    /// rate window (<see cref="UndecidedAsync"/>), with every pass under <paramref name="maxUsd"/> and the budget. When the
    /// cap or the budget leaves nothing, nothing is drawn or recorded. Returns the counts.
    /// </summary>
    public static async Task<AuditRunResult> RunAsync(
        string connectionString, IScreeningModel model, ScreeningOptions options, Profile profile, long? runId, int sampleSize, decimal maxUsd,
        TimeProvider time, CancellationToken ct, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        var empty = new AuditRunResult(0, new SortedDictionary<string, int>(StringComparer.Ordinal), 0m, 0);
        // A cap of zero would record jobs with no calls; the service reads the budget again under the same lock.
        var (cap, _) = await SpendBudget.CapAsync(connectionString, maxUsd, options, time.GetUtcNow(), ct);
        if (cap <= 0m) return empty;
        IReadOnlyList<(long JobId, string RemovedBy)> sample;
        IReadOnlyList<long> retry;
        await using (var conn = new SqlConnection(connectionString))
        {
            await conn.OpenAsync(ct);
            var now = time.GetUtcNow();
            retry = await UndecidedAsync(conn, profile, new ScreeningInputs(options.Model, options.MaxAttempts), now, ct);
            sample = await SampleAsync(conn, sampleSize, ct);
            foreach (var (jobId, removedBy) in sample)
            {
                await using var insert = conn.CreateCommand();
                insert.CommandText = "INSERT INTO PrefilterAudits (JobId, RunId, RemovedBy, SampledAt) VALUES (@job, @run, @by, @at);";
                insert.Parameters.Add("@job", SqlDbType.BigInt).Value = jobId;
                insert.Parameters.Add("@run", SqlDbType.BigInt).Value = (object?)runId ?? DBNull.Value;
                insert.Parameters.Add("@by", SqlDbType.VarChar, 20).Value = removedBy;
                insert.Parameters.Add("@at", SqlDbType.DateTimeOffset).Value = now;
                await insert.ExecuteNonQueryAsync(ct);
            }
        }
        var byReason = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, reason) in sample) byReason[reason] = byReason.GetValueOrDefault(reason) + 1;
        if (sample.Count == 0 && retry.Count == 0) return empty;

        var result = await new ScreeningService(connectionString, model, options, time, delay)
            .RunAsync(profile, runId, new ScreeningLimits(maxUsd, null, ScreeningPasses.All, OnlyJobs: [.. retry, .. sample.Select(s => s.JobId)]), ct);
        return new AuditRunResult(sample.Count, byReason, result.SpentUsd, result.NoDescription, retry.Count);
    }

    /// <summary>
    /// The rate of each audited reason with rows sampled in the last <see cref="RateDays"/> days before
    /// <paramref name="snapshotNow"/> (every row when null): wrong over confirmed plus wrong with the Wilson interval,
    /// cannot tell beside it, outcomes computed live from <see cref="AiVerdicts.DecideAsync"/> (free). A job no longer open
    /// with usable text cannot tell.
    /// </summary>
    public static async Task<IReadOnlyList<AuditRate>> RatesAsync(
        SqlConnection conn, Profile profile, ScreeningInputs inputs, DateTimeOffset? snapshotNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentNullException.ThrowIfNull(profile);
        var rows = new List<(long JobId, string RemovedBy)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT JobId, RemovedBy FROM PrefilterAudits WHERE @since IS NULL OR SampledAt >= @since ORDER BY Id;";
            cmd.Parameters.Add("@since", SqlDbType.DateTimeOffset).Value = snapshotNow is { } now ? now.AddDays(-RateDays) : DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetInt64(0), r.GetString(1)));
        }
        if (rows.Count == 0) return [];
        var decided = await AiVerdicts.DecideAsync(conn, null, profile, inputs, ct);
        var rates = new List<AuditRate>();
        foreach (var reason in Reasons)
        {
            var outcomes = rows.Where(x => x.RemovedBy == reason)
                .Select(x => decided.TryGetValue(x.JobId, out var o) ? AuditOutcome.Of(reason, o.Role, o.Facts, o.Rules, profile.Prune) : AuditOutcome.CannotTell)
                .ToList();
            if (outcomes.Count == 0) continue;
            var wrong = outcomes.Count(o => o == AuditOutcome.Wrong);
            var n = wrong + outcomes.Count(o => o == AuditOutcome.Confirmed);
            var (rate, low, high) = RateInterval.Wilson(wrong, n);
            rates.Add(new AuditRate(reason, n, wrong, outcomes.Count(o => o == AuditOutcome.CannotTell), rate, low, high,
                !double.IsNaN(low) && low > CheckThreshold));
        }
        return rates;
    }

    /// <summary>The posting fields of each job in <paramref name="ids"/> with usable text, for pricing a dry run.</summary>
    public static async Task<Dictionary<long, PostingFields>> FieldsAsync(SqlConnection conn, IReadOnlyList<long> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conn);
        var fields = new Dictionary<long, PostingFields>();
        if (ids.Count == 0) return fields;
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = $"""
            SELECT j.Id, d.Compressed, {PostingFieldsReader.Columns}
            FROM Jobs j
            JOIN JobDescriptions d ON d.JobId = j.Id
            {PostingFieldsReader.WorkdayJoin}
            WHERE d.Compressed IS NOT NULL AND j.Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@ids, ','));
            """;
        cmd.Parameters.Add("@ids", SqlDbType.VarChar, -1).Value = string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string text;
            try { text = DescriptionCompression.Decompress((byte[])r.GetValue(1)); }
            catch (Exception e) when (e is InvalidDataException or IOException) { continue; }
            fields[r.GetInt64(0)] = PostingFieldsReader.Read(r, 2, text);
        }
        return fields;
    }
}
