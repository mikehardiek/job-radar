using System.Text.RegularExpressions;
using JobRadar.Core.Facts;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Salary;
using JobRadar.Core.Screening;

namespace JobRadar.Core.Pay;

/// <summary>The board's salary fields as a pay item.</summary>
public static partial class BoardPay
{
    public const string Key = "board";

    /// <summary>
    /// No item when the board gives no salary information (no figure and no summary). Otherwise one item: the figures with
    /// the currency and period as given (one figure is both bounds; a minimum of 0 beside a maximum is "up to" the
    /// maximum). The summary's marker decides the kind: on-target earnings or commission make it <c>Ote</c> (shown, never
    /// judged); a bonus percent ("+ 10% bonus") leaves it base pay (the bonus is an extra, see <see cref="Extras"/>); any
    /// other tier marker ("Multiple Ranges", a bare "%") marks it <see cref="PayItem.Unreadable"/> (<c>tier marker</c>).
    /// With no figure, the summary itself is read (<see cref="PayTextExtractor.ReadSummary"/>), the board's currency field
    /// winning over the currency the summary implies; a summary that does not read gives <c>no figures</c> (a regex timeout
    /// <c>timeout</c>). Figures with no currency give <c>currency</c>.
    /// </summary>
    public static IReadOnlyList<PayItem> Items(SalaryFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var hasInfo = fields.SalaryMin is not null || fields.SalaryMax is not null || !string.IsNullOrWhiteSpace(fields.SalarySummary);
        if (!hasInfo) return [];
        var currency = fields.SalaryCurrency?.Trim().ToUpperInvariant() ?? "";
        var period = PayYear.Period(fields.SalaryPeriod);
        var min = Finite(fields.SalaryMin);
        var max = Finite(fields.SalaryMax);
        var lo = min is { } a && max is { } b ? Math.Min(a, b) : min ?? max;
        var hi = min is { } c && max is { } d ? Math.Max(c, d) : max ?? min;
        var bound = lo == hi ? PayBound.Exact : PayBound.Range;
        if (lo == 0 && hi is > 0)
        {
            lo = null;
            bound = PayBound.Maximum;
        }
        var marker = fields.SalarySummary is { } s ? MarkerOf(s) : Marker.None;
        var kind = marker == Marker.Ote ? PayKind.Ote : PayKind.Base;
        var item = new PayItem(lo, hi, currency, period, kind, bound, [], false, false, PaySource.Board, Key,
            fields.SalarySummary?.Trim() ?? "");
        if (marker == Marker.Other) return [item with { Unreadable = PayValues.WhyTierMarker }];
        if (hi is null) return [FromSummary(item, fields.SalarySummary, marker)];
        if (currency.Length == 0) return [item with { Unreadable = PayValues.WhyCurrency }];
        return [item];
    }

