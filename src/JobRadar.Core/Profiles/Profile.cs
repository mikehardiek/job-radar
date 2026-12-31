using JobRadar.Core.Ranking;
using JobRadar.Core.Salary;
using JobRadar.Core.Screening;

namespace JobRadar.Core.Profiles;

public sealed record Profile(
    SalaryRules Salary,
    TitleRuleSet Titles,
    IReadOnlyList<string> HardwareCompanies,
    IngestSettings Ingest,
    RemoteLexicon Remote,
    MetroSettings Metro)
{
    /// <summary>The optional <c>freshness</c> section; <see cref="FreshnessSettings.Default"/> when absent.</summary>
    public FreshnessSettings Freshness { get; init; } = FreshnessSettings.Default;

    /// <summary>The optional <c>roles</c> section; <see cref="RoleSettings.Default"/> when absent.</summary>
    public RoleSettings Roles { get; init; } = RoleSettings.Default;

    /// <summary>The optional <c>rules</c> section; <see cref="RuleSwitches.Default"/> (every AI rule in shadow) when absent.</summary>
    public RuleSwitches Rules { get; init; } = RuleSwitches.Default;

    /// <summary>The optional <c>stack</c> section; <see cref="StackSettings.Default"/> (no items) when absent.</summary>
    public StackSettings Stack { get; init; } = StackSettings.Default;

    /// <summary>The optional <c>prune</c> section; <see cref="PruneSettings.Default"/> (no active rule) when absent.</summary>
    public PruneSettings Prune { get; init; } = PruneSettings.Default;

    /// <summary>The optional <c>rank</c> section; <see cref="RankSettings.Default"/> (every weight at its default) when absent.</summary>
    public RankSettings Rank { get; init; } = RankSettings.Default;
}

