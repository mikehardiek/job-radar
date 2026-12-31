namespace JobRadar.Screening;

/// <summary>What the HTTP layer saw during one model call: the last response's status and <c>Retry-After</c>.</summary>
public sealed class CallTrace
{
    private readonly Lock gate = new();
    private int? status;
    private TimeSpan? retryAfter;

    public int? Status
    {
        get { lock (gate) return status; }
    }

    public TimeSpan? RetryAfter
    {
        get { lock (gate) return retryAfter; }
    }

    internal void Record(int responseStatus, TimeSpan? responseRetryAfter)
    {
        lock (gate)
        {
            status = responseStatus;
            retryAfter = responseRetryAfter;
        }
    }
}

/// <summary>
/// Records each response's status and <c>Retry-After</c> into the current call's <see cref="CallTrace"/>, so the adapter
/// can tell a refused request from one that may have been billed whatever exception the SDK throws. A call starts its own
/// trace with <see cref="Begin"/>; the trace flows to this handler through the async context.
/// </summary>
public sealed class HttpStatusRecorder(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private static readonly AsyncLocal<CallTrace?> Current = new();

    /// <summary>Starts a fresh trace for the calling async flow and returns it.</summary>
    public static CallTrace Begin()
    {
        var trace = new CallTrace();
        Current.Value = trace;
        return trace;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        Current.Value?.Record((int)response.StatusCode, RetryAfterOf(response));
        return response;
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not { } header) return null;
        if (header.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (header.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        return null;
    }
}
