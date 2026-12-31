namespace JobRadar.Core.Ranking;

/// <summary>
/// The rank weights (the profile's <c>rank.weights</c>): whole numbers added to a kept job's score when their fact applies.
/// <see cref="Keys"/> are the profile names in table order; a missing key takes its <see cref="Default"/> value. Only
/// <c>payLowTop</c> and <c>payHighBottom</c> read a pay amount (USD base pay, through <see cref="RankPay"/>); none reads the seniority level.
/// </summary>
public sealed record RankWeights
{
    public int StackHit { get; init; } = 12;
    public int AgentExposure { get; init; } = 10;
    public int AgentNone { get; init; } = 6;
    public int AgentRequired { get; init; }
    public int AgeUnderOneDay { get; init; } = 12;
    public int AgeOneToThreeDays { get; init; } = 6;
    public int EmployerDirect { get; init; } = 6;
    public int AgencyNamedClient { get; init; } = 2;
    public int AgencyUnnamedClient { get; init; } = 2;
    public int RepostingAccount { get; init; } = -8;
    public int SalaryPublished { get; init; } = 5;
    public int Repost { get; init; } = -3;
    public int CheckLocation { get; init; } = -10;
    public int Contract { get; init; } = -10;
    public int IacMentioned { get; init; } = -6;
    public int DeepDistributed { get; init; } = -5;
    public int ClearanceSponsored { get; init; } = -5;
    public int SelfDisqualifier { get; init; } = -4;
    public int Travel { get; init; } = -4;
    public int Devrel { get; init; } = -3;
    public int PayLowTop { get; init; }
    public int PayHighBottom { get; init; }

    public static RankWeights Default { get; } = new();

    private static readonly (string Key, Func<RankWeights, int> Get, Func<RankWeights, int, RankWeights> Set)[] Table =
    [
        ("stackHit", w => w.StackHit, (w, v) => w with { StackHit = v }),
        ("agentExposure", w => w.AgentExposure, (w, v) => w with { AgentExposure = v }),
        ("agentNone", w => w.AgentNone, (w, v) => w with { AgentNone = v }),
        ("agentRequired", w => w.AgentRequired, (w, v) => w with { AgentRequired = v }),
        ("ageUnderOneDay", w => w.AgeUnderOneDay, (w, v) => w with { AgeUnderOneDay = v }),
        ("ageOneToThreeDays", w => w.AgeOneToThreeDays, (w, v) => w with { AgeOneToThreeDays = v }),
        ("employerDirect", w => w.EmployerDirect, (w, v) => w with { EmployerDirect = v }),
        ("agencyNamedClient", w => w.AgencyNamedClient, (w, v) => w with { AgencyNamedClient = v }),
        ("agencyUnnamedClient", w => w.AgencyUnnamedClient, (w, v) => w with { AgencyUnnamedClient = v }),
        ("repostingAccount", w => w.RepostingAccount, (w, v) => w with { RepostingAccount = v }),
        ("salaryPublished", w => w.SalaryPublished, (w, v) => w with { SalaryPublished = v }),
        ("repost", w => w.Repost, (w, v) => w with { Repost = v }),
        ("checkLocation", w => w.CheckLocation, (w, v) => w with { CheckLocation = v }),
        ("contract", w => w.Contract, (w, v) => w with { Contract = v }),
        ("iacMentioned", w => w.IacMentioned, (w, v) => w with { IacMentioned = v }),
        ("deepDistributed", w => w.DeepDistributed, (w, v) => w with { DeepDistributed = v }),
        ("clearanceSponsored", w => w.ClearanceSponsored, (w, v) => w with { ClearanceSponsored = v }),
        ("selfDisqualifier", w => w.SelfDisqualifier, (w, v) => w with { SelfDisqualifier = v }),
        ("travel", w => w.Travel, (w, v) => w with { Travel = v }),
        ("devrel", w => w.Devrel, (w, v) => w with { Devrel = v }),
        ("payLowTop", w => w.PayLowTop, (w, v) => w with { PayLowTop = v }),
        ("payHighBottom", w => w.PayHighBottom, (w, v) => w with { PayHighBottom = v }),
    ];

    /// <summary>The profile names of the weights, in table order.</summary>
    public static IReadOnlyList<string> Keys { get; } = [.. Table.Select(t => t.Key)];

    /// <summary>True when <paramref name="key"/> is one of <see cref="Keys"/> (ordinal).</summary>
    public static bool IsKey(string key) => Table.Any(t => string.Equals(t.Key, key, StringComparison.Ordinal));

    /// <summary>The weight named <paramref name="key"/>.</summary>
    public int Get(string key) => Find(key).Get(this);

    /// <summary>A copy with the weight named <paramref name="key"/> set to <paramref name="value"/>.</summary>
    public RankWeights With(string key, int value) => Find(key).Set(this, value);

    private static (string Key, Func<RankWeights, int> Get, Func<RankWeights, int, RankWeights> Set) Find(string key)
    {
        foreach (var t in Table)
        {
            if (string.Equals(t.Key, key, StringComparison.Ordinal)) return t;
        }
        throw new ArgumentException($"unknown rank weight '{key}'", nameof(key));
    }
}

/// <summary>
/// The pay thresholds of the rank (<c>rank.pay</c>), yearly USD: <c>payLowTop</c> applies when the pay's top is at or below
/// <see cref="LowTopUsd"/>, <c>payHighBottom</c> when its bottom is at or above <see cref="HighBottomUsd"/>. Null never applies.
/// </summary>
public sealed record RankPay(int? LowTopUsd, int? HighBottomUsd)
{
    public static RankPay None { get; } = new(null, null);
}

/// <summary>The optional <c>rank</c> section of the profile.</summary>
public sealed record RankSettings(RankWeights Weights)
{
    public RankPay Pay { get; init; } = RankPay.None;

    public static RankSettings Default { get; } = new(RankWeights.Default);
}
