using System.Text.RegularExpressions;

namespace JobRadar.Core.Ingest;

/// <summary>
/// The ingest filter: a cheap title test from the profile plus a country test that drops a row only when
/// every structured country signal is non-US and the location text gives no US hint.
/// </summary>
public sealed class IngestFilter
{
    public const string DroppedByTitle = "title";
    public const string DroppedByCountry = "country";

    /// <summary>US and its territories, as ISO country codes.</summary>
    public static IReadOnlySet<string> UsCountryCodes { get; } =
        new HashSet<string>(["US", "PR", "GU", "VI", "AS", "MP"], StringComparer.Ordinal);

    /// <summary>Location text that keeps a row whatever its country code says.</summary>
    public const string UsLocationPattern = @"(\bUS\b|\bU\.S\.|\bUSA\b|United States|\bAmericas\b|North America|^\s*remote\s*$)";

    private static readonly Regex UsLocation = new(UsLocationPattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private readonly string[] _titleTerms;

    public IngestFilter(IReadOnlyList<string> titleTerms)
    {
        _titleTerms = titleTerms.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
    }

    public bool Passes(StapplyRow r, out string? droppedBy)
    {
        if (!_titleTerms.Any(t => r.Title.Contains(t, StringComparison.OrdinalIgnoreCase)))
        {
            droppedBy = DroppedByTitle;
            return false;
        }
        if (!CountryPasses(r))
        {
            droppedBy = DroppedByCountry;
            return false;
        }
        droppedBy = null;
        return true;
    }

    private static bool CountryPasses(StapplyRow r)
    {
        if (r.CountryIso is null || UsCountryCodes.Contains(r.CountryIso)) return true;
        if (r.LocationCountries.Any(c => c is not null && UsCountryCodes.Contains(c))) return true;
        if (r.Location is null) return false;
        try
        {
            return UsLocation.IsMatch(r.Location);
        }
        catch (RegexMatchTimeoutException)
        {
            return true; // keep when the data cannot tell
        }
    }
}
