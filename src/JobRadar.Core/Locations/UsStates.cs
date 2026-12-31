using System.Collections.Frozen;

namespace JobRadar.Core.Locations;

/// <summary>The 50 US states and DC: codes and full names.</summary>
public static class UsStates
{
    private static readonly Dictionary<string, string> ByCode = new(StringComparer.Ordinal)
    {
        ["AL"] = "Alabama", // privacy:allow
        ["AK"] = "Alaska", // privacy:allow
        ["AZ"] = "Arizona", // privacy:allow
        ["AR"] = "Arkansas", // privacy:allow
        ["CA"] = "California", // privacy:allow
        ["CO"] = "Colorado", // privacy:allow
        ["CT"] = "Connecticut", // privacy:allow
        ["DE"] = "Delaware", // privacy:allow
        ["DC"] = "District of Columbia", // privacy:allow
        ["FL"] = "Florida", // privacy:allow
        ["GA"] = "Georgia", // privacy:allow
        ["HI"] = "Hawaii", // privacy:allow
        ["ID"] = "Idaho", // privacy:allow
        ["IL"] = "Illinois", // privacy:allow
        ["IN"] = "Indiana", // privacy:allow
        ["IA"] = "Iowa", // privacy:allow
        ["KS"] = "Kansas", // privacy:allow
        ["KY"] = "Kentucky", // privacy:allow
        ["LA"] = "Louisiana", // privacy:allow
        ["ME"] = "Maine", // privacy:allow
        ["MD"] = "Maryland", // privacy:allow
        ["MA"] = "Massachusetts", // privacy:allow
        ["MI"] = "Michigan", // privacy:allow
        ["MN"] = "Minnesota", // privacy:allow
        ["MS"] = "Mississippi", // privacy:allow
        ["MO"] = "Missouri", // privacy:allow
        ["MT"] = "Montana", // privacy:allow
        ["NE"] = "Nebraska", // privacy:allow
        ["NV"] = "Nevada", // privacy:allow
        ["NH"] = "New Hampshire", // privacy:allow
        ["NJ"] = "New Jersey", // privacy:allow
        ["NM"] = "New Mexico", // privacy:allow
        ["NY"] = "New York", // privacy:allow
        ["NC"] = "North Carolina", // privacy:allow
        ["ND"] = "North Dakota", // privacy:allow
        ["OH"] = "Ohio", // privacy:allow
        ["OK"] = "Oklahoma", // privacy:allow
        ["OR"] = "Oregon", // privacy:allow
        ["PA"] = "Pennsylvania", // privacy:allow
        ["RI"] = "Rhode Island", // privacy:allow
        ["SC"] = "South Carolina", // privacy:allow
        ["SD"] = "South Dakota", // privacy:allow
        ["TN"] = "Tennessee", // privacy:allow
        ["TX"] = "Texas", // privacy:allow
        ["UT"] = "Utah", // privacy:allow
        ["VT"] = "Vermont", // privacy:allow
        ["VA"] = "Virginia", // privacy:allow
        ["WA"] = "Washington", // privacy:allow
        ["WV"] = "West Virginia", // privacy:allow
        ["WI"] = "Wisconsin", // privacy:allow
        ["WY"] = "Wyoming", // privacy:allow
    };

    private static readonly FrozenDictionary<string, string> ByName = BuildByName();

    /// <summary>All state codes (upper case), including DC.</summary>
    public static IReadOnlyCollection<string> Codes { get; } = [.. ByCode.Keys];

    /// <summary>The full name of a state code; the code itself when unknown.</summary>
    public static string Name(string code) => ByCode.TryGetValue(code, out var n) ? n : code;

    /// <summary>A full state name (case-insensitive), including "Washington DC" and "Washington D.C.".</summary>
    public static bool TryParseName(string text, out string code)
    {
        code = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var key = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return ByName.TryGetValue(key, out code!);
    }

    /// <summary>A two-letter state code; upper case only, so "in" and "or" are never states.</summary>
    public static bool TryParseCode(string token, out string code)
    {
        code = "";
        if (token is null || !ByCode.ContainsKey(token)) return false;
        code = token;
        return true;
    }

    private static FrozenDictionary<string, string> BuildByName()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (code, name) in ByCode) d[name] = code;
        d["Washington DC"] = "DC";
        d["Washington D.C."] = "DC";
        return d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
