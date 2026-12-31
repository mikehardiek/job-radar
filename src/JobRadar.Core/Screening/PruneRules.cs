namespace JobRadar.Core.Screening;

/// <summary>The AI prune rules (the <c>RemovedBy</c> values and profile names).</summary>
public static class PruneRules
{
    public const string Language = "language";
    public const string IacYears = "iac_years";
    public const string Cloud = "cloud";
    public const string Clearance = "clearance";
    public const string AgentsProduct = "agents_product";
    public const string SecurityDomain = "security_domain";
    public const string EnterprisePlatform = "enterprise_platform";
    public const string Seniority = "seniority";
    public const string Location = "location";

    /// <summary>
    /// A job kept by the prefilter with no location signal whose request A read states no work arrangement. Decided in
    /// code, with no second check (shadow gives "would remove").
    /// </summary>
    public const string LocationUnstated = "location_unstated";
    public const string Salary = "salary";
    public const string Travel = "travel";

    /// <summary>Every prune rule, in the order candidates are evaluated and a removal reason is picked.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Language, IacYears, Cloud, Clearance, AgentsProduct, SecurityDomain, EnterprisePlatform, Seniority, Location, LocationUnstated, Salary, Travel];

    /// <summary>
    /// The rules whose request A facts can come from the ATS header lines (title, locations, salary). Their candidates count
    /// only while the request A answer's <c>FieldsHash</c> matches the job's current fields.
    /// </summary>
    public static IReadOnlyList<string> FieldRules { get; } = [Seniority, Location, LocationUnstated, Salary];

    /// <summary>Rules that may not be enforcing yet. Empty; kept for a future rule.</summary>
    public static IReadOnlyList<string> ShadowOnly { get; } = [];

    /// <summary>Rules decided in code from the read facts alone: no second check is asked for or read.</summary>
    public static IReadOnlyList<string> NoSecondCheck { get; } = [LocationUnstated];

    /// <summary>The rules with a second check (a verify prompt, schema and version): <see cref="All"/> without <see cref="NoSecondCheck"/>.</summary>
    public static IReadOnlyList<string> Checked { get; } = [.. All.Where(r => !NoSecondCheck.Contains(r))];

    /// <summary>The fixed label used in flags and logs: the rule name with <c>_</c> as a space.</summary>
    public static string Label(string rule) =>
        All.Contains(rule, StringComparer.Ordinal)
            ? rule.Replace('_', ' ')
            : throw new ArgumentException($"unknown prune rule '{rule}'", nameof(rule));
}