    /// <summary>The bonus a board summary states beside its band ("+ 10% bonus"): one <c>annual_bonus</c> from <c>board</c>, or none.</summary>
    public static IReadOnlyList<PayExtra> Extras(SalaryFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.SalarySummary is not { } s || MarkerOf(s) != Marker.Bonus) return [];
        try
        {
            var m = BonusPercent().Match(s);
            double? percent = m.Success && double.TryParse(m.Groups["p"].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && v is > 0 and <= 100 ? v : null;
            return [new PayExtra(PayExtra.AnnualBonus, percent, null, PayValues.SourceBoard, null)];
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }

    /// <summary>
    /// "Multiple Ranges", "OTE", "Commission" or "%" in a salary summary. A regex timeout counts as a marker (fail safe: the
    /// band is not trusted). <paramref name="match"/> replaces the regex, for tests.
    /// </summary>
    public static bool HasTierMarker(string summary, Func<string, bool>? match = null)
    {
        try
        {
            return (match ?? TierMarker().IsMatch)(summary);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private enum Marker { None, Ote, Bonus, Other }

    // On-target earnings or commission: OTE. A bonus percent and nothing else: Bonus. Any other marker (or a timeout): Other.
    private static Marker MarkerOf(string summary)
    {
        try
        {
            if (!TierMarker().IsMatch(summary)) return Marker.None;
            if (MultipleRanges().IsMatch(summary)) return Marker.Other;
            if (OteMarker().IsMatch(summary)) return Marker.Ote;
            return BonusPercent().IsMatch(summary) ? Marker.Bonus : Marker.Other;
        }
        catch (RegexMatchTimeoutException)
        {
            return Marker.Other;
        }
    }

    private static double? Finite(double? v) => v is { } x && double.IsFinite(x) ? x : null;

    // A summary with no figures beside it, read as pay; the bonus part of a bonus summary is left out first.
    private static PayItem FromSummary(PayItem item, string? summary, Marker marker)
    {
        if (string.IsNullOrWhiteSpace(summary)) return item with { Unreadable = PayValues.WhyNoFigures };
        PayRange? p;
        try
        {
            var text = marker == Marker.Bonus ? BonusPart().Replace(summary, " ") : summary;
            if (marker == Marker.Ote) text = OteMarker().Replace(text, " ");
            p = PayTextExtractor.ReadSummary(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return item with { Unreadable = PayValues.WhyTimeout };
        }
        if (p is null) return item with { Unreadable = PayValues.WhyNoFigures };
        return item with
        {
            Min = p.Bound == PayBound.Maximum ? null : p.Min,
            Max = p.Bound == PayBound.Minimum ? null : p.Max,
            Currency = item.Currency.Length > 0 ? item.Currency : p.Currency.Trim().ToUpperInvariant(),
            Period = PayYear.Period(p.Period),
            Bound = p.Bound == PayBound.Range && p.Min == p.Max ? PayBound.Exact : p.Bound,
        };
    }

    // "Multiple Ranges", "OTE", "Commission" or "%" anywhere in the summary means min/max may not be the base band.
    [GeneratedRegex(@"multiple\s+ranges|\bOTE\b|\bon[- ]target\b|commission|%", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex TierMarker();
    [GeneratedRegex(@"multiple\s+ranges", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex MultipleRanges();
    [GeneratedRegex(@"\bOTE\b|\bon[- ]target(?: earnings)?\b|\bcommissions?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex OteMarker();
    [GeneratedRegex(@"(?<p>\d{1,3}(?:\.\d+)?) ?%[^%]{0,30}?\bbonus|\bbonus[^%]{0,30}?(?<p>\d{1,3}(?:\.\d+)?) ?%", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex BonusPercent();
    [GeneratedRegex(@"(?:[+,;]|\b(?:plus|and|with)\b)?\s*(?:\d{1,3}(?:\.\d+)?\s?%[^%,;]{0,30}?\bbonus\w*|\bbonus[^%,;]{0,30}?\d{1,3}(?:\.\d+)?\s?%)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex BonusPart();
}

/// <summary>The pay ranges read from a description's text as pay items.</summary>
public static class TextPay
{
    /// <summary>One item per range or single figure, in order, keyed <c>pay[i]</c>; a single figure keeps its bound.</summary>
    public static IReadOnlyList<PayItem> Items(IReadOnlyList<PayRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        return [.. ranges.Select((p, i) => new PayItem(
            double.IsFinite(p.Min) ? p.Min : null, double.IsFinite(p.Max) ? p.Max : null, p.Currency.Trim(), PayYear.Period(p.Period),
            p.Kind, p.Bound, p.Places, p.CatchAll, p.PlacesAreExamples, PaySource.Text, $"pay[{i}]", p.Label))];
    }
}

/// <summary>
/// The salary items a model reported (request A's <c>salary</c>, or a salary second check's <c>ranges</c>) as pay items.
/// Items whose quote did not verify are dropped here, once.
/// </summary>
public static class AiPay
{
    /// <summary>
    /// One item per verified salary item, keyed <c>salary[i]</c> by its place in <paramref name="salary"/>. Period
    /// <c>year</c>, <c>hour</c>, <c>week</c> or <c>month</c> as such; <c>unknown</c> on a yearly-sized amount (at least
    /// <see cref="BandParser.MinPlausibleAnnual"/>) is a year, otherwise it stays unknown. Kind <c>base</c>, <c>level</c> or
    /// <c>ote</c> as such (base reads as on-target earnings when <paramref name="oteNotBase"/>), anything else not base.
    /// The bound is the item's own (prompt v2); else one figure gives a minimum or maximum, two equal figures an exact amount.
    /// Places are reduced (catch-all and example places marked) from the places joined with <c>; </c>, which is also the
    /// label. May throw <see cref="RegexMatchTimeoutException"/>.
    /// </summary>
    public static IReadOnlyList<PayItem> Items(IReadOnlyList<SalaryFact> salary, Func<int, bool> verified, bool oteNotBase = false)
    {
        ArgumentNullException.ThrowIfNull(salary);
        ArgumentNullException.ThrowIfNull(verified);
        var items = new List<PayItem>(salary.Count);
        for (var i = 0; i < salary.Count; i++)
        {
            if (!verified(i)) continue;
            var s = salary[i];
            var amount = s.Min ?? s.Max;
            var period = s.Period switch
            {
                "year" => "YEAR",
                "hour" => "HOUR",
                "week" => "WEEK",
                "month" => "MONTH",
                _ => amount >= BandParser.MinPlausibleAnnual ? "YEAR" : "UNKNOWN",
            };
            var kind = s.Kind switch
            {
                "base" => oteNotBase ? PayKind.Ote : PayKind.Base,
                "level" => PayKind.Level,
                "ote" => PayKind.Ote,
                _ => PayKind.NotBase,
            };
            var bound = s.Bound switch
            {
                "range" => PayBound.Range,
                "exact" => PayBound.Exact,
                "minimum" => PayBound.Minimum,
                "maximum" => PayBound.Maximum,
                _ => s.Min is not null && s.Max is null ? PayBound.Minimum
                    : s.Min is null && s.Max is not null ? PayBound.Maximum
                    : s.Min == s.Max ? PayBound.Exact
                    : PayBound.Range,
            };
            var label = string.Join("; ", s.Places.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));
            var (places, catchAll, examples) = label.Length == 0
                ? ((IReadOnlyList<string>)[], false, false)
                : PayTextExtractor.ReducePlaces(label);
            items.Add(new PayItem(s.Min, s.Max, s.Currency.Trim(), period, kind, bound, places, catchAll, examples, PaySource.Ai,
                $"salary[{i}]", label));
        }
        return items;
    }

    /// <summary>
    /// Request A's pay extras whose <c>compensation_extras[i]</c> quote verified in <paramref name="checks"/>, as
    /// <see cref="PayExtra"/> values from <c>ai</c>; an extra that did not verify is not shown.
    /// </summary>
    public static IReadOnlyList<PayExtra> Extras(ScreenAAnswer a, CheckedFacts checks)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(checks);
        return [.. a.CompensationExtras
            .Where((x, i) => checks.QuoteOk.TryGetValue($"compensation_extras[{i}]", out var ok) && ok)
            .Select(x => new PayExtra(x.Type, x.Percent, x.Amount, PayValues.SourceAi, x.Quote))];
    }

    /// <summary>Request A's items whose <c>salary[i]</c> quote verified in <paramref name="checks"/>.</summary>
    public static IReadOnlyList<PayItem> Items(ScreenAAnswer a, CheckedFacts checks)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(checks);
        return Items(a.Salary, i => checks.QuoteOk.TryGetValue($"salary[{i}]", out var ok) && ok, a.OteNotBase.Value == "yes");
    }
}
