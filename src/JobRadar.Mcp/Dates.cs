using System.Globalization;

namespace JobRadar.Mcp;

/// <summary>
/// Dates and times given to the tools by Claude: one exact format each. <see cref="Resolve"/> is for dates of things that
/// happened (within the last year); <see cref="Day"/> and <see cref="Time"/> are for interview rounds, which may be ahead.
/// Every date and time is the user's local time; no zone is read.
/// </summary>
public static class Dates
{
    public const string Format = "yyyy-MM-dd";
    public const string TimeFormat = "HH:mm";

    /// <summary>Most days after today a round's date may be: further out is more likely a wrong year.</summary>
    public const int DaysAheadMax = 180;

    /// <summary>
    /// A required <c>yyyy-MM-dd</c> date from a year before <paramref name="today"/> through <see cref="DaysAheadMax"/> days
    /// after it. Refusals are <see cref="ArgumentException"/>s.
    /// </summary>
    public static DateOnly Day(string? value, DateOnly today, string what)
    {
        var todayText = today.ToString(Format, CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(value)
            || !DateOnly.TryParseExact(value.Trim(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new ArgumentException($"{what} is not a date: use {Format}, for example {todayText}.");
        }

        var dateText = date.ToString(Format, CultureInfo.InvariantCulture);
        if (date > today.AddDays(DaysAheadMax))
        {
            throw new ArgumentException($"Date {dateText} is more than {DaysAheadMax} days after today ({todayText}); check the year.");
        }

        if (date < today.AddYears(-1))
        {
            throw new ArgumentException($"Date {dateText} is more than a year before today ({todayText}).");
        }

        return date;
    }

    /// <summary>A <c>HH:mm</c> 24-hour time of day in the user's local time, with no zone.</summary>
    public static TimeOnly Time(string value, string what)
    {
        if (!TimeOnly.TryParseExact((value ?? "").Trim(), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            throw new ArgumentException(
                $"{what} is not a time: use {TimeFormat}, 24-hour, in the user's local time with no zone, for example 14:30.");
        }

        return time;
    }

    /// <summary>
    /// Null or blank is <paramref name="today"/>; otherwise only <c>yyyy-MM-dd</c> is read, and a date after today or more
    /// than a year back is refused. Every refusal is an <see cref="ArgumentException"/> naming <paramref name="what"/>.
    /// </summary>
    public static DateOnly Resolve(string? value, DateOnly today, string what)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return today;
        }

        if (!DateOnly.TryParseExact(value.Trim(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new ArgumentException($"{what} is not a date: use {Format}, for example {today.ToString(Format, CultureInfo.InvariantCulture)}.");
        }

        if (date > today)
        {
            throw new ArgumentException($"{what} cannot be after today ({today.ToString(Format, CultureInfo.InvariantCulture)}).");
        }

        var earliest = today.AddYears(-1);
        if (date < earliest)
        {
            throw new ArgumentException($"{what} cannot be more than a year back (earliest {earliest.ToString(Format, CultureInfo.InvariantCulture)}).");
        }

        return date;
    }
}
