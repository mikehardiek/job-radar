using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Locations;

public enum LocationClass { Us, NonUs, CannotTell }

public enum LocationShape { Empty, CountOnly, CountryOnly, RemoteOnly, Specific }

/// <summary>
/// Classifies a posting as US, non-US or cannot-tell by combining every signal the row carries: each
/// <c>locations</c> country code (null means uncoded), <c>country_iso</c>, and the text of the location and
/// every label. A US signal wins. Non-US needs a non-US signal, no US signal, no uncoded entry and no
/// unqualified US-namesake city in the text. Anything else is cannot-tell (keep and flag).
/// </summary>
public static partial class LocationClassifier
{
    public static (LocationClass Class, LocationShape Shape) Classify(
        string? location, string? countryIso, IReadOnlyList<string?> locationCountries, IReadOnlyList<string> labels)
    {
        var shape = ShapeOf(location);
        bool us = false, nonUs = false, uncoded = false, cannotTell = false, coded = false;

        foreach (var raw in locationCountries)
        {
            var code = ResolveCode(raw);
            if (code is null) { uncoded = true; continue; }
            coded = true;
            if (P.UsCountryCodes.Contains(code)) us = true; else nonUs = true;
        }
        var iso = ResolveCode(countryIso);
        if (iso is not null)
        {
            coded = true;
            if (P.UsCountryCodes.Contains(iso)) us = true; else nonUs = true;
        }

        void Text(string? t)
        {
            if (string.IsNullOrWhiteSpace(t)) return;
            foreach (var seg in SplitRx().Split(t))
            {
                var s = Analyze(seg);
                us |= s.Us;
                nonUs |= s.NonUs;
                cannotTell |= s.CannotTell;
            }
        }
        Text(location);
        foreach (var l in labels) Text(l);

        // A coded country qualifies a namesake city ("London" + GB).
        if (coded) cannotTell = false;

        var cls = us ? LocationClass.Us
            : nonUs && !uncoded && !cannotTell ? LocationClass.NonUs
            : LocationClass.CannotTell;
        return (cls, shape);
    }

    /// <summary>The shape of a location text alone (count, country, remote, specific or empty).</summary>
    public static LocationShape Shape(string? location) => ShapeOf(location);

    /// <summary>
    /// The ISO2 code of the one country a single location names, when that location alone classifies as
    /// <see cref="LocationClass.NonUs"/>: a country name, an ISO3 token or a leading or trailing ISO2 code.
    /// Null when it is not non-US, names no country (a city or a region only) or names more than one.
    /// </summary>
    public static string? NonUsCountryCode(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        try
        {
            if (Classify(location, null, [], []).Class != LocationClass.NonUs) return null;
            var codes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var seg in SplitRx().Split(location))
            {
                var body = seg.Trim();
                if (body.Length == 0) continue;
                var sfx = SuffixRx().Match(body);
                if (sfx.Success && P.Iso2.Contains(sfx.Groups[1].Value.ToUpperInvariant()))
                {
                    codes.Add(sfx.Groups[1].Value.ToUpperInvariant());
                    body = body[..sfx.Index];
                }
                var pm = PrefixRx().Match(body);
                if (pm.Success)
                {
                    var c = pm.Groups["c"].Value;
                    if (c != "NA" && P.Iso2.Contains(c) && (!P.UsStateCodes.Contains(c) || (c == "CA" && pm.Groups["sep"].Value == ".")))
                        codes.Add(c);
                }
                foreach (Match m in Iso3Rx().Matches(body))
                    if (P.Iso3.TryGetValue(m.Groups["c"].Value, out var iso2)) codes.Add(iso2);
                foreach (Match m in P.CountryNameRx.Matches(Normalize(body)))
                    if (P.CountryIso.TryGetValue(m.Value, out var iso2)) codes.Add(iso2);
            }
            codes.ExceptWith(P.UsCountryCodes);
            return codes.Count == 1 ? codes.Single() : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>The non-US country names of places.json, normalized.</summary>
    internal static IReadOnlyCollection<string> NonUsCountryNames => P.NonUsCountryNames;

    /// <summary>Normalized non-US country name to ISO2.</summary>
    internal static IReadOnlyDictionary<string, string> NonUsCountryIso => P.CountryIso;

    /// <summary>ISO2 for an ISO2 or ISO3 code (and UK); null for blank or unknown codes (treated as uncoded).</summary>
    private static string? ResolveCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var c = code.Trim().ToUpperInvariant();
        if (c == "UK") return "GB";
        if (c.Length == 3) return P.Iso3.GetValueOrDefault(c);
        return P.Iso2.Contains(c) ? c : null;
    }