/// <summary>
/// The <c>prune</c> section. <see cref="Rules"/> are the active prune rules (each runs in shadow unless it is also in
/// <c>rules.enabled</c>); the lists say which languages, clouds and platforms a rule acts on.
/// </summary>
public sealed record PruneSettings(
    IReadOnlyList<string> Rules,
    LanguageLists Languages,
    IReadOnlyList<StackItem> CloudsPruneWhenOnly,
    IReadOnlyList<StackItem> Platforms)
{
    public static PruneSettings Default { get; } = new([], LanguageLists.Empty, [], []);

    /// <summary>Clouds whose name anywhere in a posting's description keeps the job from the <c>cloud</c> rule; empty by default.</summary>
    public IReadOnlyList<StackItem> CloudsKeepWhenNamed { get; init; } = [];

    /// <summary>
    /// A short key of <see cref="CloudsKeepWhenNamed"/> (its names and aliases, ignoring case and order): empty for an empty
    /// list, else the first 16 lower-case hex characters of a SHA-256. Stored in each second check's checks, so a check made
    /// under another keep list is not trusted until <c>screen recheck</c> recomputes it.
    /// </summary>
    public string KeepCloudsKey
    {
        get
        {
            var terms = CloudsKeepWhenNamed.SelectMany(i => i.Aliases.Prepend(i.Name))
                .Select(t => t.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (terms.Count == 0) return "";
            var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", terms)));
            return Convert.ToHexStringLower(bytes)[..16];
        }
    }

    /// <summary>The item whose name or alias equals <paramref name="term"/> (trimmed, ignoring case), or null.</summary>
    public static StackItem? Match(IReadOnlyList<StackItem> items, string term)
    {
        var t = term.Trim();
        if (t.Length == 0) return null;
        foreach (var item in items)
        {
            if (string.Equals(item.Name, t, StringComparison.OrdinalIgnoreCase)) return item;
            foreach (var alias in item.Aliases)
            {
                if (string.Equals(alias, t, StringComparison.OrdinalIgnoreCase)) return item;
            }
        }
        return null;
    }
}

/// <summary>Languages the <c>language</c> rule acts on: required (hard-required removes), primary (the role's main language) and flag-only.</summary>
public sealed record LanguageLists(
    IReadOnlyList<StackItem> Required,
    IReadOnlyList<StackItem> Primary,
    IReadOnlyList<StackItem> FlagPrimary)
{
    public static LanguageLists Empty { get; } = new([], [], []);

    /// <summary>
    /// Languages the person knows. When set, a language not in it that the posting requires with a stated number of years
    /// ("5+ years of Swift") is a prune candidate too, whatever the other lists say. Empty turns that off.
    /// </summary>
    public IReadOnlyList<StackItem> Known { get; init; } = [];

    /// <summary>
    /// Whether a language as the posting writes it is known: it, or any part of a joined name ("JavaScript/TypeScript",
    /// "C# and .NET"), is in <see cref="Known"/>.
    /// </summary>
    public bool IsKnown(string language) => Parts(language).Any(p => PruneSettings.Match(Known, p) is not null);

    /// <summary>The parts of a joined language name, split at slashes, commas, ampersands, "or" and "and".</summary>
    public static IReadOnlyList<string> Parts(string language) =>
        System.Text.RegularExpressions.Regex.Split(language, @"\s*(?:[/,&|]|\bor\b|\band\b)\s*", System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(100)).Select(p => p.Trim()).Where(p => p.Length > 0).Append(language.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>Postings older than <see cref="MaxPostingAgeDays"/> (by their posted date) are removed as stale.</summary>
public sealed record FreshnessSettings(int MaxPostingAgeDays)
{
    public const int DefaultMaxPostingAgeDays = 90;
    public const int MaxAllowedDays = 3650;
    public static FreshnessSettings Default { get; } = new(DefaultMaxPostingAgeDays);
}

public sealed record TitleRuleSet(IReadOnlyList<TitleRemovalRule> Removals, IReadOnlyList<string> KeepPatterns);

/// <summary>An empty <see cref="RescueTokens"/> means the rule can never be softened.</summary>
public sealed record TitleRemovalRule(string Category, string Pattern, IReadOnlyList<string> RescueTokens);

/// <summary>Which Stapply sources are read, and the plain title terms of the ingest filter (case-insensitive substrings).</summary>
public sealed record IngestSettings(IReadOnlyList<string> Sources, IReadOnlyList<string> TitleTerms);

/// <summary>
/// Remote signals. <see cref="LocationTerms"/> are matched in location, location labels and title;
/// <see cref="DescriptionPhrases"/> are multi-word phrases only, matched in descriptions.
/// <see cref="HybridCountsOnlyInMetro"/>: a Hybrid workplace is a signal only together with a metro match (hybrid elsewhere
/// means commuting elsewhere). <see cref="DescriptionPhrasesNeedGenericLocation"/>: a description phrase is a signal only
/// when the location is empty, a count ("3 Locations"), country-only or remote-only, never next to a specific other city.
/// </summary>
public sealed record RemoteLexicon(
    IReadOnlyList<string> LocationTerms,
    IReadOnlyList<string> DescriptionPhrases,
    bool HybridCountsOnlyInMetro = true,
    bool DescriptionPhrasesNeedGenericLocation = true);

public sealed record MetroSettings(IReadOnlyList<MetroPlace> Places)
{
    /// <summary>Optional two-letter US state code; null = off. Remote jobs then count only when open to that state.</summary>
    public string? HomeState { get; init; }

    /// <summary>
    /// Optional, off by default. When on, a work arrangement whose eligibility cannot be told (hybrid or on site with no
    /// place, a state or country alone, a place the metro matcher cannot tell, an unknown kind) counts as ineligible, so
    /// only a clearly eligible or home-metro arrangement keeps a job.
    /// </summary>
    public bool UnclearIsIneligible { get; init; }
}

/// <summary>
/// A metro place name. When <see cref="RequiresState"/> is set, the name counts only with one of those state tokens
/// (code, full name or abbreviation) in the same location segment.
/// </summary>
public sealed record MetroPlace(string Name, IReadOnlyList<string>? RequiresState);

/// <summary>Role families removed as not a software role (see <c>RoleFamilies.All</c> for the known names).</summary>
public sealed record RoleSettings(IReadOnlyList<string> RemoveFamilies)
{
    public static RoleSettings Default { get; } = new(RoleFamilies.SampleRemove);
}

/// <summary>AI rules that are enforcing. Every rule not listed runs in shadow (recorded, never removing).</summary>
public sealed record RuleSwitches(IReadOnlySet<string> Enabled)
{
    public static RuleSwitches Default { get; } = new(new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>
/// A technology the user works with. <see cref="Aliases"/> are other spellings that count as the same item. <see cref="Group"/>
/// and <see cref="Points"/> are for the rank: items of one group score once, at the best item found; an item with neither
/// counts <c>stackHit</c> per hit as before.
/// </summary>
public sealed record StackItem(string Name, IReadOnlyList<string> Aliases)
{
    /// <summary>The rank group, or null (the item is its own group when it has <see cref="Points"/>).</summary>
    public string? Group { get; init; }

    /// <summary>The points this item is worth when its group scores; null means the <c>stackHit</c> weight.</summary>
    public int? Points { get; init; }
}

/// <summary>
/// The stack list sent with request B. Only the names are sent and versioned (see <c>ScreeningKey.ScreenBPromptVersion</c>);
/// aliases are used locally when matching the model's hits.
/// </summary>
public sealed record StackSettings(IReadOnlyList<StackItem> Items)
{
    public static StackSettings Default { get; } = new([]);

    /// <summary>
    /// The names and aliases of the items worth the most points (every item when none has points), once each, in list order:
    /// the terms a posting highlights.
    /// </summary>
    public IReadOnlyList<string> StrongestTerms()
    {
        var top = Items.Max(i => i.Points);
        return [.. Items.Where(i => top is null || i.Points == top)
            .SelectMany(i => new[] { i.Name }.Concat(i.Aliases))
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}
