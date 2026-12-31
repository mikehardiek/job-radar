using System.Globalization;
using JobRadar.Core.Facts;
using JobRadar.Core.Pay;
using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;

namespace JobRadar.Core.Prefilter;

/// <summary>
/// Step 5, group-aware: a posting group is removed for salary only when every member that carries any salary
/// information has a judged band below the floor, and at least one does. Each member's pay is read by
/// <see cref="PayResolver"/> from its board fields and, with <paramref name="metro"/> set, its description's pay ranges
/// (the AI facts are not read here), and judged by <see cref="PayJudge"/>. A member with salary information that cannot be
/// judged (pay that cannot be read, a board band in another currency or with a tier marker, a period that cannot be read)
/// or with a bottom at or above the ceiling keeps the whole group; when it is what prevents the removal, every member is
/// flagged <see cref="UnclearInGroupFlag"/>. Members without any salary information (and members whose only pay is a text
/// range that is not judged, such as another currency or on-target earnings) neither keep nor block. It runs before
/// dedupe so it sees every surviving member.
/// When <see cref="SalaryRules.MaxBottomUsd"/> is set, a group is also removed when every member with salary
/// information is judged above it, and at least one is. Any unclear member keeps the group.
/// A member whose description pay cannot be read (and decides over the board) is flagged <see cref="LocalUnclearFlag"/>.
/// </summary>
public static class SalaryStep
{
    public const string ImplausibleFlag = "salary implausible";
    public const string UnclearInGroupFlag = "salary unclear in group";
    public const string LocalUnclearFlag = "salary: local range unclear";

    public static IReadOnlyDictionary<long, StepResult> EvaluateGroup(IReadOnlyList<PrefilterJob> survivingMembers, SalaryRules r,
        MetroSettings? metro = null)
    {
        var flags = new Dictionary<long, List<string>>();
        var usable = new List<(PrefilterJob Job, ResolvedPay Pay, PayJudgment Judgment)>();
        var unclear = false;
        var notUsable = false;
        var ceiling = false;
        foreach (var j in survivingMembers)
        {
            var board = BoardPay.Items(Fields(j));
            var boardOnly = PayResolver.Resolve(board, null, null, null);
            var pay = Pay(j, metro);
            flags[j.JobId] = boardOnly.UnreadableWhy == PayValues.WhyImplausible && board[0].Currency == PayValues.Usd
                ? [ImplausibleFlag] : [];   // the board band's own flag
            if (pay is { Status: PayValues.Unreadable, Source: PayValues.SourceText }) flags[j.JobId].Add(LocalUnclearFlag);

            // Pay stated only in another currency counts like pay below the floor when the profile asks for USD.
            if (r.RemoveNonUsd && pay.IsKnownNonUsd && !(pay.Source == PayValues.SourceText && pay.SingleFigure) && !HasUsdPay(j))
            {
                usable.Add((j, pay, PayJudgment.NotUsd));
                continue;
            }

            if (Decides(pay))
            {
                var judgment = PayJudge.Judge(pay, r);
                if (judgment == PayJudgment.NotJudged) unclear = ceiling = true;   // a bottom at or above the ceiling
                else usable.Add((j, pay, judgment));
            }
            else if (pay.Status == PayValues.Unreadable || boardOnly.Status != PayValues.None)
            {
                unclear = true;
                notUsable = true;
            }
        }

        var result = new Dictionary<long, StepResult>();
        if (r.MaxBottomUsd is { } maxBottom && !notUsable && !ceiling && usable.Count > 0
            && usable.All(u => u.Judgment == PayJudgment.Above))
        {
            var lowest = usable.OrderBy(u => u.Pay.YearMin).ThenBy(u => u.Job.JobId).First();
            var above = usable.ToDictionary(u => u.Job.JobId,
                u => Reason(u.Job, u.Pay, "bottom", u.Pay.YearMin!.Value, ">= max bottom", maxBottom));
            foreach (var j in survivingMembers)
                result[j.JobId] = StepResult.Remove("salary", above.GetValueOrDefault(j.JobId, above[lowest.Job.JobId]), flags[j.JobId]);
            return result;
        }

        var allBelow = usable.Count > 0 && usable.All(u => u.Judgment is PayJudgment.Below or PayJudgment.NotUsd);
        if (!allBelow || unclear)
        {
            if (allBelow)
                foreach (var f in flags.Values) f.Add(UnclearInGroupFlag);
            foreach (var j in survivingMembers) result[j.JobId] = StepResult.Keep([.. flags[j.JobId]]);
            return result;
        }

        // Members without salary information carry the reason of the group's highest band.
        var best = usable.OrderByDescending(u => u.Judgment == PayJudgment.Below).ThenByDescending(u => u.Pay.YearMax)
            .ThenBy(u => u.Job.JobId).First();
        var reasons = usable.ToDictionary(u => u.Job.JobId, u => u.Judgment == PayJudgment.NotUsd
            ? NotUsdReason(u.Pay)
            : Reason(u.Job, u.Pay, "top", u.Pay.YearMax!.Value, "< floor", r.FloorUsd));
        var fallback = reasons[best.Job.JobId];
        foreach (var j in survivingMembers)
            result[j.JobId] = StepResult.Remove("salary", reasons.GetValueOrDefault(j.JobId, fallback), flags[j.JobId]);
        return result;
    }

