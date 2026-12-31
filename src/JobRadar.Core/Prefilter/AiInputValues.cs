namespace JobRadar.Core.Prefilter;

/// <summary>Values of <c>Verdicts.GroupLocation</c>: the best structured location class of a job's posting group.</summary>
public static class GroupLocations
{
    public const string Eligible = "eligible";
    public const string Ambiguous = "ambiguous";
    public const string Ineligible = "ineligible";

    public static IReadOnlyList<string> All { get; } = [Eligible, Ambiguous, Ineligible];
}

/// <summary>Values of <c>Verdicts.PayBasis</c>: whether the prefilter's salary step could decide pay.</summary>
public static class PayBases
{
    public const string Decided = "decided";
    public const string Multiple = "multiple";
    public const string Open = "open";

    public static IReadOnlyList<string> All { get; } = [Decided, Multiple, Open];
}
