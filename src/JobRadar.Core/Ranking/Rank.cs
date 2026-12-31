using JobRadar.Core.Profiles;
using System.Globalization;

namespace JobRadar.Core.Ranking;

/// <summary>
/// The facts the rank reads from requests A and B, from the read kinds only. <see cref="AgentClass"/> (B
/// <c>agent_requirement</c>) and <see cref="EmployerType"/> (A <c>employer_type</c>) count as read; every flag-like fact
/// counts only with a verified quote. <see cref="StackItems"/> are the verified stack hits by canonical item name (distinct,
/// profile order).
/// </summary>
public sealed record RankFacts(
    string? AgentClass,
    string? EmployerType,
    bool RepostingVerified,
    bool Contract,
    bool IacMentioned,
    bool DeepDistributed,
    bool ClearanceSponsored,
    bool SelfDisqualifier,
    bool Travel,
    bool Devrel,
    IReadOnlyList<string> StackItems)
{
    public static RankFacts None { get; } = new(null, null, false, false, false, false, false, false, false, false, []);

    /// <summary>Value equality, with <see cref="StackItems"/> compared item by item.</summary>
    public bool Equals(RankFacts? other) =>
        other is not null
        && (AgentClass, EmployerType, RepostingVerified, Contract, IacMentioned, DeepDistributed, ClearanceSponsored, SelfDisqualifier, Travel, Devrel)
        == (other.AgentClass, other.EmployerType, other.RepostingVerified, other.Contract, other.IacMentioned, other.DeepDistributed,
            other.ClearanceSponsored, other.SelfDisqualifier, other.Travel, other.Devrel)
        && StackItems.SequenceEqual(other.StackItems, StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(AgentClass, EmployerType, Contract, Travel, StackItems.Count);
}

/// <summary>
/// The job columns the rank reads. <see cref="SalaryPublished"/> is whether the job's resolved pay is readable
/// (<c>JobPay.Status</c> is <c>ok</c>, from the board, the text or the AI); <see cref="CheckLocation"/> is whether the
/// prefilter kept the job without a location signal. <see cref="PayMinUsd"/> and <see cref="PayMaxUsd"/> are the yearly
/// bounds of readable USD base pay only (null otherwise); <see cref="PayUpTo"/> is an "up to" figure, which has no bottom.
/// </summary>
public sealed record RankJob(
    DateTimeOffset? PostedAt,
    DateTimeOffset FirstSeen,
    bool AgeUnknown,
    bool SalaryPublished,
    bool IsRepost,
    bool CheckLocation,
    int? PayMinUsd = null,
    int? PayMaxUsd = null,
    bool PayUpTo = false);

/// <summary>A score and the reasons that made it, one fixed string per weight that applied and is not 0, in table order.</summary>
public sealed record RankResult(int Score, IReadOnlyList<string> Reasons);

/// <summary>Scores a kept job by how likely a response is (pure, no clock: age is measured against the snapshot time).</summary>
public static class Rank
{
    /// <summary>Scores with <paramref name="w"/>, no pay thresholds and no stack groups (every hit counts <c>stackHit</c>).</summary>
    public static RankResult Score(RankFacts f, RankJob j, DateTimeOffset? snapshotNow, RankWeights w) =>
        Score(f, j, snapshotNow, new RankSettings(w ?? throw new ArgumentNullException(nameof(w))), StackSettings.Default);

    /// <summary>
    /// Scores a kept job. Stack hits whose item has no group and no points (or is not in <paramref name="stack"/>) count
    /// <c>stackHit</c> each under one <c>stack hits N</c> reason; every other hit belongs to its group (<c>Group</c>, else its
    /// name), and each group scores once at its highest-points hit (<c>Points</c>, else <c>stackHit</c>; ties go to the first
    /// in profile order) as <c>stack: &lt;item&gt;</c>, groups in profile order. Pay points read only USD base pay.
    /// </summary>
    public static RankResult Score(RankFacts f, RankJob j, DateTimeOffset? snapshotNow, RankSettings rank, StackSettings stack)
    {
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(j);
        ArgumentNullException.ThrowIfNull(rank);
        ArgumentNullException.ThrowIfNull(stack);
        var w = rank.Weights;
        var score = 0;
        var reasons = new List<string>();
        void Add(bool applies, int points, string label)
        {
            if (!applies || points == 0) return;
            score += points;
            reasons.Add(string.Create(CultureInfo.InvariantCulture, $"{label} ({(points > 0 ? "+" : "")}{points})"));
        }

        var (ungrouped, groups) = StackGroups(f.StackItems, stack, w.StackHit);
        Add(ungrouped > 0, ungrouped * w.StackHit, string.Create(CultureInfo.InvariantCulture, $"stack hits {ungrouped}"));
        foreach (var (item, points) in groups) Add(true, points, $"stack: {item}");
        Add(f.AgentClass == "exposure", w.AgentExposure, "agent exposure");
        Add(f.AgentClass == "none", w.AgentNone, "no agent work");
        Add(f.AgentClass == "required", w.AgentRequired, "agent required");
        var days = AgeDays(j, snapshotNow);
        Add(days == 0, w.AgeUnderOneDay, "age 0 days");
        Add(days is >= 1 and <= 3, w.AgeOneToThreeDays, "age 1 to 3 days");
        Add(f.EmployerType == "direct", w.EmployerDirect, "direct employer");
        Add(f.EmployerType == "agency_named_client", w.AgencyNamedClient, "agency, client named");
        Add(f.EmployerType == "agency_unnamed_client", w.AgencyUnnamedClient, "agency, client not named");
        Add(f.EmployerType == "reposting_account" && f.RepostingVerified, w.RepostingAccount, "reposting account");
        Add(j.SalaryPublished, w.SalaryPublished, "salary published");
        Add(rank.Pay.LowTopUsd is { } lowTop && j.PayMaxUsd is { } top && top <= lowTop, w.PayLowTop,
            $"pay top {Dollars(rank.Pay.LowTopUsd)} or less");
        Add(rank.Pay.HighBottomUsd is { } highBottom && !j.PayUpTo && j.PayMinUsd is { } bottom && bottom >= highBottom, w.PayHighBottom,
            $"pay bottom {Dollars(rank.Pay.HighBottomUsd)} or more");
        Add(j.IsRepost, w.Repost, "repost");
        Add(j.CheckLocation, w.CheckLocation, "check location");
        Add(f.Contract, w.Contract, "contract");
        Add(f.IacMentioned, w.IacMentioned, "IaC mentioned");
        Add(f.DeepDistributed, w.DeepDistributed, "deep distributed systems");
        Add(f.ClearanceSponsored, w.ClearanceSponsored, "clearance sponsored");
        Add(f.SelfDisqualifier, w.SelfDisqualifier, "may need a credential");
        Add(f.Travel, w.Travel, "heavy travel");
        Add(f.Devrel, w.Devrel, "devrel");
        return new RankResult(score, reasons);
    }

    /// <summary>The ungrouped hit count, and each scoring group's winning item and points, in profile order.</summary>
    private static (int Ungrouped, List<(string Item, int Points)> Groups) StackGroups(
        IReadOnlyList<string> hits, StackSettings stack, int stackHit)
    {
        var ungrouped = 0;
        var best = new List<(string Group, string Item, int Points, int Order)>();
        foreach (var name in hits)
        {
            var index = -1;
            for (var i = 0; i < stack.Items.Count; i++)
            {
                if (string.Equals(stack.Items[i].Name, name, StringComparison.Ordinal)) { index = i; break; }
            }
            var item = index >= 0 ? stack.Items[index] : null;
            if (item is null || (item.Group is null && item.Points is null))
            {
                ungrouped++;
                continue;
            }
            var group = item.Group ?? item.Name;
            var points = item.Points ?? stackHit;
            var at = best.FindIndex(b => string.Equals(b.Group, group, StringComparison.Ordinal));
            if (at < 0) best.Add((group, item.Name, points, index));
            else if (points > best[at].Points || (points == best[at].Points && index < best[at].Order))
                best[at] = (group, item.Name, points, Math.Min(index, best[at].Order));
            else best[at] = best[at] with { Order = Math.Min(index, best[at].Order) };
        }
        return (ungrouped, [.. best.OrderBy(b => b.Order).Select(b => (b.Item, b.Points))]);
    }

    /// <summary><c>$100k</c> for a whole thousand, else <c>$100,500</c>.</summary>
    private static string Dollars(int? usd) =>
        usd is not { } v ? "" : v % 1000 == 0
            ? string.Create(CultureInfo.InvariantCulture, $"${v / 1000}k")
            : string.Create(CultureInfo.InvariantCulture, $"${v:N0}");

    /// <summary>
    /// The job's age in whole days at <paramref name="snapshotNow"/>, from the earlier of its posted date and first sighting
    /// (floor of hours over 24); null when the age is unknown, there is no snapshot time or the age is negative.
    /// </summary>
    public static int? AgeDays(RankJob j, DateTimeOffset? snapshotNow)
    {
        ArgumentNullException.ThrowIfNull(j);
        if (j.AgeUnknown || snapshotNow is not { } now) return null;
        var start = j.PostedAt is { } posted && posted < j.FirstSeen ? posted : j.FirstSeen;
        var hours = (now - start).TotalHours;
        if (hours < 0) return null;
        return (int)Math.Floor(hours / 24);
    }
}
