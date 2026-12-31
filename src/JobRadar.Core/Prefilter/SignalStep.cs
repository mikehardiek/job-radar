using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Locations;
using JobRadar.Core.Profiles;
using JobRadar.Core.Text;

namespace JobRadar.Core.Prefilter;

/// <summary>Step 2: keep only jobs with a remote or metro signal; keep and flag when the data cannot tell.</summary>
public static class SignalStep
{
    private const int ShortDescription = 800;

    public static StepResult Evaluate(PrefilterJob j, Profile p)
    {
        var texts = new List<string>();
        if (!string.IsNullOrWhiteSpace(j.Location)) texts.Add(j.Location);
        texts.AddRange(j.LocationLabels.Where(l => !string.IsNullOrWhiteSpace(l)));

        var stateFlags = new List<string>();
        var (_, shape) = EarlySteps.Classify(j);
        var metro = texts.Any(t => MetroMatcher.Matches(t, p.Metro.Places, stateFlags));
        if (metro) return StepResult.Keep();

        var hybridCounts = j.Workplace == Workplace.Hybrid && !p.Remote.HybridCountsOnlyInMetro;
        var phraseCounts = j.RemotePhraseHit && (!p.Remote.DescriptionPhrasesNeedGenericLocation || IsGeneric(shape));
        var remoteSignal = j.Workplace == Workplace.Remote
            || phraseCounts
            || HasLocationTerm(texts, j.Title, p.Remote.LocationTerms);
        if (remoteSignal && !hybridCounts)
        {
            // Kept only through a remote condition: a listing limited to other states does not count for the home state.
            var (excluded, reason) = RemoteEligibility.Check(
                j.Facts?.Remote, RemoteScopeParser.FromLocations(j.Location, j.LocationLabels), p.Metro.HomeState);
            return excluded ? StepResult.Remove("remote_state", reason!) : StepResult.Keep();
        }
        if (remoteSignal || hybridCounts) return StepResult.Keep();

        var why = j.DescriptionState == "none" ? "no description yet"
            : j.DescriptionState == "failed" ? "description fetch failed"
            : j.DescriptionState == "empty" ? "empty description"
            : j.DescriptionLength < ShortDescription ? "short description"
            : shape is LocationShape.Empty or LocationShape.CountOnly or LocationShape.CountryOnly
                ? $"location {shape.ToString().ToLowerInvariant()}"
            : null;
        if (why is not null) stateFlags.Add($"cannot tell: {why}");
        if (stateFlags.Count > 0) return StepResult.Keep([.. stateFlags.Distinct()]);

        return StepResult.Remove("remote_signal", "no remote or metro signal");
    }

    /// <summary>A location that names no specific place: empty, a count, country-only or remote-only.</summary>
    private static bool IsGeneric(LocationShape shape)
        => shape is LocationShape.Empty or LocationShape.CountOnly or LocationShape.CountryOnly or LocationShape.RemoteOnly;

    private static bool HasLocationTerm(List<string> texts, string title, IReadOnlyList<string> terms)
        => texts.Append(title ?? "").Any(t => RemoteSignals.DescriptionHasRemotePhrase(t, terms));
}
