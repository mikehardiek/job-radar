using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest.Listings;

/// <param name="Selected">Checkable jobs the selection returned (at most the run's maximum).</param>
/// <param name="Unknown">Checked jobs whose answer was an error, timeout, unexpected status or unreadable body: nothing stored.</param>
/// <param name="NotCheckable">Due jobs with no checker for their source, or whose URL the checker cannot read. Not capped.</param>
/// <param name="Skipped">Selected jobs not checked because their host stopped or the time budget ran out.</param>
/// <param name="StoppedHosts">Hosts stopped for this run (429, or three 403/5xx/timeout/network errors in a row), sorted.</param>
public sealed record ListingCheckResult(
    int Selected, int Listed, int Gone, int Unknown, int NotCheckable, int Skipped, IReadOnlyList<string> StoppedHosts, bool TimeBudgetHit)
{
    /// <summary>Jobs a request was made for (or answered from a response already fetched this run).</summary>
    public int Checked => Listed + Gone + Unknown;

    /// <summary>The one-line summary <c>listings check</c> prints.</summary>
    public string Summary => string.Create(CultureInfo.InvariantCulture,
        $"listings check: {Checked} checked, {Listed} listed, {Gone} taken down, {Unknown} unknown, {NotCheckable} not checkable")
        + (Skipped > 0 ? string.Create(CultureInfo.InvariantCulture, $", {Skipped} skipped") : "")
        + (StoppedHosts.Count > 0 ? $", stopped hosts: {string.Join(", ", StoppedHosts)}" : "")
        + (TimeBudgetHit ? ", time budget reached" : "");
}

