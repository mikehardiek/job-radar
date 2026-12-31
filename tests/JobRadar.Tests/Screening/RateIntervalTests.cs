using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class RateIntervalTests
{
    [Fact]
    public void Zero_of_forty_six_upper_bound()
    {
        var (rate, low, high) = RateInterval.Wilson(0, 46);
        Assert.Equal(0, rate);
        Assert.Equal(0, low, 6);
        Assert.InRange(high, 0.0765, 0.0775);
    }

    [Fact]
    public void Half_rate_is_symmetric()
    {
        var (rate, low, high) = RateInterval.Wilson(10, 20);
        Assert.Equal(0.5, rate);
        Assert.Equal(0.5 - low, high - 0.5, 9);
        Assert.InRange(low, 0.29, 0.30);
    }

    [Fact]
    public void All_of_n_lower_bound_below_one()
    {
        var (rate, low, high) = RateInterval.Wilson(12, 12);
        Assert.Equal(1, rate);
        Assert.Equal(1, high, 6);
        Assert.True(low < 1);
        Assert.InRange(low, 0.75, 0.76);
    }

    [Fact]
    public void Zero_n_is_no_data()
    {
        var (rate, low, high) = RateInterval.Wilson(0, 0);
        Assert.True(double.IsNaN(rate) && double.IsNaN(low) && double.IsNaN(high));
    }

    [Fact]
    public void Bad_counts_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RateInterval.Wilson(-1, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => RateInterval.Wilson(5, 4));
    }
}
