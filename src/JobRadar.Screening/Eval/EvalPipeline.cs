using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;

namespace JobRadar.Screening.Eval;

/// <summary>
/// One labeled posting through the live pipeline in memory, with no database: the role check, its second check
/// when the decision needs it, requests A and B when the role is not removed, their quote checks, the facts outcome over
/// synthetic increasing row Ids, one rule second check per candidate decided by <see cref="RuleDecision"/>, then
/// <see cref="EvalOutcome.From"/>. Calls go through the spend cap and the classifier as the screening service makes them;
/// an <c>ok</c> answer may come from, and goes to, the answer cache. The location and salary rules read the prefilter's
/// per-job inputs, which a posting outside the database does not have, so they make no candidate here and are not
/// counted as evaluated for the case.
/// </summary>
public static class EvalPipeline
{
    private const long FactARow = 1;
    private const long FactBRow = 2;

    /// <exception cref="ArgumentException">The model is not priced (nothing is called).</exception>
    public static async Task<EvalOutcome> RunAsync(
        EvalCase c, IScreeningModel model, Profile profile, ScreeningOptions options, SpendCap cap, EvalCache? cache, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(cap);
        if (!ModelPricing.TryGet(options.Model, out var prices)) throw new ArgumentException(ModelPricing.UnpricedMessage(options.Model), nameof(options));
        var run = new Calls(model, prices, options, cap, cache, delay ?? Task.Delay);
        var fields = c.Fields;
        var evidence = ScreeningRequests.Evidence(fields);

        // The role check, and its second check when the decision needs it.
        var live = profile.Rules.Enabled.Contains("role");
        if (await run.AskAsync(ScreeningRequests.Role(fields, options), null, ScreeningKey.RolePromptVersion, evidence,
                t => RoleAnswer.TryParse(t, out _), ct) is not { } roleText)
            return EvalOutcome.Unchecked(c.Id, run.Source);
        RoleAnswer.TryParse(roleText, out var role);
        var roleQuoteOk = QuoteCheck.Verifies(role!.Quote, evidence);
        var decision = RoleDecision.Decide(role, roleQuoteOk, false, null, false, false, profile.Roles, live);
        if (decision.Kind == RoleOutcomeKind.NeedsVerifier)
        {
            if (await run.AskAsync(ScreeningRequests.Verify(fields, options), "role", ScreeningKey.RoleVerifyPromptVersion, evidence,
                    t => RoleVerifierAnswer.TryParse(t, out _), ct) is not { } verifyText)
                return EvalOutcome.Unchecked(c.Id, run.Source);
            RoleVerifierAnswer.TryParse(verifyText, out var verifier);
            decision = RoleDecision.Decide(role, roleQuoteOk, false, verifier, QuoteCheck.Verifies(verifier!.Quote, evidence), false, profile.Roles, live);
        }
        var none = new FactsOutcome(FactKindState.Missing, FactKindState.Missing, [], []);
        if (decision.Kind is not (RoleOutcomeKind.Pass or RoleOutcomeKind.FlaggedUnsure))
            return EvalOutcome.From(c.Id, decision, none, [], run.Source, roleQuote: role.Quote);

        // Requests A and B, with the checks the service stores for them.
        var truncated = PostingBlock.IsTruncated(fields);
        var fieldsHash = PostingBlock.FieldsHash(fields);
        if (await run.AskAsync(ScreeningRequests.ScreenA(fields, options), null, ScreeningKey.ScreenAPromptVersion, evidence,
                t => ScreenAAnswer.TryParse(t, out _), ct) is not { } aText)
            return EvalOutcome.Unchecked(c.Id, run.Source);
        if (await run.AskAsync(ScreeningRequests.ScreenB(fields, profile.Stack, options), null, ScreeningKey.ScreenBPromptVersion(profile.Stack),
                evidence, t => ScreenBAnswer.TryParse(t, out _), ct) is not { } bText)
            return EvalOutcome.Unchecked(c.Id, run.Source);
        ScreenAAnswer.TryParse(aText, out var a);
        ScreenBAnswer.TryParse(bText, out var b);
        var storedA = new StoredFacts(FactARow, aText, FactChecks.CheckA(a!, evidence, truncated).ToJson(), true, 0, fieldsHash);
        var storedB = new StoredFacts(FactBRow, bText, FactChecks.CheckB(b!, evidence, truncated).ToJson(), true, 0);
        var context = new RuleContext(profile.Metro, profile.Salary, null, null) { RemoteTerms = profile.Remote.LocationTerms };
        var facts = FactsOutcome.From(storedA, storedB, options.MaxAttempts, profile.Stack, profile.Prune, fieldsHash, context);

        // One second check per candidate, decided over that rule's rows of this case.
        var rows = new Dictionary<string, List<VerifyRow>>(StringComparer.Ordinal);
        var nextRow = FactBRow;
        var rules = new List<RuleOutcome>();
        var limits = new RuleLimits(profile.Metro, profile.Salary, null) { RemoteTerms = profile.Remote.LocationTerms };
        foreach (var candidate in facts.Candidates)
        {
            if (facts.FactRowId(candidate) is not { } factRow) continue;
            var rule = candidate.Rule;
            if (PruneRules.NoSecondCheck.Contains(rule, StringComparer.Ordinal)) continue;
            if (await run.AskAsync(ScreeningRequests.RuleVerify(rule, fields, options), rule, ScreeningKey.RuleVerifyPromptVersion(rule), evidence,
                    t => PruneVerifierAnswer.TryParse(rule, t, out _), ct) is not { } ruleText)
                return EvalOutcome.Unchecked(c.Id, run.Source);
            PruneVerifierAnswer.TryParse(rule, ruleText, out var answer);
            var checks = VerifyChecks.Compute(rule, answer, candidate, factRow, evidence, profile.Prune);
            if (!rows.TryGetValue(rule, out var list)) rows[rule] = list = [];
            list.Add(new VerifyRow(++nextRow, RuleDecision.OkState, true, ruleText, checks.ToJson(), fieldsHash));
        }
        foreach (var candidate in facts.Candidates)
        {
            var enforcing = profile.Rules.Enabled.Contains(candidate.Rule) && profile.Prune.Rules.Contains(candidate.Rule, StringComparer.Ordinal);
            var list = rows.TryGetValue(candidate.Rule, out var r) ? r : [];
            if (RuleDecision.ForCandidate(candidate, facts, list, options.MaxAttempts, profile.Prune, enforcing, fieldsHash, limits) is { } o)
                rules.Add(o);
        }
        return EvalOutcome.From(c.Id, decision, facts, rules, run.Source, roleQuote: role.Quote,
            quoteOf: x => FactQuotes.Of(x.FactKind == RuleCandidates.FactKindA ? a : null, x.FactKind == RuleCandidates.FactKindB ? b : null, x.CandidateKey),
            activeRules: [.. profile.Prune.Rules.Where(r => r is not (PruneRules.Location or PruneRules.LocationUnstated or PruneRules.Salary))]);
    }

    /// <summary>One case's calls: the cache first, else a capped, classified call; tracks where the answers came from.</summary>
    private sealed class Calls(IScreeningModel model, ModelPrices prices, ScreeningOptions options, SpendCap cap, EvalCache? cache,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        private bool cached;
        private bool called;

        public string Source => cached && called ? "mixed" : cached ? "cache" : "called";

        /// <summary>The <c>ok</c> answer's text, or null when the call failed, gave an invalid answer or was left by the cap.</summary>
        public async Task<string?> AskAsync(
            ModelRequest request, string? rule, string promptVersion, string evidence, Func<string, bool> parses, CancellationToken ct)
        {
            var key = EvalCache.Key(request.Kind, rule, options.Model, promptVersion, evidence);
            if (cache is not null && cache.TryGet(key, out var text) && parses(text))
            {
                cached = true;
                return text;
            }
            called = true;
            if (await CappedCall.TryAsync(model, prices, request, cap, options.TransportRetries, delay, ct) is not { } result) return null;
            if (ScreeningClassifier.Classify(result, parses, kindHasAnswered: true).State != ScreeningStates.Ok) return null;
            cache?.Append(key, request, result);
            return result.Text;
        }
    }
}
