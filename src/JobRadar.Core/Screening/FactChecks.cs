using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Screening;

/// <summary>
/// Which fact quotes were found in the posting text, keyed by the fact's snake_case name and each list item as
/// <c>name[i]</c>. <see cref="Version"/> is <see cref="FactChecks.Version"/> when written; a reader that finds another
/// version treats the checks as missing.
/// </summary>
public sealed record CheckedFacts(int Version, IReadOnlyDictionary<string, bool> QuoteOk, bool Truncated)
{
    private static readonly IReadOnlyDictionary<string, string> NoText = new Dictionary<string, string>();
    private static readonly IReadOnlyDictionary<string, bool> NoFlags = new Dictionary<string, bool>();

    /// <summary>Key to the section the quote sits in (<c>required</c>, <c>preferred</c>, <c>neutral</c> or <c>unknown</c>); only for a key whose quote verified and whose check did not time out.</summary>
    public IReadOnlyDictionary<string, string> Section { get; init; } = NoText;

    /// <summary>Key to whether some occurrence of the quote lies in the description, not the ATS header lines.</summary>
    public IReadOnlyDictionary<string, bool> InDescription { get; init; } = NoFlags;

    /// <summary>Key to whether the quote's own line or sentence says it is preferred (true when the check timed out).</summary>
    public IReadOnlyDictionary<string, bool> PreferenceNear { get; init; } = NoFlags;

    /// <summary>Key to whether an alternative is offered near the quote; only for language, cloud and platform keys (true when the check timed out).</summary>
    public IReadOnlyDictionary<string, bool> Alternatives { get; init; } = NoFlags;

    /// <summary>Key to whether the sentence around the quote has a word that defeats the rule (<c>iac_years_required</c>: such as, like, e.g., or similar; <c>clearance</c>: the obtain words). True when the check timed out; a missing entry reads as true.</summary>
    public IReadOnlyDictionary<string, bool> SentenceFlags { get; init; } = NoFlags;

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("version", Version);
            WriteFlags(w, "quote_ok", QuoteOk);
            w.WriteStartObject("section");
            foreach (var (key, value) in Section.OrderBy(p => p.Key, StringComparer.Ordinal)) w.WriteString(key, value);
            w.WriteEndObject();
            WriteFlags(w, "in_description", InDescription);
            WriteFlags(w, "preference_near", PreferenceNear);
            WriteFlags(w, "alternatives", Alternatives);
            WriteFlags(w, "sentence_flags", SentenceFlags);
            w.WriteBoolean("truncated", Truncated);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteFlags(Utf8JsonWriter w, string name, IReadOnlyDictionary<string, bool> flags)
    {
        w.WriteStartObject(name);
        foreach (var (key, ok) in flags.OrderBy(p => p.Key, StringComparer.Ordinal)) w.WriteBoolean(key, ok);
        w.WriteEndObject();
    }

    /// <summary>The stored checks, or null when the JSON is missing or does not have the expected shape. A version 2 document (no section objects) reads with empty maps.</summary>
    public static CheckedFacts? FromJson(string? json)
    {
        if (json is null || !AnswerJson.TryObject(json, out var doc)) return null;
        using (doc)
        {
            var e = doc.RootElement;
            if (!e.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version)) return null;
            if (!e.TryGetProperty("truncated", out var t) || t.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            if (!ReadFlags(e, "quote_ok", required: true, out var ok) || ok is null) return null;
            if (!ReadFlags(e, "in_description", false, out var inDescription)
                || !ReadFlags(e, "preference_near", false, out var preference)
                || !ReadFlags(e, "alternatives", false, out var alternatives)
                || !ReadFlags(e, "sentence_flags", false, out var sentenceFlags)) return null;
            var section = new Dictionary<string, string>(StringComparer.Ordinal);
            if (e.TryGetProperty("section", out var s))
            {
                if (s.ValueKind != JsonValueKind.Object) return null;
                foreach (var p in s.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String) return null;
                    section[p.Name] = p.Value.GetString()!;
                }
            }
            return new CheckedFacts(version, ok, t.GetBoolean())
            {
                Section = section,
                InDescription = inDescription ?? NoFlags,
                PreferenceNear = preference ?? NoFlags,
                Alternatives = alternatives ?? NoFlags,
                SentenceFlags = sentenceFlags ?? NoFlags,
            };
        }
    }

    private static bool ReadFlags(JsonElement e, string name, bool required, out Dictionary<string, bool>? flags)
    {
        flags = null;
        if (!e.TryGetProperty(name, out var o)) return !required;
        if (o.ValueKind != JsonValueKind.Object) return false;
        flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var p in o.EnumerateObject())
        {
            if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            flags[p.Name] = p.Value.GetBoolean();
        }
        return true;
    }
}