    // ---- shape ----

    private static LocationShape ShapeOf(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return LocationShape.Empty;
        var t = Normalize(location);
        if (t == "null") return LocationShape.Empty;
        if (CountRx().IsMatch(t)) return LocationShape.CountOnly;
        if (P.RemoteWords.Contains(t)) return LocationShape.RemoteOnly;
        if (P.CountryOnlyNames.Contains(t)) return LocationShape.CountryOnly;
        return LocationShape.Specific;
    }

    // ---- text analysis of one segment ----

    private readonly record struct Signals(bool Us, bool NonUs, bool CannotTell);

    private static Signals Analyze(string segment)
    {
        var seg = segment.Trim();
        if (seg.Length == 0) return default;
        bool us = false, non = false;

        void Code(string iso2)
        {
            if (!P.Iso2.Contains(iso2)) return;
            if (P.UsCountryCodes.Contains(iso2)) us = true; else non = true;
        }

        // SmartRecruiters: "City, REGION, cc" where the trailing lower-case token is the country code.
        var body = seg;
        var hasSuffix = false;
        var sfx = SuffixRx().Match(seg);
        if (sfx.Success && P.Iso2.Contains(sfx.Groups[1].Value.ToUpperInvariant()))
        {
            hasSuffix = true;
            Code(sfx.Groups[1].Value.ToUpperInvariant());
            body = seg[..sfx.Index];
        }

        // Prefix forms: "GB - ", "IN-KA-", "IN KA ", "CA.ON.", "SA.". Codes that are also US state codes
        // are accepted only in the forms listed here.
        var inDash = false;
        var pm = PrefixRx().Match(body);
        if (pm.Success)
        {
            var c = pm.Groups["c"].Value;
            var sep = pm.Groups["sep"].Value;
            if (c == "NA") { /* North America, not Namibia */ }
            else if (!P.UsStateCodes.Contains(c)) Code(c);
            else if (c == "IN" && sep.Contains('-')) inDash = true;
            else if (c == "CA" && sep == ".") Code("CA");
        }
        else if (InPrefixRx().IsMatch(body))
        {
            inDash = true;
        }

        // ISO3 only as a leading or trailing token that is not the whole segment.
        foreach (Match m in Iso3Rx().Matches(body))
        {
            if (m.Value.Length == body.Length) continue;
            if (!P.Iso3.TryGetValue(m.Groups["c"].Value, out var iso2)) continue;
            if (iso2 == "IN") inDash = true; else Code(iso2);
        }

        if (UsTokenRx().IsMatch(body)) us = true;

        if (!hasSuffix)
        {
            foreach (Match m in StateCodeRx().Matches(body))
            {
                var c = m.Groups["c"].Value;
                if (P.UsStateCodes.Contains(c)) us = true;
            }
            foreach (Match m in CommaCodeRx().Matches(body))
            {
                var c = m.Groups["c"].Value;
                if (P.RemoteWords.Contains(m.Groups["w"].Value.ToLowerInvariant())) continue;
                if (P.CaProvinceCodes.Contains(c)) non = true;
                else if (c is "PR" or "GU" or "VI") us = true;
            }
        }
        foreach (Match m in StateSiteRx().Matches(body))
            if (P.UsStateCodes.Contains(m.Groups["c"].Value)) us = true;

        // Phrases on the diacritic-free lower-case text. US names are masked first. Full US state names are
        // deliberately not listed (privacy: a public list would disclose by omission); a state name alone
        // gives no signal, and two-letter codes carry the state. Non-US phrases never match right after
        // "new " so a US name built on one ("New Mexico", "New England") does not read as non-US.
        var norm = Normalize(body);
        var usPhrase = false;
        norm = P.UsPhraseRx.Replace(norm, m =>
        {
            usPhrase = true;
            return new string(' ', m.Length);
        });
        var usCity = false;
        var before = norm;
        norm = P.UsCityRx.Replace(norm, m =>
        {
            // Disqualified only when a non-US country follows the city directly ("San Jose, Costa Rica").
            if (!P.CountryAfterRx.IsMatch(before.AsSpan(m.Index + m.Length))) usCity = true;
            return new string(' ', m.Length);
        });
        us |= usPhrase;
        if (P.NonUsPhraseRx.IsMatch(norm)) non = true;
        if (usCity) us = true;
        if (inDash && !us) Code("IN");
        var namesake = P.NamesakeRx.IsMatch(norm);

        return new Signals(us, non, namesake && !(us || non));
    }

