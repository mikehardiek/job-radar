using System.Text.RegularExpressions;

namespace JobRadar.Core.Locations;

/// <summary>Whether a place text names a city at all, for the location rule: a state, a country or a vague word alone does not.</summary>
public static partial class PlaceText
{
    /// <summary>
    /// True when some segment of <paramref name="text"/> (split at <c>;</c>, <c>|</c> and <c>/</c>) names no city: after the
    /// US country words and vague words ("any", "multiple", "various", "office", "locations", "HQ" and the like) are taken out
    /// it is empty, has no letter, or is one US state name or code. "New York" and "Washington" alone count as cities. A
    /// regex timeout gives true (cannot tell, so the job is kept).
    /// </summary>
    public static bool NamesNoCity(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        try
        {
            return Segments().Split(text).Where(s => !string.IsNullOrWhiteSpace(s)).Any(SegmentNamesNoCity);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static bool SegmentNamesNoCity(string segment)
    {
        var rest = Vague().Replace(segment, " ");
        var parts = rest.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Trim(' ', '-', '(', ')', '.', ':')).Where(p => p.Any(char.IsLetter)).ToList();
        if (parts.Count == 0) return true;
        if (parts.Count > 1) return false;
        var only = parts[0];
        if (UsStates.TryParseCode(only, out _)) return true;
        if (string.Equals(only, "New York", StringComparison.OrdinalIgnoreCase) || string.Equals(only, "Washington", StringComparison.OrdinalIgnoreCase))
            return false;
        return UsStates.TryParseName(only, out _);
    }

    [GeneratedRegex(@"[;|/]", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Segments();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:united\s+states(?:\s+of\s+america)?|u\.?s\.?a\.?|u\.?s\.?|america|any|all|multiple|various|several|other|nationwide"
        + @"|locations?|offices?|sites?|hq|headquarters|in|the|or|and|remote|hybrid|on[\s-]?site|flexible|tbd|countrywide|across|based)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex Vague();
}
