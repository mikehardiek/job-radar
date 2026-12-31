namespace JobRadar.Core.Pay;

/// <summary>The stored values of a resolved pay (the <c>JobPay</c> columns).</summary>
public static class PayValues
{
    public const string Ok = "ok";
    public const string None = "none";
    public const string Unreadable = "unreadable";

    public const string WhyPeriod = "period";
    public const string WhyImplausible = "implausible";
    public const string WhyTierMarker = "tier marker";
    public const string WhyTimeout = "timeout";
    public const string WhyNoFigures = "no figures";
    public const string WhyCurrency = "currency";

    public const string ShapeRange = "range";
    public const string ShapeSingle = "single";
    public const string ShapeFrom = "from";
    public const string ShapeUpTo = "up_to";

    public const string KindBase = "base";
    public const string KindOte = "ote";

    public const string SourceBoard = "board";
    public const string SourceText = "text";
    public const string SourceAi = "ai";

    public const string ChoiceOnly = "only";
    public const string ChoiceMetro = "metro";
    public const string ChoiceState = "state";
    public const string ChoiceCatchAll = "catch_all";
    public const string ChoiceFullSpan = "full_span";
    public const string ChoiceBoard = "board";

    public const string Usd = "USD";
}

/// <summary>
/// A job's pay after one choice among its sources: what the salary step and the AI salary rule judge, what the inbox shows
/// and what <c>JobPay</c> stores. <see cref="Status"/> is <c>ok</c> (both yearly bounds set; a single figure sets both),
/// <c>none</c> (no pay given) or <c>unreadable</c> (pay given that cannot be read, <see cref="UnreadableWhy"/> says why).
/// Yearly amounts are in <see cref="Currency"/> as stated: no conversion. <see cref="Stated"/> holds the chosen pay as
/// written. <see cref="Key"/> names the chosen item in its source (for a full span, the item with the highest top),
/// <see cref="Candidates"/> counts the ranges the choice was made among, and <see cref="ChosenByPlace"/> says a metro or
/// home-state place chose it. Those three are not stored.
/// </summary>
public sealed record ResolvedPay
{
    public string Status { get; init; } = PayValues.None;
    public string? UnreadableWhy { get; init; }
    public double? YearMin { get; init; }
    public double? YearMax { get; init; }
    public string? Currency { get; init; }
    public string? Shape { get; init; }
    public string? Kind { get; init; }
    public string? Source { get; init; }
    public string? Choice { get; init; }
    public string? ChoiceDetail { get; init; }
    public double? StatedMin { get; init; }
    public double? StatedMax { get; init; }
    public string? StatedPeriod { get; init; }
    public IReadOnlyList<PayExtra> Extras { get; init; } = [];
    public bool Conflict { get; init; }

    public string? Key { get; init; }

    /// <summary>
    /// The chosen pay is one stated figure, not a range (for a full span, every range in it is): the salary step never
    /// decides on a single figure read from the description alone. Not stored.
    /// </summary>
    public bool SingleFigure { get; init; }
    public int Candidates { get; init; }
    public bool ChosenByPlace => Choice is PayValues.ChoiceMetro or PayValues.ChoiceState;

    /// <summary>A bonus is mentioned (annual or signing).</summary>
    public bool HasBonus => Extras.Any(e => e.Type is PayExtra.AnnualBonus or PayExtra.SigningBonus);

    /// <summary>Equity is mentioned.</summary>
    public bool HasEquity => Extras.Any(e => e.Type == PayExtra.Equity);

    public bool IsOk => Status == PayValues.Ok;

    /// <summary>Ok, in USD and base pay: the only pay the profile's salary rules judge.</summary>
    public bool IsJudgeable => IsOk && string.Equals(Currency, PayValues.Usd, StringComparison.Ordinal) && Kind == PayValues.KindBase;

    /// <summary>Ok pay stated in a known currency other than USD (an unknown currency is not this).</summary>
    public bool IsKnownNonUsd => IsOk && !string.IsNullOrEmpty(Currency) && !string.Equals(Currency, PayValues.Usd, StringComparison.Ordinal)
                                 && !string.Equals(Currency, PayText.UnknownCurrency, StringComparison.Ordinal);

    public static ResolvedPay NoPay { get; } = new();

    public static ResolvedPay Unreadable(string why, PaySource source, int candidates = 0) => new()
    {
        Status = PayValues.Unreadable, UnreadableWhy = why, Source = SourceName(source), Candidates = candidates,
    };

    public static string SourceName(PaySource s) => s switch
    {
        PaySource.Board => PayValues.SourceBoard,
        PaySource.Text => PayValues.SourceText,
        _ => PayValues.SourceAi,
    };
}