/// <summary>The text checks FactChecks runs over a quote's position, replaceable so a test can make one time out.</summary>
internal sealed record TextProbe(
    Func<string, int, string> At,
    Func<string, int, int, bool> PreferenceNear,
    Func<string, int, int, string, bool> LanguageNear,
    Func<string, int, int, bool> ListNear)
{
    /// <summary>Whether the sentence around an occurrence has any of the given words.</summary>
    public Func<string, int, int, IEnumerable<string>, bool> SentenceHas { get; init; } = PostingSections.SentenceHasAny;

    public static TextProbe Default { get; } = new(
        PostingSections.At, PostingSections.PreferenceNear, Alternatives.LanguageNear, Alternatives.ListNear);
}

/// <summary>Checks every quote of a fact answer against the posting text the model was sent.</summary>
public static class FactChecks
{
    /// <summary>
    /// The version of these checks, stored with them (as <c>text_version</c> on verify rows too); a change to what a check
    /// accepts bumps it, so the recheck recomputes stored checks. 2: a short-term stack quote ("Go") no longer verifies
    /// where the posting goes on with "-to-" or " to market". 3: <see cref="CheckedFacts"/> gained <c>section</c>,
    /// <c>in_description</c>, <c>preference_near</c> and <c>alternatives</c> (see <see cref="PostingSections"/> and
    /// <see cref="Alternatives"/>). 4: a language counts as offered with an alternative only when the way out sits beside
    /// it in its own sentence, not for any "or" or second language within 80 characters. 5: "and" ends the
    /// language's own words ("Python and Shell/Bash"), and "one or more languages" counts only when the language is not named. 6: a
    /// preference counts only in the quote's own sentence, and a heading ending "…, plus:" is not a preferred heading. 7: a preference inside an aside that names something
    /// else ("(Spring Boot preferred)", "(PostgreSQL preferred)") is not a preference for the whole sentence. It is the one text-check version: it must move with any change to
    /// <see cref="QuoteCheck"/> (normalizing, <c>Find</c>, <c>ContainsTerm</c>, same span), <see cref="PostingSections"/>,
    /// <see cref="Alternatives"/>, <see cref="PostingBlock.Build"/> or the item-selection rules. A change to the verify JSON
    /// or the judgment inputs alone moves <c>VerifyChecks.CurrentVersion</c> instead.
    /// </summary>
    public const int Version = 7;

    /// <summary>Words in an iac_years quote's sentence that make it an example, not a requirement.</summary>
    internal static readonly string[] ExampleWords = ["such as", "like", "e.g.", "or similar"];

    /// <summary>Words in a clearance quote's sentence that make it obtainable, not held.</summary>
    internal static readonly string[] ClearanceWords =
        ["obtain", "obtainable", "eligible", "eligibility", "ability to", "able to", "willing", "sponsor", "sponsorship"];

    /// <summary>Fact quotes need two words.</summary>
    private const int FactMinWords = 2;

    /// <summary>
    /// Stack-hit and location quotes need one word: they quote short ATS fields. Stack-hit quotes are checked
    /// verbatim (<see cref="QuoteCheck.VerifiesVerbatim"/>), case and punctuation kept, because the term check then runs
    /// on the quote and must see the posting's own text.
    /// </summary>
    private const int ShortFieldMinWords = 1;

    public static CheckedFacts CheckA(ScreenAAnswer a, string evidence, bool truncated) => CheckA(a, evidence, truncated, TextProbe.Default);

