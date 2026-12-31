using JobRadar.Core.Locations;
using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

/// <summary>How one work arrangement fits the profile's metro and home state.</summary>
public enum OptionClass { Eligible, HomeMetro, Ineligible, CannotTell }

/// <summary>
/// Maps a reported work arrangement (request A's <c>location_options</c> item, or a second check's arrangement) with the
/// profile's metro and home state. Eligibility is code, never the model. Pure; a regex timeout inside the
/// location helpers propagates to the caller, which fails safe.
/// </summary>
public static class LocationEligibility
{
    private static readonly string[] Kinds = ["remote", "hybrid", "onsite"];

    /// <summary>
    /// In order: a stated country that is not the US, or places that all name a non-US country or city, is ineligible
    /// (whatever the kind); an unknown kind cannot tell; remote is ineligible when the home state is in <c>excluded_states</c> or
    /// <c>allowed_states</c> lists states without it (cannot tell when that list names no state it can read), else
    /// eligible (also with no home state set); onsite or hybrid with no places cannot tell, with a metro place is
    /// <see cref="OptionClass.HomeMetro"/>, with a place the metro matcher cannot tell or a place that names no city (a state,
    /// a country or a vague word alone) cannot tell, else ineligible.
    /// </summary>
    public static OptionClass Option(LocationOption o, MetroSettings metro) => Option(o, metro, []);

    /// <summary>
    /// <see cref="Option(LocationOption, MetroSettings)"/>, and for a remote option whose <c>allowed_states</c> and
    /// <c>excluded_states</c> say nothing: when its quote, with <paramref name="remoteTerms"/> and label words taken out, names
    /// only US states (<see cref="Prefilter.RemoteEntry.StatesOnly"/>), it is eligible when the home state is among them and
    /// ineligible otherwise ("Location: Remote - DC"). Empty terms read no quote.
    /// </summary>
    public static OptionClass Option(LocationOption o, MetroSettings metro, IReadOnlyList<string> remoteTerms)
    {
        ArgumentNullException.ThrowIfNull(metro);
        var c = Classify(o, metro, remoteTerms);
        return c == OptionClass.CannotTell && metro.UnclearIsIneligible ? OptionClass.Ineligible : c;
    }

    private static OptionClass Classify(LocationOption o, MetroSettings metro, IReadOnlyList<string> remoteTerms)
    {
        ArgumentNullException.ThrowIfNull(remoteTerms);
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(metro);
        // Another country is ineligible whatever the arrangement, even one read as unknown ("based at our Bengaluru office").
        var places = o.Places.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        if (!string.IsNullOrWhiteSpace(o.Country) && NonUs(o.Country)) return OptionClass.Ineligible;
        if (places.Count > 0 && places.All(NonUs)) return OptionClass.Ineligible;

        var kind = o.Kind.Trim().ToLowerInvariant();
        // An arrangement of unknown kind that names places and says nothing of remote is an office: judged as on site.
        if (kind == "unknown" && places.Count > 0 && o.AllowedStates.Count == 0 && o.ExcludedStates.Count == 0
            && !places.Any(SaysRemote) && !(o.Quote is { } q && SaysRemote(q))
            && !remoteTerms.Any(t => places.Any(p => p.Contains(t, StringComparison.OrdinalIgnoreCase))
                                     || (o.Quote?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false)))
            kind = "onsite";
        if (!Kinds.Contains(kind, StringComparer.Ordinal)) return OptionClass.CannotTell;

        if (kind == "remote")
        {
            if (metro.HomeState is not { } home) return OptionClass.Eligible;
            if (o.ExcludedStates.Any(s => State(s) == home)) return OptionClass.Ineligible;
            var allowed = o.AllowedStates.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            if (allowed.Count == 0)
            {
                if (remoteTerms.Count == 0 || string.IsNullOrWhiteSpace(o.Quote)) return OptionClass.Eligible;
                var named = Prefilter.RemoteEntry.StatesOnly(o.Quote, remoteTerms);
                return named is null || named.Contains(home, StringComparer.Ordinal) ? OptionClass.Eligible : OptionClass.Ineligible;
            }
            var codes = allowed.Select(State).ToList();
            if (codes.Contains(home, StringComparer.Ordinal)) return OptionClass.Eligible;
            return codes.All(c => c is not null) ? OptionClass.Ineligible : OptionClass.CannotTell;
        }

        if (places.Count == 0) return OptionClass.CannotTell;
        var cannotTell = new List<string>();
        if (places.Any(p => MetroMatcher.Matches(p, metro.Places, cannotTell))) return OptionClass.HomeMetro;
        // A place with no city (a state, a country or a vague word alone) may hold the metro.
        return cannotTell.Count > 0 || places.Any(PlaceText.NamesNoCity) ? OptionClass.CannotTell : OptionClass.Ineligible;
    }

    /// <summary>Words that put a job anywhere but one office: remote work under its common names, or a hybrid arrangement.</summary>
    private static bool SaysRemote(string text) =>
        RemoteWords.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] RemoteWords =
        ["remote", "work from home", "work-from-home", "wfh", "telecommut", "telework", "virtual", "distributed", "anywhere", "hybrid", "home-based", "home based"];

    /// <summary>A place or country that names a non-US country or city (and no US place).</summary>
    private static bool NonUs(string text) =>
        LocationClassifier.NonUsCountryCode(text) is not null
        || LocationClassifier.Classify(text, null, [], []).Class == LocationClass.NonUs
        || (LocationClassifier.Classify(text, null, [], []).Class != LocationClass.Us && LocationClassifier.NamesNonUsCountryOrRegion(text));

    /// <summary>The state code of a state code or name (trimmed, any case), or null.</summary>
    private static string? State(string text)
    {
        var t = text.Trim();
        if (UsStates.TryParseCode(t.ToUpperInvariant(), out var code)) return code;
        return UsStates.TryParseName(t, out code) ? code : null;
    }
}
