using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

public sealed class SpendBudgetTests
{
    [Fact]
    public void Run_day_starts_at_ten_utc()
    {
        var ten = new DateTimeOffset(2026, 3, 10, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(ten, SpendBudget.RunDayStart(ten));
        Assert.Equal(ten, SpendBudget.RunDayStart(ten.AddHours(13)));
        Assert.Equal(ten.AddDays(-1), SpendBudget.RunDayStart(ten.AddMinutes(-1)));   // 09:59 belongs to the day before
        // An offset is read in UTC: 05:30 at -05:00 is 10:30 UTC.
        Assert.Equal(ten, SpendBudget.RunDayStart(new DateTimeOffset(2026, 3, 10, 5, 30, 0, TimeSpan.FromHours(-5))));
    }

    [Fact]
    public void Month_starts_on_the_first_utc()
    {
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), SpendBudget.MonthStart(new DateTimeOffset(2026, 3, 31, 23, 59, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
            SpendBudget.MonthStart(new DateTimeOffset(2026, 3, 31, 22, 0, 0, TimeSpan.FromHours(-3))));
    }

    [Fact]
    public void Effective_cap_takes_the_smallest()
    {
        Assert.Equal((0.50m, "run cap"), SpendBudget.EffectiveCap(0.50m, 5m, 30m, 1m, 10m));
        Assert.Equal((0.25m, "daily budget"), SpendBudget.EffectiveCap(0.50m, 5m, 30m, 4.75m, 10m));
        Assert.Equal((0.10m, "monthly budget"), SpendBudget.EffectiveCap(0.50m, 5m, 30m, 1m, 29.90m));
    }

    [Fact]
    public void Effective_cap_is_never_negative()
    {
        Assert.Equal((0m, "daily budget"), SpendBudget.EffectiveCap(0.50m, 5m, 30m, 6m, 10m));
        Assert.Equal((0m, "monthly budget"), SpendBudget.EffectiveCap(0.50m, 5m, 30m, 1m, 31m));
    }

    [Fact]
    public void Tie_names_the_run_cap()
    {
        Assert.Equal((0.50m, "run cap"), SpendBudget.EffectiveCap(0.50m, 5m, 30m, 4.50m, 29.50m));
        Assert.Equal((0.25m, "daily budget"), SpendBudget.EffectiveCap(0.50m, 5m, 30m, 4.75m, 29.75m));
    }
}
