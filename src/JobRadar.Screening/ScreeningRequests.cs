using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;

namespace JobRadar.Screening;

/// <summary>The model requests of the role check, shared by the screening service and the eval command.</summary>
public static class ScreeningRequests
{
    /// <summary>The text a quote must appear in: the posting block the model reads.</summary>
    public static string Evidence(PostingFields f) => PostingBlock.Build(f);

    /// <summary>The role call: role prompt (cached) and schema, effort <c>low</c>.</summary>
    public static ModelRequest Role(PostingFields f, ScreeningOptions o) =>
        new(ScreeningKinds.Role, ScreeningPrompts.Role, CacheSystem: true, Posting(f), ScreeningPrompts.RoleSchema, "low", o.RoleMaxTokens);

    /// <summary>The role second check: verifier prompt (not cached), its question and schema, effort <c>medium</c>.</summary>
    public static ModelRequest Verify(PostingFields f, ScreeningOptions o) =>
        new(ScreeningKinds.Verify, ScreeningPrompts.RoleVerify, CacheSystem: false,
            $"{Posting(f)}\n\nQuestion: {ScreeningPrompts.RoleVerifyQuestion}", ScreeningPrompts.RoleVerifySchema, "medium", o.RoleMaxTokens);

    /// <summary>
    /// The second check of one prune rule: the rule's own prompt (not cached), its question and schema, effort
    /// <c>medium</c>. It never carries the first answer.
    /// </summary>
    public static ModelRequest RuleVerify(string rule, PostingFields f, ScreeningOptions o) =>
        new(ScreeningKinds.Verify, ScreeningPrompts.RuleVerify(rule), CacheSystem: false,
            $"{Posting(f)}\n\nQuestion: {ScreeningPrompts.RuleVerifyQuestion(rule)}", ScreeningPrompts.RuleVerifySchema(rule), "medium", o.RoleMaxTokens);

    /// <summary>Full-screen request A: the facts that need no stack list. The prompt is shared with B and cached.</summary>
    public static ModelRequest ScreenA(PostingFields f, ScreeningOptions o) =>
        new(ScreeningKinds.ScreenA, ScreeningPrompts.Facts, CacheSystem: true, Posting(f), ScreeningPrompts.FactsASchema, "low", o.FactsMaxTokens);

    /// <summary>Full-screen request B: the facts that need the stack list, which goes in the user turn.</summary>
    public static ModelRequest ScreenB(PostingFields f, StackSettings s, ScreeningOptions o) =>
        new(ScreeningKinds.ScreenB, ScreeningPrompts.Facts, CacheSystem: true,
            Posting(f) + "\n\nStack list: " + ScreeningKey.StackListText(s), ScreeningPrompts.FactsBSchema, "low", o.FactsMaxTokens);

    private static string Posting(PostingFields f) => $"<posting>\n{PostingBlock.Build(f)}\n</posting>";
}

/// <summary>How a model result is stored: its state, reason, and whether it used up an attempt.</summary>
public sealed record ScreeningClassification(string State, string? Reason, bool CountsAsAttempt);

/// <summary>Classifies a model result for storage, shared by the screening service and the eval command.</summary>
public static class ScreeningClassifier
{
    /// <summary>Longest stored reason (the <c>Screenings.Reason</c> column holds 400).</summary>
    public const int MaxReasonLength = 300;

    private const string ErrorPrefix = "error: ";

    /// <summary>
    /// <c>ok</c> only when the stop reason is <c>end_turn</c> and the text parses. <c>refusal</c>, <c>max_tokens</c> and
    /// any other answer (<c>invalid answer</c>) use an attempt. A failed call (<c>error</c>) uses one only in this case: once a
    /// call of the same request kind has had an answer in the run (<paramref name="kindHasAnswered"/>), a 400, 413 or 422,
    /// or a maybe-billed failure without a 5xx status; never a 401, 403, 408, 409, 429, 5xx or a call not sent. A
    /// maybe-billed failure after a status below 400 (such as a 200 with an unreadable body) uses one whether or not the
    /// kind has answered: that status already proves the key, the account and the request are fine.
    /// </summary>
    public static ScreeningClassification Classify(ModelResult r, Func<string, bool> parses, bool kindHasAnswered)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(parses);
        return r.StopReason switch
        {
            "error" => new(ScreeningStates.Retry, ErrorPrefix + Short(r.Error),
                ErrorCounts(r) && (kindHasAnswered || r.HttpStatus is < 400)),
            "refusal" or "max_tokens" => new(ScreeningStates.Retry, r.StopReason, true),
            "end_turn" when r.Text is not null && parses(r.Text) => new(ScreeningStates.Ok, null, true),
            _ => new(ScreeningStates.Retry, "invalid answer", true),
        };
    }

    /// <summary>A rejection that is probably this request's own defect: it is the same for every job until fixed.</summary>
    public static bool IsRequestDefect(ModelResult r) => r.StopReason == "error" && r.HttpStatus is 400 or 413 or 422;

    /// <summary>A model answer: the call came back with <c>end_turn</c>, <c>max_tokens</c> or <c>refusal</c>.</summary>
    public static bool IsAnswer(ModelResult r) => r.StopReason is "end_turn" or "max_tokens" or "refusal";

    private static bool ErrorCounts(ModelResult r) =>
        IsRequestDefect(r) || (r.Failure == FailureKind.MaybeBilled && r.HttpStatus is null or < 500);

    private static string Short(string? error)
    {
        var oneLine = string.Join(' ', (error ?? "unknown").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (oneLine.Length == 0) oneLine = "unknown";
        var max = MaxReasonLength - ErrorPrefix.Length;
        return TextLimit.Prefix(oneLine, max);
    }
}
