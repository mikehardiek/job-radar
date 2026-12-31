using JobRadar.Core.Facts;
using JobRadar.Core.Profiles;

namespace JobRadar.Core.Pay;

/// <summary>
/// Picks a job's pay from its sources (pure). Within one source the order is <see cref="LocalPay"/>'s: a range chosen by a
/// metro place, then by the home state, then the catch-all, then the only range; when the local range cannot be told, the
/// full span of the ranges (one rule for every source). A source reads its USD base and level ranges first; with none, the
/// ranges of another currency, then on-target earnings, which are shown but never judged.
/// Between sources:
/// <list type="number">
/// <item>A USD range chosen by a metro or home-state place: the text's, then the AI's.</item>
/// <item>The board's usable band (USD, a readable period, a plausible top), unless the description lists two or more
/// USD ranges, or its one USD range cannot be read and is placed with numbers other than the board's.</item>
/// <item>The text's USD reading (its only range, catch-all or full span; a full span takes in the board's usable band).
/// A text reading that cannot be read gives way only to a readable AI reading.</item>
/// <item>The AI's USD reading, from verified items only, in the same order.</item>
/// <item>Pay that is shown but not judged: the board's band in another currency, then the text's, then the AI's other
/// currency or on-target reading; else the first reading that cannot be read; else no pay.</item>
/// </list>
/// When the text and the AI both give a USD reading of the same kind and they differ beyond rounding, the chosen one is
/// widened to span both (<c>full_span</c>, <see cref="ResolvedPay.Conflict"/> set).
/// </summary>
public static class PayResolver
{
    public const string FullRangeDetail = "full range of {0} ranges";
    public const string ConflictDetail = "text and AI differ";

    /// <summary>The cap on a yearly amount in a currency other than USD (no plausible window: amounts differ by currency).</summary>
    public const double MaxOtherCurrency = 2_000_000_000;

    private sealed record Reading(ResolvedPay Pay, bool Primary)
    {
        public static Reading Nothing { get; } = new(ResolvedPay.NoPay, false);
        public bool Ok => Primary && Pay.IsOk;
        public bool Unreadable => Primary && Pay.Status == PayValues.Unreadable;
    }

    /// <summary>
    /// The resolved pay. Text and AI items are read only with <paramref name="metro"/> set (null ignores them). A regex
    /// timeout in the place reading gives that source <c>unreadable</c> (<c>timeout</c>), never an exception.
    /// </summary>
    public static ResolvedPay Resolve(
        IReadOnlyList<PayItem>? board, IReadOnlyList<PayItem>? text, IReadOnlyList<PayItem>? ai, MetroSettings? metro,
        IReadOnlyList<PayExtra>? extras = null)
    {
        var b = Board(board);
        var t = metro is null || text is null ? Reading.Nothing : FromSource(text, metro, PaySource.Text);
        var a = metro is null || ai is null ? Reading.Nothing : FromSource(ai, metro, PaySource.Ai);
        var chosen = Choose(b, t, a, text ?? []);
        chosen = WithConflict(chosen, t, a);
        return chosen with { Extras = extras ?? [] };
    }

