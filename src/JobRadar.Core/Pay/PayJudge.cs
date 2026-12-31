using JobRadar.Core.Salary;

namespace JobRadar.Core.Pay;

/// <summary>How a resolved pay stands against the profile's salary rules.</summary>
public enum PayJudgment { NotJudged, Within, Below, Above, NotUsd }

/// <summary>
/// The one place the salary floor, max bottom and ceiling are compared. Only pay that is <c>ok</c>, in USD and base pay is
/// judged (anything else is <see cref="PayJudgment.NotJudged"/>): a yearly top under the floor is <c>Below</c>; with a max
/// bottom set, a yearly bottom at or above it is <c>Above</c>; a bottom at or above the ceiling is not judged (kept);
/// anything else is <c>Within</c>. "Starting at X" is X–X on both checks; "up to X" is judged on the floor only. With
/// <see cref="SalaryRules.RemoveNonUsd"/> on, ok pay in a known currency other than USD is <c>NotUsd</c>; callers apply it
/// only when the posting has no USD pay item at all.
/// </summary>
public static class PayJudge
{
    public static PayJudgment Judge(ResolvedPay pay, SalaryRules rules)
    {
        ArgumentNullException.ThrowIfNull(pay);
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.RemoveNonUsd && pay.IsKnownNonUsd) return PayJudgment.NotUsd;
        if (!pay.IsJudgeable || pay.YearMin is not { } min || pay.YearMax is not { } max) return PayJudgment.NotJudged;
        if (max < rules.FloorUsd) return PayJudgment.Below;
        if (rules.MaxBottomUsd is { } maxBottom && pay.Shape != PayValues.ShapeUpTo && min >= maxBottom) return PayJudgment.Above;
        if (min >= rules.CeilingUsd) return PayJudgment.NotJudged;
        return PayJudgment.Within;
    }
}
