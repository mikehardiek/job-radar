namespace JobRadar.Core.Salary;

public sealed record SalaryRules(double FloorUsd, double CeilingUsd)
{
    /// <summary>
    /// Optional. When set, a posting whose band starts at or above this amount is removed as pay above the target
    /// level. Null (the default) turns the check off. Must be above <see cref="FloorUsd"/>.
    /// </summary>
    public double? MaxBottomUsd { get; init; }

    /// <summary>
    /// Optional, off by default. When on, a posting whose pay is stated only in another known currency (no USD pay item at
    /// all) is removed as pay not in USD.
    /// </summary>
    public bool RemoveNonUsd { get; init; }
}
