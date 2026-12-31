using System.Collections.Concurrent;
using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

/// <summary>
/// Test double for <see cref="IScreeningModel"/>: answers from per-key queues (the key comes from <c>keyOf</c>, by default
/// the request kind; a test can key by job id read from the posting) or else from a function, and records every request.
/// </summary>
internal sealed class FakeScreeningModel(Func<ModelRequest, string>? keyOf = null, Func<ModelRequest, ModelResult>? fallback = null)
    : IScreeningModel
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ModelResult>> queues = new();
    private readonly Func<ModelRequest, string> keyOf = keyOf ?? (r => r.Kind);

    public string ModelId { get; init; } = "claude-haiku-5-5";

    public ConcurrentQueue<ModelRequest> Requests { get; } = new();

    public FakeScreeningModel Enqueue(string key, params ModelResult[] results)
    {
        var queue = queues.GetOrAdd(key, _ => new ConcurrentQueue<ModelResult>());
        foreach (var r in results) queue.Enqueue(r);
        return this;
    }

    public Task<ModelResult> CallAsync(ModelRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Requests.Enqueue(request);
        var key = keyOf(request);
        if (queues.TryGetValue(key, out var queue) && queue.TryDequeue(out var queued)) return Task.FromResult(queued);
        if (fallback is not null) return Task.FromResult(fallback(request));
        throw new InvalidOperationException($"No queued result for '{key}'.");
    }

    /// <summary>The prices of the default model id.</summary>
    public static ModelPrices Prices { get; } = ModelPricing.TryGet("claude-haiku-5-5", out var p) ? p : throw new InvalidOperationException("Haiku is not priced.");

    public static ModelResult Ok(string text, long input = 1000, long output = 100) =>
        new(text, "end_turn", input, output, 0, 0, ModelPricing.Cost(Prices, input, output, 0, 0), UsageKnown: true, Error: null);

    /// <summary>A failed call; by default one never sent (free, never retried, never an attempt).</summary>
    public static ModelResult Failed(string error = "stub failure", FailureKind kind = FailureKind.NotSent, int? status = null) =>
        ModelResult.Failed(error, kind, status);
}
