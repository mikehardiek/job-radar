using System.Text.RegularExpressions;
using JobRadar.Core.Ingest;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Text;

namespace JobRadar.Core.Locations;

/// <summary>
/// The location a job is shown with. A posting that lists several places (one Workday job lists a "Work At Home-{state}"
/// label per state) shows only the places that fit the profile, the most specific kind that any place reaches:
/// <list type="number">
/// <item>places in the home metro (<see cref="MetroMatcher"/>);</item>
/// <item>remote places that name the home state ("Remote - MN", "Work At Home-Minnesota");</item>
/// <item>remote places open to the whole US ("Remote - US").</item>
/// </list>
/// A place is remote when it carries a remote location term or the job's workplace is remote. When no place fits, or the
/// job lists one place, the location is shown as stored. Display only: eligibility, screening and the stored location
/// never read it. A regex timeout shows the location as stored.
/// </summary>
public static class ShownLocation
{
    private const string Separator = " | ";

    /// <summary>How a stored location joins several places when the job has no labels ("A | B", Greenhouse's "A; B").</summary>
    private static readonly string[] StoredSeparators = [Separator, "; "];

    public static string? For(string? location, IReadOnlyList<string> labels, Workplace workplace, Profile profile)
    {
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(location)) return null;

        var source = labels.Any(l => !string.IsNullOrWhiteSpace(l)) ? labels : location.Split(StoredSeparators, StringSplitOptions.None);
        var places = source.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (places.Count < 2) return location;

        try
        {
            var metro = places.Where(p => MetroMatcher.Matches(p, profile.Metro.Places, [])).ToList();
            if (metro.Count > 0) return string.Join(Separator, metro);

            var terms = profile.Remote.LocationTerms;
            var remote = places
                .Where(p => workplace == Workplace.Remote || RemoteSignals.DescriptionHasRemotePhrase(p, terms))
                .ToList();
            if (profile.Metro.HomeState is { } home)
            {
                var homeState = remote
                    .Where(p => RemoteEntry.StatesOnly(p, terms) is { } states && states.Contains(home, StringComparer.Ordinal))
                    .ToList();
                if (homeState.Count > 0) return string.Join(Separator, homeState);
            }

            var usWide = remote.Where(p => RemoteEntry.IsEligible(p, terms, profile.Metro.HomeState)).ToList();
            return usWide.Count > 0 ? string.Join(Separator, usWide) : location;
        }
        catch (RegexMatchTimeoutException)
        {
            return location;
        }
    }
}
