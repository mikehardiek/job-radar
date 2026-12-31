using System.Data;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using Microsoft.Data.SqlClient;

namespace JobRadar.Screening;

/// <summary>
/// Which passes a run makes: the role check (with its second check), the facts (requests A and B), the prune rules' second
/// checks, or all of them. A run with facts or rules rechecks the stored checks first.
/// </summary>
[Flags]
public enum ScreeningPasses
{
    Role = 1,
    Facts = 2,
    Rules = 4,
    All = 7,
}

/// <summary>
/// Per-run limits: the dollar cap shared by all calls, an optional cap on the jobs of each pass, the passes to
/// make, and <paramref name="Rule"/>, which limits the rules pass to one active prune rule. With
/// <paramref name="OnlyJobs"/>, every pass picks only from those jobs and replaces its eligibility (open, not removed by the
/// prefilter) with "open and in the set", so a prefilter-removed job can be screened; stored rows are reused as in any run.
/// </summary>
public sealed record ScreeningLimits(
    decimal MaxUsd, int? MaxJobs, ScreeningPasses Passes = ScreeningPasses.All, string? Rule = null, IReadOnlyCollection<long>? OnlyJobs = null);

/// <summary>
/// What a run did. <see cref="FactCalls"/> counts the calls of requests A and B; <see cref="Rechecked"/> the stored fact
/// and rule second-check rows whose checks were recomputed without a call. <see cref="FailedCalls"/> counts calls stored as
/// <c>not_screened_retry</c>; <see cref="LeftForCap"/> the candidates (role, second check, rule second check or facts job) not called, or
/// not finished, because the spend cap stopped; <see cref="NoDescription"/> the eligible jobs without usable stored
/// text. <see cref="WriterFaulted"/> is true when a row insert failed in any pass of the run: the rows already paid for
/// were kept (or the run threw), and the jobs not yet started were left for the next run.
/// <see cref="RejectedKinds"/> names, in ordinal order, the request kinds that stopped starting calls after
/// <see cref="ScreeningService.PreAnswerRejectionLimit"/> request rejections before any answer of that kind; the
/// other kinds went on. <see cref="ErrorStoppedKinds"/> names, in ordinal order, the request kinds that stopped starting
/// calls after <see cref="ScreeningOptions.MaxConsecutiveErrors"/> failed calls of that kind in a row, while the run as a
/// whole went on. Request kinds of the rule second checks are named <c>verify:&lt;rule&gt;</c>.
/// </summary>
public sealed record ScreeningResult(
    int RoleCalls, int VerifyCalls, int FactCalls, int Rechecked, int FailedCalls, int LeftForCap, int NoDescription,
    bool StoppedOnErrors, bool WriterFaulted, decimal SpentUsd)
{
    /// <summary>The request kinds stopped on rejections (empty when none).</summary>
    public IReadOnlyList<string> RejectedKinds { get; init; } = [];

    /// <summary>The request kinds stopped on their own consecutive errors (empty when none).</summary>
    public IReadOnlyList<string> ErrorStoppedKinds { get; init; } = [];

    /// <summary>The calls of the prune rules' second checks; <see cref="VerifyCalls"/> counts only the role second check.</summary>
    public int RuleCalls { get; init; }

    /// <summary>The stored fact rows the recheck left as they were because their checks threw (they read as not read).</summary>
    public int RecheckFailed { get; init; }

    /// <summary>
    /// The cap the run used: the smallest of <see cref="ScreeningLimits.MaxUsd"/> and what was left of the daily and monthly
    /// budget when it started.
    /// </summary>
    public decimal CapUsd { get; init; }

    /// <summary>What set <see cref="CapUsd"/>: <c>run cap</c>, <c>daily budget</c> or <c>monthly budget</c>.</summary>
    public string CapLimit { get; init; } = SpendBudget.RunCap;

    /// <summary>
    /// The API's refusal of the key (HTTP 401 or 403) when a call got one: the run stopped at once, as every later call
    /// would be refused too. Null otherwise.
    /// </summary>
    public KeyRefusal? KeyRefused { get; init; }

    /// <summary>True when the run, or a request kind, stopped on API errors or request rejections (never for the spend cap).</summary>
    public bool StoppedOnFailures =>StoppedOnErrors || RejectedKinds.Count > 0 || ErrorStoppedKinds.Count > 0;
}

/// <summary>The API refused the key: <see cref="HttpStatus"/> is 401 (invalid, expired or revoked) or 403 (not allowed), <see cref="Error"/> the call's error text.</summary>
public sealed record KeyRefusal(int HttpStatus, string Error)
{
    /// <summary>A refusal of the key rather than of one request.</summary>
    public static bool Is(ModelResult r) => r.StopReason == "error" && r.HttpStatus is 401 or 403;
}

/// <summary>One second check to make: the job, the candidate it is about and the Id of the fact row the candidate came from.</summary>
public sealed record RuleCheckRequest(long JobId, RuleCandidate Candidate, long FactRowId);

