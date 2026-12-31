namespace JobRadar.Core.Screening;

/// <summary>A rate with its Wilson score interval, so a small set never reads as proof.</summary>
public static class RateInterval
{
    /// <summary>
    /// The rate <paramref name="k"/> of <paramref name="n"/> and its Wilson interval at <paramref name="z"/> (1.96 for 95%).
    /// With <paramref name="n"/> 0 every value is NaN (no data); with <paramref name="k"/> 0 the upper bound is still above 0.
    /// </summary>
    public static (double Rate, double Low, double High) Wilson(int k, int n, double z = 1.96)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(n);
        if (k < 0 || k > n) throw new ArgumentOutOfRangeException(nameof(k), k, "k must be between 0 and n");
        if (n == 0) return (double.NaN, double.NaN, double.NaN);
        var p = (double)k / n;
        var z2 = z * z;
        var denom = 1 + z2 / n;
        var center = (p + z2 / (2.0 * n)) / denom;
        var half = z * Math.Sqrt(p * (1 - p) / n + z2 / (4.0 * n * n)) / denom;
        return (p, Math.Max(0, center - half), Math.Min(1, center + half));
    }
}
