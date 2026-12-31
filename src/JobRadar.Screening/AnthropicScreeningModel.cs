using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;

namespace JobRadar.Screening;

/// <summary>
/// <see cref="IScreeningModel"/> over the Anthropic Messages API with structured JSON output. Each call is one attempt:
/// the SDK runs with <c>MaxRetries = 0</c> and a per-attempt timeout, and retries belong to <see cref="CappedCall"/>,
/// so every attempt passes the spend cap. A failure is mapped to a <see cref="FailureKind"/> from the response status
/// that <see cref="HttpStatusRecorder"/> saw: a 4xx or a 529 is <see cref="FailureKind.Rejected"/>; any other 5xx, or a
/// failure with no error status (a timeout, a cut or unreadable body), is <see cref="FailureKind.MaybeBilled"/>; a request
/// that could not be built, or a connection never made, is <see cref="FailureKind.NotSent"/>. Retries of an answer that
/// came back (an invalid answer, a refusal, max tokens) stay with the caller (<see cref="ScreeningOptions.MaxAttempts"/>).
/// </summary>
public sealed class AnthropicScreeningModel : IScreeningModel
{
    private readonly AnthropicClient client;
    private readonly ModelPrices prices;

    /// <param name="timeout">The longest one attempt may take (<see cref="ScreeningOptions.RequestTimeoutSeconds"/>).</param>
    /// <param name="handler">Optional innermost HTTP handler, for tests to stub responses; null uses a new <see cref="HttpClientHandler"/>.</param>
    public AnthropicScreeningModel(string apiKey, string modelId, TimeSpan timeout, HttpMessageHandler? handler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        if (!ModelPricing.TryGet(modelId, out var prices)) throw new ArgumentException(ModelPricing.UnpricedMessage(modelId), nameof(modelId));
        this.prices = prices;
        ModelId = modelId;
        // The SDK's own Timeout applies per attempt; the HttpClient's 100 s default would cut it short, so it is off.
        var http = new HttpClient(new HttpStatusRecorder(handler ?? new HttpClientHandler()), disposeHandler: handler is null)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
        client = new AnthropicClient(new ClientOptions { ApiKey = apiKey, MaxRetries = 0, Timeout = timeout, HttpClient = http });
    }

    public string ModelId { get; }

    /// <summary>The SDK request for <paramref name="request"/>.</summary>
    public static MessageCreateParams BuildParams(ModelRequest request, string modelId)
    {
        var system = new TextBlockParam { Text = request.SystemPrompt };
        if (request.CacheSystem) system = system with { CacheControl = new CacheControlEphemeral { Ttl = Ttl.Ttl1h } };
        var schema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.SchemaJson)
            ?? throw new ArgumentException("Schema JSON is null.", nameof(request));
        return new MessageCreateParams
        {
            Model = modelId,
            MaxTokens = request.MaxTokens,
            System = new List<TextBlockParam> { system },
            OutputConfig = new OutputConfig { Effort = ToEffort(request.Effort), Format = new JsonOutputFormat { Schema = schema } },
            Messages = [new UserMessageParam { Content = request.UserContent }],
        };
    }

    public async Task<ModelResult> CallAsync(ModelRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MessageCreateParams parameters;
        try
        {
            parameters = BuildParams(request, ModelId);
        }
        catch (Exception ex)
        {
            return Failed(ex, FailureKind.NotSent, null, null);
        }

        var trace = HttpStatusRecorder.Begin();
        try
        {
            var resp = await client.Messages.Create(parameters, ct).ConfigureAwait(false);
            var text = string.Concat(resp.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
            var u = resp.Usage;
            long input = u.InputTokens, output = u.OutputTokens, cacheWrite = u.CacheCreationInputTokens ?? 0, cacheRead = u.CacheReadInputTokens ?? 0;
            return new ModelResult(text, MapStopReason(resp.StopReason), input, output, cacheWrite, cacheRead,
                ModelPricing.Cost(prices, input, output, cacheWrite, cacheRead), UsageKnown: true, Error: null)
            {
                HttpStatus = trace.Status,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex)
        {
            var status = trace.Status;
            return Failed(ex, Classify(status, ex), status, trace.RetryAfter);
        }
    }

    private static ModelResult Failed(Exception ex, FailureKind kind, int? status, TimeSpan? retryAfter) =>
        ModelResult.Failed(TextLimit.Prefix($"{ex.GetType().Name}: {ex.Message}", MaxErrorLength), kind, status, retryAfter);

    /// <summary>How a failed attempt may have been billed, from the recorded status or else the exception.</summary>
    internal static FailureKind Classify(int? status, Exception ex) => status switch
    {
        >= 400 and <= 499 or 529 => FailureKind.Rejected,
        not null => FailureKind.MaybeBilled,
        null when NeverConnected(ex) => FailureKind.NotSent,
        null => FailureKind.MaybeBilled,
    };

    /// <summary>An <see cref="HttpRequestException"/> anywhere in the chain whose error means no connection was made.</summary>
    private static bool NeverConnected(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                    or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError })
                return true;
        }
        return false;
    }

    /// <summary>Longest <see cref="ModelResult.Error"/> kept, so a large error body cannot bloat stored results.</summary>
    public const int MaxErrorLength = 500;

    private static Effort ToEffort(string effort) => effort switch
    {
        "low" => Effort.Low,
        "medium" => Effort.Medium,
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Effort must be low or medium."),
    };

    /// <summary>Explicit mapping: the wrapper's ToString() is the quoted JSON value, never used here.</summary>
    internal static string MapStopReason(ApiEnum<string, StopReason>? stop)
    {
        if (stop is null) return "unknown";
        StopReason value;
        try
        {
            value = stop.Value();
        }
        catch (Exception)
        {
            return Raw(stop);
        }
        return value switch
        {
            StopReason.EndTurn => "end_turn",
            StopReason.MaxTokens => "max_tokens",
            StopReason.Refusal => "refusal",
            _ => Raw(stop),
        };
    }

    private static string Raw(ApiEnum<string, StopReason> stop)
    {
        try
        {
            return stop.Raw().ToLowerInvariant();
        }
        catch (Exception)
        {
            return "unknown";
        }
    }
}
