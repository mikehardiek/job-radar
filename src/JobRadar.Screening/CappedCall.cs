namespace JobRadar.Screening;

/// <summary>
/// One model call under the spend cap with our own retries, shared by the screening service and the eval command. Each
/// attempt reserves the worst case and settles what it may have cost: the actual cost when the usage is known, the
/// reservation when the failure is <see cref="FailureKind.MaybeBilled"/>, and nothing otherwise. A 408, 409, 429 or 5xx is
/// retried up to <c>retries</c> times, and another maybe-billed failure at most once (also within <c>retries</c>); each
/// retry reserves again and is not made when the cap cannot cover it. The result is the last attempt's, with
/// <see cref="ModelResult.CostUsd"/> the sum of every attempt's charge, so a stored row carries what the cap charged and
/// the stored costs add up to the printed spend.
/// </summary>
internal static class CappedCall
{
    /// <summary>Longest wait before a retry, before the jitter.</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    /// <summary>Most random jitter added to each wait, in milliseconds.</summary>
    private const int MaxJitterMs = 500;

    /// <summary>The result, or null when the cap refused the first reservation (no call was made).</summary>
    /// <param name="retries">Retries after the first attempt (<see cref="ScreeningOptions.TransportRetries"/>).</param>
    /// <param name="delay">Waits before a retry; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> outside tests.</param>
    public static async Task<ModelResult?> TryAsync(IScreeningModel model, ModelPrices prices, ModelRequest request, SpendCap cap,
        int retries, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retries);
        var reserve = ModelPricing.WorstCase(prices, request);
        if (!cap.TryReserve(reserve)) return null;

        var charged = 0m;
        var retriesMade = 0;
        var maybeBilledRetried = false;
        while (true)
        {
            ModelResult result;
            try
            {
                result = await model.CallAsync(request, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cap.Settle(reserve, reserve);   // the attempt may have been billed
                throw;
            }
            catch (Exception ex)
            {
                // The seam promises not to throw; if it does, nothing says the request was not sent.
                result = ModelResult.Failed($"{ex.GetType().Name}: {ex.Message}", FailureKind.MaybeBilled);
            }

            var cost = Charge(result, reserve);
            cap.Settle(reserve, cost);
            charged += cost;

            var byStatus = RetriedByStatus(result.HttpStatus);
            var retry = byStatus || (result.Failure == FailureKind.MaybeBilled && !maybeBilledRetried);
            if (result.Error is null || !retry || retriesMade >= retries) return result with { CostUsd = charged };
            if (!byStatus) maybeBilledRetried = true;

            retriesMade++;
            await delay(Wait(retriesMade, result.RetryAfter), ct);
            if (!cap.TryReserve(reserve)) return result with { CostUsd = charged };
        }
    }

    /// <summary>What the cap is charged for one attempt.</summary>
    private static decimal Charge(ModelResult r, decimal reserve) =>
        r.UsageKnown ? r.CostUsd : r.Failure == FailureKind.MaybeBilled ? reserve : 0m;

    /// <summary>A timeout, conflict, rate limit or server error (including the overload 529).</summary>
    private static bool RetriedByStatus(int? status) => status is 408 or 409 or 429 or (>= 500 and <= 599);

    /// <summary>Max(2^k seconds, Retry-After), at most 30 s, plus up to 500 ms of jitter.</summary>
    internal static TimeSpan Wait(int retry, TimeSpan? retryAfter)
    {
        var backoff = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, retry), MaxWait.TotalSeconds));
        if (retryAfter is { } after && after > backoff) backoff = after;
        if (backoff > MaxWait) backoff = MaxWait;
        return backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(MaxJitterMs + 1));
    }
}
