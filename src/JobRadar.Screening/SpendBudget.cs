using System.Data;
using System.Globalization;
using JobRadar.Core.Screening;
using Microsoft.Data.SqlClient;

namespace JobRadar.Screening;

/// <summary>
/// The daily and monthly spend budget. "Spent" is the sum of <c>Screenings.CostUsd</c> since a window's start, every
/// row with a cost included (failed calls too), plus <c>EvalSpend.CostUsd</c> (eval calls that leave no screening row). The cap of a run is the smallest of its own cap, what is left of the run
/// day's budget and what is left of the month's, never below 0.
/// </summary>
public static class SpendBudget
{
    public const string RunCap = "run cap";
    public const string DailyBudget = "daily budget";
    public const string MonthlyBudget = "monthly budget";

    /// <summary>The start of the run day holding <paramref name="now"/> (10:00 UTC).</summary>
    public static DateTimeOffset RunDayStart(DateTimeOffset now) => SpendDays.RunDayStart(now);

    /// <summary>The first of the UTC month holding <paramref name="now"/>.</summary>
    public static DateTimeOffset MonthStart(DateTimeOffset now) => SpendDays.MonthStart(now);

    /// <summary>The sum of <c>Screenings.CostUsd</c> and <c>EvalSpend.CostUsd</c> of the rows created at or after <paramref name="since"/>.</summary>
    public static async Task<decimal> SpentAsync(SqlConnection conn, DateTimeOffset since, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conn);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT ISNULL(SUM(CostUsd), 0) FROM Screenings WHERE CreatedAt >= @since)
                 + (SELECT ISNULL(SUM(CostUsd), 0) FROM EvalSpend WHERE CreatedAt >= @since);
            """;
        cmd.Parameters.Add("@since", SqlDbType.DateTimeOffset).Value = since;
        return Convert.ToDecimal(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The smallest of <paramref name="runCap"/>, the daily budget left and the monthly budget left, never negative, and which
    /// of them set it (<see cref="RunCap"/>, <see cref="DailyBudget"/> or <see cref="MonthlyBudget"/>; the first in that
    /// order on a tie).
    /// </summary>
    public static (decimal Cap, string Limit) EffectiveCap(
        decimal runCap, decimal dailyBudget, decimal monthlyBudget, decimal spentToday, decimal spentMonth)
    {
        var cap = (Value: Math.Max(0m, runCap), Limit: RunCap);
        var daily = Math.Max(0m, dailyBudget - spentToday);
        if (daily < cap.Value) cap = (daily, DailyBudget);
        var monthly = Math.Max(0m, monthlyBudget - spentMonth);
        if (monthly < cap.Value) cap = (monthly, MonthlyBudget);
        return cap;
    }

    /// <summary>
    /// Records <paramref name="costUsd"/> spent by <paramref name="command"/> on calls that leave no <c>Screenings</c> row, so
    /// the budget counts it. Nothing is written for zero.
    /// </summary>
    public static async Task RecordEvalAsync(string connectionString, string command, decimal costUsd, DateTimeOffset now, CancellationToken ct)
    {
        if (costUsd <= 0m) return;
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO EvalSpend (Command, CostUsd, CreatedAt) VALUES (@command, @cost, @at);";
        cmd.Parameters.Add("@command", SqlDbType.VarChar, 20).Value = command;
        var cost = cmd.Parameters.Add("@cost", SqlDbType.Decimal);
        cost.Precision = 10;
        cost.Scale = 6;
        cost.Value = costUsd;
        cmd.Parameters.Add("@at", SqlDbType.DateTimeOffset).Value = now;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The effective cap of a run starting at <paramref name="now"/>, read from the database (the caller holds the run lock).</summary>
    public static async Task<(decimal Cap, string Limit)> CapAsync(
        string connectionString, decimal runCap, ScreeningOptions options, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var today = await SpentAsync(conn, RunDayStart(now), ct);
        var month = await SpentAsync(conn, MonthStart(now), ct);
        return EffectiveCap(runCap, options.DailyBudgetUsd, options.MonthlyBudgetUsd, today, month);
    }
}
