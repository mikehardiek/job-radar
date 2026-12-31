namespace JobRadar.Data.Entities;

/// <summary>
/// The money one eval command spent on calls that leave no <c>Screenings</c> row (the in-memory eval path and
/// <c>eval role</c>), so the daily and monthly budget count it. Backed up with the paid calls.
/// </summary>
public class EvalSpendRow
{
    public long Id { get; set; }
    /// <summary>The command that spent it: <c>eval role</c> or <c>eval screen</c>.</summary>
    public string Command { get; set; } = "";
    public decimal CostUsd { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
