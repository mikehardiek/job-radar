using System.Text.RegularExpressions;
using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Locations;
using JobRadar.Core.Profiles;
using JobRadar.Core.Text;

namespace JobRadar.Core.Prefilter;

/// <summary>
/// The structured location class of a job for the AI <c>location</c> rule: read from its structured fields
/// only (location, labels and workplace, after the Workday overlay), never its description or title. The table errs
/// toward <see cref="GroupLocations.Eligible"/> and <see cref="GroupLocations.Ambiguous"/>, which keep the job.
/// </summary>
public static class StructuredLocation
{
    /// <summary>
    /// First match wins: a metro place is eligible; a metro place the matcher cannot tell is ambiguous; a remote workplace
    /// or a remote location term is ineligible when the remote scope of the locations excludes the home state, eligible
    /// when some remote entry (the texts with a remote term, else every text of a remote workplace, none counting as US-wide)
    /// is US-wide or names the home state (<see cref="RemoteEntry"/>), and ambiguous otherwise (a foreign place, an
    /// unknown city or another state: the AI facts decide); a non-US location is ineligible; a location the classifier cannot tell, or an empty, count-only or
    /// country-only one, or one with a part that names no city (a state or a vague word alone), is ambiguous; anything else (a specific US place outside the metro) is ineligible. A regex
    /// timeout is ambiguous.
    /// </summary>
    public static string Classify(PrefilterJob j, Profile p)
    {
        ArgumentNullException.ThrowIfNull(j);
        ArgumentNullException.ThrowIfNull(p);
        try
        {
            var texts = new List<string>();
            if (!string.IsNullOrWhiteSpace(j.Location)) texts.Add(j.Location);
            texts.AddRange(j.LocationLabels.Where(l => !string.IsNullOrWhiteSpace(l)));

            var cannotTell = new List<string>();
            if (texts.Any(t => MetroMatcher.Matches(t, p.Metro.Places, cannotTell))) return GroupLocations.Eligible;
            if (cannotTell.Count > 0) return GroupLocations.Ambiguous;

            var terms = p.Remote.LocationTerms;
            var remoteEntries = texts.Where(t => RemoteSignals.DescriptionHasRemotePhrase(t, terms)).ToList();
            if (j.Workplace == Workplace.Remote || remoteEntries.Count > 0)
            {
                var (excluded, _) = RemoteEligibility.Check(null, RemoteScopeParser.FromLocations(j.Location, j.LocationLabels), p.Metro.HomeState);
                if (excluded) return GroupLocations.Ineligible;
                // A remote workplace whose texts carry no remote term: each text is where that remote role is.
                var entries = remoteEntries.Count > 0 ? remoteEntries : texts;
                if (entries.Count == 0) return GroupLocations.Eligible;
                return entries.Any(e => RemoteEntry.IsEligible(e, terms, p.Metro.HomeState))
                    ? GroupLocations.Eligible
                    : GroupLocations.Ambiguous;
            }

            var (cls, shape) = LocationClassifier.Classify(j.Location, j.CountryIso, j.LocationCountries, j.LocationLabels);
            if (cls == LocationClass.NonUs) return GroupLocations.Ineligible;
            if (cls == LocationClass.CannotTell || shape is LocationShape.Empty or LocationShape.CountOnly or LocationShape.CountryOnly)
                return GroupLocations.Ambiguous;
            // A location or label that names no city (a state, a country or a vague word alone) may hold the metro.
            if (texts.Count == 0 || texts.Any(PlaceText.NamesNoCity)) return GroupLocations.Ambiguous;
            return GroupLocations.Ineligible;
        }
        catch (RegexMatchTimeoutException)
        {
            return GroupLocations.Ambiguous;
        }
    }

    /// <summary>The best class: eligible over ambiguous over ineligible (ambiguous for none).</summary>
    public static string Best(IEnumerable<string> classes)
    {
        ArgumentNullException.ThrowIfNull(classes);
        var list = classes.ToList();
        if (list.Contains(GroupLocations.Eligible, StringComparer.Ordinal)) return GroupLocations.Eligible;
        if (list.Count == 0 || list.Contains(GroupLocations.Ambiguous, StringComparer.Ordinal)) return GroupLocations.Ambiguous;
        return GroupLocations.Ineligible;
    }
}

/// <summary>
/// Whether one structured remote entry ("Remote - US", "USA > PA > Remote", "Remote Krakow") counts as eligible for
/// <see cref="StructuredLocation"/>. Used only for <c>Verdicts.GroupLocation</c>, never by a prefilter removal.
/// </summary>
public static partial class RemoteEntry
{
    private static readonly string[] UsWords = ["US", "USA", "U.S.", "U.S.A.", "United States", "United States of America"];

