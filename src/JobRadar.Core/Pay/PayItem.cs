using JobRadar.Core.Facts;

namespace JobRadar.Core.Pay;

/// <summary>
/// What a figure says about the pay: a <c>Range</c> of two figures, one <c>Exact</c> figure, a <c>Minimum</c> ("starting
/// at", "from") or a <c>Maximum</c> ("up to").
/// </summary>
public enum PayBound { Range, Exact, Minimum, Maximum }

/// <summary>Where a pay item was read: the board's salary fields, the description text, or the AI facts read.</summary>
public enum PaySource { Board, Text, Ai }

/// <summary>
/// One pay figure or range as one source states it, before any choice is made. <see cref="Min"/> and <see cref="Max"/>
/// are as written (either may be null for an open end), in <see cref="Currency"/> per <see cref="Period"/>
/// (<c>YEAR</c>, <c>HOUR</c>, <c>WEEK</c>, <c>MONTH</c>, <c>DAY</c> or anything else, upper case). <see cref="Key"/> names the
/// item in its source (<c>salary[2]</c> for an AI item, <c>pay[0]</c> for a text range, <c>board</c>). <see cref="Unreadable"/>
/// is set on a board item that carries pay information which cannot be read as a band (<c>tier marker</c>,
/// <c>no figures</c>, <c>currency</c>).
/// </summary>
public sealed record PayItem(
    double? Min,
    double? Max,
    string Currency,
    string Period,
    PayKind Kind,
    PayBound Bound,
    IReadOnlyList<string> Places,
    bool CatchAll,
    bool PlacesAreExamples,
    PaySource Source,
    string Key,
    string Label)
{
    /// <summary>Why a board item that carries pay information is not a readable band; null for a readable item.</summary>
    public string? Unreadable { get; init; }
}

/// <summary>
/// A pay extra a source mentions beside the pay: <see cref="Type"/> is <c>annual_bonus</c>, <c>signing_bonus</c>,
/// <c>commission</c> or <c>equity</c>; <see cref="Percent"/> and <see cref="Amount"/> are optional (presence alone is shown).
/// <see cref="Source"/> is <c>text</c> or <c>ai</c>.
/// </summary>
public sealed record PayExtra(string Type, double? Percent, double? Amount, string Source, string? Quote)
{
    public const string AnnualBonus = "annual_bonus";
    public const string SigningBonus = "signing_bonus";
    public const string Commission = "commission";
    public const string Equity = "equity";

    public static IReadOnlyList<string> Types { get; } = [AnnualBonus, SigningBonus, Commission, Equity];
}
