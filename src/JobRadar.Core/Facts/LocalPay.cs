using System.Text.RegularExpressions;
using JobRadar.Core.Locations;
using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;

namespace JobRadar.Core.Facts;

/// <summary>None: no USD base or level range. Local: the range that applies to the metro. Unclear: cannot tell which.</summary>
public enum LocalPayStatus { None, Local, Unclear }

/// <summary>
/// <see cref="Range"/> is set only when <see cref="Status"/> is Local. <see cref="Why"/> is the matched place,
/// "all other locations" or "only range" when Local, a short fixed cause otherwise. <see cref="Candidates"/> counts the
/// USD base and level ranges.
/// </summary>
public sealed record LocalPayResult(LocalPayStatus Status, PayRange? Range, string Why, int Candidates)
{
    /// <summary>How a Local range was picked: by a metro place, by the home state, as the catch-all or as the only range; None otherwise.</summary>
    public LocalPayChoice Choice { get; init; }
}

/// <summary>How <see cref="LocalPay"/> picked a local range.</summary>
public enum LocalPayChoice { None, Metro, State, CatchAll, Only }

/// <summary>Picks the pay range that applies to the profile's metro from the ranges a description lists.</summary>
public static partial class LocalPay
{
    public const string CatchAllWhy = "all other locations";
    public const string OnlyRangeWhy = "only range";
    public const string FullRangeWhy = "full range";

    public const string TimeoutWhy = "timeout";

    /// <summary>The range that applies to <paramref name="metro"/>. A regex timeout gives Unclear ("timeout"), never an exception.</summary>
    public static LocalPayResult Resolve(IReadOnlyList<PayRange> ranges, MetroSettings metro) => Resolve(ranges, metro, UsdWindow);

    /// <summary>The plausible yearly window of USD pay.</summary>
    public static (double Lo, double Hi) UsdWindow => (BandParser.MinPlausibleAnnual, BandParser.MaxPlausibleAnnual);

    /// <summary>As <see cref="Resolve(IReadOnlyList{PayRange}, MetroSettings)"/> with the plausible yearly window given (another currency has its own).</summary>
    public static LocalPayResult Resolve(IReadOnlyList<PayRange> ranges, MetroSettings metro, (double Lo, double Hi) window)
        => Resolve(ranges, metro, (r, m) => ResolveCore(r, m, window));

    internal static LocalPayResult Resolve(
        IReadOnlyList<PayRange> ranges, MetroSettings metro, Func<IReadOnlyList<PayRange>, MetroSettings, LocalPayResult> core)
    {
        try { return core(ranges, metro); }
        catch (RegexMatchTimeoutException) { return new(LocalPayStatus.Unclear, null, TimeoutWhy, Candidates(ranges).Count); }
    }

    private static List<PayRange> Candidates(IReadOnlyList<PayRange> ranges)
        => ranges
            .Where(p => string.Equals(p.Currency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase)
                        && p.Kind is PayKind.Base or PayKind.Level)
            .ToList();

    /// <summary>
    /// One usable range is the job's pay, whatever words the text puts around it ("The likely range", "projected", "for
    /// full-time employees", "All other locations"): places only choose between two or more ranges. A place that matches
    /// the metro still names the reason.
    /// </summary>
    private static LocalPayResult ResolveCore(IReadOnlyList<PayRange> ranges, MetroSettings metro, (double Lo, double Hi) window)
    {
        var r = ResolveByPlace(ranges, metro, window);
        var candidates = Candidates(ranges);
        return r.Status == LocalPayStatus.Unclear && candidates.Count == 1 && Annual(candidates[0]) is { } a
               && a.Min >= window.Lo && a.Max <= window.Hi
            ? new(LocalPayStatus.Local, candidates[0], OnlyRangeWhy, 1) { Choice = LocalPayChoice.Only }
            : r;
    }

    /// <summary>
    /// When the local range cannot be told: the full span of the USD base and level ranges, the lowest bottom to the
    /// highest top as a yearly range (label "full range of N ranges"), as long as each is a plausible yearly or hourly
    /// amount; null otherwise.
    /// </summary>
    public static PayRange? FullSpan(IReadOnlyList<PayRange> ranges) => FullSpan(ranges, UsdWindow);

    /// <inheritdoc cref="FullSpan(IReadOnlyList{PayRange})"/>
    public static PayRange? FullSpan(IReadOnlyList<PayRange> ranges, (double Lo, double Hi) window)
    {
        var candidates = Candidates(ranges);
        var annual = candidates.Select(Annual).ToList();
        if (annual.Count == 0 || annual.Any(a => a is null
                || a.Value.Min < window.Lo || a.Value.Max > window.Hi))
            return null;
        return new PayRange(annual.Min(a => a!.Value.Min), annual.Max(a => a!.Value.Max), "USD", "YEAR", [], false, false,
            PayKind.Base, $"full range of {candidates.Count} ranges");
    }