    [GeneratedRegex(@"[-\u2013\u2014(),:/&>|;]|\s+(?:and|or)\s+", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Separators { get; }

    /// <summary>
    /// After the remote terms are taken out, the entry is eligible when what is left is only US country words (US-wide)
    /// or names the home state. With no home state, it is eligible when every part left is a US state or the classifier
    /// reads it as US (the old behavior), so only a foreign or unknown place stops it. A regex timeout throws (the caller
    /// treats it as ambiguous).
    /// </summary>
    public static bool IsEligible(string entry, IReadOnlyList<string> remoteTerms, string? homeState)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(remoteTerms);
        var rest = WithoutTerms(DescriptionHash.Normalize(entry), remoteTerms);
        var parts = Separators.Split(rest)
            .Select(x => string.Join(' ', x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(x => x.Any(char.IsLetter) && !UsWords.Contains(x, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (parts.Count == 0) return true;
        if (homeState is not null) return parts.Any(x => StateCode(x) == homeState);
        if (parts.All(x => StateCode(x) is not null)) return true;
        return LocationClassifier.Classify(string.Join(", ", parts), null, [], []).Class == LocationClass.Us;
    }

    // Parenthesized groups ("Remote (Texas or Florida)"), taken out before looking for a top-level alternative.
    [GeneratedRegex(@"\([^()]*\)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Parenthesized { get; }

    // A top-level alternative between places and remote ("New York or Remote", "Remote / Texas"): the state is an office, not a limit.
    [GeneratedRegex(@"\s(?:or|and)\s|[/|&]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 100)]
    private static partial Regex Alternative { get; }

    // Words of a location label line ("Location: Remote - DC"), not places; "workday type" is "Workday remote type" with the remote term taken out.
    private static readonly string[] LabelWords =
        ["location", "locations", "job location", "work location", "workday locations", "workday location", "workplace type", "workday type"];

    /// <summary>
    /// The US state codes a remote entry names when, after the remote terms are taken out (split as <see cref="IsEligible"/>
    /// does, US country words and label words dropped), every part left is a US state name or code (DC included), in order
    /// without repeats; null when no part is left, any part is something else, the entry joins places and remote as
    /// alternatives at its top level ("New York or Remote", "Remote / Texas"; a list inside parentheses still counts), a part
    /// is the bare code "OK" ("Remote OK" means remote is allowed; "Oklahoma" counts), or a regex times out.
    /// </summary>
    public static IReadOnlyList<string>? StatesOnly(string entry, IReadOnlyList<string> remoteTerms)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(remoteTerms);
        try
        {
            var normalized = DescriptionHash.Normalize(entry);
            if (Alternative.IsMatch(Parenthesized.Replace(normalized, " "))) return null;
            var rest = WithoutTerms(normalized, remoteTerms);
            var parts = Separators.Split(rest)
                .Select(x => string.Join(' ', x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
                .Where(x => x.Any(char.IsLetter) && !UsWords.Contains(x, StringComparer.OrdinalIgnoreCase)
                            && !LabelWords.Contains(x, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (parts.Count == 0 || parts.Any(x => x.Equals("ok", StringComparison.OrdinalIgnoreCase))) return null;
            var codes = parts.Select(StateCode).ToList();
            return codes.All(c => c is not null) ? [.. codes.Distinct(StringComparer.Ordinal).Select(c => c!)] : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static string? StateCode(string part) =>
        UsStates.TryParseName(part, out var c) || UsStates.TryParseCode(part, out c) ? c : null;

    // Each remote term as a whole word, case-insensitively, longest first ("work from home" before "home").
    private static string WithoutTerms(string text, IReadOnlyList<string> terms)
    {
        foreach (var term in terms.Select(DescriptionHash.Normalize).Where(t => t.Length > 0).OrderByDescending(t => t.Length))
        {
            var from = 0;
            while (from <= text.Length - term.Length)
            {
                var at = text.IndexOf(term, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0) break;
                var end = at + term.Length;
                if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end])))
                    text = string.Concat(text.AsSpan(0, at), " ", text.AsSpan(end));
                from = at + 1;
            }
        }
        return text;
    }
}

/// <summary>The prefilter's per-job inputs for the AI rules: a <see cref="GroupLocations"/> and a <see cref="PayBases"/> value (or null).</summary>
public sealed record AiInputs(string? GroupLocation, string? PayBasis);