/// <summary>
/// The AI screening: calls the model for candidate jobs under a hard spend cap and stores every result as a
/// <c>Screenings</c> row the moment it returns. The role check and its second check run first; then jobs whose role
/// outcome is <see cref="RoleOutcomeKind.Pass"/> or <see cref="RoleOutcomeKind.FlaggedUnsure"/> get the facts of
/// requests A and B. Besides new rows it writes only the checks of stored fact and rule second-check rows (the recheck): verdicts
/// are rebuilt from the stored rows by the prefilter pass that follows. A failed call, an invalid answer or an exhausted
/// retry never fails the run. The caller holds the run lock. The stored model is <see cref="ScreeningOptions.Model"/>,
/// which must equal the adapter's <see cref="IScreeningModel.ModelId"/> (compared case-sensitively), so a stored key
/// always names the model called.
/// </summary>
public sealed class ScreeningService
{
    private readonly string connectionString;
    private readonly IScreeningModel model;
    private readonly ModelPrices prices;
    private readonly ScreeningOptions options;
    private readonly TimeProvider time;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    /// <param name="delay">The wait before a retry; null uses <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    /// <exception cref="ArgumentException">The adapter's model id differs from <see cref="ScreeningOptions.Model"/>.</exception>
    public ScreeningService(string connectionString, IScreeningModel model, ScreeningOptions options, TimeProvider time,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        if (!string.Equals(model.ModelId, options.Model, StringComparison.Ordinal))
            throw new ArgumentException(
                $"The model adapter calls '{model.ModelId}' but Screening:Model is '{options.Model}'; they must be the same.", nameof(model));
        if (!ModelPricing.TryGet(options.Model, out var prices)) throw new ArgumentException(ModelPricing.UnpricedMessage(options.Model), nameof(options));
        this.prices = prices;
        this.connectionString = connectionString;
        this.model = model;
        this.options = options;
        this.time = time;
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// A service that only rechecks: it makes no model call, so it needs no adapter and no price (the budget guards calls, and a
    /// recheck makes none).
    /// </summary>
    private ScreeningService(string connectionString, ScreeningOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        this.connectionString = connectionString;
        this.options = options;
        model = new NoCallModel(options.Model);
        prices = new ModelPrices(0m, 0m, 0m, 0m);   // never read: the model makes no call
        time = TimeProvider.System;
        delay = Task.Delay;
    }

    /// <summary>
    /// <see cref="RecheckAsync(Profile, CancellationToken)"/> without a model or a price check, for <c>screen recheck</c>:
    /// it makes no API call, so it runs for whatever <see cref="ScreeningOptions.Model"/> says.
    /// </summary>
    public static async Task<int> RecheckAsync(string connectionString, ScreeningOptions options, Profile profile, CancellationToken ct,
        Action<int>? failed = null)
    {
        var service = new ScreeningService(connectionString, options);
        var n = await service.RecheckAsync(profile, ct);
        failed?.Invoke(service.RecheckFailed);
        return n;
    }

    /// <summary>The fact rows the last <see cref="RecheckAsync(Profile, CancellationToken)"/> left as they were because their checks threw.</summary>
    public int RecheckFailed { get; private set; }

    /// <summary>The model of a recheck-only service: a call is a bug.</summary>
    private sealed class NoCallModel(string modelId) : IScreeningModel
    {
        public string ModelId { get; } = modelId;

        public Task<ModelResult> CallAsync(ModelRequest request, CancellationToken ct)
            => throw new InvalidOperationException("A recheck makes no model calls.");
    }

    /// <summary>
    /// Request rejections (HTTP 400, 413 or 422) of one kind before any answer of that kind in the run, after which that
    /// kind starts no new call. They are stored without using an attempt.
    /// </summary>
    public const int PreAnswerRejectionLimit = 3;

    /// <summary>Test hook: runs inside the writer's fault callback, after the stop flags are set.</summary>
    internal Action? OnWriterFault { get; init; }

    /// <summary>Test hook: runs in the worker with the job id after the posting is loaded, just before the model call.</summary>
    internal Action<long>? BeforeCall { get; init; }

    /// <summary>Test hook: runs with the request kind inside the quote checks of an <c>ok</c> answer.</summary>
    internal Action<string>? OnCheck { get; init; }

    /// <summary>Test hook: runs with the count of stored rows the recheck's queries returned (fact rows, then verify rows).</summary>
    internal Action<int>? OnRecheckRows { get; init; }

    private const string Bin2 = JobRadarDbContext.BinaryCollation;
    private const string RoleRule = "role";

    /// <summary>
    /// One kind of call. <see cref="Check"/> turns an <c>ok</c> answer and the posting sent into the row's
    /// <c>QuoteVerified</c> (role kinds) or <c>ChecksJson</c> (fact kinds).
    /// </summary>
    private sealed record Pass(string Kind, string? Rule, string PromptVersion, Func<PostingFields, ModelRequest> Request,
        Func<string, bool> Parses, Func<string, PostingFields, (bool? QuoteVerified, string? ChecksJson)> Check)
    {
        /// <summary>The key of the pass's per-kind run state: the kind, or <c>verify:&lt;rule&gt;</c> for a rule second check.</summary>
        public string StateKey { get; init; } = Kind;

        /// <summary>What an <c>ok</c> row stores when <see cref="Check"/> throws; null stores no checks.</summary>
        public Func<(bool? QuoteVerified, string? ChecksJson)>? OnCheckFailed { get; init; }

        /// <summary>A rule second check, not the role one.</summary>
        public bool IsRuleCheck => Kind == ScreeningKinds.Verify && Rule is not null && Rule != RoleRule;
    }

    /// <summary>
    /// The pass of one rule second check: its own prompt and version, answer parse, and the checks against the candidate
    ///; a check that throws still stores the candidate part with <c>checks_failed</c> true.
    /// </summary>
    private Pass RuleVerifyPass(Profile profile, RuleCheckRequest request)
    {
        var c = request.Candidate;
        var rule = c.Rule;
        return new Pass(ScreeningKinds.Verify, rule, ScreeningKey.RuleVerifyPromptVersion(rule),
            f => ScreeningRequests.RuleVerify(rule, f, options),
            t => PruneVerifierAnswer.TryParse(rule, t, out _),
            (t, f) =>
            {
                PruneVerifierAnswer.TryParse(rule, t, out var answer);
                var checks = VerifyChecks.Compute(rule, answer, c, request.FactRowId, ScreeningRequests.Evidence(f), profile.Prune);
                return (checks.QuoteOk, checks.ToJson());
            })
        {
            StateKey = RuleStateKey(rule),
            OnCheckFailed = () => (false, VerifyChecks.CandidateOnly(c, request.FactRowId, checksFailed: true).ToJson()),
        };
    }

    private static string RuleStateKey(string rule) => $"{ScreeningKinds.Verify}:{rule}";

    private Pass RolePass() => new(ScreeningKinds.Role, null, ScreeningKey.RolePromptVersion, f => ScreeningRequests.Role(f, options),
        t => RoleAnswer.TryParse(t, out _),
        (t, f) => (RoleAnswer.TryParse(t, out var a) && QuoteCheck.Verifies(a!.Quote, ScreeningRequests.Evidence(f)), null));

    private Pass VerifyPass() => new(ScreeningKinds.Verify, RoleRule, ScreeningKey.RoleVerifyPromptVersion, f => ScreeningRequests.Verify(f, options),
        t => RoleVerifierAnswer.TryParse(t, out _),
        (t, f) => (RoleVerifierAnswer.TryParse(t, out var a) && QuoteCheck.Verifies(a!.Quote, ScreeningRequests.Evidence(f)), null));

    private Pass APass() => new(ScreeningKinds.ScreenA, null, ScreeningKey.ScreenAPromptVersion, f => ScreeningRequests.ScreenA(f, options),
        t => ScreenAAnswer.TryParse(t, out _), (t, f) => (null, ChecksJson(ScreeningKinds.ScreenA, t, f)));

    /// <summary>Request B of this run: its prompt version and stack list come from the profile.</summary>
    private Pass BPass(StackSettings stack) => new(ScreeningKinds.ScreenB, null, ScreeningKey.ScreenBPromptVersion(stack),
        f => ScreeningRequests.ScreenB(f, stack, options),
        t => ScreenBAnswer.TryParse(t, out _), (t, f) => (null, ChecksJson(ScreeningKinds.ScreenB, t, f)));

    /// <summary>
    /// The quote checks of a fact answer over exactly the posting block sent, or null when the answer does not parse.
    /// </summary>
    private static string? ChecksJson(string kind, string answer, PostingFields f)
    {
        var evidence = ScreeningRequests.Evidence(f);
        var truncated = PostingBlock.IsTruncated(f);
        if (kind == ScreeningKinds.ScreenA)
            return ScreenAAnswer.TryParse(answer, out var a) ? FactChecks.CheckA(a!, evidence, truncated).ToJson() : null;
        return ScreenBAnswer.TryParse(answer, out var b) ? FactChecks.CheckB(b!, evidence, truncated).ToJson() : null;
    }

    private sealed record Posting(PostingFields Fields, string DescriptionHash, int PriorRows);

    /// <summary>A job of the facts pass and the kinds it still needs.</summary>
    private sealed record FactsJob(long JobId, bool NeedsA, bool NeedsB);

    /// <summary>
    /// What one call did. <see cref="KindStopped"/>: its kind stopped on rejections, so no call was made, but other kinds
    /// go on.
    /// </summary>
    private enum CallOutcome { Called, Stopped, KindStopped, Capped, NoDescription }

    /// <summary>
    /// The answer and rejection state of one request kind in the run: <see cref="HasAnswered"/> is 1 once a call of this kind returned an
    /// answer; <see cref="PreAnswerRejections"/> counts its request rejections before that; <see cref="Stopped"/> is 1 once
    /// they reached <see cref="PreAnswerRejectionLimit"/>. <see cref="ConsecutiveErrors"/> counts this kind's failed calls
    /// in a row (only this kind's success resets it), and <see cref="ErrorStopped"/> is 1 once they reached
    /// <see cref="ScreeningOptions.MaxConsecutiveErrors"/>, so a kind that keeps failing cannot run on while another kind
    /// answers.
    /// </summary>
    private sealed class KindState
    {
        public int HasAnswered, PreAnswerRejections, Stopped, ConsecutiveErrors, ErrorStopped;
    }

    /// <summary>
    /// Counters shared by the workers of one run. <see cref="Kinds"/> holds the answer and rejection state of each request kind for the whole
    /// run, across passes. <see cref="WriterFaulted"/> is 1 once a row insert of the current pass failed: no new call
    /// starts, but calls in flight finish and their rows are kept. <see cref="AnyWriterFault"/> is 1 once that
    /// happened in any pass of the run. <see cref="WorkerFaulted"/> is 1 once a worker of the current pass threw: no new
    /// call starts, the calls in flight finish and their rows are stored, and the pass then rethrows the first exception.
    /// </summary>
    private sealed class Tally
    {
        public int RoleCalls, VerifyCalls, RuleCalls, FactCalls, Failed, LeftForCap, NoDescription, ConsecutiveErrors, StoppedOnErrors,
            WriterFaulted, AnyWriterFault, WorkerFaulted;

        /// <summary>The first refusal of the key in the run; set once.</summary>
        public KeyRefusal? KeyRefused;

        /// <summary>What set the run's cap (<see cref="SpendBudget"/>); set before any worker starts.</summary>
        public string CapLimit { get; init; } = SpendBudget.RunCap;

        /// <summary>Filled before any worker starts and never changed after, so concurrent lookups are safe.</summary>
        public Dictionary<string, KindState> Kinds { get; } = new(StringComparer.Ordinal)
        {
            [ScreeningKinds.Role] = new(),
            [ScreeningKinds.Verify] = new(),
            [ScreeningKinds.ScreenA] = new(),
            [ScreeningKinds.ScreenB] = new(),
        };

        public Tally()
        {
            foreach (var rule in PruneRules.All) Kinds[RuleStateKey(rule)] = new KindState();
        }
    }

    private static ref int CallCounter(Tally t, Pass pass)
    {
        if (pass.Kind == ScreeningKinds.Role) return ref t.RoleCalls;
        if (pass.IsRuleCheck) return ref t.RuleCalls;
        if (pass.Kind == ScreeningKinds.Verify) return ref t.VerifyCalls;
        return ref t.FactCalls;
    }

    /// <summary>
    /// One run: with <see cref="ScreeningPasses.Facts"/> or <see cref="ScreeningPasses.Rules"/>, the recheck first (no
    /// calls); with <see cref="ScreeningPasses.Role"/>, the role pass and then the second-check pass; with
    /// <see cref="ScreeningPasses.Rules"/>, the rules pass; with <see cref="ScreeningPasses.Facts"/>, the facts pass,
    /// and with both, the rules pass once more after it, for the jobs read in this run, so a facts backlog cannot starve
    /// the rules. All passes share one spend cap, one consecutive-error counter
    /// and the "has answered" and error state of each request kind, and a stop on errors skips every later pass. A
    /// worker exception lets the calls in flight finish and store their rows, then ends the run with that exception. A kind stopped
    /// on rejections before its first answer starts no new call, and so does a kind whose own calls failed
    /// <see cref="ScreeningOptions.MaxConsecutiveErrors"/> times in a row; the other kinds go on.
    /// </summary>
    /// <param name="finished">Called once with the run's tally when the run ends, also when it throws, so the money
    /// already spent is always reported.</param>
    /// <exception cref="ArgumentException"><see cref="ScreeningLimits.Rule"/> names no active prune rule (nothing is called).</exception>
    public async Task<ScreeningResult> RunAsync(Profile profile, long? runId, ScreeningLimits limits, CancellationToken ct,
        Action<ScreeningResult>? finished = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.Rule is { } only && RuleLimitProblem(only, profile) is { } problem) throw new ArgumentException(problem, nameof(limits));
        onlyJobs.Value = OnlyJobsText(limits.OnlyJobs);
        // The budget is read once, under the run lock the caller holds, so two commands never see the same money left.
        var (capUsd, capLimit) = await SpendBudget.CapAsync(connectionString, limits.MaxUsd, options, time.GetUtcNow(), ct);
        var cap = new SpendCap(capUsd);
        var tally = new Tally { CapLimit = capLimit };
        var facts = limits.Passes.HasFlag(ScreeningPasses.Facts);
        var rules = limits.Passes.HasFlag(ScreeningPasses.Rules);
        var rechecked = 0;
        RecheckFailed = 0;
        try
        {
            // The rules pass decides from the stored checks, so they are brought to the current version first: a version
            // bump alone never makes a paid call.
            if (facts || rules) rechecked = await RecheckAsync(profile, ct);
            tally.NoDescription = await CountNoDescriptionAsync(ct);

            if (limits.Passes.HasFlag(ScreeningPasses.Role))
            {
                var rolePass = RolePass();
                var roleIds = await SelectRoleCandidatesAsync(rolePass, limits.MaxJobs, ct);
                await RunPassAsync(roleIds, tally, (id, writer, token) => ScreenOneAsync(rolePass, id, runId, cap, tally, writer, token), ct);

                if (Volatile.Read(ref tally.StoppedOnErrors) == 0)
                {
                    var verifyPass = VerifyPass();
                    var verifyIds = await SelectVerifyCandidatesAsync(profile, limits.MaxJobs, ct);
                    await RunPassAsync(verifyIds, tally, (id, writer, token) => ScreenOneAsync(verifyPass, id, runId, cap, tally, writer, token), ct);
                }
            }

            var asked = new HashSet<(long JobId, string Rule)>();
            if (rules && Volatile.Read(ref tally.StoppedOnErrors) == 0) await RulesPassAsync(profile, limits, runId, cap, tally, asked, ct);

            if (facts && Volatile.Read(ref tally.StoppedOnErrors) == 0)
            {
                var a = APass();
                var b = BPass(profile.Stack);
                var jobs = await SelectFactsCandidatesAsync(profile, limits.MaxJobs, ct);
                await RunPassAsync(jobs, tally, (job, writer, token) => FactsJobAsync(job, a, b, runId, cap, tally, writer, token), ct);

                // The jobs read just now; a rule already asked about in this run (a failed call, say) waits for the next run.
                if (rules && Volatile.Read(ref tally.StoppedOnErrors) == 0) await RulesPassAsync(profile, limits, runId, cap, tally, asked, ct);
            }

            return Result(tally, rechecked, RecheckFailed, cap);
        }
        finally
        {
            finished?.Invoke(Result(tally, rechecked, RecheckFailed, cap));
        }
    }