    // ---- helpers and data ----

    /// <summary>Whether the text names a known non-US country or region (not cities, which can be namesakes).</summary>
    public static bool NamesNonUsCountryOrRegion(string text)
        => !string.IsNullOrWhiteSpace(text) && P.NonUsCountryRegionRx.IsMatch(Normalize(text));

    internal static string Normalize(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(ch));
        return WhitespaceRx().Replace(sb.ToString().Normalize(NormalizationForm.FormC), " ").Trim();
    }

    // Segments split on ; | / & "or" and a spaced dash, but not after a leading country code ("GB - London").
    [GeneratedRegex(@"[;|/]|\s&\s|\s+(?i:or)\s+|(?<!^[A-Z]{2,3})\s-\s")]
    private static partial Regex SplitRx();

    [GeneratedRegex(@"^\d+\s+locations?$")]
    private static partial Regex CountRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRx();

    [GeneratedRegex(@",\s*([a-z]{2})\s*$")]
    private static partial Regex SuffixRx();

    [GeneratedRegex(@"^(?<c>[A-Z]{2})(?<sep>\s*-\s*|\.)")]
    private static partial Regex PrefixRx();

    [GeneratedRegex(@"^IN\s+[A-Z]{2}\s")]
    private static partial Regex InPrefixRx();

    [GeneratedRegex(@"(?:^|,\s*)(?<c>[A-Z]{3})(?=\s|-|,|$)")]
    private static partial Regex Iso3Rx();

    [GeneratedRegex(@"(?<![A-Za-z])(?:US|U\.S\.)(?![A-Za-z])")]
    private static partial Regex UsTokenRx();

    // Upper-case two-letter code after a comma, dash or space that follows a place word: "Austin, TX", "US-CA".
    [GeneratedRegex(@"(?<=\p{L}\s*[,\-–]\s*|\p{L}\s+)(?<c>[A-Z]{2})(?![\p{L}\d])")]
    private static partial Regex StateCodeRx();

    // Province and territory codes count only after a comma that follows a word, never in "ON SITE".
    [GeneratedRegex(@"(?<w>\p{L}[\p{L}.']*)\s*,\s*(?<c>[A-Z]{2})(?![\p{L}\d])(?!\s*-?\s*SITE)")]
    private static partial Regex CommaCodeRx();

    // Site-code form: "GA01".
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<c>[A-Z]{2})\d{2}(?![A-Za-z0-9])")]
    private static partial Regex StateSiteRx();

    private sealed class PlacesData
    {
        public string[] UsStateCodes { get; set; } = [];
        public string[] UsCountryCodes { get; set; } = [];
        public string[] CaProvinceCodes { get; set; } = [];
        public string[] UsTerritoryAndCountryNames { get; set; } = [];
        public string[] UsCities { get; set; } = [];
        public string[] UsNamesakes { get; set; } = [];
        public string[] NonUsCountries { get; set; } = [];
        public string[] NonUsRegions { get; set; } = [];
        public string[] NonUsCities { get; set; } = [];
        public string[] Iso2 { get; set; } = [];
        public Dictionary<string, string> Iso3 { get; set; } = [];
        public Dictionary<string, string> NonUsCountryIso { get; set; } = [];
    }

    private sealed class Places
    {
        public required HashSet<string> UsStateCodes { get; init; }
        public required HashSet<string> UsCountryCodes { get; init; }
        public required HashSet<string> CaProvinceCodes { get; init; }
        public required HashSet<string> Iso2 { get; init; }
        public required Dictionary<string, string> Iso3 { get; init; }
        public required Regex UsPhraseRx { get; init; }
        public required Regex UsCityRx { get; init; }
        public required Regex CountryAfterRx { get; init; }
        public required Regex NonUsPhraseRx { get; init; }
        public required Regex NonUsCountryRegionRx { get; init; }
        public required Regex NamesakeRx { get; init; }
        public required HashSet<string> CountryOnlyNames { get; init; }
        public required HashSet<string> NonUsCountryNames { get; init; }
        public required Dictionary<string, string> CountryIso { get; init; }
        public required Regex CountryNameRx { get; init; }
        public HashSet<string> RemoteWords { get; } = ["remote", "hybrid", "worldwide", "global", "in-office", "in office"];
    }

    private static readonly Places P = Load();

    private static Places Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("JobRadar.Core.Locations.places.json")
            ?? throw new InvalidOperationException("places.json is not embedded.");
        var d = JsonSerializer.Deserialize<PlacesData>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("places.json is empty.");

        var namesakes = d.UsNamesakes.Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var us = d.UsTerritoryAndCountryNames.Select(Normalize);
        var non = d.NonUsCountries.Concat(d.NonUsRegions).Concat(d.NonUsCities).Select(Normalize).Where(p => !namesakes.Contains(p));
        var countryOnly = d.NonUsCountries.Concat(["united states", "united states of america", "usa", "us", "u.s.", "u.s.a."])
            .Select(Normalize).ToHashSet(StringComparer.Ordinal);

        return new Places
        {
            UsStateCodes = [.. d.UsStateCodes],
            UsCountryCodes = [.. d.UsCountryCodes],
            CaProvinceCodes = [.. d.CaProvinceCodes],
            Iso2 = [.. d.Iso2],
            Iso3 = d.Iso3,
            UsPhraseRx = PhraseRx(us),
            UsCityRx = PhraseRx(d.UsCities.Select(Normalize)),
            CountryAfterRx = new Regex(@"^\s*,\s*(?:" + string.Join("|", d.NonUsCountries.Concat(d.NonUsRegions).Select(Normalize).Where(p => !namesakes.Contains(p)).Distinct().OrderByDescending(p => p.Length).Select(Regex.Escape)) + ")(?![a-z0-9])", RegexOptions.CultureInvariant | RegexOptions.Compiled),
            NonUsPhraseRx = PhraseRx(non, NotAfterNew),
            NonUsCountryRegionRx = PhraseRx(d.NonUsCountries.Concat(d.NonUsRegions).Select(Normalize).Where(p => !namesakes.Contains(p)), NotAfterNew),
            NamesakeRx = PhraseRx(namesakes),
            CountryOnlyNames = countryOnly,
            NonUsCountryNames = d.NonUsCountries.Select(Normalize).ToHashSet(StringComparer.Ordinal),
            CountryIso = d.NonUsCountryIso.ToDictionary(kv => Normalize(kv.Key), kv => kv.Value, StringComparer.Ordinal),
            CountryNameRx = PhraseRx(d.NonUsCountryIso.Keys.Select(Normalize), NotAfterNew, TimeSpan.FromMilliseconds(100)),
        };
    }

    private const string NotAfterNew = @"(?<!(?<![a-z0-9])new\s)";

    private static Regex PhraseRx(IEnumerable<string> phrases, string prefix = "", TimeSpan? timeout = null)
    {
        var alt = string.Join("|", phrases.Distinct().OrderByDescending(p => p.Length).Select(Regex.Escape));
        return new Regex($"{prefix}(?<![a-z0-9])(?:{alt})(?![a-z0-9])", RegexOptions.CultureInvariant | RegexOptions.Compiled,
            timeout ?? Regex.InfiniteMatchTimeout);
    }
}
