namespace JobRadar.Core.Screening;

/// <summary>The original (not normalized) quote of a fact answer at a prune candidate's key. Pure.</summary>
public static class FactQuotes
{
    /// <summary>
    /// The quote of request A or B at <paramref name="candidateKey"/> for the keys the prune rules use
    /// (<c>languages_required[i]</c>, <c>iac_years_required</c>, <c>cloud</c>, <c>clearance</c>, <c>agent_requirement</c>,
    /// <c>security_domain_required</c>, <c>enterprise_platform_years_required[i]</c>, <c>seniority_fit</c>); null for any other
    /// key, an index out of range, or a missing answer.
    /// </summary>
    public static string? Of(ScreenAAnswer? a, ScreenBAnswer? b, string candidateKey)
    {
        ArgumentNullException.ThrowIfNull(candidateKey);
        switch (candidateKey)
        {
            case "iac_years_required": return b?.IacYearsRequired.Quote;
            case "cloud": return b?.Cloud.Quote;
            case "clearance": return a?.Clearance.Quote;
            case "agent_requirement": return b?.AgentRequirement.Quote;
            case "security_domain_required": return b?.SecurityDomainRequired.Quote;
            case "seniority_fit": return a?.SeniorityFit.Quote;
        }
        if (b is null) return null;
        if (Index(candidateKey, "languages_required") is { } li)
            return li < b.LanguagesRequired.Count ? b.LanguagesRequired[li].Quote : null;
        if (Index(candidateKey, "enterprise_platform_years_required") is { } pi)
            return pi < b.EnterprisePlatformYearsRequired.Count ? b.EnterprisePlatformYearsRequired[pi].Quote : null;
        return null;
    }

    /// <summary>The index of <c>name[i]</c>, or null when <paramref name="key"/> is not of that form.</summary>
    private static int? Index(string key, string name)
    {
        if (!key.StartsWith(name + "[", StringComparison.Ordinal) || !key.EndsWith(']')) return null;
        var digits = key[(name.Length + 1)..^1];
        if (digits.Length == 0 || digits.Length > 6 || !digits.All(char.IsAsciiDigit)) return null;
        return int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
    }
}