    private static ScreeningResult Result(Tally tally, int rechecked, int recheckFailed, SpendCap cap)
    {
        List<string> KindsWhere(Func<KindState, bool> stopped) =>
            [.. tally.Kinds.Where(k => stopped(k.Value)).Select(k => k.Key).Order(StringComparer.Ordinal)];
        return new ScreeningResult(Volatile.Read(ref tally.RoleCalls), Volatile.Read(ref tally.VerifyCalls),
            Volatile.Read(ref tally.FactCalls), rechecked, Volatile.Read(ref tally.Failed), Volatile.Read(ref tally.LeftForCap),
            Volatile.Read(ref tally.NoDescription), Volatile.Read(ref tally.StoppedOnErrors) == 1,
            Volatile.Read(ref tally.AnyWriterFault) == 1, cap.Spent)
        {
            RejectedKinds = KindsWhere(k => Volatile.Read(ref k.Stopped) == 1),
            ErrorStoppedKinds = KindsWhere(k => Volatile.Read(ref k.ErrorStopped) == 1),
            RuleCalls = Volatile.Read(ref tally.RuleCalls),
            RecheckFailed = recheckFailed,
            CapUsd = cap.MaxUsd,
            CapLimit = tally.CapLimit,
            KeyRefused = Volatile.Read(ref tally.KeyRefused),
        };
    }

