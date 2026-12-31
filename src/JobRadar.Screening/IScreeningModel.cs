namespace JobRadar.Screening;

/// <summary>One structured-output call to the model. <see cref="Effort"/> is <c>low</c> or <c>medium</c>.</summary>
public sealed record ModelRequest(
    string Kind, string SystemPrompt, bool CacheSystem, string UserContent, string SchemaJson, string Effort, int MaxTokens);

/// <summary>
/// How a failed call may have been billed. <see cref="NotSent"/>: nothing reached the API. <see cref="Rejected"/>: the
/// API refused it with a 4xx or a 529, which is not billed. <see cref="MaybeBilled"/>: the request was sent and failed
/// another way (a timeout, a cut or unreadable body, or a 5xx other than 529), so it may have been billed.
/// </summary>
public enum FailureKind
{
    None,
    NotSent,
    Rejected,
    MaybeBilled,
}

/// <summary>
/// What a model call returned. <see cref="StopReason"/> is <c>end_turn</c>, <c>max_tokens</c>, <c>refusal</c>, <c>error</c>,
/// or the raw value lower-cased for anything else. When <see cref="Error"/> is set, <see cref="UsageKnown"/> is false and
/// <see cref="Failure"/> says how the call may have been billed. <see cref="HttpStatus"/> is the response status when one
/// came back, and <see cref="RetryAfter"/> the response's <c>Retry-After</c>.
/// </summary>
public sealed record ModelResult(
    string? Text, string StopReason, long InputTokens, long OutputTokens, long CacheWriteTokens, long CacheReadTokens,
    decimal CostUsd, bool UsageKnown, string? Error)
{
    public int? HttpStatus { get; init; }

    public FailureKind Failure { get; init; } = FailureKind.None;

    public TimeSpan? RetryAfter { get; init; }

    public static ModelResult Failed(string error, FailureKind kind, int? status = null, TimeSpan? retryAfter = null) =>
        new(null, "error", 0, 0, 0, 0, 0m, UsageKnown: false, error) { Failure = kind, HttpStatus = status, RetryAfter = retryAfter };
}

/// <summary>
/// The model seam. Implementations never throw except for the caller's cancellation: any other failure comes back as a
/// result with <see cref="ModelResult.Error"/> set and <see cref="ModelResult.StopReason"/> <c>error</c>. An implementation
/// makes one attempt per call; retries belong to <see cref="CappedCall"/>.
/// </summary>
public interface IScreeningModel
{
    string ModelId { get; }

    Task<ModelResult> CallAsync(ModelRequest request, CancellationToken ct);
}
