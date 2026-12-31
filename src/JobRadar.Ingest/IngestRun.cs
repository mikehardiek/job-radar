using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Core.Text;
using JobRadar.Core.Titles;
using JobRadar.Data;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using JobRadar.Data.Maintenance;
using JobRadar.Ingest.Listings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Ingest;

/// <param name="Trigger"><c>schedule</c> or <c>on_demand</c>.</param>
public sealed record RunRequest(string Trigger);

/// <summary>The exit code (Global Constraints), the outcome state, the Runs row written (if any), and a message for the console.</summary>
public sealed record RunOutcome(int ExitCode, string State, long? RunId, string? Message = null)
{
    /// <summary>The role check's error when the screening step or the pass after it failed; null otherwise.</summary>
    public string? ScreeningError { get; init; }
}

/// <summary>
/// The AI role check as a step of a run, so Ingest never references the screening project. Called under the run lock
/// with the run's id and the stored profile; returns counts to merge into the run's CountsJson. A step that fails after
/// it has counts (money may already be spent) throws <see cref="ScreeningStepException"/>, so the counts are still recorded.
/// </summary>
public delegate Task<IReadOnlyDictionary<string, object>> ScreeningStep(long runId, Profile profile, CancellationToken ct);

/// <summary>
/// The free recheck of stored screening checks, as a step so Ingest never references the screening project: it brings
/// stored fact and second-check rows of another check version up to date from their stored answers, with no model call,
/// and returns how many rows it updated. Called under the run lock before the transaction of every prefilter pass, so a
/// check-version bump never makes a read job look unread.
/// </summary>
public delegate Task<int> RecheckStep(Profile profile, CancellationToken ct);

/// <summary>
/// Writes the markdown report of run <c>runId</c>, as a step so Ingest never references the worker. Called last in a run,
/// under the run lock, after the final prefilter pass. A failure is recorded as <c>reportError</c> and never fails the run.
/// </summary>
public delegate Task ReportStep(long runId, Profile profile, CancellationToken ct);

/// <summary>
/// A failed <see cref="ScreeningStep"/> with the counts it reached: the run records them under <c>screening</c> and the
/// failure under <c>screeningError</c>. The message is the cause's message.
/// </summary>
public sealed class ScreeningStepException(IReadOnlyDictionary<string, object> counts, Exception inner) : Exception(inner.Message, inner)
{
    public IReadOnlyDictionary<string, object> Counts { get; } = counts;
}

