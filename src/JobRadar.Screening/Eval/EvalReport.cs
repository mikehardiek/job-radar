using System.Globalization;
using System.Text;
using JobRadar.Core.Screening;

namespace JobRadar.Screening.Eval;

/// <summary>One case beside its outcome, for the report's table.</summary>
public sealed record EvalRow(EvalCase Case, EvalOutcome Outcome, bool Mismatch);

/// <summary>
/// The eval's counts. <see cref="KeepChecked"/> is n of the any-rule line, the keep cases with an outcome other than
/// not checked; <see cref="KeepCheckedByRule"/> is n per rule, those the rule ran on (<see cref="EvalOutcome.Evaluated"/>);
/// <see cref="FalsePrunes"/> is k per rule (<c>role</c> and every prune rule), the keep cases that rule would prune (every
/// pruning rule of a case counts, not only the first);
/// <see cref="MissedByRule"/> counts the remove cases kept, by their expected rule.
/// </summary>
public sealed record EvalSummary(
    IReadOnlyList<EvalRow> Rows,
    int KeepChecked,
    IReadOnlyDictionary<string, int> FalsePrunes,
    int AnyRuleFalsePrunes,
    int MissedPrunes,
    IReadOnlyDictionary<string, int> MissedByRule,
    int NotChecked,
    int PrefilterRemovedKeep,
    decimal SpentUsd)
{
    /// <summary>n per rule: the checked keep cases the rule ran on; a rule that ran on no checked case is absent (not evaluated).</summary>
    public IReadOnlyDictionary<string, int> KeepCheckedByRule { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);
}

/// <summary>The eval's rates and report (pure).</summary>
public static class EvalReport
{
    public const string NoRuleGiven = "(no rule given)";

    public static EvalSummary Summarize(IReadOnlyList<EvalCase> cases, IReadOnlyList<EvalOutcome> outcomes, decimal spentUsd)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(outcomes);
        var byId = outcomes.ToDictionary(o => o.CaseId, StringComparer.Ordinal);
        var rows = new List<EvalRow>();
        var falsePrunes = AiRules.All.ToDictionary(r => r, _ => 0, StringComparer.Ordinal);
        var missedByRule = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var keepByRule = new Dictionary<string, int>(StringComparer.Ordinal);
        int keepChecked = 0, anyRule = 0, missed = 0, notChecked = 0, prefilterKeep = 0;
        foreach (var c in cases)
        {
            var o = byId.TryGetValue(c.Id, out var found) ? found : EvalOutcome.Unchecked(c.Id, "called");
            var keep = c.Expected == EvalCase.Keep;
            var mismatch = false;
            // A rule enters n only for the checked cases it ran on; one that ran on remove cases only still shows (n = 0).
            if (o.Outcome != EvalOutcome.NotChecked)
            {
                foreach (var rule in o.Evaluated) keepByRule[rule] = keepByRule.GetValueOrDefault(rule) + (keep ? 1 : 0);
            }
            if (o.Outcome == EvalOutcome.NotChecked) notChecked++;
            else if (keep)
            {
                keepChecked++;
                if (o.Outcome == EvalOutcome.Pruned)
                {
                    mismatch = true;
                    anyRule++;
                    foreach (var rule in o.PrunedByAll) falsePrunes[rule] = falsePrunes.GetValueOrDefault(rule) + 1;
                }
            }
            else if (o.Outcome == EvalOutcome.Kept)
            {
                mismatch = true;
                missed++;
                var rule = c.Rule ?? NoRuleGiven;
                missedByRule[rule] = missedByRule.GetValueOrDefault(rule) + 1;
            }
            else if (c.Rule is not null && o.PrunedBy != c.Rule) mismatch = true;
            if (keep && o.PrefilterRemovedBy is not null) prefilterKeep++;
            rows.Add(new EvalRow(c, o, mismatch));
        }
        return new EvalSummary(rows, keepChecked, falsePrunes, anyRule, missed, missedByRule, notChecked, prefilterKeep, spentUsd)
        {
            KeepCheckedByRule = keepByRule,
        };
    }

    /// <summary>The case table, a rate line per rule, the any-rule line, missed prunes, not checked, prefilter and spend.</summary>
    public static string Render(EvalSummary s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var sb = new StringBuilder();
        void Line(string text = "") => sb.Append(text).Append('\n');

        Line("| id | source | expected | expected rule | outcome | pruned by | reason | quote | prefilter | answers | mismatch |");
        Line("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in s.Rows)
        {
            var o = r.Outcome;
            Line("| " + string.Join(" | ",
                Cell(r.Case.Id), Cell(r.Case.Source), r.Case.Expected, Cell(r.Case.Rule), o.Outcome, Cell(o.PrunedBy), Cell(o.Reason), Cell(o.Quote),
                Cell(o.PrefilterRemovedBy), o.AnswerSource, r.Mismatch ? "yes" : "no") + " |");
        }
        Line();
        foreach (var (rule, k) in s.FalsePrunes.OrderBy(kv => Order(kv.Key)))
            Line(s.KeepCheckedByRule.TryGetValue(rule, out var n) ? RateLine(rule, k, n) : $"{rule}: not evaluated");
        Line(RateLine("any rule", s.AnyRuleFalsePrunes, s.KeepChecked));
        Line(Inv($"missed prunes: {s.MissedPrunes}") + (s.MissedByRule.Count == 0 ? "" :
            " (" + string.Join(", ", s.MissedByRule.Select(kv => Inv($"{kv.Key} {kv.Value}"))) + ")"));
        Line(Inv($"not checked: {s.NotChecked}"));
        Line(Inv($"prefilter removed a keep case: {s.PrefilterRemovedKeep}"));
        Line(Inv($"spent: ${s.SpentUsd:F4}"));
        return sb.ToString();
    }

    /// <summary><c>&lt;rule&gt;: &lt;k&gt; false prunes of &lt;n&gt; keep cases (&lt;rate&gt;%, 95% CI &lt;low&gt;% to &lt;high&gt;%)</c>.</summary>
    public static string RateLine(string rule, int k, int n)
    {
        var (rate, low, high) = RateInterval.Wilson(k, n);
        var interval = n == 0 ? "no data" : Inv($"{rate * 100:F1}%, 95% CI {low * 100:F1}% to {high * 100:F1}%");
        return Inv($"{rule}: {k} false prunes of {n} keep cases ({interval})");
    }

    private static int Order(string rule)
    {
        for (var i = 0; i < AiRules.All.Count; i++)
        {
            if (string.Equals(AiRules.All[i], rule, StringComparison.Ordinal)) return i;
        }
        return int.MaxValue;
    }

    /// <summary>A table cell: <c>-</c> when empty; pipes and line breaks escaped; long dashes written as plain hyphens.</summary>
    private static string Cell(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "-";
        return text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal)
            .Replace("—", "-", StringComparison.Ordinal).Replace("–", "-", StringComparison.Ordinal).Trim();
    }

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
