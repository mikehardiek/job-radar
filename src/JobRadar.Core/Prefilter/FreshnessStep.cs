using System.Globalization;

namespace JobRadar.Core.Prefilter;

/// <summary>
/// Step 0c: removes a dated posting older than the profile's maximum age, measured from the run's as-of time.
/// An undated posting is kept (its date may arrive later, for example from a Workday lookup).
/// </summary>
public static class FreshnessStep
{
    public static StepResult Evaluate(PrefilterJob j, int maxPostingAgeDays, DateTimeOffset asOf)
    {
        if (j.PostedAt is not { } posted) return StepResult.Keep();
        // Whole calendar days in UTC, so the cut is stable through the day and the reason never changes between runs.
        var days = (asOf.UtcDateTime.Date - posted.UtcDateTime.Date).Days;
        if (days <= maxPostingAgeDays) return StepResult.Keep();
        var date = posted.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return StepResult.Remove("stale_posting", $"posted {date}, over the {maxPostingAgeDays}-day limit");
    }
}
