using JobRadar.Mcp;

namespace JobRadar.Tests.Mcp;

public sealed class DatesTests
{
    private static readonly DateOnly Today = new(2026, 12, 10);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Blank_is_today(string? value)
        => Assert.Equal(Today, Dates.Resolve(value, Today, "applied_on"));

    [Fact]
    public void Exact_date_is_read()
        => Assert.Equal(new DateOnly(2026, 11, 5), Dates.Resolve("2026-11-05", Today, "applied_on"));

    [Theory]
    [InlineData("12/10/2026")]
    [InlineData("2026-12-10T00:00:00")]
    [InlineData("Friday")]
    [InlineData("2026-1-5")]
    [InlineData("2026-02-30")]
    public void Exact_format_only(string value)
    {
        var e = Assert.Throws<ArgumentException>(() => Dates.Resolve(value, Today, "applied_on"));
        Assert.Contains("applied_on", e.Message, StringComparison.Ordinal);
        Assert.Contains("use yyyy-MM-dd", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Future_refused()
    {
        var e = Assert.Throws<ArgumentException>(() => Dates.Resolve("2026-12-11", Today, "applied_on"));
        Assert.Contains("applied_on", e.Message, StringComparison.Ordinal);
        Assert.Contains("after today", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void More_than_a_year_back_refused()
    {
        Assert.Equal(new DateOnly(2025, 12, 10), Dates.Resolve("2025-12-10", Today, "contacted_on"));

        var e = Assert.Throws<ArgumentException>(() => Dates.Resolve("2025-12-09", Today, "contacted_on"));
        Assert.Contains("contacted_on", e.Message, StringComparison.Ordinal);
        Assert.Contains("more than a year", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Messages_carry_no_parameter_suffix()
    {
        var e = Assert.Throws<ArgumentException>(() => Dates.Resolve("Friday", Today, "applied_on"));
        Assert.DoesNotContain("(Parameter", e.Message, StringComparison.Ordinal);
    }

    // ---- round dates and times: the future is allowed ----

    [Fact]
    public void Day_reads_past_and_future_dates()
    {
        Assert.Equal(new DateOnly(2027, 1, 15), Dates.Day("2027-01-15", Today, "date"));
        Assert.Equal(new DateOnly(2026, 11, 2), Dates.Day(" 2026-11-02 ", Today, "date"));
    }

    [Fact]
    public void Day_is_bounded_to_a_year_back_and_180_days_ahead()
    {
        Assert.Equal(new DateOnly(2027, 6, 8), Dates.Day("2027-06-08", Today, "date"));
        Assert.Equal(new DateOnly(2025, 12, 10), Dates.Day("2025-12-10", Today, "date"));

        Assert.Equal("Date 2027-06-09 is more than 180 days after today (2026-12-10); check the year.",
            Assert.Throws<ArgumentException>(() => Dates.Day("2027-06-09", Today, "date")).Message);
        Assert.Equal("Date 2025-12-09 is more than a year before today (2026-12-10).",
            Assert.Throws<ArgumentException>(() => Dates.Day("2025-12-09", Today, "date")).Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("12/15/2026")]
    [InlineData("tomorrow")]
    public void Day_refuses_blank_and_other_formats(string? value)
    {
        var e = Assert.Throws<ArgumentException>(() => Dates.Day(value, Today, "date"));
        Assert.Contains("date", e.Message, StringComparison.Ordinal);
        Assert.Contains("yyyy-MM-dd", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Time_reads_24_hour_local_time()
    {
        Assert.Equal(new TimeOnly(14, 30), Dates.Time("14:30", "time"));
        Assert.Equal(new TimeOnly(9, 5), Dates.Time("09:05", "time"));
    }

    [Theory]
    [InlineData("2:30 PM")]
    [InlineData("14:30:00")]
    [InlineData("14:30 CT")]
    [InlineData("9:05")]
    [InlineData("24:00")]
    public void Time_refuses_other_formats_and_zones(string value)
    {
        var e = Assert.Throws<ArgumentException>(() => Dates.Time(value, "time"));
        Assert.Contains("HH:mm", e.Message, StringComparison.Ordinal);
        Assert.Contains("local", e.Message, StringComparison.Ordinal);
    }
}
