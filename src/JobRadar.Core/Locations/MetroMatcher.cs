using System.Text.RegularExpressions;
using JobRadar.Core.Profiles;

namespace JobRadar.Core.Locations;

/// <summary>Matches a location text against the profile's metro places.</summary>
public static class MetroMatcher
{
    private static readonly Regex Splitter = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    // Same separators as the location classifier: ; | / & "or" and a spaced dash (not after a leading country code).
    private static readonly Regex SegmentSplit = new(@"[;|/]|\s&\s|\s+(?i:or)\s+|(?<!^[A-Z]{2,3})\s-\s",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static string[] Tokens(string s)
    {
        return Splitter.Split(s.ToLowerInvariant())
            .Where(t => t.Length > 0)
            .Select(t => t == "st" ? "saint" : t)
            .ToArray();
    }

    /// <summary>
    /// A place matches within one segment. With <c>requiresState</c>: an accepted state token matches; a different
    /// state token rejects; no state token at all adds a "cannot tell" flag (keep and flag).
    /// </summary>
    public static bool Matches(string text, IReadOnlyList<MetroPlace> places, List<string> flags)
        => Matches(text, places, flags, SegmentSplit.Split);

    /// <summary>
    /// <see cref="Matches(string, IReadOnlyList{MetroPlace}, List{string})"/> with the segment split given (for timeout
    /// tests). A regex timeout fails safe: no match plus a "cannot tell" flag, which every caller reads as keep.
    /// </summary>
    internal static bool Matches(string text, IReadOnlyList<MetroPlace> places, List<string> flags, Func<string, string[]> split)
    {
        try
        {
            return MatchesCore(text, places, flags, split);
        }
        catch (RegexMatchTimeoutException)
        {
            flags.Add(TimeoutFlag);
            return false;
        }
    }

    /// <summary>The flag of a metro check that timed out.</summary>
    public const string TimeoutFlag = "cannot tell: metro check timed out";

    private static bool MatchesCore(string text, IReadOnlyList<MetroPlace> places, List<string> flags, Func<string, string[]> split)
    {
        foreach (var segment in split(text))
        {
            var tokens = Tokens(segment);
            foreach (var place in places)
            {
                var run = Tokens(place.Name);
                if (run.Length == 0 || !ContainsRun(tokens, run)) continue;
                if (place.RequiresState is not { Count: > 0 } accepted) return true;
                if (accepted.Any(t => Tokens(t) is { Length: > 0 } tt && ContainsRun(tokens, tt))) return true;
                if (!HasOtherState(segment))
                    flags.Add($"cannot tell: {place.Name} without state");
            }
        }
        return false;
    }

    /// <summary>
    /// A different place is named: a two-letter US state code (not in the accepted list, which was checked first),
    /// or a comma qualifier naming a known non-US country or region. Anything else cannot tell.
    /// </summary>
    private static bool HasOtherState(string segment)
    {
        if (Splitter.Split(segment).Any(t => t.Length == 2 && UsStates.Codes.Contains(t, StringComparer.Ordinal))) return true;
        return segment.Split(',').Skip(1).Any(LocationClassifier.NamesNonUsCountryOrRegion);
    }

    private static bool ContainsRun(string[] tokens, string[] run)
    {
        for (var i = 0; i + run.Length <= tokens.Length; i++)
        {
            var ok = true;
            for (var k = 0; k < run.Length && ok; k++) ok = tokens[i + k] == run[k];
            if (ok) return true;
        }
        return false;
    }
}
