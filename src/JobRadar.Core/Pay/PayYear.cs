using JobRadar.Core.Salary;

namespace JobRadar.Core.Pay;

/// <summary>Turns stated pay into yearly amounts: an hour is 2,080 a year, a week 52, a month 12. A day is never read.</summary>
public static class PayYear
{
    public const int WeeksPerYear = 52;
    public const int MonthsPerYear = 12;

    /// <summary>The upper-case period name, trimmed; empty for null.</summary>
    public static string Period(string? period) => period?.Trim().ToUpperInvariant() ?? "";

    /// <summary>Yearly amount per stated amount for <paramref name="period"/>; null for a day, or a period that cannot be read.</summary>
    public static double? Factor(string? period) => Period(period) switch
    {
        "YEAR" => 1,
        "HOUR" => BandParser.HoursPerYear,
        "WEEK" => WeeksPerYear,
        "MONTH" => MonthsPerYear,
        _ => null,
    };

    /// <summary>
    /// The yearly low and high of <paramref name="min"/> and <paramref name="max"/>: an open end takes the other figure, so
    /// one figure is both. Null when the period cannot be read or neither figure is a finite number.
    /// </summary>
    public static (double Min, double Max)? Of(double? min, double? max, string? period)
    {
        if (Factor(period) is not { } factor) return null;
        var lo = Finite(min) ?? Finite(max);
        var hi = Finite(max) ?? Finite(min);
        if (lo is not { } a || hi is not { } b) return null;
        return (Math.Min(a, b) * factor, Math.Max(a, b) * factor);
    }

    /// <summary>True when a yearly amount lies in the plausible window (<see cref="BandParser.MinPlausibleAnnual"/> to <see cref="BandParser.MaxPlausibleAnnual"/>).</summary>
    public static bool Plausible(double yearly) => yearly is >= BandParser.MinPlausibleAnnual and <= BandParser.MaxPlausibleAnnual;

    private static double? Finite(double? v) => v is { } x && double.IsFinite(x) ? x : null;
}