/// <summary>
/// One <c>jobradar run</c>: check for a new snapshot, guard, lock, then three stages.
/// <list type="number">
/// <item><b>Check</b>: the manifest and slice HEADs; SQL only for the profile, the guard history and IngestStatus.</item>
/// <item><b>Guard</b> (<see cref="Guard"/>): already processed, stale, refused, or proceed.</item>
/// <item><b>Lock</b> (<see cref="RunLock"/>), abandoned-run cleanup, and the stale-norm check.</item>
/// <item><b>Stage A</b>, no transaction: remote reads, ingest filter, staging, early steps, description fetch, re-HEAD.</item>
/// <item><b>Stage B</b>, one transaction: merges, grouping, prefilter, the us-eng check, baselines, the Runs row.</item>
/// <item><b>Stage C</b>, after commit: the archive (retried by the next invocation on failure).</item>
/// <item><b>Workday lookup</b>, when a <see cref="WorkdayLookupService"/> is given: after stage C (and after an
/// on-demand prefilter-only pass), then one more prefilter pass when it fetched anything. It never fails the run.</item>
/// <item><b>Role check</b>, when a <see cref="ScreeningStep"/> is given: after the Workday lookup of a run that ingested
/// a new snapshot, then one more prefilter pass on stored data. It never fails the run.</item>
/// <item><b>Listing check</b>, when a <see cref="ListingCheckService"/> is given: after the role check of a run that
/// ingested a new snapshot, whether the sources still list the inbox and shortlist jobs. It never fails the run.</item>
/// </list>
/// Each step delegates to its component; this class only orders them and records the outcome. Every prefilter pass is
/// given <paramref name="screeningInputs"/> (the model and attempts of the <c>Screening</c> settings; null means
/// <see cref="ScreeningInputs.Default"/>), so the stored answers it applies are those of the configured model. When
/// <paramref name="recheck"/> is given, it runs before every prefilter pass, under the run lock and before the pass's
/// transaction opens.
/// </summary>
public sealed class IngestRun(
    IStapplySource src, IngestOptions o, string connection, IFileStore store, TimeProvider clock, WorkdayLookupService? lookup = null,
    ScreeningStep? screening = null, ScreeningInputs? screeningInputs = null, RecheckStep? recheck = null, ReportStep? report = null,
    ListingCheckService? listings = null)
{

    public const int ExitOk = 0;
    public const int ExitUsage = 1;
    public const int ExitUnexpected = 2;
    public const int ExitRefused = 3;

    public const int AbandonedAfterHours = 6;
    public const int FilterSampleSize = 50;

    public const string StateBusy = "busy";
    public const string StateStaleNorms = "stale_norms";
    public const string StateUsage = "usage";

    public const string BusyMessage = "another run is in progress";
    public const string StaleNormsMessage = "Stored normalized names are out of date; run `db renormalize` first.";
    public const string AbandonedError = "abandoned";
    public const string LookupDisabledMessage = "The Workday lookup is disabled (WorkdayLookup:Enabled is false).";

    /// <summary>CountsJson keys written by the Workday lookup step.</summary>
    public const string WorkdayLookupKey = "workdayLookup";
    public const string PrefilterAfterLookupKey = "prefilterAfterLookup";
    public const string WorkdayLookupErrorKey = "workdayLookupError";

    /// <summary>CountsJson keys written by the role check step.</summary>
    public const string ScreeningCountsKey = "screening";
    public const string PrefilterAfterScreeningKey = "prefilterAfterScreening";
    public const string ScreeningErrorKey = "screeningError";

    /// <summary>A key a <see cref="ScreeningStep"/> may return: the prefilter audit's counts, recorded at the top level of CountsJson.</summary>
    public const string AuditCountsKey = "audit";

    /// <summary>CountsJson keys written by the listing check step.</summary>
    public const string ListingCheckKey = "listingCheck";
    public const string ListingCheckErrorKey = "listingCheckError";

    /// <summary>CountsJson key written when the report step fails.</summary>
    public const string ReportErrorKey = "reportError";

    private readonly ScreeningInputs _screeningInputs = screeningInputs ?? ScreeningInputs.Default;

    /// <summary>The recheck before a prefilter pass: the caller holds the run lock and has no transaction open yet.</summary>
    private Task RecheckAsync(Profile profile, CancellationToken ct) => recheck is null ? Task.CompletedTask : recheck(profile, ct);

    /// <summary>The start of <see cref="Guard.CheckUsEngSlice"/>'s reason.</summary>
    private const string UsEngReasonPrefix = "us-eng";

    /// <summary>Test seam: called with a stage name at fault-injection points.</summary>
    internal Func<string, CancellationToken, Task>? Hook { get; init; }

    internal const string HookBeforeReHead = "before-rehead";
    internal const string HookAfterMerge = "after-merge";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly SliceReader _reader = new(src, o);

    /// <summary>What the check step saw: the manifest, the ingested sources it lists, and their HEADs.</summary>
    private sealed record Check(
        string ManifestJson,
        SnapshotManifest Manifest,
        IReadOnlyList<string> Sources,
        IReadOnlyList<string> Urls,
        IReadOnlyDictionary<string, SliceHead> Heads,
        IReadOnlyDictionary<string, string?> ETags,
        IReadOnlyList<string> Mismatched);

    /// <summary>What stage A hands to stages B and C.</summary>
    private sealed record StageA(
        List<StapplyRow> Survivors,
        IReadOnlyList<TenantStatusRow> TenantStatus,
        IReadOnlySet<string> ReadSources,
        IReadOnlySet<string> OkSources,
        IReadOnlyDictionary<string, string> Warned,
        IReadOnlyDictionary<(string Ats, string Key), string> StatusMap,
        IReadOnlyDictionary<(string Ats, string Key), long> Totals,
        IReadOnlySet<(string Ats, string AtsId)> FilteredButPresent,
        SortedDictionary<string, object> Counts,
        SortedDictionary<string, object> Samples,
        IReadOnlyList<SkippedRow> Skipped);

    private sealed class RunRefusedException(string reason) : Exception(reason);

    public async Task<RunOutcome> ExecuteAsync(RunRequest request, CancellationToken ct = default)
    {
        var trigger = request.Trigger;
        if (trigger is not (RunValues.TriggerSchedule or RunValues.TriggerOnDemand))
            return new(ExitUsage, StateUsage, null, $"Unknown trigger '{trigger}' (use schedule or on_demand).");

        Profile profile;
        try
        {
            profile = await LoadProfileAsync(ct) ?? throw new ProfileValidationException(["No profile is stored; run 'profile seed' first."]);
        }
        catch (ProfileValidationException ex)
        {
            return new(ExitUsage, StateUsage, null, string.Join(Environment.NewLine, ex.Errors));
        }

        // 1. Check for new data.
        Check check;
        try
        {
            check = await CheckAsync(profile, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await UpdateIngestStatusAsync(null, null, ct);
            var id = await InsertRunAsync(NewRun(trigger, null, RunValues.StateFailed, $"manifest: {ex.Message}"), ct);
            return new(ExitUnexpected, RunValues.StateFailed, id, $"Could not read the manifest: {ex.Message}");
        }
        await UpdateIngestStatusAsync(check.Manifest.GeneratedAt, null, ct);
        await RetryPendingArchivesAsync(check, profile, ct);
        if (check.Mismatched.Count > 0)
            return new(ExitOk, RunValues.StateNoNewSnapshot, null,
                $"Not yet published (size or HEAD mismatch): {string.Join(", ", check.Mismatched)}.");

        // 2. Guard.
        GuardHistory history;
        await using (var db = Context())
            history = await GuardService.LoadHistoryAsync(db, ct);
        var verdict = Guard.Evaluate(new GuardInput(
            check.Manifest, check.ETags, profile.Ingest.Sources, history, clock.GetUtcNow(), o.StaleSnapshotHours));

        switch (verdict)
        {
            case GuardResult.NoNewSnapshot:
                return new(ExitOk, RunValues.StateNoNewSnapshot, null);
            case GuardResult.AlreadyProcessed when trigger == RunValues.TriggerSchedule:
                return new(ExitOk, RunValues.StateAlreadyProcessed, null, "Snapshot already processed.");
            case GuardResult.StaleFailure stale:
            {
                var reason = $"stale snapshot: generated_at {stale.GeneratedAt:u} is more than {o.StaleSnapshotHours} hours old";
                var id = await InsertRunAsync(NewRun(trigger, check, RunValues.StateFailed, reason), ct);
                await UpdateIngestStatusAsync(check.Manifest.GeneratedAt, stale.GeneratedAt, ct);
                return new(ExitRefused, RunValues.StateFailed, id, reason);
            }
            case GuardResult.Fail fail:
            {
                // Once per snapshot and reason for the schedule: later scheduled invocations exit 3 without a new row.
                // An on-demand run always records its own refusal (the user may be retrying after a fix).
                if (trigger == RunValues.TriggerSchedule && await StillRefusedAsync(check.Manifest.GeneratedAt, r => r == fail.Reason, ct))
                    return new(ExitRefused, RunValues.StateFailed, null, $"Still refused by the guard: {fail.Reason} (recorded earlier for this snapshot).");
                var id = await InsertRunAsync(NewRun(trigger, check, RunValues.StateFailed, fail.Reason), ct);
                await RecordRefusalAsync(check.Manifest.GeneratedAt, fail.Reason, ct);
                return new(ExitRefused, RunValues.StateFailed, id, $"Refused by the guard: {fail.Reason}");
            }
            case GuardResult.Proceed when trigger == RunValues.TriggerSchedule
                                          && await StillRefusedAsync(check.Manifest.GeneratedAt, IsUsEngRefusal, ct):
                // For the schedule, a us-eng refusal of this snapshot stands until a new snapshot or `guard accept`, and
                // stage A is not redone. An on-demand run re-runs fully, so a fixed profile or build can retry the snapshot.
                return new(ExitRefused, RunValues.StateFailed, null,
                    "Still refused: the us-eng check failed for this snapshot. After fixing the cause, retry with an on-demand run; " +
                    "to accept the drop, run 'guard accept us-eng'.");
        }

        // 3. Lock.
        await using var runLock = await RunLock.TryAcquireAsync(connection, ct);
        if (runLock is null)
            return new(trigger == RunValues.TriggerSchedule ? ExitOk : ExitUsage, StateBusy, null, BusyMessage);
        await MarkAbandonedAsync(ct);

        // Another run may have processed this snapshot between the guard and the lock: evaluate again under the lock.
        if (verdict is GuardResult.Proceed)
        {
            await using (var db = Context())
                history = await GuardService.LoadHistoryAsync(db, ct);
            if (Guard.Evaluate(new GuardInput(check.Manifest, check.ETags, profile.Ingest.Sources, history, clock.GetUtcNow(),
                    o.StaleSnapshotHours)) is GuardResult.AlreadyProcessed processed)
            {
                if (trigger == RunValues.TriggerSchedule)
                    return new(ExitOk, RunValues.StateAlreadyProcessed, null, "Snapshot already processed.");
                verdict = processed;
            }
        }

        // 4. Stale norms.
        await using (var db = Context())
        {
            var (decisions, applications, jobs) = await Renormalizer.CountStaleAsync(db, ct);
            if (decisions + applications + jobs > 0) return new(ExitUsage, StateStaleNorms, null, StaleNormsMessage);
        }

        return verdict is GuardResult.Proceed proceed
            ? await IngestAsync(trigger, check, profile, proceed, history, ct)
            : await PrefilterOnlyAsync(trigger, check, profile, ct);
    }

    // ---------------------------------------------------------------- check

    private async Task<Check> CheckAsync(Profile profile, CancellationToken ct)
    {
        var json = await src.GetManifestJsonAsync(ct);
        var manifest = SnapshotManifest.Parse(json);
        var sources = profile.Ingest.Sources.Distinct(StringComparer.Ordinal).Where(manifest.Slices.ContainsKey).ToList();
        var urls = sources.Select(s => manifest.Slices[s].ParquetUrl).Append(manifest.TenantStatus.ParquetUrl)
            .Distinct(StringComparer.Ordinal).ToList();
        var heads = await src.HeadAsync(urls, ct);
        var mismatched = IntegrityCheck.Compare(manifest, [.. sources, "tenant_status"], heads);
        var etags = sources.ToDictionary(s => s,
            s => heads.TryGetValue(manifest.Slices[s].ParquetUrl, out var h) ? h.ETag : null, StringComparer.Ordinal);
        return new Check(json, manifest, sources, urls, heads, etags, mismatched);
    }

    // ---------------------------------------------------------------- stages

    private async Task<RunOutcome> IngestAsync(
        string trigger, Check check, Profile profile, GuardResult.Proceed proceed, GuardHistory history, CancellationToken ct)
    {
        var runId = await InsertRunAsync(NewRun(trigger, check, RunValues.StateRunning, null,
            WarnedJson(proceed.Warned, proceed.SchemaWarnings)), ct);
        var staging = new Staging(connection);
        StageA stageA;
        try
        {
            await staging.TruncateAllAsync(ct);

            var a = await StageAAsync(runId, check, profile, proceed, staging, ct);
            if (a is null)
            {
                await staging.ClearRunAsync(runId, ct);
                await FinishRunAsync(runId, RunValues.StateNoNewSnapshot, "a slice changed during the run (not yet published)", ct);
                return new(ExitOk, RunValues.StateNoNewSnapshot, runId, "A slice changed during the run; nothing was written.");
            }

            await StageBAsync(runId, check, profile, proceed, history, a, ct);
            stageA = a;
        }
        catch (Exception ex)
        {
            var refused = ex is RunRefusedException or SchemaMismatchException;
            var reason = ex is SchemaMismatchException ? $"schema: {ex.Message}" : ex.Message;
            await FailAsync(runId, staging, reason);
            if (ex is RunRefusedException) await RecordRefusalAsync(check.Manifest.GeneratedAt, reason, CancellationToken.None);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            return new(refused ? ExitRefused : ExitUnexpected, RunValues.StateFailed, runId, reason);
        }

        // Committed: from here on nothing may turn the run into a failure.
        var archiveWarning = await WriteArchiveAsync(runId, check.Manifest.GeneratedAt, stageA.Survivors, stageA.TenantStatus, check.ManifestJson, ct);
        try
        {
            await staging.ClearRunAsync(runId, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Left for the next run, which truncates every staging table at its start.
        }
        await LookupAfterRunAsync(runId, profile, stageA.ReadSources, stageA.OkSources, ct);
        var screeningError = await ScreenAfterRunAsync(runId, profile, stageA.ReadSources, ct);
        await ListingsAfterRunAsync(runId, ct);
        await ReportAfterRunAsync(runId, profile, ct);
        return new(ExitOk, RunValues.StateSucceeded, runId, archiveWarning) { ScreeningError = screeningError };
    }

    /// <summary>Stage A. Returns null when a slice changed between the start of the run and the re-HEAD.</summary>
    private async Task<StageA?> StageAAsync(
        long runId, Check check, Profile profile, GuardResult.Proceed proceed, Staging staging, CancellationToken ct)
    {
        var m = check.Manifest;
        var tenantStatus = await _reader.ReadTenantStatusAsync(m.TenantStatus, ct);
        var nameMap = TenantDeriver.BuildGreenhouseNameMap(tenantStatus);
        var filter = new IngestFilter(profile.Ingest.TitleTerms);
        var seed = Seed(m.GeneratedAt);
        var openIds = await OpenJobIdsAsync(ct);

        var survivors = new List<StapplyRow>();
        var presence = new List<(string, string)>();
        var filtered = new HashSet<(string, string)>();
        var totals = new Dictionary<(string, string), long>();
        var read = new HashSet<string>(StringComparer.Ordinal);
        var ok = new HashSet<string>(proceed.OkSources, StringComparer.Ordinal);
        var warned = new Dictionary<string, string>(proceed.Warned, StringComparer.Ordinal);
        var filterCounts = new SortedDictionary<string, object>(StringComparer.Ordinal);
        var samples = new SortedDictionary<string, object>(StringComparer.Ordinal);

        foreach (var source in check.Sources)
        {
            var slice = m.Slices[source];
            var (rows, distinct) = await _reader.UniquenessAsync(slice, ct);
            if (Guard.CheckUniqueness(rows, distinct) is { } why)
            {
                warned[source] = why;
                ok.Remove(source);
                continue;
            }
            read.Add(source);

            var titleDrops = new List<(string Key, string AtsId, string? Title, string? Location)>();
            var countryDrops = new List<(string Key, string AtsId, string? Title, string? Location)>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            long candidates = 0, titleCount = 0, countryCount = 0;
            await foreach (var row in _reader.ReadCandidatesAsync(slice, profile.Ingest.TitleTerms, nameMap, ct))
            {
                candidates++;
                if (filter.Passes(row, out var by))
                {
                    survivors.Add(row);
                    ids.Add(row.AtsId);
                    continue;
                }
                var byTitle = by == IngestFilter.DroppedByTitle;
                if (byTitle) titleCount++; else countryCount++;
                var drops = byTitle ? titleDrops : countryDrops;
                drops.Add((SampleKey(row.AtsId, seed), row.AtsId, row.Title, row.Location));
                if (drops.Count > FilterSampleSize * 20) Trim(drops);
            }
            titleCount += rows - candidates; // rows the title pushdown never read
            foreach (var (id, title, location) in await _reader.SampleOutsideTitleTermsAsync(
                         slice, profile.Ingest.TitleTerms, seed, FilterSampleSize, ct))
                titleDrops.Add((SampleKey(id, seed), id, title, location));
            Trim(titleDrops);
            Trim(countryDrops);
            filterCounts[source] = new SortedDictionary<string, long>(StringComparer.Ordinal)
            {
                ["rows"] = rows, ["survivors"] = ids.Count,
                [IngestFilter.DroppedByTitle] = titleCount, [IngestFilter.DroppedByCountry] = countryCount,
            };
            samples[source] = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                [IngestFilter.DroppedByTitle] = titleDrops.Select(d => new { atsId = d.AtsId, title = d.Title, location = d.Location }),
                [IngestFilter.DroppedByCountry] = countryDrops.Select(d => new { atsId = d.AtsId, title = d.Title, location = d.Location }),
            };

            // Open jobs still in the slice but not passing the ingest filter: seen, and removed by ingest_filter.
            if (openIds.TryGetValue(source, out var open))
            {
                foreach (var id in await _reader.PresentIdsAsync(slice, open, ct))
                {
                    if (ids.Contains(id)) continue;
                    presence.Add((source, id));
                    filtered.Add((source, id));
                }
            }

            var sourceTotals = TenantKeys.HasSourceLevelStatus(source)
                ? TenantKeys.CompanyTotals(await _reader.CompanyTotalsAsync(slice, ct))
                : TenantKeys.ResolveTotals(await _reader.TenantTotalsAsync(slice, ct), nameMap);
            foreach (var (key, count) in sourceTotals) totals[(source, key)] = count;
        }

        var staged = await staging.WriteRowsAsync(runId, survivors, ct);
        var presenceStaged = await staging.WritePresenceAsync(runId, presence, ct);

        // Early steps in memory, then descriptions for their survivors (jobs are staged first: the fetch set reads them).
        // Only rows actually staged: a skipped over-length id must never reach a bulk copy.
        var early = EarlySurvivors(survivors.Where(r => staging.IsStaged(r.AtsType, r.AtsId)).ToList(), profile);
        var phrases = profile.Remote.DescriptionPhrases;
        var work = await DescriptionFetchSet.SelectAsync(connection, runId, early, RemoteSignals.LexiconHash(phrases), JobFacts.CurrentVersion, ct);
        var fetcher = new DescriptionFetcher(connection, phrases, clock);
        var readSlices = m.Slices.Where(kv => read.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var fetch = await fetcher.FetchAsync(_reader, readSlices, work.Fetch, runId, ct);
        var recomputed = await fetcher.RecomputeAsync(work.Recompute, runId, ct);

        if (Hook is { } hook) await hook(HookBeforeReHead, ct);
        var again = await src.HeadAsync(check.Urls, ct);
        var changed = check.Urls.Any(u => !check.Heads.TryGetValue(u, out var before) || !again.TryGetValue(u, out var now)
                                          || before.ETag != now.ETag || before.ContentLength != now.ContentLength)
                      || IntegrityCheck.Compare(m, [.. check.Sources, "tenant_status"], again).Count > 0;
        if (changed) return null;

        var counts = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["ingestFilter"] = filterCounts,
            ["staged"] = staged,
            ["presenceStaged"] = presenceStaged,
            ["skippedRows"] = staging.SkippedRows.Count,
            ["skippedPresenceIds"] = staging.SkippedPresenceIds,
            ["earlyStepSurvivors"] = early.Count,
            ["descriptions"] = new SortedDictionary<string, int>(StringComparer.Ordinal)
            {
                ["fetched"] = fetch.Staged, ["failed"] = fetch.Failed, ["empty"] = fetch.Empty, ["recomputed"] = recomputed,
                ["givenUp"] = work.GivenUp,
            },
        };
        return new StageA(survivors, tenantStatus, read, ok, warned, TenantKeys.StatusMap(tenantStatus), totals, filtered,
            counts, samples, staging.SkippedRows);
    }

    private async Task StageBAsync(
        long runId, Check check, Profile profile, GuardResult.Proceed proceed, GuardHistory history, StageA a, CancellationToken ct)
    {
        var snapshotAt = check.Manifest.GeneratedAt;
        await RecheckAsync(profile, ct);
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        var merge = await JobMerger.MergeAsync(conn, tx,
            new MergeContext(runId, snapshotAt, a.OkSources, a.ReadSources, a.StatusMap, a.Totals, o.UnconfirmedCloseDays), ct);
        if (Hook is { } hook) await hook(HookAfterMerge, ct);
        var descriptions = await DescriptionMerger.MergeAsync(conn, tx, runId, snapshotAt, ct);
        var watch = Stopwatch.StartNew();
        var grouping = await GroupingService.RecomputeAsync(conn, tx, snapshotAt, ct);
        watch.Stop();
        var prefilter = await PrefilterService.RunAsync(conn, tx, runId,
            new PrefilterRunInputs(profile, a.FilteredButPresent, clock.GetUtcNow(), a.ReadSources, _screeningInputs), ct);
        var usEngBySource = await CountUsEngSurvivorsAsync(conn, tx, a.OkSources, ct);
        var usEng = (int)Math.Min(int.MaxValue, usEngBySource.Values.Sum(v => (long)v));

        var counts = a.Counts;
        counts[GuardService.UsEngCountKey] = usEng;
        counts[GuardService.UsEngBySourceKey] = usEngBySource;
        counts["merge"] = merge;
        counts["heldTenants"] = merge.HeldTenants;
        counts["descriptionMerge"] = descriptions;
        counts["grouping"] = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["ms"] = watch.ElapsedMilliseconds,
            ["openJobs"] = grouping.OpenJobs,
            ["groups"] = grouping.Groups,
            ["updated"] = grouping.Updated,
            ["reposts"] = grouping.Reposts,
            ["degradedPartitions"] = grouping.DegradedPartitions.Count,
            ["degradedPartitionNames"] = grouping.DegradedPartitions.Select(p => $"{p.CompanyNorm} | {p.TitleNorm} ({p.OpenJobs} open)"),
        };
        counts["prefilter"] = PrefilterCounts(prefilter);
        var countsJson = JsonSerializer.Serialize(counts, Json);

        // Like with like: the history sums the same ok sources (runs without the per-source key use their total).
        var usEngHistory = Guard.UsEngComparable(history.UsEngHistory, history.UsEngBySourceHistory, a.OkSources);
        if (Guard.CheckUsEngSlice(usEng, usEngHistory) is { } refusal)
        {
            await tx.RollbackAsync(ct);
            await using var db = Context();
            await db.Runs.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u.SetProperty(r => r.CountsJson, countsJson), ct);
            throw new RunRefusedException(refusal);
        }

        await using (var db = Context(conn))
        {
            await db.Database.UseTransactionAsync(tx, ct);
            var run = await db.Runs.SingleAsync(r => r.Id == runId, ct);
            if (proceed.Bootstrap) AddBootstrapBaselines(db, check, history, a.OkSources, run.StartedAt);
            run.State = RunValues.StateSucceeded;
            run.FinishedAt = clock.GetUtcNow();
            run.CountsJson = countsJson;
            run.SourcesWarnedJson = WarnedJson(a.Warned, proceed.SchemaWarnings);
            run.FilterSamplesJson = JsonSerializer.Serialize(a.Samples, Json);
            run.SkippedRowsJson = a.Skipped.Count == 0 ? null : JsonSerializer.Serialize(a.Skipped, Json);
            run.ArchivePending = true;
            run.DataSizeMb = await DataSizeMbAsync(conn, tx, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Step 7: an on-demand run on an already-processed snapshot re-runs the prefilter on stored data, in one transaction.</summary>
    private async Task<RunOutcome> PrefilterOnlyAsync(string trigger, Check check, Profile profile, CancellationToken ct)
    {
        var runId = await InsertRunAsync(NewRun(trigger, check, RunValues.StateRunning, null), ct);
        try
        {
            await RecheckAsync(profile, ct);
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            var filtered = await StoredIngestFilterRemovalsAsync(conn, tx, ct);
            var prefilter = await PrefilterService.RunAsync(conn, tx, runId,
                new PrefilterRunInputs(profile, filtered, clock.GetUtcNow(), null, _screeningInputs), ct);
            await using (var db = Context(conn))
            {
                await db.Database.UseTransactionAsync(tx, ct);
                var run = await db.Runs.SingleAsync(r => r.Id == runId, ct);
                run.State = RunValues.StateAlreadyProcessed;
                run.FinishedAt = clock.GetUtcNow();
                run.CountsJson = JsonSerializer.Serialize(new { prefilter = PrefilterCounts(prefilter) }, Json);
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await FailAsync(runId, null, ex.Message);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            return new(ExitUnexpected, RunValues.StateFailed, runId, ex.Message);
        }
        await LookupAfterRunAsync(runId, profile, readSources: null, okSources: null, ct);
        await ReportAfterRunAsync(runId, profile, ct);
        return new(ExitOk, RunValues.StateAlreadyProcessed, runId, "Snapshot already processed; the prefilter was re-run on stored data.");
    }

    // ---------------------------------------------------------------- Workday lookup

    /// <summary>
    /// <c>jobradar workday lookup</c>: under the run lock, looks up at most <paramref name="maxJobs"/> Workday jobs, then
    /// runs one prefilter pass on stored data (the stored ingest-filter removals stay removed) and records an on-demand
    /// Runs row with the counts. The row has no snapshot, so it never enters the guard history.
    /// </summary>
    public async Task<RunOutcome> LookupAndPrefilterAsync(int maxJobs, CancellationToken ct)
    {
        if (lookup is null) return new(ExitUsage, StateUsage, null, LookupDisabledMessage);
        Profile profile;
        try
        {
            profile = await LoadProfileAsync(ct) ?? throw new ProfileValidationException(["No profile is stored; run 'profile seed' first."]);
        }
        catch (ProfileValidationException ex)
        {
            return new(ExitUsage, StateUsage, null, string.Join(Environment.NewLine, ex.Errors));
        }

        await using var runLock = await RunLock.TryAcquireAsync(connection, ct);
        if (runLock is null) return new(ExitUsage, StateBusy, null, BusyMessage);
        await MarkAbandonedAsync(ct);
        await using (var db = Context())
        {
            var (decisions, applications, jobs) = await Renormalizer.CountStaleAsync(db, ct);
            if (decisions + applications + jobs > 0) return new(ExitUsage, StateStaleNorms, null, StaleNormsMessage);
        }

        var runId = await InsertRunAsync(NewRun(RunValues.TriggerOnDemand, null, RunValues.StateRunning, null), ct);
        try
        {
            var result = await lookup.RunAsync(maxJobs, ct);
            await RecheckAsync(profile, ct);
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            var filtered = await StoredIngestFilterRemovalsAsync(conn, tx, ct);
            var prefilter = await PrefilterService.RunAsync(conn, tx, runId,
                new PrefilterRunInputs(profile, filtered, clock.GetUtcNow(), null, _screeningInputs), ct);
            await using (var db = Context(conn))
            {
                await db.Database.UseTransactionAsync(tx, ct);
                var run = await db.Runs.SingleAsync(r => r.Id == runId, ct);
                run.State = RunValues.StateSucceeded;
                run.FinishedAt = clock.GetUtcNow();
                run.CountsJson = JsonSerializer.Serialize(new SortedDictionary<string, object>(StringComparer.Ordinal)
                {
                    [WorkdayLookupKey] = LookupCounts(result),
                    [PrefilterAfterLookupKey] = PrefilterCounts(prefilter),
                }, Json);
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return new(ExitOk, RunValues.StateSucceeded, runId,
                $"selected {result.Selected}, ok {result.Ok}, gone {result.Gone}, failed {result.Failed}, skipped {result.Skipped}"
                + (result.StoppedHosts.Count > 0 ? $", stopped hosts: {string.Join(", ", result.StoppedHosts)}" : "")
                + (result.TimeBudgetHit ? ", time budget reached" : ""));
        }
        catch (Exception ex)
        {
            await FailAsync(runId, null, ex.Message);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            return new(ExitUnexpected, RunValues.StateFailed, runId, ex.Message);
        }
    }

    /// <summary>
    /// After a committed run (the caller holds the run lock): looks up at most <see cref="WorkdayLookupOptions.MaxPerRun"/>
    /// Workday jobs and, when any came back ok or gone, runs one more prefilter pass with the stored ingest-filter
    /// removals in its own transaction. Merges <c>workdayLookup</c>, <c>prefilterAfterLookup</c> and (for an ingest,
    /// <paramref name="okSources"/> given) the recomputed us-eng counts into the run's CountsJson, so the guard history
    /// holds the survivors after the lookup. Any failure is recorded as <c>workdayLookupError</c>; the run keeps its state.
    /// </summary>
    private async Task LookupAfterRunAsync(
        long runId, Profile profile, IReadOnlySet<string>? readSources, IReadOnlySet<string>? okSources, CancellationToken ct)
    {
        if (lookup is null) return;
        try
        {
            var result = await lookup.RunAsync(lookup.MaxPerRun, ct);
            var extra = new SortedDictionary<string, object>(StringComparer.Ordinal) { [WorkdayLookupKey] = LookupCounts(result) };
            var rebuild = result.Ok + result.Gone > 0;
            if (rebuild) await RecheckAsync(profile, ct);
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            if (rebuild)
            {
                var filtered = await StoredIngestFilterRemovalsAsync(conn, tx, ct);
                var prefilter = await PrefilterService.RunAsync(conn, tx, runId,
                    new PrefilterRunInputs(profile, filtered, clock.GetUtcNow(), readSources, _screeningInputs), ct);
                extra[PrefilterAfterLookupKey] = PrefilterCounts(prefilter);
                if (okSources is not null)
                {
                    var usEngBySource = await CountUsEngSurvivorsAsync(conn, tx, okSources, ct);
                    extra[GuardService.UsEngCountKey] = (int)Math.Min(int.MaxValue, usEngBySource.Values.Sum(v => (long)v));
                    extra[GuardService.UsEngBySourceKey] = usEngBySource;
                }
            }
            await MergeCountsAsync(conn, tx, runId, extra, ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = new SqlConnection(connection);
                await conn.OpenAsync(CancellationToken.None);
                await MergeCountsAsync(conn, null, runId,
                    new SortedDictionary<string, object>(StringComparer.Ordinal) { [WorkdayLookupErrorKey] = ex.Message }, CancellationToken.None);
            }
            catch (Exception)
            {
                // Recording the error is best effort: the run has committed and stays as it is.
            }
        }
    }

    // ---------------------------------------------------------------- listing check

    /// <summary>
    /// <c>jobradar listings check</c>: under the run lock, checks at most <paramref name="maxJobs"/> jobs. No Runs row is
    /// written (nothing about the snapshot or the verdicts changes). The message is <see cref="ListingCheckResult.Summary"/>.
    /// </summary>
    public async Task<RunOutcome> CheckListingsAsync(int maxJobs, CancellationToken ct)
    {
        if (listings is null) return new(ExitUsage, StateUsage, null, "The listing check is not available.");
        if (maxJobs <= 0) return new(ExitUsage, StateUsage, null, "--max must be a whole number above 0.");
        await using var runLock = await RunLock.TryAcquireAsync(connection, ct);
        if (runLock is null) return new(ExitUsage, StateBusy, null, BusyMessage);
        try
        {
            var result = await listings.RunAsync(maxJobs, ct);
            return new(ExitOk, RunValues.StateSucceeded, null, result.Summary);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new(ExitUnexpected, RunValues.StateFailed, null, ex.Message);
        }
    }

    /// <summary>
    /// After a committed ingest and its role check (the caller holds the run lock): the listing check, merging
    /// <c>listingCheck</c> into the run's CountsJson. Any failure other than cancellation is recorded as
    /// <c>listingCheckError</c>; the run keeps its state and exit code.
    /// </summary>
    private async Task ListingsAfterRunAsync(long runId, CancellationToken ct)
    {
        if (listings is null) return;
        SortedDictionary<string, object> extra;
        try
        {
            var r = await listings.RunAsync(ListingCheckService.DefaultMaxPerRun, ct);
            extra = new(StringComparer.Ordinal) { [ListingCheckKey] = ListingCounts(r) };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            extra = new(StringComparer.Ordinal) { [ListingCheckErrorKey] = ex.Message };
        }
        await TryMergeCountsAsync(runId, extra);
    }

    private static object ListingCounts(ListingCheckResult r) => new
    {
        selected = r.Selected,
        @checked = r.Checked,
        listed = r.Listed,
        takenDown = r.Gone,
        unknown = r.Unknown,
        notCheckable = r.NotCheckable,
        skipped = r.Skipped,
        stoppedHosts = r.StoppedHosts,
        timeBudgetHit = r.TimeBudgetHit,
    };

    // ---------------------------------------------------------------- role check

    /// <summary>
    /// <c>jobradar screen role</c> and <c>jobradar screen apply</c>: like <see cref="LookupAndPrefilterAsync"/> (run lock,
    /// abandoned-run cleanup, stale-norm check, an on-demand Runs row with no snapshot), calls <paramref name="step"/> when
    /// given, then runs one prefilter pass on stored data, which applies the stored role outcomes under the current
    /// profile. The message is the role outcome line (<see cref="RoleOutcomeLine"/>). A failing step is recorded as
    /// <c>screeningError</c> and the pass still runs and commits (the run row is <c>succeeded</c>), but the outcome carries
    /// <see cref="RunOutcome.ScreeningError"/> and exit code <see cref="ExitUnexpected"/>: unlike <c>run</c>, the screen
    /// command itself is the screening, so its failure is the command's failure.
    /// </summary>
    public async Task<RunOutcome> ScreenAndPrefilterAsync(ScreeningStep? step, CancellationToken ct)
    {
        Profile profile;
        try
        {
            profile = await LoadProfileAsync(ct) ?? throw new ProfileValidationException(["No profile is stored; run 'profile seed' first."]);
        }
        catch (ProfileValidationException ex)
        {
            return new(ExitUsage, StateUsage, null, string.Join(Environment.NewLine, ex.Errors));
        }

        await using var runLock = await RunLock.TryAcquireAsync(connection, ct);
        if (runLock is null) return new(ExitUsage, StateBusy, null, BusyMessage);
        await MarkAbandonedAsync(ct);
        await using (var db = Context())
        {
            var (decisions, applications, jobs) = await Renormalizer.CountStaleAsync(db, ct);
            if (decisions + applications + jobs > 0) return new(ExitUsage, StateStaleNorms, null, StaleNormsMessage);
        }

        var runId = await InsertRunAsync(NewRun(RunValues.TriggerOnDemand, null, RunValues.StateRunning, null), ct);
        try
        {
            var (extra, prefilter) = await ScreenAndApplyAsync(runId, profile, step, readSources: null, finish: true, ct);
            var error = extra.TryGetValue(ScreeningErrorKey, out var e) ? (string)e : null;
            return new(error is null ? ExitOk : ExitUnexpected, RunValues.StateSucceeded, runId, RoleOutcomeLine(prefilter))
            {
                ScreeningError = error,
            };
        }
        catch (Exception ex)
        {
            await FailAsync(runId, null, ex.Message);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            return new(ExitUnexpected, RunValues.StateFailed, runId, ex.Message);
        }
    }

    /// <summary>
    /// After a committed ingest (the caller holds the run lock): the role check step, then one prefilter pass on stored
    /// data with the stored ingest-filter removals, merging <c>screening</c> and <c>prefilterAfterScreening</c> into the
    /// run's CountsJson. Any failure is recorded as <c>screeningError</c> and returned; the run keeps its state and exit code.
    /// </summary>
    private async Task<string?> ScreenAfterRunAsync(long runId, Profile profile, IReadOnlySet<string> readSources, CancellationToken ct)
    {
        if (screening is null) return null;
        try
        {
            var (extra, _) = await ScreenAndApplyAsync(runId, profile, screening, readSources, finish: false, ct);
            return extra.TryGetValue(ScreeningErrorKey, out var error) ? (string)error : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = new SqlConnection(connection);
                await conn.OpenAsync(CancellationToken.None);
                await MergeCountsAsync(conn, null, runId,
                    new SortedDictionary<string, object>(StringComparer.Ordinal) { [ScreeningErrorKey] = ex.Message }, CancellationToken.None);
            }
            catch (Exception)
            {
                // Recording the error is best effort: the run has committed and stays as it is.
            }
            return ex.Message;
        }
    }

    /// <summary>
    /// Runs <paramref name="step"/> (a failure other than cancellation becomes <c>screeningError</c>), then the recheck, then one prefilter
    /// pass in its own transaction, and merges the counts into the run. With <paramref name="finish"/>, the same
    /// transaction marks the run succeeded. When the recheck or the pass fails after a step, the step's counts are still merged into the run (money may have been spent), then the failure is rethrown.
    /// </summary>
    private async Task<(SortedDictionary<string, object> Counts, PrefilterRunResult Prefilter)> ScreenAndApplyAsync(
        long runId, Profile profile, ScreeningStep? step, IReadOnlySet<string>? readSources, bool finish, CancellationToken ct)
    {
        var extra = new SortedDictionary<string, object>(StringComparer.Ordinal);
        if (step is not null)
        {
            try
            {
                var counts = await step(runId, profile, ct);
                // The audit's counts, when the step ran it, go to their own top-level key.
                if (counts.TryGetValue(AuditCountsKey, out var audit))
                {
                    extra[AuditCountsKey] = audit;
                    counts = new SortedDictionary<string, object>(counts.Where(kv => kv.Key != AuditCountsKey).ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.Ordinal);
                }
                extra[ScreeningCountsKey] = counts;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                extra[ScreeningErrorKey] = ex.Message;
                if (ex is ScreeningStepException { Counts: var counts }) extra[ScreeningCountsKey] = counts;
            }
        }

        try
        {
            await RecheckAsync(profile, ct);
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            var filtered = await StoredIngestFilterRemovalsAsync(conn, tx, ct);
            var prefilter = await PrefilterService.RunAsync(conn, tx, runId,
                new PrefilterRunInputs(profile, filtered, clock.GetUtcNow(), readSources, _screeningInputs), ct);
            extra[PrefilterAfterScreeningKey] = PrefilterCounts(prefilter);
            await MergeCountsAsync(conn, tx, runId, extra, ct);
            if (finish)
            {
                await using var done = Command(conn, tx, "UPDATE Runs SET State = @state, FinishedAt = @now WHERE Id = @id");
                done.Parameters.Add("@id", SqlDbType.BigInt).Value = runId;
                done.Parameters.Add("@state", SqlDbType.VarChar, 30).Value = RunValues.StateSucceeded;
                done.Parameters.Add("@now", SqlDbType.DateTimeOffset).Value = clock.GetUtcNow();
                await done.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return (extra, prefilter);
        }
        catch (Exception) when (extra.Count > 0)
        {
            // The step may have spent money: its counts (and its error) are recorded even though the recheck or the pass
            // after it failed, then the failure goes on as before. The pass's own counts never committed, so they are left out.
            extra.Remove(PrefilterAfterScreeningKey);
            await TryMergeCountsAsync(runId, extra);
            throw;
        }
    }

    /// <summary>
    /// The report step, last in a run (the caller holds the run lock). A failure other than cancellation is recorded as
    /// <c>reportError</c> in the run's CountsJson; the run keeps its state and exit code.
    /// </summary>
    private async Task ReportAfterRunAsync(long runId, Profile profile, CancellationToken ct)
    {
        if (report is null) return;
        try
        {
            await report(runId, profile, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await TryMergeCountsAsync(runId, new SortedDictionary<string, object>(StringComparer.Ordinal) { [ReportErrorKey] = ex.Message });
        }
    }

    /// <summary>Best effort: merges <paramref name="extra"/> into the run's CountsJson outside any transaction.</summary>
    private async Task TryMergeCountsAsync(long runId, IReadOnlyDictionary<string, object> extra)
    {
        try
        {
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(CancellationToken.None);
            await MergeCountsAsync(conn, null, runId, extra, CancellationToken.None);
        }
        catch (Exception)
        {
            // The failure that brought us here is the one reported.
        }
    }

    /// <summary>One line of the role, fact and prune rule outcomes of a prefilter pass (rule outcomes summed over the rules), for the console.</summary>
    public static string RoleOutcomeLine(PrefilterRunResult p)
    {
        ArgumentNullException.ThrowIfNull(p);
        int N(RoleOutcomeKind k) => p.RoleOutcomes.TryGetValue(k, out var n) ? n : 0;
        int F(FactsSummary k) => p.FactOutcomes.TryGetValue(k, out var n) ? n : 0;
        int R(RuleOutcomeKind k) => p.RuleOutcomes.Values.Sum(perKind => perKind.TryGetValue(k, out var n) ? n : 0);
        return string.Create(CultureInfo.InvariantCulture,
            $"role outcomes: {N(RoleOutcomeKind.Pass)} pass, {N(RoleOutcomeKind.FlaggedUnsure)} unsure (flagged), "
            + $"{N(RoleOutcomeKind.NeedsVerifier)} waiting for a second check, {N(RoleOutcomeKind.WouldRemove)} would remove (flagged), "
            + $"{N(RoleOutcomeKind.Removed)} removed, {N(RoleOutcomeKind.NeedsRoleCheck)} not yet checked; "
            + $"fact outcomes: {F(FactsSummary.Read)} read, {F(FactsSummary.PartlyRead)} partly read, "
            + $"{F(FactsSummary.NotRead)} not read (flagged), {F(FactsSummary.NotScreened)} not screened; "
            + $"rules: {R(RuleOutcomeKind.Pending)} pending, {R(RuleOutcomeKind.NeedsReread)} need a re-read, {R(RuleOutcomeKind.Unsure)} unsure (flagged), "
            + $"{R(RuleOutcomeKind.WouldRemove)} would remove (flagged), {R(RuleOutcomeKind.Removed)} removed; "
            + $"{p.OverridesUpdated} verdicts changed by AI overrides");
    }

    /// <summary>Sets <paramref name="extra"/>'s keys in the run's CountsJson (keys kept sorted).</summary>
    private static async Task MergeCountsAsync(
        SqlConnection conn, SqlTransaction? tx, long runId, IReadOnlyDictionary<string, object> extra, CancellationToken ct)
    {
        string? current;
        await using (var read = Command(conn, tx, "SELECT CountsJson FROM Runs WITH (UPDLOCK) WHERE Id = @id"))
        {
            read.Parameters.Add("@id", SqlDbType.BigInt).Value = runId;
            current = await read.ExecuteScalarAsync(ct) as string;
        }

        var merged = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(current) && JsonNode.Parse(current) is JsonObject existing)
            foreach (var (key, value) in existing) merged[key] = value?.DeepClone();
        foreach (var (key, value) in extra) merged[key] = JsonSerializer.SerializeToNode(value, Json);
        var json = new JsonObject();
        foreach (var (key, value) in merged) json[key] = value;

        await using var write = Command(conn, tx, "UPDATE Runs SET CountsJson = @json WHERE Id = @id");
        write.Parameters.Add("@id", SqlDbType.BigInt).Value = runId;
        write.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = json.ToJsonString(Json);
        await write.ExecuteNonQueryAsync(ct);
    }

    private static object LookupCounts(WorkdayLookupResult r) => new
    {
        selected = r.Selected,
        ok = r.Ok,
        gone = r.Gone,
        failed = r.Failed,
        skipped = r.Skipped,
        stoppedHosts = r.StoppedHosts,
        timeBudgetHit = r.TimeBudgetHit,
    };

    // ---------------------------------------------------------------- stage C

    /// <summary>Writes the archive and clears ArchivePending. On failure, records a warning and leaves it pending. Returns the warning.</summary>
    private async Task<string?> WriteArchiveAsync(long runId, DateTimeOffset generatedAt, IEnumerable<StapplyRow> survivors,
        IReadOnlyList<TenantStatusRow> tenantStatus, string manifestJson, CancellationToken ct)
    {
        try
        {
            await Archive.WriteAsync(store, generatedAt, survivors, tenantStatus, manifestJson, ct, o.ArchiveDays);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var warning = $"archive pending: {ex.Message}";
            await using var db = Context();
            await db.Runs.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u.SetProperty(r => r.Error, warning), CancellationToken.None);
            return $"Run succeeded, but the archive was not written ({ex.Message}); the next run retries it.";
        }
        try
        {
            await using var db = Context();
            await db.Runs.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u.SetProperty(r => r.ArchivePending, false), ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Still pending: the next invocation finds the archive written and clears the flag.
        }
        return null;
    }

    /// <summary>
    /// Retries archives left pending by earlier runs. The survivors are read again from the source, which works only while
    /// it still serves that snapshot (same generated_at and ETags); otherwise the archive for it is given up and noted.
    /// Skipped when another run holds the lock.
    /// </summary>
    private async Task RetryPendingArchivesAsync(Check check, Profile profile, CancellationToken ct)
    {
        List<RunRow> pending;
        await using (var db = Context())
            pending = await db.Runs.AsNoTracking()
                .Where(r => r.ArchivePending && r.State == RunValues.StateSucceeded).OrderBy(r => r.Id).ToListAsync(ct);
        if (pending.Count == 0) return;

        await using var runLock = await RunLock.TryAcquireAsync(connection, ct);
        if (runLock is null) return;

        foreach (var run in pending)
        {
            string? note = null;
            try
            {
                if (run.SnapshotGeneratedAt is { } at && !await Archive.ExistsAsync(store, at, ct))
                {
                    if (at == check.Manifest.GeneratedAt && check.Mismatched.Count == 0 && SameETags(run.SliceETagsJson, check.ETags))
                    {
                        var tenantStatus = await _reader.ReadTenantStatusAsync(check.Manifest.TenantStatus, ct);
                        var survivors = await ReadSurvivorsAsync(check, profile, TenantDeriver.BuildGreenhouseNameMap(tenantStatus), ct);
                        await Archive.WriteAsync(store, at, survivors, tenantStatus, check.ManifestJson, ct, o.ArchiveDays);
                    }
                    else
                    {
                        note = $"archive not written: snapshot {at:u} is no longer served";
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await using var db = Context();
                var warning = $"archive pending: {ex.Message}";
                await db.Runs.Where(r => r.Id == run.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.Error, warning), ct);
                continue;
            }

            await using (var db = Context())
            {
                var error = note is null ? run.Error : string.IsNullOrEmpty(run.Error) ? note : $"{run.Error}; {note}";
                await db.Runs.Where(r => r.Id == run.Id).ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.ArchivePending, false)
                    .SetProperty(r => r.Error, error), ct);
            }
        }
    }

    /// <summary>The ingest-filter survivors of every ingested source with unique ids (the archive rows).</summary>
    private async Task<List<StapplyRow>> ReadSurvivorsAsync(
        Check check, Profile profile, IReadOnlyDictionary<string, string> nameMap, CancellationToken ct)
    {
        var filter = new IngestFilter(profile.Ingest.TitleTerms);
        var survivors = new List<StapplyRow>();
        foreach (var source in check.Sources)
        {
            var slice = check.Manifest.Slices[source];
            var (rows, distinct) = await _reader.UniquenessAsync(slice, ct);
            if (Guard.CheckUniqueness(rows, distinct) is not null) continue;
            await foreach (var row in _reader.ReadCandidatesAsync(slice, profile.Ingest.TitleTerms, nameMap, ct))
                if (filter.Passes(row, out _)) survivors.Add(row);
        }
        return survivors;
    }

    // ---------------------------------------------------------------- helpers

    private static List<(string Ats, string AtsId)> EarlySurvivors(IReadOnlyList<StapplyRow> rows, Profile profile)
    {
        var rules = new TitleRules(profile.Titles, profile.HardwareCompanies);
        var jobs = rows.Select((r, i) =>
        {
            var companyNorm = Normalize.Company(r.Company);
            var titleNorm = Normalize.Title(r.Title);
            var key = PrefilterJob.ProvisionalKeyFor(companyNorm, titleNorm, GroupCandidate.ReqKeyFor(r.AtsType, r.RequisitionId, r.InternalJobId));
            return new PrefilterJob(i, r.AtsType, r.Company, companyNorm, r.Title, titleNorm, r.Location, r.CountryIso,
                r.LocationCountries, r.LocationLabels, r.Workplace, r.IsStale, r.PostedAt, key, null, false,
                r.DescriptionLength, false, "none", r.SalaryMin, r.SalaryMax, r.SalaryCurrency, r.SalaryPeriod, r.SalarySummary)
            { AtsId = r.AtsId };
        }).ToList();
        var groups = jobs.GroupBy(j => j.ProvisionalKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PrefilterJob>)g.ToList(), StringComparer.Ordinal);
        return jobs.Where(j => !EarlySteps.Evaluate(j, groups[j.ProvisionalKey], rules).Removed)
            .Select(j => (j.AtsType, j.AtsId)).ToList();
    }

    private static object PrefilterCounts(PrefilterRunResult p) => new
    {
        openJobs = p.OpenJobs,
        survivors = p.Survivors,
        removedBy = new SortedDictionary<string, int>(p.RemovedBy.ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.Ordinal),
        verdictsInserted = p.VerdictsInserted,
        verdictsUpdated = p.VerdictsUpdated,
        verdictChanges = p.VerdictChanges,
        keepersChanged = p.KeepersChanged,
        frozenUnreadSource = p.Frozen,
        roleOutcomes = new SortedDictionary<string, int>(
            Enum.GetValues<RoleOutcomeKind>().ToDictionary(CamelName, k => p.RoleOutcomes.TryGetValue(k, out var n) ? n : 0),
            StringComparer.Ordinal),
        factOutcomes = new SortedDictionary<string, int>(
            Enum.GetValues<FactsSummary>().ToDictionary(CamelName, k => p.FactOutcomes.TryGetValue(k, out var n) ? n : 0),
            StringComparer.Ordinal),
        overridesUpdated = p.OverridesUpdated,
        ranked = p.Ranked,
        ruleOutcomes = new SortedDictionary<string, SortedDictionary<string, int>>(
            PruneRules.All.ToDictionary(rule => rule, rule => new SortedDictionary<string, int>(
                Enum.GetValues<RuleOutcomeKind>().ToDictionary(CamelName,
                    k => p.RuleOutcomes.TryGetValue(rule, out var perKind) && perKind.TryGetValue(k, out var n) ? n : 0),
                StringComparer.Ordinal)),
            StringComparer.Ordinal),
    };

    /// <summary>The CountsJson name of an outcome: the enum name in camel case (<c>wouldRemove</c>, <c>partlyRead</c>).</summary>
    private static string CamelName<T>(T kind) where T : struct, Enum
    {
        var name = kind.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static string Seed(DateTimeOffset generatedAt) => generatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>md5(ats_id || generated_at) in lowercase hex, the same as DuckDB's md5 over the concatenation.</summary>
    private static string SampleKey(string atsId, string seed)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(atsId + seed))).ToLowerInvariant();

    private static void Trim(List<(string Key, string AtsId, string? Title, string? Location)> drops)
    {
        var keep = drops.DistinctBy(d => d.AtsId, StringComparer.Ordinal)
            .OrderBy(d => d.Key, StringComparer.Ordinal).ThenBy(d => d.AtsId, StringComparer.Ordinal).Take(FilterSampleSize).ToList();
        drops.Clear();
        drops.AddRange(keep);
    }

    private static string? WarnedJson(IReadOnlyDictionary<string, string> warned, IReadOnlyList<string> schemaWarnings)
    {
        var all = new SortedDictionary<string, string>(warned.ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.Ordinal);
        if (schemaWarnings.Count > 0) all["schema"] = string.Join("; ", schemaWarnings);
        return all.Count == 0 ? null : JsonSerializer.Serialize(all, Json);
    }

    private static bool SameETags(string? json, IReadOnlyDictionary<string, string?> current)
    {
        Dictionary<string, string?>? stored;
        try { stored = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<Dictionary<string, string?>>(json); }
        catch (JsonException) { stored = null; }
        return stored is not null && stored.Count == current.Count
               && stored.All(kv => current.TryGetValue(kv.Key, out var v) && string.Equals(kv.Value, v, StringComparison.Ordinal));
    }

    private void AddBootstrapBaselines(JobRadarDbContext db, Check check, GuardHistory history, IReadOnlySet<string> ok, DateTimeOffset at)
    {
        if (history.AcceptedSchema is null)
        {
            db.GuardBaselines.Add(new GuardBaselineRow
            {
                Kind = GuardBaselineKind.Schema,
                SchemaVersion = check.Manifest.SchemaVersion,
                SchemaColumnsJson = JsonSerializer.Serialize(check.Manifest.SchemaColumns, Json),
                AcceptedAt = at,
            });
        }
        foreach (var source in ok.Order(StringComparer.Ordinal).Where(s => !history.SourceReference.ContainsKey(s)))
        {
            db.GuardBaselines.Add(new GuardBaselineRow
            {
                Kind = GuardBaselineKind.Source, Source = source, RowCount = check.Manifest.Slices[source].Rows, AcceptedAt = at,
            });
        }
    }

    private RunRow NewRun(string trigger, Check? check, string state, string? error, string? warnedJson = null)
    {
        var now = clock.GetUtcNow();
        var m = check?.Manifest;
        return new RunRow
        {
            Kind = trigger == RunValues.TriggerSchedule ? RunValues.KindNightly : RunValues.KindOnDemand,
            Trigger = trigger,
            StartedAt = now,
            FinishedAt = state == RunValues.StateRunning ? null : now,
            State = state,
            Error = error,
            SnapshotGeneratedAt = m?.GeneratedAt,
            SliceETagsJson = check is null ? null : JsonSerializer.Serialize(check.ETags, Json),
            ManifestCountsJson = check is null
                ? "{}"
                : JsonSerializer.Serialize(check.Sources.ToDictionary(s => s, s => m!.Slices[s].Rows, StringComparer.Ordinal), Json),
            SchemaVersion = m?.SchemaVersion ?? "",
            SchemaColumnsJson = m is null ? "[]" : JsonSerializer.Serialize(m.SchemaColumns, Json),
            SourcesWarnedJson = warnedJson,
        };
    }

    private async Task<long> InsertRunAsync(RunRow row, CancellationToken ct)
    {
        await using var db = Context();
        db.Runs.Add(row);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    private async Task FinishRunAsync(long runId, string state, string? error, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var db = Context();
        await db.Runs.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u
            .SetProperty(r => r.State, state)
            .SetProperty(r => r.FinishedAt, now)
            .SetProperty(r => r.Error, error), ct);
    }

    /// <summary>Records a failed run and clears its staging rows, whatever the cancellation state.</summary>
    private async Task FailAsync(long runId, Staging? staging, string reason)
    {
        try
        {
            if (staging is not null) await staging.ClearRunAsync(runId, CancellationToken.None);
        }
        finally
        {
            await FinishRunAsync(runId, RunValues.StateFailed, reason, CancellationToken.None);
        }
    }

    private static bool IsUsEngRefusal(string reason) => reason.StartsWith(UsEngReasonPrefix, StringComparison.Ordinal);

    /// <summary>
    /// True when IngestStatus holds a refusal of this snapshot whose reason matches, and no guard baseline was accepted
    /// after it (an accept lifts it).
    /// </summary>
    private async Task<bool> StillRefusedAsync(DateTimeOffset generatedAt, Func<string, bool> reason, CancellationToken ct)
    {
        await using var db = Context();
        var status = await db.IngestStatus.AsNoTracking().FirstOrDefaultAsync(ct);
        if (status?.LastRefusalFor != generatedAt || status.LastRefusalReason is not { } stored || !reason(stored)) return false;
        var at = status.LastRefusalAt ?? DateTimeOffset.MinValue;
        return !await db.GuardBaselines.AnyAsync(b => b.AcceptedAt > at, ct);
    }

    private async Task RecordRefusalAsync(DateTimeOffset generatedAt, string reason, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var db = Context();
        await db.IngestStatus.Where(s => s.Id == 1).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.LastRefusalFor, generatedAt)
            .SetProperty(s => s.LastRefusalReason, reason)
            .SetProperty(s => s.LastRefusalAt, now), ct);
    }

    private async Task UpdateIngestStatusAsync(DateTimeOffset? manifestGeneratedAt, DateTimeOffset? staleFailureFor, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync(ct);
        await using var cmd = Command(conn, null, """
            MERGE IngestStatus WITH (HOLDLOCK) AS t
            USING (SELECT 1 AS Id) AS s ON t.Id = s.Id
            WHEN MATCHED THEN UPDATE SET LastCheckedAt = @now, LastManifestGeneratedAt = COALESCE(@gen, t.LastManifestGeneratedAt),
                LastStaleFailureFor = COALESCE(@stale, t.LastStaleFailureFor)
            WHEN NOT MATCHED THEN INSERT (Id, LastCheckedAt, LastManifestGeneratedAt, LastStaleFailureFor) VALUES (1, @now, @gen, @stale);
            """);
        cmd.Parameters.Add("@now", SqlDbType.DateTimeOffset).Value = clock.GetUtcNow();
        cmd.Parameters.Add("@gen", SqlDbType.DateTimeOffset).Value = (object?)manifestGeneratedAt ?? DBNull.Value;
        cmd.Parameters.Add("@stale", SqlDbType.DateTimeOffset).Value = (object?)staleFailureFor ?? DBNull.Value;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task MarkAbandonedAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var cutoff = now.AddHours(-AbandonedAfterHours);
        await using var db = Context();
        await db.Runs.Where(r => r.State == RunValues.StateRunning && r.StartedAt < cutoff)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.State, RunValues.StateFailed)
                .SetProperty(r => r.FinishedAt, now)
                .SetProperty(r => r.Error, AbandonedError), ct);
    }

    private async Task<Profile?> LoadProfileAsync(CancellationToken ct)
    {
        await using var db = Context();
        var row = await db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.Id == 1, ct);
        return row is null ? null : ProfileLoader.Load(row.Json);
    }

    /// <summary>Open job ids per source (stage A reads them to find filtered-but-present jobs).</summary>
    private async Task<Dictionary<string, List<string>>> OpenJobIdsAsync(CancellationToken ct)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync(ct);
        await using var cmd = Command(conn, null, "SELECT AtsType, AtsId FROM Jobs WHERE Status = 'open'");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var ats = r.GetString(0);
            if (!result.TryGetValue(ats, out var list)) result[ats] = list = [];
            list.Add(r.GetString(1));
        }
        return result;
    }

    /// <summary>Open jobs whose stored prefilter removal is the ingest filter (the filtered-but-present set of the processed snapshot).</summary>
    private static async Task<IReadOnlySet<(string Ats, string AtsId)>> StoredIngestFilterRemovalsAsync(
        SqlConnection conn, SqlTransaction tx, CancellationToken ct)
    {
        var set = new HashSet<(string, string)>();
        await using var cmd = Command(conn, tx, """
            SELECT j.AtsType, j.AtsId FROM Jobs j JOIN Verdicts v ON v.JobId = j.Id
            WHERE j.Status = 'open' AND v.PrefilterRemovedBy = 'ingest_filter'
            """);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) set.Add((r.GetString(0), r.GetString(1)));
        return set;
    }

    /// <summary>Open jobs from ok sources that the prefilter kept (the us-eng slice), per source; every ok source is listed.</summary>
    private static async Task<SortedDictionary<string, int>> CountUsEngSurvivorsAsync(
        SqlConnection conn, SqlTransaction tx, IReadOnlySet<string> ok, CancellationToken ct)
    {
        var result = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (ok.Count == 0) return result;
        var names = ok.Order(StringComparer.Ordinal).ToList();
        foreach (var n in names) result[n] = 0;
        await using var cmd = Command(conn, tx, $"""
            SELECT j.AtsType, COUNT(*) FROM Jobs j JOIN Verdicts v ON v.JobId = j.Id
            WHERE j.Status = 'open' AND v.PrefilterRemovedBy IS NULL
              AND j.AtsType IN ({string.Join(", ", names.Select((_, i) => $"@s{i}"))})
            GROUP BY j.AtsType
            """);
        for (var i = 0; i < names.Count; i++) cmd.Parameters.Add($"@s{i}", SqlDbType.VarChar, 30).Value = names[i];
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            if (result.ContainsKey(r.GetString(0))) result[r.GetString(0)] = r.GetInt32(1);
        return result;
    }

    /// <summary>The database size from <c>sp_spaceused</c> (its first result's <c>database_size</c>, "N.NN MB").</summary>
    private static async Task<decimal?> DataSizeMbAsync(SqlConnection conn, SqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = Command(conn, tx, "EXEC sp_spaceused");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var text = Convert.ToString(r.GetValue(1), CultureInfo.InvariantCulture)?.Trim() ?? "";
        var number = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return decimal.TryParse(number, NumberStyles.Number, CultureInfo.InvariantCulture, out var mb) ? Math.Round(mb, 2) : null;
    }

    private static SqlCommand Command(SqlConnection conn, SqlTransaction? tx, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        return cmd;
    }

    private JobRadarDbContext Context()
        => new(new DbContextOptionsBuilder<JobRadarDbContext>()
            .UseSqlServer(connection, s => s.CommandTimeout(JobMerger.CommandTimeoutSeconds)).Options);

    private static JobRadarDbContext Context(SqlConnection conn)
        => new(new DbContextOptionsBuilder<JobRadarDbContext>()
            .UseSqlServer(conn, s => s.CommandTimeout(JobMerger.CommandTimeoutSeconds)).Options);
}
