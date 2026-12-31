using System.Globalization;
using System.Text.RegularExpressions;
using JobRadar.Core.Locations;
using JobRadar.Core.Titles;

namespace JobRadar.Core.Prefilter;

/// <summary>Steps 0 (title), 0b (stale) and 1 (location). Pure and in memory, run before any write.</summary>
public static class EarlySteps
{
    public static StepResult Evaluate(PrefilterJob j, IReadOnlyList<PrefilterJob> provisionalGroup, TitleRules rules)
    {
        var flags = new List<string>();

        try
        {
            var v = rules.Evaluate(j.Title, j.Company);
            if (v.Outcome == TitleOutcome.Remove)
                return StepResult.Remove("title", v.Reason ?? $"title: {v.Category}", flags);
            if (v.Outcome == TitleOutcome.Borderline)
                flags.Add($"title borderline: {v.Category}");
        }
        catch (RegexMatchTimeoutException)
        {
            flags.Add("title rule timeout");
        }

        if (j.IsStale)
        {
            var posted = j.PostedAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown date";
            return StepResult.Remove("stale_posting", $"posted over a year ago ({posted})", flags);
        }

        var (cls, _) = Classify(j);
        if (cls == LocationClass.NonUs
            && provisionalGroup.All(m => Classify(m).Class == LocationClass.NonUs))
        {
            return StepResult.Remove("location", $"non-US location: {j.Location}", flags);
        }

        return StepResult.Keep([.. flags]);
    }

    internal static (LocationClass Class, LocationShape Shape) Classify(PrefilterJob j)
        => LocationClassifier.Classify(j.Location, j.CountryIso, j.LocationCountries, j.LocationLabels);
}
