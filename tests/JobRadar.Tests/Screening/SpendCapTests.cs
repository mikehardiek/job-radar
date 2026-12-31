using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

public sealed class SpendCapTests
{
    [Fact]
    public void Reserve_refuses_past_cap()
    {
        var cap = new SpendCap(1.00m);

        Assert.True(cap.TryReserve(0.60m));
        Assert.True(cap.TryReserve(0.40m));
        Assert.False(cap.TryReserve(0.01m));
        Assert.Equal(1.00m, cap.Reserved);
        Assert.True(cap.Stopped);
    }

    [Fact]
    public void Settle_moves_reserved_to_spent()
    {
        var cap = new SpendCap(1.00m);
        Assert.True(cap.TryReserve(0.30m));

        cap.Settle(0.30m, 0.05m);

        Assert.Equal(0m, cap.Reserved);
        Assert.Equal(0.05m, cap.Spent);
        Assert.False(cap.Stopped);
    }

    [Fact]
    public void Settle_above_reservation_records_actual_and_stops()
    {
        var cap = new SpendCap(1.00m);
        Assert.True(cap.TryReserve(0.10m));

        cap.Settle(0.10m, 1.20m);

        Assert.Equal(1.20m, cap.Spent);
        Assert.Equal(0m, cap.Reserved);
        Assert.True(cap.Stopped);
        Assert.False(cap.TryReserve(0.0001m));
    }

    [Fact]
    public void Settle_reaching_cap_exactly_stops()
    {
        var cap = new SpendCap(1.00m);
        Assert.True(cap.TryReserve(0.50m));

        cap.Settle(0.50m, 1.00m);

        Assert.True(cap.Stopped);
        Assert.False(cap.TryReserve(0m));
    }

    [Fact]
    public void Refusal_is_sticky()
    {
        var cap = new SpendCap(1.00m);
        Assert.True(cap.TryReserve(0.90m));
        Assert.False(cap.TryReserve(0.20m));

        cap.Settle(0.90m, 0.01m);

        Assert.False(cap.TryReserve(0.01m));
        Assert.True(cap.Stopped);
    }

    [Fact]
    public async Task Parallel_reserves_never_exceed_cap()
    {
        const decimal max = 0.50m;
        var cap = new SpendCap(max);
        var violations = 0;
        var granted = 0;

        var tasks = Enumerable.Range(0, 100).Select(i => Task.Run(async () =>
        {
            var amount = 0.01m + (i % 7) * 0.003m;
            if (!cap.TryReserve(amount)) return;
            Interlocked.Increment(ref granted);
            await Task.Yield();
            cap.Settle(amount, amount / 2);
            if (cap.Spent + cap.Reserved > max) Interlocked.Increment(ref violations);
        }, TestContext.Current.CancellationToken));
        await Task.WhenAll(tasks);

        Assert.Equal(0, violations);
        Assert.True(granted > 0);
        Assert.Equal(0m, cap.Reserved);
        Assert.True(cap.Spent <= max);
    }
}
