using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

/// <summary>
/// One call under the spend cap with our own retries: what each attempt is charged, which failures are retried,
/// the wait before a retry, and cancellation. The model is scripted; no test waits for a real delay.
/// </summary>
public sealed class CappedCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static ModelPrices Prices => FakeScreeningModel.Prices;

    private static readonly ModelRequest Request =
        new("role", "system prompt", true, "<posting>\nTitle: Engineer\n</posting>", "{}", "low", 4000);

    private static decimal Reserve => ModelPricing.WorstCase(Prices, Request);

    private static ModelResult Ok(decimal? cost = null) =>
        new("{}", "end_turn", 10, 5, 0, 0, cost ?? 0.0001m, UsageKnown: true, Error: null) { HttpStatus = 200 };

    private static ModelResult Rejected(int status, TimeSpan? retryAfter = null) =>
        ModelResult.Failed($"status {status}", FailureKind.Rejected, status, retryAfter);

    private static ModelResult MaybeBilled(int? status = null) => ModelResult.Failed("maybe billed", FailureKind.MaybeBilled, status);

    private static ModelResult NotSent() => ModelResult.Failed("not sent", FailureKind.NotSent);

    /// <summary>Answers attempt n (from 0) with the script's nth entry; records how many attempts were made.</summary>
    private sealed class Scripted(Func<int, CancellationToken, Task<ModelResult>> script) : IScreeningModel
    {
        private int calls;

        public Scripted(params ModelResult[] results) : this((n, _) => Task.FromResult(results[n]))
        {
        }

        public int Calls => Volatile.Read(ref calls);

        public string ModelId => "claude-haiku-5-5";

        public Task<ModelResult> CallAsync(ModelRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return script(Interlocked.Increment(ref calls) - 1, ct);
        }
    }

    private sealed class Waits
    {
        private readonly List<TimeSpan> spans = [];

        public IReadOnlyList<TimeSpan> Spans
        {
            get { lock (spans) return [.. spans]; }
        }

        public Task Delay(TimeSpan span, CancellationToken ct)
        {
            lock (spans) spans.Add(span);
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private static Task<ModelResult?> Call(IScreeningModel model, SpendCap cap, Waits? waits = null, int retries = 2, CancellationToken? ct = null) =>
        CappedCall.TryAsync(model, Prices, Request, cap, retries, (waits ?? new Waits()).Delay, ct ?? Ct);

    [Fact]
    public async Task Rejected_call_costs_nothing_and_is_not_retried()
    {
        var model = new Scripted(Rejected(400), Ok());
        var cap = new SpendCap(1m);

        var result = await Call(model, cap);

        Assert.Equal((1, FailureKind.Rejected, 0m), (model.Calls, result!.Failure, result.CostUsd));
        Assert.Equal((0m, 0m), (cap.Spent, cap.Reserved));
    }

    [Fact]
    public async Task Status_200_failure_is_charged_its_reservation_and_retried_once()
    {
        var model = new Scripted(MaybeBilled(200), MaybeBilled(200), Ok());
        var cap = new SpendCap(1m);

        var result = await Call(model, cap);

        Assert.Equal(2, model.Calls);
        Assert.Equal((FailureKind.MaybeBilled, 2 * Reserve), (result!.Failure, result.CostUsd));
        Assert.Equal((2 * Reserve, 0m), (cap.Spent, cap.Reserved));
    }

    [Fact]
    public async Task Retry_after_429_then_success_charges_only_success()
    {
        var model = new Scripted(Rejected(429, TimeSpan.FromSeconds(3)), Ok(0.0002m));
        var cap = new SpendCap(1m);

        var result = await Call(model, cap);

        Assert.Equal((2, "end_turn", 0.0002m), (model.Calls, result!.StopReason, result.CostUsd));
        Assert.Equal(0.0002m, cap.Spent);
    }

    [Fact]
    public async Task Timeout_then_success_charges_both()
    {
        var model = new Scripted(MaybeBilled(), Ok(0.0002m));
        var cap = new SpendCap(1m);

        var result = await Call(model, cap);

        Assert.Equal((2, "end_turn", Reserve + 0.0002m), (model.Calls, result!.StopReason, result.CostUsd));
        Assert.Equal(Reserve + 0.0002m, cap.Spent);
    }

    [Fact]
    public async Task Server_errors_retry_up_to_limit()
    {
        var model = new Scripted(MaybeBilled(503), MaybeBilled(503), MaybeBilled(503), Ok());
        var cap = new SpendCap(1m);
        var waits = new Waits();

        var result = await Call(model, cap, waits, retries: 2);

        Assert.Equal((3, (int?)503, 3 * Reserve), (model.Calls, result!.HttpStatus, result.CostUsd));
        Assert.Equal(3 * Reserve, cap.Spent);
        Assert.Equal(2, waits.Spans.Count);
        Assert.InRange(waits.Spans[0], TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2.5));
        Assert.InRange(waits.Spans[1], TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(4.5));
    }

    [Fact]
    public async Task Overload_and_rate_limits_retry_at_no_cost()
    {
        var model = new Scripted(Rejected(529), Rejected(408), Rejected(409));
        var cap = new SpendCap(1m);

        var result = await Call(model, cap, retries: 2);

        Assert.Equal((3, (int?)409, 0m), (model.Calls, result!.HttpStatus, result.CostUsd));
        Assert.Equal(0m, cap.Spent);
    }

    [Fact]
    public async Task Not_sent_is_free_and_not_retried()
    {
        var model = new Scripted(NotSent(), Ok());
        var cap = new SpendCap(1m);

        var result = await Call(model, cap);

        Assert.Equal((1, FailureKind.NotSent, 0m), (model.Calls, result!.Failure, result.CostUsd));
    }

    [Fact]
    public async Task No_retries_when_the_limit_is_zero()
    {
        var model = new Scripted(MaybeBilled(), Ok());

        var result = await Call(model, new SpendCap(1m), retries: 0);

        Assert.Equal((1, FailureKind.MaybeBilled), (model.Calls, result!.Failure));
    }

    [Fact]
    public async Task First_reservation_refused_returns_null()
    {
        var model = new Scripted(Ok());

        Assert.Null(await Call(model, new SpendCap(Reserve / 2)));
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task Retry_not_made_when_cap_refuses()
    {
        var model = new Scripted(MaybeBilled(), Ok());
        var cap = new SpendCap(Reserve * 1.5m);

        var result = await Call(model, cap);

        Assert.Equal((1, FailureKind.MaybeBilled, Reserve), (model.Calls, result!.Failure, result.CostUsd));
        Assert.Equal((Reserve, 0m), (cap.Spent, cap.Reserved));
    }

    [Fact]
    public async Task Cancel_during_wait_settles_nothing_more()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var model = new Scripted(MaybeBilled(503), Ok());
        var cap = new SpendCap(1m);
        Task Delay(TimeSpan _, CancellationToken token)
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CappedCall.TryAsync(model, Prices, Request, cap, 2, Delay, cts.Token));

        Assert.Equal(1, model.Calls);
        Assert.Equal((Reserve, 0m), (cap.Spent, cap.Reserved));
    }

    [Fact]
    public async Task Cancel_during_attempt_settles_its_reservation()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var model = new Scripted((n, token) =>
        {
            if (n == 0) return Task.FromResult(Rejected(429));
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Ok());
        });
        var cap = new SpendCap(1m);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(model, cap, ct: cts.Token));

        Assert.Equal(2, model.Calls);
        Assert.Equal((Reserve, 0m), (cap.Spent, cap.Reserved));
    }

    [Fact]
    public async Task Wait_honors_retry_after_up_to_30s()
    {
        var waits = new Waits();
        var model = new Scripted(Rejected(429, TimeSpan.FromSeconds(10)), Rejected(429, TimeSpan.FromSeconds(45)), Ok());

        await Call(model, new SpendCap(1m), waits);

        Assert.Equal(2, waits.Spans.Count);
        Assert.InRange(waits.Spans[0], TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10.5));
        Assert.InRange(waits.Spans[1], TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30.5));
    }

    [Fact]
    public async Task Seam_exception_is_a_maybe_billed_failure()
    {
        var model = new Scripted((_, _) => throw new InvalidOperationException("boom"));
        var cap = new SpendCap(1m);

        var result = await Call(model, cap, retries: 0);

        Assert.Equal(("error", FailureKind.MaybeBilled, Reserve), (result!.StopReason, result.Failure, result.CostUsd));
        Assert.Contains("boom", result.Error);
    }

    [Fact]
    public async Task Spend_never_exceeds_cap_with_retries()
    {
        var rng = new Random(42);
        var reserve = Reserve;
        var script = Enumerable.Range(0, 1000).Select(_ => rng.Next(7) switch
        {
            0 => Ok(decimal.Round(reserve * (decimal)rng.NextDouble(), 8)),
            1 => Rejected(400),
            2 => Rejected(429, TimeSpan.FromSeconds(rng.Next(60))),
            3 => Rejected(529),
            4 => MaybeBilled(503),
            5 => MaybeBilled(),
            _ => NotSent(),
        }).ToArray();
        var model = new Scripted(script);
        var cap = new SpendCap(reserve * 20.5m);

        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => Call(model, cap), Ct)));

        Assert.True(cap.Spent <= cap.MaxUsd, $"spent {cap.Spent} over cap {cap.MaxUsd}");
        Assert.Equal(0m, cap.Reserved);
        Assert.Equal(cap.Spent, results.Where(r => r is not null).Sum(r => r!.CostUsd));
        Assert.Contains(results, r => r is null);
    }
}
