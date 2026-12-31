using System.Globalization;

namespace JobRadar.Core.Pay;

/// <summary>The one display formatter of a resolved pay.</summary>
public static class PayText
{
    /// <summary>
    /// A short yearly pay line, or null when the pay is not <c>ok</c>: <c>$120k–$150k</c>, <c>$135k</c>, <c>from $135k</c>,
    /// <c>up to $150k</c>, <c>$103k–$171k (all locations)</c> for a full span, <c>OTE $180k–$220k</c> for on-target
    /// earnings and <c>CAD 110k–140k</c> for another currency; then <c> + bonus 15%, equity</c> when a bonus or equity is
    /// mentioned.
    /// </summary>
    /// <summary>The stored code of a currency that was not stated as three letters.</summary>
    public const string UnknownCurrency = "XXX";

    public static string? Format(ResolvedPay? pay)
    {
        if (pay is not { IsOk: true, YearMin: { } min, YearMax: { } max }) return null;
        var usd = string.Equals(pay.Currency, PayValues.Usd, StringComparison.Ordinal);
        string Amount(double v) => (usd ? "$" : "") + Number(v);
        var amount = pay.Shape switch
        {
            PayValues.ShapeFrom => $"from {Amount(min)}",
            PayValues.ShapeUpTo => $"up to {Amount(max)}",
            _ => min == max ? Amount(min) : $"{Amount(min)}–{Amount(max)}",
        };
        var unknown = string.IsNullOrWhiteSpace(pay.Currency) || pay.Currency == UnknownCurrency;
        var text = (pay.Kind == PayValues.KindOte ? "OTE " : "") + (usd || unknown ? "" : pay.Currency + " ") + amount
                   + (unknown ? " (currency unknown)" : "");
        if (pay.Choice == PayValues.ChoiceFullSpan && !pay.Conflict) text += " (all locations)";
        var extras = Extras(pay);
        return extras.Length == 0 ? text : $"{text} + {extras}";
    }

    /// <summary>The extras part of the line: <c>bonus 15%</c> or <c>bonus</c>, and <c>equity</c>, joined with a comma; empty for none.</summary>
    public static string Extras(ResolvedPay pay)
    {
        ArgumentNullException.ThrowIfNull(pay);
        var parts = new List<string>();
        if (pay.HasBonus)
        {
            var percent = pay.Extras.Where(e => e.Type is PayExtra.AnnualBonus && e.Percent is > 0)
                .Select(e => e.Percent).FirstOrDefault();
            parts.Add(percent is { } p ? $"bonus {p.ToString("0.#", CultureInfo.InvariantCulture)}%" : "bonus");
        }
        if (pay.HasEquity) parts.Add("equity");
        return string.Join(", ", parts);
    }

    /// <summary>Thousands as "k" (120000 gives 120k, 127500 gives 127.5k); a smaller amount with cents when it has them.</summary>
    public static string Number(double v)
    {
        if (v >= 1000) return (v / 1000).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        return v % 1 == 0 ? v.ToString("0", CultureInfo.InvariantCulture) : v.ToString("0.00", CultureInfo.InvariantCulture);
    }
}