    internal static CheckedFacts CheckA(ScreenAAnswer a, string evidence, bool truncated, TextProbe probe)
    {
        var ok = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (var i = 0; i < a.LocationOptions.Count; i++)
            ok[$"location_options[{i}]"] = QuoteCheck.Verifies(a.LocationOptions[i].Quote, evidence, ShortFieldMinWords);
        for (var i = 0; i < a.Salary.Count; i++)
            ok[$"salary[{i}]"] = QuoteCheck.Verifies(a.Salary[i].Quote, evidence, FactMinWords);
        for (var i = 0; i < a.CompensationExtras.Count; i++)
            ok[$"compensation_extras[{i}]"] = QuoteCheck.Verifies(a.CompensationExtras[i].Quote, evidence, FactMinWords);
        Check(ok, "clearance", a.Clearance.Quote, evidence);
        Check(ok, "employer_type", a.EmployerType.Quote, evidence);
        Check(ok, "contract_or_w2", a.ContractOrW2.Quote, evidence);
        Check(ok, "seniority_fit", a.SeniorityFit.Quote, evidence);
        Check(ok, "ote_not_base", a.OteNotBase.Quote, evidence);
        Check(ok, "travel_heavy", a.TravelHeavy.Quote, evidence);
        var placed = new Placements(evidence, probe);
        placed.Place("clearance", a.Clearance.Quote, ok, AlternativeKind.None);
        placed.Place("seniority_fit", a.SeniorityFit.Quote, ok, AlternativeKind.None);
        placed.Sentence("clearance", a.Clearance.Quote, ok, ClearanceWords);
        return placed.Result(new CheckedFacts(Version, ok, truncated));
    }

    public static CheckedFacts CheckB(ScreenBAnswer b, string evidence, bool truncated) => CheckB(b, evidence, truncated, TextProbe.Default);

    internal static CheckedFacts CheckB(ScreenBAnswer b, string evidence, bool truncated, TextProbe probe)
    {
        var ok = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (var i = 0; i < b.LanguagesRequired.Count; i++)
            ok[$"languages_required[{i}]"] = QuoteCheck.Verifies(b.LanguagesRequired[i].Quote, evidence, FactMinWords);
        Check(ok, "iac_years_required", b.IacYearsRequired.Quote, evidence);
        Check(ok, "cloud", b.Cloud.Quote, evidence);
        Check(ok, "agent_requirement", b.AgentRequirement.Quote, evidence);
        Check(ok, "agents_are_product", b.AgentsAreProduct.Quote, evidence);
        Check(ok, "security_domain_required", b.SecurityDomainRequired.Quote, evidence);
        for (var i = 0; i < b.EnterprisePlatformYearsRequired.Count; i++)
            ok[$"enterprise_platform_years_required[{i}]"] =
                QuoteCheck.Verifies(b.EnterprisePlatformYearsRequired[i].Quote, evidence, FactMinWords);
        Check(ok, "staff_scope", b.StaffScope.Quote, evidence);
        Check(ok, "mostly_mentoring", b.MostlyMentoring.Quote, evidence);
        Check(ok, "devrel", b.Devrel.Quote, evidence);
        for (var i = 0; i < b.StackHits.Count; i++)
            ok[$"stack_hits[{i}]"] = QuoteCheck.VerifiesVerbatim(b.StackHits[i].Quote, evidence, ShortFieldMinWords);
        Check(ok, "deep_distributed_systems_required", b.DeepDistributedSystemsRequired.Quote, evidence);
        Check(ok, "self_disqualifier", b.SelfDisqualifier.Quote, evidence);

        var placed = new Placements(evidence, probe);
        for (var i = 0; i < b.LanguagesRequired.Count; i++)
            placed.Place($"languages_required[{i}]", b.LanguagesRequired[i].Quote, ok, AlternativeKind.Language, b.LanguagesRequired[i].Language);
        placed.Place("iac_years_required", b.IacYearsRequired.Quote, ok, AlternativeKind.None);
        placed.Sentence("iac_years_required", b.IacYearsRequired.Quote, ok, ExampleWords);
        placed.Place("cloud", b.Cloud.Quote, ok, AlternativeKind.List);
        placed.Place("agent_requirement", b.AgentRequirement.Quote, ok, AlternativeKind.None);
        placed.Place("security_domain_required", b.SecurityDomainRequired.Quote, ok, AlternativeKind.None);
        for (var i = 0; i < b.EnterprisePlatformYearsRequired.Count; i++)
            placed.Place($"enterprise_platform_years_required[{i}]", b.EnterprisePlatformYearsRequired[i].Quote, ok, AlternativeKind.List);
        for (var i = 0; i < b.StackHits.Count; i++)
            placed.Place($"stack_hits[{i}]", b.StackHits[i].Quote, ok, AlternativeKind.None);
        return placed.Result(new CheckedFacts(Version, ok, truncated));
    }