    /// <summary>One source on its own (the AI salary rule's and the second check's reading).</summary>
    public static ResolvedPay ResolveOne(IReadOnlyList<PayItem> items, MetroSettings metro)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(metro);
        var r = FromSource(items, metro, items.FirstOrDefault()?.Source ?? PaySource.Ai);
        return r.Pay;
    }

    private static ResolvedPay Choose(Reading b, Reading t, Reading a, IReadOnlyList<PayItem> textItems)
    {
        if (t.Ok && t.Pay.ChosenByPlace) return t.Pay;
        if (a.Ok && a.Pay.ChosenByPlace) return a.Pay;

        var boardUsable = b.Pay.IsJudgeable;
        var textMany = t.Primary && t.Pay.Candidates >= 2;
        var placedDiffers = t.Unreadable && boardUsable && PlacedRangeDiffers(textItems, b.Pay);
        if (boardUsable && !textMany && !placedDiffers) return b.Pay;

        if (t.Ok)
        {
            if (!boardUsable || t.Pay.Choice != PayValues.ChoiceFullSpan) return t.Pay;
            var lo = Math.Min(t.Pay.YearMin!.Value, b.Pay.YearMin!.Value);
            var hi = Math.Max(t.Pay.YearMax!.Value, b.Pay.YearMax!.Value);
            // The board's band is a range of its own, so the widened span is never "up to".
            return t.Pay with
            {
                YearMin = lo, YearMax = hi, StatedMin = lo, StatedMax = hi,
                Shape = lo == hi ? PayValues.ShapeSingle : PayValues.ShapeRange, SingleFigure = false,
            };
        }
        if (t.Unreadable) return a.Ok ? a.Pay : t.Pay;
        if (a.Ok) return a.Pay;

        if (b.Pay.IsOk) return b.Pay;
        if (t.Pay.IsOk) return t.Pay;
        if (a.Pay.IsOk) return a.Pay;
        if (b.Pay.Status == PayValues.Unreadable) return b.Pay;
        if (t.Pay.Status == PayValues.Unreadable) return t.Pay;
        if (a.Pay.Status == PayValues.Unreadable) return a.Pay;
        return ResolvedPay.NoPay;
    }

    private static ResolvedPay WithConflict(ResolvedPay chosen, Reading t, Reading a)
    {
        if (chosen.Source is not (PayValues.SourceText or PayValues.SourceAi) || !t.Ok || !a.Ok) return chosen;
        if (t.Pay.Currency != a.Pay.Currency || t.Pay.Kind != a.Pay.Kind) return chosen;
        if (!Differs(t.Pay.YearMin!.Value, a.Pay.YearMin!.Value) && !Differs(t.Pay.YearMax!.Value, a.Pay.YearMax!.Value)) return chosen;
        // A range a metro or home-state place chose stands: the difference is only flagged.
        if (chosen.ChosenByPlace) return chosen with { Conflict = true };
        var lo = Math.Min(Math.Min(t.Pay.YearMin!.Value, a.Pay.YearMin!.Value), chosen.YearMin!.Value);
        var hi = Math.Max(Math.Max(t.Pay.YearMax!.Value, a.Pay.YearMax!.Value), chosen.YearMax!.Value);
        return chosen with
        {
            YearMin = lo, YearMax = hi, StatedMin = lo, StatedMax = hi, StatedPeriod = "YEAR",
            Shape = lo == hi ? PayValues.ShapeSingle : PayValues.ShapeRange,
            Choice = PayValues.ChoiceFullSpan, ChoiceDetail = ConflictDetail, Conflict = true,
        };
    }

    // Beyond rounding: more than 1,000 a year or 1% apart.
    private static bool Differs(double x, double y) => Math.Abs(x - y) > Math.Max(1000, 0.01 * Math.Max(Math.Abs(x), Math.Abs(y)));

    private static Reading Board(IReadOnlyList<PayItem>? board)
    {
        if (board is null || board.Count == 0) return Reading.Nothing;
        var item = board[0];
        if (item.Unreadable is { } why) return new(ResolvedPay.Unreadable(why, PaySource.Board), true);
        if (PayYear.Factor(item.Period) is null) return new(ResolvedPay.Unreadable(PayValues.WhyPeriod, PaySource.Board), true);
        if (PayYear.Of(item.Min, item.Max, item.Period) is not { } y)
            return new(ResolvedPay.Unreadable(PayValues.WhyNoFigures, PaySource.Board), true);
        // The board's band is judged implausible on its top only, and only in USD (another currency has no window but a cap).
        if (IsUsd(item.Currency) ? !PayYear.Plausible(y.Max) : y.Max > MaxOtherCurrency)
            return new(ResolvedPay.Unreadable(PayValues.WhyImplausible, PaySource.Board), true);
        var pay = Ok(item, y, PaySource.Board, PayValues.ChoiceBoard, null, 1);
        return new(pay, true);
    }

    private static Reading FromSource(IReadOnlyList<PayItem> items, MetroSettings metro, PaySource source)
    {
        var withFigures = items.Where(i => Finite(i.Min) || Finite(i.Max)).ToList();
        var primary = withFigures.Where(i => i.Kind is PayKind.Base or PayKind.Level && IsUsd(i.Currency)).ToList();
        var group = primary;
        if (group.Count == 0)
        {
            var other = withFigures.Where(i => i.Kind is PayKind.Base or PayKind.Level).ToList();
            if (other.Count > 0) group = [.. other.Where(i => SameCurrency(i.Currency, other[0].Currency))];
        }
        if (group.Count == 0)
        {
            var ote = withFigures.Where(i => i.Kind == PayKind.Ote).OrderBy(i => IsUsd(i.Currency) ? 0 : 1).ToList();
            if (ote.Count > 0) group = [.. ote.Where(i => SameCurrency(i.Currency, ote[0].Currency))];
        }
        if (group.Count == 0) return Reading.Nothing;
        var isPrimary = primary.Count > 0;

        // Each item as a yearly range, so LocalPay compares like with like; an unreadable period keeps its name so
        // LocalPay reads it as unclear.
        var working = new List<PayRange>(group.Count);
        foreach (var i in group)
        {
            var kind = i.Kind == PayKind.Level ? PayKind.Level : PayKind.Base;
            working.Add(PayYear.Of(i.Min, i.Max, i.Period) is { } y
                ? new PayRange(y.Min, y.Max, PayValues.Usd, "YEAR", i.Places, i.CatchAll, i.PlacesAreExamples, kind, i.Label)
                : new PayRange(i.Min ?? i.Max ?? double.NaN, i.Max ?? i.Min ?? double.NaN, PayValues.Usd, PeriodOrUnknown(i.Period),
                    i.Places, i.CatchAll, i.PlacesAreExamples, kind, i.Label));
        }

        // The plausible window is a USD one; another currency is only capped, so yearly amounts still fit the stored columns.
        var window = IsUsd(group[0].Currency) ? LocalPay.UsdWindow : (0.01, MaxOtherCurrency);
        var lp = LocalPay.Resolve(working, metro, window);
        if (lp is { Status: LocalPayStatus.Local, Range: { } range })
        {
            var idx = working.FindIndex(w => ReferenceEquals(w, range));
            var item = group[idx];
            var choice = lp.Choice switch
            {
                LocalPayChoice.Metro => PayValues.ChoiceMetro,
                LocalPayChoice.State => PayValues.ChoiceState,
                LocalPayChoice.CatchAll => PayValues.ChoiceCatchAll,
                _ => PayValues.ChoiceOnly,
            };
            return new(Ok(item, (range.Min, range.Max), source, choice, lp.Why, lp.Candidates), isPrimary);
        }
        if (lp.Status == LocalPayStatus.None) return Reading.Nothing;

        if (LocalPay.FullSpan(working, window) is { } span)
        {
            var top = Enumerable.Range(0, working.Count).OrderByDescending(k => working[k].Max).First();
            var upTo = group.All(i => i.Bound == PayBound.Maximum);
            var pay = new ResolvedPay
            {
                Status = PayValues.Ok,
                YearMin = span.Min,
                YearMax = span.Max,
                Currency = NormCurrency(group[0].Currency),
                Shape = upTo ? PayValues.ShapeUpTo : span.Min == span.Max ? PayValues.ShapeSingle : PayValues.ShapeRange,
                Kind = group[0].Kind == PayKind.Ote ? PayValues.KindOte : PayValues.KindBase,
                Source = ResolvedPay.SourceName(source),
                Choice = PayValues.ChoiceFullSpan,
                ChoiceDetail = string.Format(System.Globalization.CultureInfo.InvariantCulture, FullRangeDetail, working.Count),
                StatedMin = span.Min,
                StatedMax = span.Max,
                StatedPeriod = "YEAR",
                Key = group[top].Key,
                Candidates = lp.Candidates,
                SingleFigure = group.All(i => i.Bound != PayBound.Range),
            };
            return new(pay, isPrimary);
        }

        var why = lp.Why == LocalPay.TimeoutWhy ? PayValues.WhyTimeout
            : group.Any(i => PayYear.Factor(i.Period) is null) ? PayValues.WhyPeriod
            : PayValues.WhyImplausible;
        return new(ResolvedPay.Unreadable(why, source, lp.Candidates), isPrimary);
    }

    private static ResolvedPay Ok(PayItem item, (double Min, double Max) year, PaySource source, string choice, string? detail, int candidates)
        => new()
        {
            Status = PayValues.Ok,
            YearMin = year.Min,
            YearMax = year.Max,
            Currency = NormCurrency(item.Currency),
            Shape = ShapeOf(item),
            Kind = item.Kind == PayKind.Ote ? PayValues.KindOte : PayValues.KindBase,
            Source = ResolvedPay.SourceName(source),
            Choice = choice,
            ChoiceDetail = detail is { Length: > 200 } ? detail[..200] : detail,
            StatedMin = item.Min ?? item.Max,
            StatedMax = item.Max ?? item.Min,
            StatedPeriod = PayYear.Period(item.Period),
            Key = item.Key,
            Candidates = candidates,
            SingleFigure = item.Bound != PayBound.Range,
        };

    /// <summary>The shape of one item: its bound, or two equal figures (or one) as a single figure.</summary>
    public static string ShapeOf(PayItem item) => item.Bound switch
    {
        PayBound.Minimum => PayValues.ShapeFrom,
        PayBound.Maximum => PayValues.ShapeUpTo,
        PayBound.Exact => PayValues.ShapeSingle,
        _ => item.Min is { } lo && item.Max is { } hi && lo != hi ? PayValues.ShapeRange : PayValues.ShapeSingle,
    };

    // A placed USD base or level text range whose yearly numbers are not the board's.
    private static bool PlacedRangeDiffers(IReadOnlyList<PayItem> text, ResolvedPay board)
        => text.Any(p => p.Places.Count > 0 && IsUsd(p.Currency) && p.Kind is PayKind.Base or PayKind.Level
                         && PayYear.Of(p.Min, p.Max, p.Period) != (board.YearMin!.Value, board.YearMax!.Value));

    private static string PeriodOrUnknown(string period) => PayYear.Period(period) is { Length: > 0 } p ? p : "UNKNOWN";

    private static bool Finite(double? v) => v is { } x && double.IsFinite(x);

    private static bool IsUsd(string? currency) => string.Equals(currency?.Trim(), PayValues.Usd, StringComparison.OrdinalIgnoreCase);

    private static bool SameCurrency(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string NormCurrency(string? c) => c?.Trim().ToUpperInvariant() ?? "";
}
