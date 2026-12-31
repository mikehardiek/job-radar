namespace JobRadar.Core.Salary;

/// <summary>
/// The pay constants shared by the pay resolver, the salary step and the description extractor. (The old free-text band
/// parser is gone: <see cref="Facts.PayTextExtractor"/> reads pay text, including single figures and open ends.)
/// </summary>
public static class BandParser
{
    public const int HoursPerYear = 2080;

    /// <summary>Plausible annual pay window, shared by the salary step and the local pay range.</summary>
    public const double MinPlausibleAnnual = 20_000;

    public const double MaxPlausibleAnnual = 2_000_000;
}
