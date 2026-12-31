using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Ingest;

/// <summary>
/// Maps the workplace signals of a row. <c>is_remote</c> means different things per
/// ATS, so it is used only for Workable; Workday's is known to be wrong.
/// </summary>
public static class WorkplaceMapper
{
    private static readonly TimeSpan T = TimeSpan.FromMilliseconds(100);
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Workday raw.remoteType, tried in this order.
    private static readonly (Regex Pattern, Workplace Value)[] WorkdayRules =
    [
        // A choice of home or office ("Home or Office", "Office/Home") is hybrid, ahead of both the home and office rules.
        (new Regex(@"\bhome\s*(?:or|/)\s*office\b|\boffice\s*(?:or|/)\s*home\b", O, T), Workplace.Hybrid),
        (new Regex(@"home[ -]?office|home[ -]?based|work from home|telecommut|virtual|mobile office", O, T), Workplace.Remote),
        (new Regex(@"hybrid|partially remote|flex", O, T), Workplace.Hybrid),
        // "Remote: No" only as the whole tail of the value; "Remote - No Relocation" is remote.
        (new Regex(@"\bnot remote\b|\bnon[ -]?remote\b|\bno remote work\b|remote\s*[:-]\s*no\s*$", O, T), Workplace.Onsite),
        (new Regex(@"remote", O, T), Workplace.Remote),
        (new Regex(@"on-?site|in-person|\boffice\b|\bfield\b", O, T), Workplace.Onsite),
    ];

    private static readonly Regex GreenhouseName = new(@"remote|workplace|location type|work type", O, T);
    private static readonly Regex ValueNotRemote = new(@"\b(not|non)[\s-]*remote", O, T);
    private static readonly Regex ValueHybrid = new(@"hybrid", O, T);
    private static readonly Regex ValueRemote = new(@"remote", O, T);
    private static readonly Regex ValueOnsite = new(@"on.?site|in.?office", O, T);

    /// <summary>
    /// A Workday <c>remoteType</c> value through the Workday rules (the slice's raw value or a detail page's); null
    /// when the value is blank, no rule matches, or a rule times out.
    /// </summary>
    public static Workplace? FromWorkdayRemoteType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            foreach (var (pattern, workplace) in WorkdayRules)
                if (pattern.IsMatch(value)) return workplace;
        }
        catch (RegexMatchTimeoutException)
        {
        }
        return null;
    }

    public static Workplace Map(string atsType, string? workplaceTypeColumn, bool? isRemote, JsonElement? raw)
    {
        try
        {
            return MapCore(atsType, workplaceTypeColumn, isRemote, raw);
        }
        catch (RegexMatchTimeoutException)
        {
            return Workplace.Unknown;
        }
    }

    private static Workplace MapCore(string atsType, string? column, bool? isRemote, JsonElement? raw)
    {
        switch (column?.Trim().ToLowerInvariant())
        {
            case "onsite" or "on-site" or "on_site": return Workplace.Onsite;
            case "hybrid": return Workplace.Hybrid;
            case "remote": return Workplace.Remote;
        }

        if (atsType == "workday")
        {
            return FromWorkdayRemoteType(TolerantJson.GetScalar(raw, "remoteType")) ?? Workplace.Unknown;
        }

        if (atsType == "greenhouse") return Greenhouse(raw);

        // Workable does not distinguish hybrid from onsite, so false cannot tell.
        if (atsType == "workable" && isRemote == true) return Workplace.Remote;

        return Workplace.Unknown;
    }

    private static Workplace Greenhouse(JsonElement? raw)
    {
        if (raw is not { ValueKind: JsonValueKind.Object } r
            || !r.TryGetProperty("metadata", out var metadata)
            || metadata.ValueKind != JsonValueKind.Array)
            return Workplace.Unknown;

        bool hybrid = false, remote = false, onsite = false;
        foreach (var field in metadata.EnumerateArray())
        {
            var name = TolerantJson.GetScalar(field, "name");
            if (name is null || !GreenhouseName.IsMatch(name)) continue;
            if (!field.TryGetProperty("value", out var value)) continue;

            if (value.ValueKind == JsonValueKind.True && ValueRemote.IsMatch(name)) remote = true;

            foreach (var text in Strings(value))
            {
                if (ValueHybrid.IsMatch(text)) hybrid = true;
                else if (ValueNotRemote.IsMatch(text)) onsite = true;
                else if (ValueRemote.IsMatch(text)) remote = true;
                else if (ValueOnsite.IsMatch(text)) onsite = true;
            }
        }

        if (hybrid) return Workplace.Hybrid;
        if (remote && onsite) return Workplace.Unknown; // conflicting fields: the data cannot tell
        if (remote) return Workplace.Remote;
        if (onsite) return Workplace.Onsite;
        return Workplace.Unknown;
    }

    private static IEnumerable<string> Strings(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            yield return value.GetString() ?? "";
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in value.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String) yield return e.GetString() ?? "";
        }
    }
}