    /// <summary>
    /// The second checks of the prune rules: one call per request, stored as a <c>verify</c> row of the rule with
    /// its checks against the candidate, through the same spend cap, retries and writer as the other passes. Each rule
    /// has its own run state (<c>verify:&lt;rule&gt;</c>), so one rule's rejections or errors stop only that rule. Only
    /// <see cref="ScreeningLimits.MaxUsd"/> of <paramref name="limits"/> is used; the caller chooses the requests. The caller
    /// holds the run lock.
    /// </summary>
    internal async Task<ScreeningResult> RunRuleChecksAsync(
        Profile profile, IReadOnlyList<RuleCheckRequest> requests, long? runId, ScreeningLimits limits, CancellationToken ct,
        Action<ScreeningResult>? finished = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(limits);
        var (capUsd, capLimit) = await SpendBudget.CapAsync(connectionString, limits.MaxUsd, options, time.GetUtcNow(), ct);
        var cap = new SpendCap(capUsd);
        var tally = new Tally { CapLimit = capLimit };
        try
        {
            await RunPassAsync(requests, tally,
                (request, writer, token) => ScreenOneAsync(RuleVerifyPass(profile, request), request.JobId, runId, cap, tally, writer, token), ct);
            return Result(tally, 0, 0, cap);
        }
        finally
        {
            finished?.Invoke(Result(tally, 0, 0, cap));
        }
    }

