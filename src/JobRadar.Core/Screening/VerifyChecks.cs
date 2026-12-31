using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

/// <summary>
/// What code checked about a stored second-check answer, the <c>ChecksJson</c> of a verify row. <c>Version</c> is
/// <see cref="CurrentVersion"/> when written and <c>TextVersion</c> is <see cref="FactChecks.Version"/>; a row with another
/// value of either judges <c>Unclear</c> until recomputed. <see cref="Alternatives"/> is the list-alternatives check on the
/// verifier's quote for <c>cloud</c> and <c>enterprise_platform</c>, and the clearance words in its sentence for <c>clearance</c>.
/// </summary>
public sealed record VerifyChecks(
    int Version,
    int TextVersion,
    long AgainstId,
    string CandidateKey,
    string CandidateQuote,
    string Subject,
    string? Branch,
    bool ChecksFailed,
    int? Item,
    bool QuoteOk,
    bool SameSpan,
    string? Section,
    bool PreferenceNear,
    bool? ProductQuoteOk,
    bool Alternatives)
{
    /// <summary>Moves only for a change to this JSON or to the judgment inputs alone; text checks move <see cref="FactChecks.Version"/>.</summary>
    /// <remarks>Version 2 added <see cref="KeepCloudNamed"/> and <see cref="KeepKey"/>; a version 1 row parses with them false and empty.</remarks>
    public const int CurrentVersion = 2;

    /// <summary>
    /// For <c>cloud</c>: a name or alias of <see cref="PruneSettings.CloudsKeepWhenNamed"/> appears as a whole term in the
    /// posting description (true on a regex timeout). False for the other rules.
    /// </summary>
    public bool KeepCloudNamed { get; init; }

    /// <summary>The <see cref="PruneSettings.KeepCloudsKey"/> the checks were computed under (every rule; empty on a candidate-only row).</summary>
    public string KeepKey { get; init; } = "";

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("version", Version);
            w.WriteNumber("text_version", TextVersion);
            w.WriteNumber("against_id", AgainstId);
            w.WriteString("candidate_key", CandidateKey);
            w.WriteString("candidate_quote", CandidateQuote);
            w.WriteString("subject", Subject);
            if (Branch is null) w.WriteNull("branch"); else w.WriteString("branch", Branch);
            w.WriteBoolean("checks_failed", ChecksFailed);
            if (Item is null) w.WriteNull("item"); else w.WriteNumber("item", Item.Value);
            w.WriteBoolean("quote_ok", QuoteOk);
            w.WriteBoolean("same_span", SameSpan);
            if (Section is null) w.WriteNull("section"); else w.WriteString("section", Section);
            w.WriteBoolean("preference_near", PreferenceNear);
            if (ProductQuoteOk is null) w.WriteNull("product_quote_ok"); else w.WriteBoolean("product_quote_ok", ProductQuoteOk.Value);
            w.WriteBoolean("alternatives", Alternatives);
            w.WriteBoolean("keep_cloud_named", KeepCloudNamed);
            w.WriteString("keep_key", KeepKey);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The stored checks, or null when the text is unreadable or any field is missing or of the wrong type.</summary>
    public static VerifyChecks? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !AnswerJson.TryObject(json, out var doc)) return null;
        using (doc)
        {
            var e = doc.RootElement;
            if (!Int(e, "version", out var version) || !Int(e, "text_version", out var text)) return null;
            if (!e.TryGetProperty("against_id", out var a) || a.ValueKind != JsonValueKind.Number || !a.TryGetInt64(out var against)) return null;
            var key = AnswerJson.Str(e, "candidate_key");
            var quote = AnswerJson.Str(e, "candidate_quote");
            var subject = AnswerJson.Str(e, "subject");
            if (key is null || quote is null || subject is null) return null;
            if (!NullableString(e, "branch", out var branch) || !NullableString(e, "section", out var section)) return null;
            if (!Bool(e, "checks_failed", out var failed) || !Bool(e, "quote_ok", out var quoteOk) || !Bool(e, "same_span", out var same)
                || !Bool(e, "preference_near", out var pref) || !Bool(e, "alternatives", out var alt)) return null;
            int? item = null;
            if (!e.TryGetProperty("item", out var i)) return null;
            if (i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var n)) item = n;
            else if (i.ValueKind != JsonValueKind.Null) return null;
            bool? product = null;
            if (!e.TryGetProperty("product_quote_ok", out var p)) return null;
            if (p.ValueKind is JsonValueKind.True or JsonValueKind.False) product = p.GetBoolean();
            else if (p.ValueKind != JsonValueKind.Null) return null;
            // keep_cloud_named came with version 2: required from then on, false on an older row.
            var keep = false;
            var keepKey = "";
            if (version >= 2)
            {
                if (!Bool(e, "keep_cloud_named", out keep) || AnswerJson.Str(e, "keep_key") is not { } k) return null;
                keepKey = k;
            }
            return new VerifyChecks(version, text, against, key, quote, subject, branch, failed, item, quoteOk, same, section, pref, product, alt)
            {
                KeepCloudNamed = keep,
                KeepKey = keepKey,
            };
        }
    }

    /// <summary>Verify quotes need two words.</summary>
    private const int VerifyMinWords = 2;

    /// <summary>
    /// The stored candidate part names <paramref name="c"/> from fact row <paramref name="factRowId"/>: the fact row Id,
    /// candidate key, quote, subject and branch are equal (ordinal). The check versions are not compared.
    /// </summary>
    public bool IsFor(RuleCandidate c, long factRowId)
    {
        ArgumentNullException.ThrowIfNull(c);
        return AgainstId == factRowId
            && string.Equals(CandidateKey, c.CandidateKey, StringComparison.Ordinal)
            && string.Equals(CandidateQuote, c.Quote, StringComparison.Ordinal)
            && string.Equals(Subject, c.Subject, StringComparison.Ordinal)
            && string.Equals(Branch, c.Branch, StringComparison.Ordinal);
    }

    /// <summary>The checks are of <see cref="CurrentVersion"/> and the current text-check version (<see cref="FactChecks.Version"/>).</summary>
    public bool IsCurrent => Version == CurrentVersion && TextVersion == FactChecks.Version;

    /// <summary>
    /// The candidate part only, built before the model call so it is stored even when the text checks throw: every
    /// check field is false or null. <paramref name="checksFailed"/> marks a row whose text checks threw.
    /// </summary>
    public static VerifyChecks CandidateOnly(RuleCandidate c, long factRowId, bool checksFailed) => new(
        CurrentVersion, FactChecks.Version, factRowId, c.CandidateKey, c.Quote, c.Subject, c.Branch, checksFailed,
        null, false, false, null, false, null, false);

    /// <summary>
    /// The text checks of a second-check answer against the posting block it was sent, pure and with no call. A null
    /// answer (unparseable) gives <c>quote_ok</c> false. The checked quote is the answer's own; for <c>language</c> that of
    /// the first item naming the candidate's subject (looked up in the profile list of the candidate's branch), for
    /// <c>agents_product</c> the framework quote. <c>section</c> and <c>preference_near</c> follow the quote's occurrences
    /// as <see cref="FactChecks"/> does (preferred when any occurrence is); <c>same_span</c> compares it with the candidate's
    /// quote. <c>alternatives</c> is the list-alternatives check for <c>cloud</c> and <c>enterprise_platform</c>, the
    /// clearance words in the quote's sentence for <c>clearance</c>, false otherwise. For <c>cloud</c>, <c>KeepCloudNamed</c>
    /// says whether a keep-list cloud is named in the description, and every row stores the <c>KeepKey</c> of <paramref name="prune"/>. A regex timeout sets
    /// <c>alternatives</c> and <c>preference_near</c> true, <c>same_span</c> false and <c>section</c> null.
    /// </summary>
    public static VerifyChecks Compute(
        string rule, PruneVerifierAnswer? answer, RuleCandidate c, long factRowId, string evidence, PruneSettings prune) =>
        Compute(rule, answer, c, factRowId, evidence, prune, QuoteCheck.ContainsTermOrThrow);

    /// <summary><see cref="Compute(string, PruneVerifierAnswer?, RuleCandidate, long, string, PruneSettings)"/> with the keep-cloud term match given (for timeout tests).</summary>
    internal static VerifyChecks Compute(
        string rule, PruneVerifierAnswer? answer, RuleCandidate c, long factRowId, string evidence, PruneSettings prune,
        Func<string, string, bool> containsTerm)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(prune);
        var result = CandidateOnly(c, factRowId, checksFailed: false) with { KeepKey = prune.KeepCloudsKey };
        if (answer is null) return result;
        // Arrangements and tiers are legitimately quoted from several lines and from the ATS header: every item's quote must
        // verify (one word for a location, two for pay, as in request A), and the span, section and preference are not read.
        switch (answer)
        {
            case LocationVerifierAnswer l:
                return result with { QuoteOk = l.Arrangements.Count > 0 && l.Arrangements.All(o => QuoteCheck.Verifies(o.Quote, evidence, 1)), SameSpan = true };
            case SalaryVerifierAnswer s:
                return result with { QuoteOk = s.Ranges.Count > 0 && s.Ranges.All(r => QuoteCheck.Verifies(r.Quote, evidence, VerifyMinWords)), SameSpan = true };
        }
        if (rule == PruneRules.Cloud) result = result with { KeepCloudNamed = KeepCloudIn(evidence, prune, containsTerm) };

        int? item = null;
        string? quote;
        bool? productOk = null;
        switch (answer)
        {
            case LanguageVerifierAnswer l:
                var list = c.Branch == RuleCandidates.PrimaryBranch ? prune.Languages.Primary
                    : c.Branch == RuleCandidates.YearsBranch ? [new StackItem(c.Subject, [])] : prune.Languages.Required;
                for (var i = 0; i < l.Languages.Count && item is null; i++)
                {
                    if (c.Branch == RuleCandidates.YearsBranch)
                    {
                        if (RuleAgreement.SameLanguage(c.Subject, l.Languages[i].Language)) item = i;
                        continue;
                    }
                    var match = PruneSettings.Match(list, l.Languages[i].Language);
                    if (match is not null && string.Equals(match.Name, c.Subject, StringComparison.OrdinalIgnoreCase)) item = i;
                }
                quote = item is { } n ? l.Languages[n].Quote : null;
                break;
            case AgentsVerifierAnswer a:
                quote = a.FrameworkQuote;
                productOk = QuoteCheck.Verifies(a.ProductQuote, evidence, VerifyMinWords);
                break;
            case IacVerifierAnswer x: quote = x.Quote; break;
            case CloudVerifierAnswer x: quote = x.Quote; break;
            case ClearanceVerifierAnswer x: quote = x.Quote; break;
            case SecurityVerifierAnswer x: quote = x.Quote; break;
            case PlatformVerifierAnswer x: quote = x.Quote; break;
            case SeniorityVerifierAnswer x: quote = x.Quote; break;
            case TravelVerifierAnswer x: quote = x.Quote; break;
            default: quote = null; break;
        }

        var verified = quote is not null && QuoteCheck.Verifies(quote, evidence, VerifyMinWords);
        result = result with { Item = item, QuoteOk = verified, ProductQuoteOk = productOk };
        if (!verified) return result;

        try
        {
            var found = QuoteCheck.Find(quote, evidence);
            if (found.Count == 0) throw new RegexMatchTimeoutException();
            var section = Strongest(found.Select(o => PostingSections.At(evidence, o.Start)));
            var preferred = found.Any(o => PostingSections.PreferenceNear(evidence, o.Start, o.Length));
            var alternatives = rule switch
            {
                PruneRules.Cloud or PruneRules.EnterprisePlatform => found.Any(o => JobRadar.Core.Screening.Alternatives.ListNear(evidence, o.Start, o.Length)),
                PruneRules.Clearance => found.Any(o => PostingSections.SentenceHasAny(evidence, o.Start, o.Length, FactChecks.ClearanceWords)),
                _ => false,
            };
            return result with
            {
                SameSpan = QuoteCheck.SameSpan(c.Quote, quote, evidence),
                Section = section,
                PreferenceNear = preferred,
                Alternatives = alternatives,
            };
        }
        catch (RegexMatchTimeoutException)
        {
            return result with { SameSpan = false, Section = null, PreferenceNear = true, Alternatives = true };
        }
    }

    /// <summary>A keep-cloud name or alias appears as a whole term after the description marker; a regex timeout counts as named.</summary>
    private static bool KeepCloudIn(string evidence, PruneSettings prune, Func<string, string, bool> containsTerm)
    {
        if (prune.CloudsKeepWhenNamed.Count == 0) return false;
        var description = evidence[PostingBlock.DescriptionStart(evidence)..];
        try
        {
            return prune.CloudsKeepWhenNamed.Any(item => item.Aliases.Prepend(item.Name).Any(term => containsTerm(description, term)));
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static string Strongest(IEnumerable<string> sections) =>
        sections.MinBy(s => s switch
        {
            PostingSections.Preferred => 0,
            PostingSections.Required => 1,
            PostingSections.Neutral => 2,
            _ => 3,
        })!;

    private static bool Int(JsonElement e, string name, out int value)
    {
        value = 0;
        return e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out value);
    }

    private static bool Bool(JsonElement e, string name, out bool value)
    {
        value = false;
        if (!e.TryGetProperty(name, out var v) || v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = v.GetBoolean();
        return true;
    }

    private static bool NullableString(JsonElement e, string name, out string? value)
    {
        value = null;
        if (!e.TryGetProperty(name, out var v)) return false;
        if (v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString();
        return true;
    }
}