    /// <summary>
    /// The member's pay as the salary step reads it: <see cref="PayResolver.Resolve"/> over its board fields and, with
    /// <paramref name="metro"/> set, its description's pay ranges; never the AI facts.
    /// </summary>
    public static ResolvedPay Pay(PrefilterJob j, MetroSettings? metro)
    {
        ArgumentNullException.ThrowIfNull(j);
        return Pay(Fields(j), j.Facts, metro);
    }

    /// <inheritdoc cref="Pay(PrefilterJob, MetroSettings?)"/>
    public static ResolvedPay Pay(SalaryFields fields, JobFacts? facts, MetroSettings? metro)
        => PayResolver.Resolve(BoardPay.Items(fields), facts is null ? null : TextPay.Items(facts.Pay), null, metro);

    /// <summary>
    /// Whether the salary step could decide pay for a group, over the same members it reads:
    /// <see cref="PayBases.Decided"/> when any member's pay can be judged (ok, USD, base), else
    /// <see cref="PayBases.Multiple"/> when any member's salary summary has a tier marker, else <see cref="PayBases.Open"/>.
    /// </summary>
    public static string GroupPayBasis(IReadOnlyList<PrefilterJob> members, SalaryRules r, MetroSettings? metro)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(r);
        if (members.Any(j => Decides(Pay(j, metro)))) return PayBases.Decided;
        if (members.Any(j => j.SalarySummary is { } s && HasTierMarker(s))) return PayBases.Multiple;
        return PayBases.Open;
    }

    /// <summary>
    /// Pay the salary step decides on: judgeable pay that is not one figure read from the description alone. A single text
    /// figure ("The starting salary is $X") is shown but left to the AI salary rule and its second check, so the member
    /// neither keeps nor blocks and its group's pay basis stays open.
    /// </summary>
    public static bool Decides(ResolvedPay pay)
    {
        ArgumentNullException.ThrowIfNull(pay);
        return pay.IsJudgeable && !(pay.Source == PayValues.SourceText && pay.SingleFigure);
    }

    /// <inheritdoc cref="BoardPay.HasTierMarker"/>
    internal static bool HasTierMarker(string summary, Func<string, bool>? match = null) => BoardPay.HasTierMarker(summary, match);

    /// <summary>True when the job's board salary fields alone can be judged (USD, a readable period, no tier marker, plausible top).</summary>
    public static bool HasUsableBand(PrefilterJob j)
        => PayResolver.Resolve(BoardPay.Items(Fields(j)), null, null, null).IsJudgeable;

    private static SalaryFields Fields(PrefilterJob j)
        => new(j.SalaryMin, j.SalaryMax, j.SalaryCurrency, j.SalaryPeriod, j.SalarySummary);

    // A band read from the description names its choice and stated pay; the board's names its raw fields.
    private static string NotUsdReason(ResolvedPay pay) => string.Create(CultureInfo.InvariantCulture,
        $"pay not in USD ({pay.Currency} {pay.StatedMin}-{pay.StatedMax} {pay.StatedPeriod}, from {(pay.Source == PayValues.SourceBoard ? "board" : "description")})");

    /// <summary>Whether the posting's board fields or description state any pay in USD.</summary>
    private static bool HasUsdPay(PrefilterJob j)
        => BoardPay.Items(Fields(j)).Concat(j.Facts is null ? [] : TextPay.Items(j.Facts.Pay))
            .Any(i => string.Equals(i.Currency, PayValues.Usd, StringComparison.Ordinal));

    private static string Reason(PrefilterJob j, ResolvedPay pay, string what, double value, string op, double limit)
    {
        if (pay.Source == PayValues.SourceBoard)
            return string.Create(CultureInfo.InvariantCulture,
                $"{what} {value:N0} {op} {limit:N0} (raw: {j.SalaryMin}-{j.SalaryMax} {j.SalaryCurrency} {j.SalaryPeriod})");
        var why = pay.Choice == PayValues.ChoiceFullSpan ? LocalPay.FullRangeWhy : pay.ChoiceDetail;
        return string.Create(CultureInfo.InvariantCulture,
            $"local range {what} {value:N0} {op} {limit:N0} ({why}: {pay.StatedMin}-{pay.StatedMax} {pay.Currency} {pay.StatedPeriod}, from description)");
    }
}

/// <summary>A job's own salary fields, as the posting gives them.</summary>
public sealed record SalaryFields(double? SalaryMin, double? SalaryMax, string? SalaryCurrency, string? SalaryPeriod, string? SalarySummary);