    /// <summary>
    /// Why <paramref name="rule"/> cannot limit a rules pass under <paramref name="profile"/> (it is not a prune rule, or it
    /// is not in <c>prune.rules</c>), or null when it can.
    /// </summary>
    public static string? RuleLimitProblem(string rule, Profile profile)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(profile);
        if (!PruneRules.Checked.Contains(rule, StringComparer.Ordinal))
            return $"Unknown rule '{rule}'; known: {string.Join(", ", PruneRules.Checked)}.";
        if (!profile.Prune.Rules.Contains(rule, StringComparer.Ordinal))
            return $"The {rule} rule is not active; add it to prune.rules first.";
        return null;
    }

    /// <summary>
    /// The rules pass: one second check per pending (job, rule), for the jobs chosen by
    /// <see cref="SelectRuleRequestsAsync"/>, through the run's cap, tally and writer. Pairs in <paramref name="asked"/>
    /// (requested by an earlier rules pass of the run) are skipped, and this pass's pairs are added to it.
    /// </summary>
    private async Task RulesPassAsync(Profile profile, ScreeningLimits limits, long? runId, SpendCap cap, Tally tally,
        HashSet<(long JobId, string Rule)> asked, CancellationToken ct)
    {
        var requests = await SelectRuleRequestsAsync(profile, limits.MaxJobs, limits.Rule, asked, ct);
        foreach (var r in requests) asked.Add((r.JobId, r.Candidate.Rule));
        await RunPassAsync(requests, tally,
            (request, writer, token) => ScreenOneAsync(RuleVerifyPass(profile, request), request.JobId, runId, cap, tally, writer, token), ct);
    }

    /// <summary>
    /// Eligible, usable jobs whose role outcome is <see cref="RoleOutcomeKind.Pass"/> or
    /// <see cref="RoleOutcomeKind.FlaggedUnsure"/> and that have a <see cref="RuleOutcomeKind.Pending"/> rule (shadow or
    /// enforcing), with no condition on the other fact kind; newest first, the first <paramref name="maxJobs"/> after
    /// filtering, with one request for each of a job's pending rules (only <paramref name="rule"/> when given, and none in
    /// <paramref name="skip"/>). A job an enforcing rule already removes is skipped: its other checks would change nothing.
    /// </summary>
    private async Task<List<RuleCheckRequest>> SelectRuleRequestsAsync(
        Profile profile, int? maxJobs, string? rule, IReadOnlySet<(long JobId, string Rule)> skip, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var outcomes = await AiVerdicts.DecideAsync(conn, null, profile, Inputs, ct);
        var pending = new Dictionary<long, List<RuleCheckRequest>>();
        foreach (var (jobId, o) in outcomes)
        {
            if (o.Role.Kind is not (RoleOutcomeKind.Pass or RoleOutcomeKind.FlaggedUnsure)) continue;
            if (o.Rules.Any(r => r.Kind == RuleOutcomeKind.Removed && r.Enforcing)) continue;
            var requests = new List<RuleCheckRequest>();
            foreach (var c in o.Facts.Candidates)
            {
                if ((rule is not null && c.Rule != rule) || skip.Contains((jobId, c.Rule))) continue;
                if (o.Facts.FactRowId(c) is not { } factRowId) continue;
                if (o.Rules.Any(r => r.Rule == c.Rule && r.Kind == RuleOutcomeKind.Pending)) requests.Add(new RuleCheckRequest(jobId, c, factRowId));
            }
            if (requests.Count > 0) pending[jobId] = requests;
        }
        if (pending.Count == 0) return [];
        return [.. (await EligibleNewestFirstAsync(conn, ct)).Where(pending.ContainsKey).Take(Math.Max(0, maxJobs ?? int.MaxValue))
            .SelectMany(id => pending[id])];
    }

    private ScreeningInputs Inputs => new(options.Model, options.MaxAttempts);

    /// <summary>
    /// The free recheck, in order: the fact rows of another check version (<see cref="RecheckFactsAsync"/>), then the
    /// candidates are rebuilt from the new checks and the matching rule second checks recomputed
    /// (<see cref="RecheckVerifyAsync"/>). No model call. Returns how many rows were updated. The caller holds the run lock.
    /// </summary>
    public async Task<int> RecheckAsync(Profile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        RecheckFailed = 0;
        var facts = await RecheckFactsAsync(profile, ct);
        return facts + await RecheckVerifyAsync(profile, ct);
    }

    /// <summary>
    /// Recomputes, without a model call, the quote checks of every <c>ok</c> <c>screen_a</c> or <c>screen_b</c> row of
    /// the current key whose stored checks are missing, not JSON or of another <see cref="FactChecks.Version"/> (picked in
    /// SQL, so current rows are never read), from its stored answer and the current posting block, and updates them in
    /// place. A row whose answer no longer parses is left as it is (it reads as exhausted). A row whose checks throw is left
    /// as it is and counted in <see cref="RecheckFailed"/>; the other rows go on. Returns how many rows were updated.
    /// </summary>
    private async Task<int> RecheckFactsAsync(Profile profile, CancellationToken ct)
    {
        var stale = new List<(long Id, long JobId, string Kind, string Hash, string Answer)>();
        await using (var conn = await OpenAsync(ct))
        await using (var cmd = Command(conn, $"""
            SELECT s.Id, s.JobId, s.Kind, s.DescriptionHash, s.ResultJson FROM Screenings s
            JOIN JobDescriptions d ON d.JobId = s.JobId
            WHERE {Usable} AND s.State = '{ScreeningStates.Ok}' AND s.[Rule] IS NULL AND s.ResultJson IS NOT NULL
              AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2} AND s.Model COLLATE {Bin2} = @model
              AND ((s.Kind = '{ScreeningKinds.ScreenA}' AND s.PromptVersion COLLATE {Bin2} = @aVersion)
                OR (s.Kind = '{ScreeningKinds.ScreenB}' AND s.PromptVersion COLLATE {Bin2} = @bVersion))
              AND 1 = CASE
                  WHEN s.ChecksJson IS NULL OR ISJSON(s.ChecksJson) <> 1 THEN 1
                  WHEN TRY_CONVERT(int, JSON_VALUE(s.ChecksJson, '$.version')) = @checksVersion THEN 0
                  ELSE 1 END
            ORDER BY s.JobId, s.Id;
            """))
        {
            cmd.Parameters.Add("@aVersion", SqlDbType.VarChar, 30).Value = ScreeningKey.ScreenAPromptVersion;
            cmd.Parameters.Add("@bVersion", SqlDbType.VarChar, 30).Value = ScreeningKey.ScreenBPromptVersion(profile.Stack);
            cmd.Parameters.Add("@checksVersion", SqlDbType.Int).Value = FactChecks.Version;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                stale.Add((r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        }
        OnRecheckRows?.Invoke(stale.Count);

        var updated = 0;
        foreach (var job in stale.GroupBy(s => s.JobId))
        {
            var posting = await LoadPostingAsync(null, job.Key, ct);
            if (posting is null) continue;
            foreach (var row in job)
            {
                if (!string.Equals(row.Hash, posting.DescriptionHash, StringComparison.Ordinal)) continue;
                string? json;
                try
                {
                    OnCheck?.Invoke(row.Kind);
                    json = ChecksJson(row.Kind, row.Answer, posting.Fields);
                }
                catch (Exception)
                {
                    // One bad row never fails the command: it stays stale, reads as not read and is flagged, never removed.
                    RecheckFailed++;
                    continue;
                }
                if (json is null) continue;
                updated += await UpdateChecksAsync(row.Id, json, null, ct);
            }
        }
        return updated;
    }

    /// <summary>
    /// Recomputes the text checks of the prune rules' <c>ok</c> second checks of the current key whose stored checks are of
    /// another <see cref="VerifyChecks.CurrentVersion"/> or text version, or have <c>checks_failed</c> (picked in SQL), but
    /// only when the stored candidate part (fact row Id, candidate key, quote, subject and branch) equals the job's current
    /// candidate for the rule, rebuilt from the stored fact rows by the code the verdict rebuild uses. The checks are
    /// computed from the stored answer and the current posting block with no call; checks that throw are stored as the
    /// candidate part with <c>checks_failed</c>. Any other row is left alone: it no longer counts, and the rule goes back
    /// to pending. Returns how many rows changed.
    /// </summary>
    private async Task<int> RecheckVerifyAsync(Profile profile, CancellationToken ct)
    {
        var stale = new List<(long Id, long JobId, string Rule, string Hash, string Answer, string Checks)>();
        await using (var conn = await OpenAsync(ct))
        {
            await using var cmd = Command(conn, "");
            var keys = new List<string>();
            for (var i = 0; i < PruneRules.Checked.Count; i++)
            {
                keys.Add($"(@r{i}, @v{i})");
                cmd.Parameters.Add($"@r{i}", SqlDbType.VarChar, 40).Value = PruneRules.Checked[i];
                cmd.Parameters.Add($"@v{i}", SqlDbType.VarChar, 30).Value = ScreeningKey.RuleVerifyPromptVersion(PruneRules.Checked[i]);
            }
            cmd.CommandText = $"""
                SELECT s.Id, s.JobId, k.[Rule], s.DescriptionHash, s.ResultJson, s.ChecksJson FROM Screenings s
                JOIN Jobs j ON j.Id = s.JobId
                JOIN JobDescriptions d ON d.JobId = s.JobId
                JOIN (VALUES {string.Join(", ", keys)}) AS k([Rule], PromptVersion)
                  ON s.[Rule] COLLATE {Bin2} = k.[Rule] COLLATE {Bin2} AND s.PromptVersion COLLATE {Bin2} = k.PromptVersion COLLATE {Bin2}
                WHERE {Usable} AND j.Status = 'open' AND s.Kind = '{ScreeningKinds.Verify}' AND s.State = '{ScreeningStates.Ok}'
                  AND s.ResultJson IS NOT NULL AND s.ChecksJson IS NOT NULL
                  AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2} AND s.Model COLLATE {Bin2} = @model
                  AND 1 = CASE
                      WHEN ISJSON(s.ChecksJson) <> 1 THEN 0
                      WHEN TRY_CONVERT(int, JSON_VALUE(s.ChecksJson, '$.version')) = @verifyVersion
                       AND TRY_CONVERT(int, JSON_VALUE(s.ChecksJson, '$.text_version')) = @textVersion
                       AND JSON_VALUE(s.ChecksJson, '$.checks_failed') = 'false'
                       AND JSON_VALUE(s.ChecksJson, '$.keep_key') COLLATE {Bin2} = @keepKey THEN 0
                      ELSE 1 END
                ORDER BY s.JobId, s.Id;
                """;
            cmd.Parameters.Add("@keepKey", SqlDbType.VarChar, 16).Value = profile.Prune.KeepCloudsKey;
            cmd.Parameters.Add("@verifyVersion", SqlDbType.Int).Value = VerifyChecks.CurrentVersion;
            cmd.Parameters.Add("@textVersion", SqlDbType.Int).Value = FactChecks.Version;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                stale.Add((r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)));
        }
        OnRecheckRows?.Invoke(stale.Count);
        if (stale.Count == 0) return 0;

        IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)> outcomes;
        await using (var conn = await OpenAsync(ct))
            outcomes = await AiVerdicts.DecideAsync(conn, null, profile, Inputs, ct);

        var updated = 0;
        foreach (var job in stale.GroupBy(s => s.JobId))
        {
            if (!outcomes.TryGetValue(job.Key, out var o)) continue;
            Posting? posting = null;
            foreach (var row in job)
            {
                if (VerifyChecks.FromJson(row.Checks) is not { } stored) continue;
                if (o.Facts.Candidates.FirstOrDefault(x => x.Rule == row.Rule) is not { } c) continue;
                if (o.Facts.FactRowId(c) is not { } factRowId || !stored.IsFor(c, factRowId)) continue;
                posting ??= await LoadPostingAsync(null, job.Key, ct);
                if (posting is null) break;
                if (!string.Equals(row.Hash, posting.DescriptionHash, StringComparison.Ordinal)) continue;

                VerifyChecks checks;
                try
                {
                    PruneVerifierAnswer.TryParse(row.Rule, row.Answer, out var answer);
                    checks = VerifyChecks.Compute(row.Rule, answer, c, factRowId, ScreeningRequests.Evidence(posting.Fields), profile.Prune);
                }
                catch (Exception)
                {
                    checks = VerifyChecks.CandidateOnly(c, factRowId, checksFailed: true);
                }
                var json = checks.ToJson();
                if (string.Equals(json, row.Checks, StringComparison.Ordinal)) continue;
                updated += await UpdateChecksAsync(row.Id, json, checks.QuoteOk, ct);
            }
        }
        return updated;
    }

    /// <summary>Writes a row's recomputed <c>ChecksJson</c> (and, for a second check, its <c>QuoteVerified</c>).</summary>
    private async Task<int> UpdateChecksAsync(long id, string json, bool? quoteVerified, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Command(conn, quoteVerified is null
            ? "UPDATE Screenings SET ChecksJson = @checks WHERE Id = @id;"
            : "UPDATE Screenings SET ChecksJson = @checks, QuoteVerified = @quote WHERE Id = @id;");
        cmd.Parameters.Add("@checks", SqlDbType.NVarChar, -1).Value = json;
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        if (quoteVerified is { } q) cmd.Parameters.Add("@quote", SqlDbType.Bit).Value = q;
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Runs <paramref name="work"/> over <paramref name="items"/> with one writer for the pass. An exception in one worker
    /// does not cancel the others: it stops new calls (like a writer fault), the calls in flight finish and their rows are
    /// stored, and the first exception is rethrown once the pass is done.
    /// </summary>
    private async Task RunPassAsync<T>(IReadOnlyList<T> items, Tally tally, Func<T, ScreeningWriter, CancellationToken, Task> work,
        CancellationToken ct)
    {
        if (items.Count == 0) return;
        // Each pass has its own writer, so a fault of an earlier pass whose rows were all saved in the end does not carry over.
        Volatile.Write(ref tally.WriterFaulted, 0);
        Volatile.Write(ref tally.WorkerFaulted, 0);
        var writer = new ScreeningWriter(connectionString, () =>
        {
            Volatile.Write(ref tally.WriterFaulted, 1);
            Volatile.Write(ref tally.AnyWriterFault, 1);
            OnWriterFault?.Invoke();
        });
        ExceptionDispatchInfo? firstFault = null;
        try
        {
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Concurrency), CancellationToken = ct };
            // The body never throws, so ForEachAsync never cancels the calls of the other workers; only the caller's token does.
            await Parallel.ForEachAsync(items, parallel, async (item, _) =>
            {
                try
                {
                    await work(item, writer, ct);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref tally.WorkerFaulted, 1);
                    Interlocked.CompareExchange(ref firstFault, ExceptionDispatchInfo.Capture(ex), null);
                }
            });
        }
        finally
        {
            // Every row received, even after an insert failure, is stored before this returns or throws; a row still
            // unsaved surfaces its insert failure here.
            await writer.CompleteAsync();
        }
        firstFault?.Throw();
    }

    private async Task ScreenOneAsync(Pass pass, long jobId, long? runId, SpendCap cap, Tally tally, ScreeningWriter writer, CancellationToken ct)
    {
        switch (await CallAsync(pass, jobId, runId, cap, tally, writer, ct))
        {
            case CallOutcome.Capped: Interlocked.Increment(ref tally.LeftForCap); break;
            case CallOutcome.NoDescription: Interlocked.Increment(ref tally.NoDescription); break;
        }
    }

    /// <summary>
    /// One job of the facts pass: its missing calls, A then B, each through the cap. A job the cap stops before its last
    /// call counts once in LeftForCap. Only at <see cref="ScreeningOptions.Concurrency"/> 1 does a capped run finish the
    /// job it started before it starts a new one; with more workers, up to Concurrency jobs can be left half read, and the
    /// next run picks them up first. A kind stopped on rejections is skipped and the job's other kind is still called.
    /// </summary>
    private async Task FactsJobAsync(FactsJob job, Pass a, Pass b, long? runId, SpendCap cap, Tally tally, ScreeningWriter writer,
        CancellationToken ct)
    {
        var passes = new List<Pass>(2);
        if (job.NeedsA) passes.Add(a);
        if (job.NeedsB) passes.Add(b);
        foreach (var pass in passes)
        {
            switch (await CallAsync(pass, job.JobId, runId, cap, tally, writer, ct))
            {
                case CallOutcome.Called or CallOutcome.KindStopped: continue;
                case CallOutcome.Capped: Interlocked.Increment(ref tally.LeftForCap); return;
                case CallOutcome.NoDescription: Interlocked.Increment(ref tally.NoDescription); return;
                default: return;
            }
        }
    }

    /// <summary>One call of <paramref name="pass"/> for the job, stored through <paramref name="writer"/>.</summary>
    private async Task<CallOutcome> CallAsync(Pass pass, long jobId, long? runId, SpendCap cap, Tally tally, ScreeningWriter writer,
        CancellationToken ct)
    {
        if (Volatile.Read(ref tally.StoppedOnErrors) == 1 || Volatile.Read(ref tally.WriterFaulted) == 1
            || Volatile.Read(ref tally.WorkerFaulted) == 1) return CallOutcome.Stopped;
        var kind = tally.Kinds[pass.StateKey];
        if (Volatile.Read(ref kind.Stopped) == 1 || Volatile.Read(ref kind.ErrorStopped) == 1) return CallOutcome.KindStopped;
        if (cap.Stopped) return CallOutcome.Capped;

        var posting = await LoadPostingAsync(pass, jobId, ct);
        if (posting is null) return CallOutcome.NoDescription;

        var request = pass.Request(posting.Fields);
        BeforeCall?.Invoke(jobId);
        if (await CappedCall.TryAsync(model, prices, request, cap, options.TransportRetries, delay, ct) is not { } result)
            return CallOutcome.Capped;
        Interlocked.Increment(ref CallCounter(tally, pass));

        if (ScreeningClassifier.IsAnswer(result)) Volatile.Write(ref kind.HasAnswered, 1);
        var hasAnswered = Volatile.Read(ref kind.HasAnswered) == 1;
        if (KeyRefusal.Is(result))
        {
            // A refused key refuses every call: stop the whole run now and keep why, so the run can report it.
            Interlocked.CompareExchange(ref tally.KeyRefused, new KeyRefusal(result.HttpStatus!.Value, result.Error ?? "no error text"), null);
            Volatile.Write(ref tally.StoppedOnErrors, 1);
        }
        else if (result.StopReason == "error")
        {
            if (!hasAnswered && ScreeningClassifier.IsRequestDefect(result))
            {
                // Before this kind's first answer a rejection may be shared by every call of the kind or be one job's own
                // defect: it uses no attempt, and only this kind stops after a few, so one bad job cannot stall the run.
                if (Interlocked.Increment(ref kind.PreAnswerRejections) >= PreAnswerRejectionLimit) Volatile.Write(ref kind.Stopped, 1);
            }
            else
            {
                // The run's counter (any success resets it) stops the whole run, as for a bad key; the kind's own counter
                // (only this kind's success resets it) stops a kind that keeps failing while another kind answers.
                var runErrors = Interlocked.Increment(ref tally.ConsecutiveErrors);
                var kindErrors = Interlocked.Increment(ref kind.ConsecutiveErrors);
                if (runErrors >= options.MaxConsecutiveErrors) Volatile.Write(ref tally.StoppedOnErrors, 1);
                else if (kindErrors >= options.MaxConsecutiveErrors) Volatile.Write(ref kind.ErrorStopped, 1);
            }
        }
        else
        {
            Volatile.Write(ref tally.ConsecutiveErrors, 0);
            Volatile.Write(ref kind.ConsecutiveErrors, 0);
        }

        var c = ScreeningClassifier.Classify(result, pass.Parses, hasAnswered);
        if (c.State != ScreeningStates.Ok) Interlocked.Increment(ref tally.Failed);
        var (quoteVerified, checksJson) = c.State == ScreeningStates.Ok ? SafeCheck(pass, result.Text!, posting.Fields) : (null, null);
        writer.Add(new ScreeningRow
        {
            JobId = jobId,
            Kind = pass.Kind,
            Rule = pass.Rule,
            DescriptionHash = posting.DescriptionHash,
            Model = options.Model,
            PromptVersion = pass.PromptVersion,
            State = c.State,
            Reason = c.Reason,
            CountsAsAttempt = c.CountsAsAttempt,
            StopReason = result.StopReason,
            ResultJson = result.Text,
            QuoteVerified = quoteVerified,
            ChecksJson = checksJson,
            FieldsHash = SafeFieldsHash(posting.Fields),
            Transport = "sync",
            RunId = runId,
            Attempt = posting.PriorRows + 1,
            InputTokens = result.InputTokens,
            OutputTokens = result.OutputTokens,
            CacheWriteTokens = result.CacheWriteTokens,
            CacheReadTokens = result.CacheReadTokens,
            CostUsd = result.CostUsd,
            CreatedAt = time.GetUtcNow(),
        });
        return CallOutcome.Called;
    }

    /// <summary>
    /// The hash of the ATS fields the call was built from. It must not lose the row: when it throws, the row is
    /// stored without it, which reads as not fields-current (a re-read, never a removal).
    /// </summary>
    private static string? SafeFieldsHash(PostingFields fields)
    {
        try
        {
            return PostingBlock.FieldsHash(fields);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The quote checks of a paid <c>ok</c> answer. They must not lose the row: when they throw (a regex timeout in
    /// <see cref="PostingBlock.Build"/>, say), the row is stored without them. A fact row then has no <c>ChecksJson</c>, so
    /// the next recheck repairs it; a role row has no <c>QuoteVerified</c>, which reads as a quote not found (kept and
    /// flagged, never removed).
    /// </summary>
    private (bool? QuoteVerified, string? ChecksJson) SafeCheck(Pass pass, string text, PostingFields fields)
    {
        try
        {
            OnCheck?.Invoke(pass.Kind);
            return pass.Check(text, fields);
        }
        catch (Exception)
        {
            try
            {
                return pass.OnCheckFailed?.Invoke() ?? (null, null);
            }
            catch (Exception)
            {
                return (null, null);
            }
        }
    }

    /// <summary>
    /// The screening key of a row <c>s</c> for the job <c>j</c> and its description <c>d</c>. The prompt version is the
    /// parameter <c>@promptVersion</c> (B's depends on the profile), added by <see cref="AddPromptVersion"/>.
    /// </summary>
    private static string KeyOf(Pass pass) => $"""
        s.JobId = j.Id AND s.Kind = '{pass.Kind}' AND {(pass.Rule is null ? "s.[Rule] IS NULL" : $"s.[Rule] = '{pass.Rule}'")}
        AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
        AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @promptVersion
        """;

    private static void AddPromptVersion(SqlCommand cmd, Pass pass) =>
        cmd.Parameters.Add("@promptVersion", SqlDbType.VarChar, 30).Value = pass.PromptVersion;

    private static readonly string Usable = $"d.Compressed IS NOT NULL AND {AiVerdicts.UsableDescription}";
    private const string PrefilterEligible = "j.Status = 'open' AND v.PrefilterRemovedBy IS NULL";
    private const string InOnlyJobs = "j.Status = 'open' AND j.Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@only, ','))";

    /// <summary>
    /// The run's explicit job set as a comma list, or null for none; set at the start of each run. Async-local, so
    /// two runs on one service instance each keep their own set.
    /// </summary>
    private readonly AsyncLocal<string?> onlyJobs = new();

    /// <summary>Open and not removed by the prefilter; with an explicit job set, open and in the set.</summary>
    private string Eligible => onlyJobs.Value is null ? PrefilterEligible : InOnlyJobs;

    private static string? OnlyJobsText(IReadOnlyCollection<long>? jobs) =>
        jobs is null ? null : jobs.Count == 0 ? "0" : string.Join(",", jobs.Distinct().Order().Select(j => j.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    private const string Newest = "CASE WHEN j.PostedAt IS NULL THEN 1 ELSE 0 END, j.PostedAt DESC, j.FirstSeen DESC, j.Id";

    private async Task<int> CountNoDescriptionAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Command(conn, $"""
            SELECT COUNT(*) FROM Jobs j
            JOIN Verdicts v ON v.JobId = j.Id
            LEFT JOIN JobDescriptions d ON d.JobId = j.Id
            WHERE {Eligible} AND (d.JobId IS NULL OR NOT ({Usable}));
            """);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private async Task<List<long>> SelectRoleCandidatesAsync(Pass rolePass, int? maxJobs, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Command(conn, $"""
            SELECT TOP (@take) j.Id FROM Jobs j
            JOIN Verdicts v ON v.JobId = j.Id
            JOIN JobDescriptions d ON d.JobId = j.Id
            WHERE {Eligible} AND {Usable}
              AND NOT EXISTS (SELECT 1 FROM Screenings s WHERE {KeyOf(rolePass)} AND s.State = '{ScreeningStates.Ok}')
              AND (SELECT COUNT(*) FROM Screenings s WHERE {KeyOf(rolePass)} AND s.CountsAsAttempt = 1) < @maxAttempts
            ORDER BY {Newest};
            """);
        AddPromptVersion(cmd, rolePass);
        cmd.Parameters.Add("@take", SqlDbType.Int).Value = Math.Max(0, maxJobs ?? int.MaxValue);
        cmd.Parameters.Add("@maxAttempts", SqlDbType.Int).Value = options.MaxAttempts;
        return await ReadIdsAsync(cmd, ct);
    }

    /// <summary>
    /// Jobs whose decision from stored rows is <see cref="RoleOutcomeKind.NeedsVerifier"/> (a job past its attempts
    /// decides as flagged unsure instead, so it is not picked), skipping jobs the prefilter removed: filtered first, then
    /// the first <paramref name="maxJobs"/> newest first.
    /// </summary>
    private async Task<List<long>> SelectVerifyCandidatesAsync(Profile profile, int? maxJobs, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var outcomes = await AiVerdicts.DecideAsync(conn, null, profile, Inputs, ct);
        var needs = outcomes.Where(o => o.Value.Role.Kind == RoleOutcomeKind.NeedsVerifier).Select(o => o.Key).ToHashSet();
        if (needs.Count == 0) return [];
        return [.. (await EligibleNewestFirstAsync(conn, ct)).Where(needs.Contains).Take(Math.Max(0, maxJobs ?? int.MaxValue))];
    }

    /// <summary>
    /// Eligible, usable jobs whose role outcome is <see cref="RoleOutcomeKind.Pass"/> or
    /// <see cref="RoleOutcomeKind.FlaggedUnsure"/> and that miss A or B (no <c>ok</c> row for the current key and
    /// counted attempts below the limit; an exhausted kind is not called again), or that need A read again because an
    /// active field rule's candidate is <see cref="RuleOutcomeKind.NeedsReread"/> and no enforcing rule already removes the
    /// job (a <c>NeedsReread</c> outcome means re-reads are left). Jobs that already have one kind come first,
    /// then newest first; the first <paramref name="maxJobs"/> after filtering.
    /// </summary>
    private async Task<List<FactsJob>> SelectFactsCandidatesAsync(Profile profile, int? maxJobs, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var outcomes = await AiVerdicts.DecideAsync(conn, null, profile, Inputs, ct);
        var wanted = outcomes
            .Where(o => o.Value.Role.Kind is RoleOutcomeKind.Pass or RoleOutcomeKind.FlaggedUnsure
                        && (o.Value.Facts.A == FactKindState.Missing || o.Value.Facts.B == FactKindState.Missing || NeedsReread(o.Value.Rules)))
            .ToDictionary(o => o.Key, o => (o.Value.Facts, Reread: NeedsReread(o.Value.Rules)));
        if (wanted.Count == 0) return [];
        return [.. (await EligibleNewestFirstAsync(conn, ct))
            .Where(wanted.ContainsKey)
            .Select(id => (Id: id, wanted[id].Facts, wanted[id].Reread))
            .OrderBy(j => j.Facts.A == FactKindState.Read || j.Facts.B == FactKindState.Read ? 0 : 1)   // stable: newest first within each group
            .Take(Math.Max(0, maxJobs ?? int.MaxValue))
            .Select(j => new FactsJob(j.Id, j.Facts.A == FactKindState.Missing || j.Reread, j.Facts.B == FactKindState.Missing))];

        // An active field rule's candidate waits for a re-read of A, and no enforcing rule already removes the job.
        bool NeedsReread(IReadOnlyList<RuleOutcome> rules) =>
            !rules.Any(r => r.Kind == RuleOutcomeKind.Removed && r.Enforcing)
            && rules.Any(r => r.Kind == RuleOutcomeKind.NeedsReread && profile.Prune.Rules.Contains(r.Rule, StringComparer.Ordinal));
    }

    /// <summary>Eligible jobs with usable text, newest first.</summary>
    private async Task<List<long>> EligibleNewestFirstAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = Command(conn, $"""
            SELECT j.Id FROM Jobs j
            JOIN Verdicts v ON v.JobId = j.Id
            JOIN JobDescriptions d ON d.JobId = j.Id
            WHERE {Eligible} AND {Usable}
            ORDER BY {Newest};
            """);
        return await ReadIdsAsync(cmd, ct);
    }

    /// <summary>
    /// The job's posting fields and stored text with its DescriptionHash read in the same query, and the count of rows
    /// already stored for the pass's key (0 without a pass); null when the job has no usable text (or it does not
    /// decompress).
    /// </summary>
    private async Task<Posting?> LoadPostingAsync(Pass? pass, long jobId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var priorRows = pass is null ? "0" : $"(SELECT COUNT(*) FROM Screenings s WHERE {KeyOf(pass)})";
        await using var cmd = Command(conn, $"""
            SELECT d.Compressed, d.DescriptionHash, {priorRows} AS PriorRows, {PostingFieldsReader.Columns}
            FROM Jobs j
            JOIN JobDescriptions d ON d.JobId = j.Id
            {PostingFieldsReader.WorkdayJoin}
            WHERE j.Id = @id AND {Usable};
            """);
        if (pass is not null) AddPromptVersion(cmd, pass);
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = jobId;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;

        string text;
        try { text = DescriptionCompression.Decompress((byte[])r.GetValue(0)); }
        catch (Exception e) when (e is InvalidDataException or IOException) { return null; }

        return new Posting(PostingFieldsReader.Read(r, 3, text), r.GetString(1), r.GetInt32(2));
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private SqlCommand Command(SqlConnection conn, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        cmd.Parameters.Add("@model", SqlDbType.VarChar, 50).Value = options.Model;
        if (onlyJobs.Value is { } only) cmd.Parameters.Add("@only", SqlDbType.VarChar, -1).Value = only;
        return cmd;
    }

    private static async Task<List<long>> ReadIdsAsync(SqlCommand cmd, CancellationToken ct)
    {
        var ids = new List<long>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        return ids;
    }
}