    private static LocalPayResult ResolveByPlace(IReadOnlyList<PayRange> ranges, MetroSettings metro, (double Lo, double Hi) window)
    {
        var candidates = Candidates(ranges);
        var n = candidates.Count;
        LocalPayResult Unclear(string why) => new(LocalPayStatus.Unclear, null, why, n);
        LocalPayResult Local(PayRange r, string why, LocalPayChoice choice) => new(LocalPayStatus.Local, r, why, n) { Choice = choice };

        if (candidates.Any(p => p.Kind == PayKind.Level)) return Unclear("level ranges");
        if (n == 0) return new(LocalPayStatus.None, null, "no range", 0);

        if (candidates.Any(p => Annual(p) is null)) return Unclear("period not year or hour");
        if (candidates.Any(p => Annual(p)!.Value is var a
                && (a.Min < window.Lo || a.Min > window.Hi || a.Max < window.Lo || a.Max > window.Hi)))
            return Unclear("implausible range");

        // Metro tier. A place that may or may not be in the metro makes the whole reading unclear.
        var flags = new List<string>();
        var metroTiers = new List<(PayRange Range, string Place)>();
        foreach (var p in candidates)
        {
            var place = p.Places.FirstOrDefault(x => MetroMatcher.Matches(x, metro.Places, flags));
            if (place is not null) metroTiers.Add((p, place));
        }
        if (flags.Count > 0) return Unclear("place cannot tell");
        if (metroTiers.Count > 0)
            return SameNumbers(metroTiers.Select(t => t.Range)) ? Local(metroTiers[0].Range, metroTiers[0].Place, LocalPayChoice.Metro) : Unclear("metro tiers differ");

        // Home-state tier: a place that is only the home state's name or code.
        if (metro.HomeState is { } home)
        {
            var stateTiers = new List<(PayRange Range, string Place)>();
            foreach (var p in candidates)
            {
                var place = p.Places.FirstOrDefault(x => IsState(x, home));
                if (place is not null) stateTiers.Add((p, place));
            }
            if (stateTiers.Count > 0)
                return SameNumbers(stateTiers.Select(t => t.Range)) ? Local(stateTiers[0].Range, stateTiers[0].Place, LocalPayChoice.State) : Unclear("state tiers differ");
        }

        // Catch-all. A tier name or region word ("Tier 1", "Midwest", "High cost markets") on another range may or may
        // not cover the metro, and so may another range whose place was not read, so either blocks the catch-all (a metro
        // or home-state tier above has already decided).
        var catchAlls = candidates.Where(p => p.CatchAll).ToList();
        if (catchAlls.Count == 1)
        {
            if (candidates.Any(p => !p.CatchAll && (p.Places.Count == 0 || p.Places.Any(NamesNowhere))))
                return Unclear("place cannot tell");
            // "All other locations" alone means the other tiers were not read.
            if (n == 1 && RelativeCatchAll.IsMatch(catchAlls[0].Label)) return Unclear("other tiers missing");
            return candidates.Any(p => !p.CatchAll && p.PlacesAreExamples)
                ? Unclear("example places")
                : Local(catchAlls[0], CatchAllWhy, LocalPayChoice.CatchAll);
        }

        if (n == 1 && candidates[0] is { CatchAll: false, Places.Count: 0 } only) return Local(only, OnlyRangeWhy, LocalPayChoice.Only);

        return Unclear("no local tier");
    }

    /// <summary>True when the local range was chosen by a metro or home-state place, not as the catch-all or only range.</summary>
    public static bool ChosenByPlace(LocalPayResult r)
        => r.Status == LocalPayStatus.Local && r.Why is not (CatchAllWhy or OnlyRangeWhy or FullRangeWhy);

    /// <summary>A place that does not positively name somewhere: only tier names and region vocabulary.</summary>
    internal static bool NamesNowhere(string place)
    {
        var rest = RegionWords.Replace(PayTextExtractor.TierName.Replace(place, " "), " ");
        return !rest.Any(char.IsLetterOrDigit);
    }

    /// <summary>Min and max per year; null when the period is neither YEAR nor HOUR or a figure is not a number.</summary>
    public static (double Min, double Max)? Annual(PayRange p)
    {
        if (!double.IsFinite(p.Min) || !double.IsFinite(p.Max)) return null;
        var period = p.Period?.Trim();
        double factor;
        if (string.Equals(period, "YEAR", StringComparison.OrdinalIgnoreCase)) factor = 1;
        else if (string.Equals(period, "HOUR", StringComparison.OrdinalIgnoreCase)) factor = BandParser.HoursPerYear;
        else return null;
        return (Math.Min(p.Min, p.Max) * factor, Math.Max(p.Min, p.Max) * factor);
    }

    private static bool SameNumbers(IEnumerable<PayRange> ranges)
        => ranges.Select(Annual).Distinct().Count() == 1;

    // "New York" and "Washington" alone name cities in pay tiers, never the state.
    private static bool IsState(string place, string home)
    {
        var t = place.Trim();
        if (UsStates.TryParseCode(t, out var code)) return code == home;
        if (string.Equals(t, "New York", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, "Washington", StringComparison.OrdinalIgnoreCase))
            return false;
        return UsStates.TryParseName(t, out code) && code == home;
    }

    // Region and cost-tier vocabulary plus the filler words that join it. Anything left over names a place.
    [GeneratedRegex(
        @"(?<!\w)(?:(?:mid|north|south)(?:east|west)(?:ern)?|(?:east|west)(?:ern)?(?: coast)?|(?:north|south)(?:ern)?|central"
        + @"|mountain|pacific|atlantic|gulf|coastal|regions?|regional|hubs?|tiers?|zones?|bands?|geos?|geographic(?:al)?|metros?"
        + @"|metropolitan|major|high|higher|low|lower|medium|mid|cost|costs|of|living|[hml]col|markets?|areas?|cities|city"
        + @"|locations?|labor|premium|standard|select|certain|other|and|the|us|u\.s\.|top"
        + @"|one|two|three|four|five|six|seven|eight|nine|ten|\d+|\p{L})(?!\w)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex RegionWords { get; }

    // A catch-all label that implies other tiers exist ("All other US locations"), unlike "any location" or "nationwide".
    [GeneratedRegex(
        @"\b(?:(?:all|any) other|everywhere else|rest of|remaining)\b"
        + @"|\bother (?:(?:us|u\.s\.) )?(?:locations?|cities|states|markets|areas)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex RelativeCatchAll { get; }
}