    private enum AlternativeKind { None, Language, List }

    /// <summary>
    /// Section, description, inline preference and alternatives results for the keys that have a section. A key is
    /// placed exactly when its <c>quote_ok</c> is true. For a quote found more than once the section is <c>preferred</c>
    /// when any occurrence is (else the strongest of required, neutral, unknown), and the other flags are true when any
    /// occurrence says so. A regex timeout (or an occurrence that cannot be found) omits the section and sets preference
    /// and alternatives true, so the quote can never look required.
    /// </summary>
    private sealed class Placements(string evidence, TextProbe probe)
    {
        private readonly int _descriptionStart = PostingBlock.DescriptionStart(evidence);
        private readonly Dictionary<string, string> _section = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _inDescription = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _preference = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _alternatives = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _sentence = new(StringComparer.Ordinal);

        /// <summary>The sentence check for a verified key: true when any occurrence's sentence has a word; a timeout (or no occurrence) is true.</summary>
        public void Sentence(string key, string? quote, Dictionary<string, bool> ok, IEnumerable<string> words)
        {
            if (!ok.TryGetValue(key, out var verified) || !verified) return;
            try
            {
                var found = QuoteCheck.Find(quote, evidence);
                _sentence[key] = found.Count == 0 || found.Any(o => probe.SentenceHas(evidence, o.Start, o.Length, words));
            }
            catch (RegexMatchTimeoutException)
            {
                _sentence[key] = true;
            }
        }

        public void Place(string key, string? quote, Dictionary<string, bool> ok, AlternativeKind kind, string language = "")
        {
            if (!ok.TryGetValue(key, out var verified) || !verified) return;
            var found = QuoteCheck.Find(quote, evidence);
            _inDescription[key] = found.Any(o => o.Start >= _descriptionStart);
            try
            {
                if (found.Count == 0) throw new RegexMatchTimeoutException();
                var section = Strongest(found.Select(o => probe.At(evidence, o.Start)));
                var preferred = found.Any(o => probe.PreferenceNear(evidence, o.Start, o.Length));
                var alternative = kind switch
                {
                    AlternativeKind.Language => found.Any(o => probe.LanguageNear(evidence, o.Start, o.Length, language)),
                    AlternativeKind.List => found.Any(o => probe.ListNear(evidence, o.Start, o.Length)),
                    _ => false,
                };
                _section[key] = section;
                _preference[key] = preferred;
                if (kind != AlternativeKind.None) _alternatives[key] = alternative;
            }
            catch (RegexMatchTimeoutException)
            {
                _section.Remove(key);
                _preference[key] = true;
                if (kind != AlternativeKind.None) _alternatives[key] = true;
            }
        }

        public CheckedFacts Result(CheckedFacts facts) =>
            facts with { Section = _section, InDescription = _inDescription, PreferenceNear = _preference, Alternatives = _alternatives, SentenceFlags = _sentence };

        private static string Strongest(IEnumerable<string> sections) =>
            sections.MinBy(s => s switch
            {
                PostingSections.Preferred => 0,
                PostingSections.Required => 1,
                PostingSections.Neutral => 2,
                _ => 3,
            })!;
    }

    private static void Check(Dictionary<string, bool> ok, string key, string? quote, string evidence) =>
        ok[key] = QuoteCheck.Verifies(quote, evidence, FactMinWords);
}