/// <summary>
/// Checks whether the sources still list the jobs the user would see: open jobs in the inbox (including those a
/// previous check hid) or marked interested, whose latest check is missing or older than <see cref="RecheckAfter"/>,
/// best scored first. Each job goes to the checker of its <c>Jobs.AtsType</c>; jobs without one are counted as not
/// checkable. The latest definite answer per job is upserted into <c>ListingChecks</c>; an unknown answer stores nothing.
/// Polite like the Workday lookup (it reuses <see cref="WorkdayLookupOptions"/>): at most
/// <see cref="WorkdayLookupOptions.MaxParallelHosts"/> hosts at once, one request at a time per host,
/// <see cref="WorkdayLookupOptions.PerHostDelayMs"/> between two, a host stopped after a 429 or three errors in a row, and
/// no new request after <see cref="WorkdayLookupOptions.TimeBudgetMinutes"/>. Jobs.Status is never touched: ingest owns
/// it. The caller holds the run lock.
/// </summary>
public sealed class ListingCheckService(
    string connectionString,
    HttpMessageHandler handler,
    WorkdayLookupOptions options,
    TimeProvider clock,
    IReadOnlyList<IListingChecker> checkers,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    /// <summary>Jobs checked per run at most, and the default of <c>listings check --max</c>.</summary>
    public const int DefaultMaxPerRun = 2000;

    /// <summary>A job is checked again once its latest check is older than this.</summary>
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromHours(20);

    private const int StopAfterConsecutive = 3;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
    private readonly Dictionary<string, IListingChecker> _byAts = checkers.ToDictionary(c => c.AtsType, StringComparer.Ordinal);

    private sealed record Candidate(ListingJob Job, IListingChecker Checker, ListingTarget Target);

    public async Task<ListingCheckResult> RunAsync(int maxJobs, CancellationToken ct)
    {
        if (maxJobs <= 0) return new ListingCheckResult(0, 0, 0, 0, 0, 0, [], false);
        var start = clock.GetUtcNow();
        var due = await SelectAsync(start, ct);

        var candidates = new List<Candidate>();
        var notCheckable = 0;
        foreach (var job in due)
        {
            if (_byAts.TryGetValue(job.AtsType, out var checker) && checker.TargetOf(job) is { } target)
            {
                if (candidates.Count < maxJobs) candidates.Add(new Candidate(job, checker, target));
            }
            else notCheckable++;
        }

        // Group by host in selection order (best first within each host).
        var hosts = candidates.GroupBy(c => c.Target.Host, StringComparer.OrdinalIgnoreCase).Select(g => g.ToList()).ToList();
        var budget = TimeSpan.FromMinutes(options.TimeBudgetMinutes);
        int listed = 0, gone = 0, unknown = 0, budgetHit = 0;
        var stopped = new ConcurrentBag<string>();
        using var http = new ListingHttp(handler, options);
        using var gate = new SemaphoreSlim(Math.Max(1, options.MaxParallelHosts));

        async Task RunHostAsync(List<Candidate> jobs)
        {
            await gate.WaitAsync(ct);
            try
            {
                var consecutive = 0;
                var sent = false;
                foreach (var c in jobs)
                {
                    if (Volatile.Read(ref budgetHit) == 1) return;
                    if (sent && options.PerHostDelayMs > 0) await _delay(TimeSpan.FromMilliseconds(options.PerHostDelayMs), ct);
                    if (clock.GetUtcNow() - start >= budget)
                    {
                        Interlocked.Exchange(ref budgetHit, 1);
                        return;
                    }

                    var probe = await c.Checker.CheckAsync(c.Target, http, ct);
                    sent = !probe.Cached;
                    switch (probe.State)
                    {
                        case ListingState.Listed:
                            Interlocked.Increment(ref listed);
                            await StoreAsync(c.Job.JobId, true, probe.HttpStatus, ct);
                            if (probe.Html is { } html) await StoreFormatAsync(c.Job.JobId, html, ct);
                            break;
                        case ListingState.NotListed:
                            Interlocked.Increment(ref gone);
                            await StoreAsync(c.Job.JobId, false, probe.HttpStatus, ct);
                            break;
                        default:
                            Interlocked.Increment(ref unknown);
                            break;
                    }

                    if (probe.Cached) continue;
                    if (probe.Kind == ListingHttpKind.RateLimited)
                    {
                        stopped.Add(c.Target.Host);
                        return;
                    }
                    consecutive = probe.Kind == ListingHttpKind.Blocked ? consecutive + 1 : 0;
                    if (consecutive >= StopAfterConsecutive)
                    {
                        stopped.Add(c.Target.Host);
                        return;
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }

        await Task.WhenAll(hosts.Select(RunHostAsync));
        var done = listed + gone + unknown;
        return new ListingCheckResult(candidates.Count, listed, gone, unknown, notCheckable, candidates.Count - done,
            [.. stopped.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)], budgetHit == 1);
    }

    // ------------------------------------------------------------------ selection

    private async Task<List<ListingJob>> SelectAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = $"""
            SELECT j.Id, j.AtsType, j.AtsId, j.Url, j.Tenant
            FROM Jobs j
            LEFT JOIN Verdicts v ON v.JobId = j.Id
            LEFT JOIN JobDescriptions d ON d.JobId = j.Id
            LEFT JOIN ListingChecks lc ON lc.JobId = j.Id
            WHERE j.Status = 'open'
              AND (lc.JobId IS NULL OR lc.CheckedAt < @due)
              AND (({InboxMembership.Kept}) OR ({InboxMembership.Interested}))
            ORDER BY CASE WHEN v.Score IS NULL THEN 1 ELSE 0 END, v.Score DESC, COALESCE(j.PostedAt, j.FirstSeen) DESC, j.Id;
            """;
        cmd.Parameters.Add("@due", SqlDbType.DateTimeOffset).Value = now - RecheckAfter;
        cmd.Parameters.Add("@interested", SqlDbType.VarChar, 10).Value = JobActionKinds.Interested;

        var list = new List<ListingJob>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new ListingJob(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }

    // ------------------------------------------------------------------ writes

    /// <summary>Upserts the job's latest check. A job deleted since selection is skipped.</summary>
    private async Task StoreAsync(long jobId, bool listed, int? httpStatus, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE ListingChecks SET Listed = @listed, CheckedAt = @at, HttpStatus = @status WHERE JobId = @id;
            IF @@ROWCOUNT = 0
                INSERT INTO ListingChecks (JobId, Listed, CheckedAt, HttpStatus)
                SELECT @id, @listed, @at, @status WHERE EXISTS (SELECT 1 FROM Jobs WHERE Id = @id);
            """;
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = jobId;
        cmd.Parameters.Add("@listed", SqlDbType.Bit).Value = listed;
        cmd.Parameters.Add("@at", SqlDbType.DateTimeOffset).Value = clock.GetUtcNow();
        cmd.Parameters.Add("@status", SqlDbType.Int).Value = (object?)httpStatus ?? DBNull.Value;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Upserts the posting as its source formats it, with the job's description hash as it is now (the display shows it only
    /// while that hash is current). A job deleted since selection is skipped.
    /// </summary>
    private async Task StoreFormatAsync(long jobId, string html, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DECLARE @hash char(64) = (SELECT DescriptionHash FROM JobDescriptions WHERE JobId = @id);
            UPDATE PostingFormats SET Html = @html, DescriptionHash = @hash, FetchedAt = @at WHERE JobId = @id;
            IF @@ROWCOUNT = 0
                INSERT INTO PostingFormats (JobId, Html, DescriptionHash, FetchedAt)
                SELECT @id, @html, @hash, @at WHERE EXISTS (SELECT 1 FROM Jobs WHERE Id = @id);
            """;
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = jobId;
        cmd.Parameters.Add("@html", SqlDbType.NVarChar, -1).Value = html;
        cmd.Parameters.Add("@at", SqlDbType.DateTimeOffset).Value = clock.GetUtcNow();
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
