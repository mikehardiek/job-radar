namespace JobRadar.Core.Screening;

/// <summary>The spend windows of the budget: the run day starts at 10:00 UTC, the month on the first of the UTC month.</summary>
public static class SpendDays
{
    /// <summary>The hour (UTC) at which a run day starts.</summary>
    public const int RunDayStartHourUtc = 10;

    /// <summary>The start of the run day holding <paramref name="now"/>: 10:00 UTC that day, or the day before when earlier.</summary>
    public static DateTimeOffset RunDayStart(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        var start = new DateTimeOffset(utc.Year, utc.Month, utc.Day, RunDayStartHourUtc, 0, 0, TimeSpan.Zero);
        return utc < start ? start.AddDays(-1) : start;
    }

    /// <summary>The first of the UTC month holding <paramref name="now"/>, at 00:00 UTC.</summary>
    public static DateTimeOffset MonthStart(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);
    }
}
