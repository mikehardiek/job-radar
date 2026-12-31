using JobRadar.Core.Screening;
using JobRadar.Screening.Eval;

namespace JobRadar.Tests.Screening.Eval;

public sealed class EvalReportTests
{
    private static EvalCase Case(string id, string expected, string? rule = null) =>
        new(id, new PostingFields("Engineer", "Contoso Invented", null, [], [], null, null, null, null, null, null, null, "text"),
            expected, rule, null, null, "synthetic");

    private static EvalOutcome Out(
        string id, string outcome, string? by = null, string? reason = null, string? prefilter = null, string[]? evaluated = null, string[]? prunedByAll = null) =>
        new EvalOutcome(id, outcome, by, reason, by is null ? null : "a quote", prefilter, "called")
        {
            Evaluated = outcome == EvalOutcome.NotChecked ? [] : evaluated ?? [.. AiRules.All],
            PrunedByAll = prunedByAll ?? (by is null ? [] : [by]),
        };

    [Fact]
    public void Every_pruning_rule_counts_a_false_prune()
    {
        var s = Summarize(
            (Case("k1", "keep"), Out("k1", "pruned", "language", prunedByAll: ["language", "cloud"])),
            (Case("k2", "keep"), Out("k2", "kept")));
        Assert.Equal((1, 1, 0), (s.FalsePrunes["language"], s.FalsePrunes["cloud"], s.FalsePrunes["role"]));
        Assert.Equal(1, s.AnyRuleFalsePrunes);
        var text = EvalReport.Render(s);
        Assert.Contains("cloud: 1 false prunes of 2 keep cases", text);
        Assert.Contains("any rule: 1 false prunes of 2 keep cases", text);
    }

    [Fact]
    public void Rule_never_evaluated_prints_not_evaluated()
    {
        var s = Summarize(
            (Case("k1", "keep"), Out("k1", "kept", evaluated: ["role", "language"])),
            (Case("r1", "remove"), Out("r1", "pruned", "language", evaluated: ["role", "language"])));
        var text = EvalReport.Render(s);
        Assert.Contains("language: 0 false prunes of 1 keep cases", text);
        Assert.Contains("role: 0 false prunes of 1 keep cases", text);
        Assert.Contains("\ncloud: not evaluated\n", text);
        Assert.Contains("\nsalary: not evaluated\n", text);
        Assert.DoesNotContain("cloud: 0 false prunes", text);
    }

    [Fact]
    public void Rule_n_counts_only_cases_it_was_evaluated_on()
    {
        var s = Summarize(
            (Case("k1", "keep"), Out("k1", "kept", evaluated: ["role", "language", "location"])),
            (Case("k2", "keep"), Out("k2", "kept", evaluated: ["role", "language"])),
            (Case("k3", "keep"), Out("k3", "pruned", "role", evaluated: ["role"])));
        Assert.Equal(3, s.KeepChecked);
        Assert.Equal((3, 2, 1), (s.KeepCheckedByRule["role"], s.KeepCheckedByRule["language"], s.KeepCheckedByRule["location"]));
        var text = EvalReport.Render(s);
        Assert.Contains("location: 0 false prunes of 1 keep cases", text);
        Assert.Contains("language: 0 false prunes of 2 keep cases", text);
        Assert.Contains("role: 1 false prunes of 3 keep cases", text);
    }

    private static EvalSummary Summarize(params (EvalCase Case, EvalOutcome Outcome)[] rows) =>
        EvalReport.Summarize([.. rows.Select(r => r.Case)], [.. rows.Select(r => r.Outcome)], 0.0123m);

    [Fact]
    public void False_prune_counted_per_rule()
    {
        var s = Summarize(
            (Case("k1", "keep"), Out("k1", "pruned", "language")),
            (Case("k2", "keep"), Out("k2", "kept")),
            (Case("k3", "keep"), Out("k3", "pruned", "cloud")),
            (Case("k4", "keep"), Out("k4", "kept")));
        Assert.Equal((1, 4), (s.FalsePrunes["language"], s.KeepChecked));
        Assert.Equal(1, s.FalsePrunes["cloud"]);
        Assert.Equal(0, s.FalsePrunes["role"]);
        Assert.Equal(2, s.AnyRuleFalsePrunes);
    }

    [Fact]
    public void Missed_prune_counted_by_expected_rule()
    {
        var s = Summarize(
            (Case("r1", "remove", "language"), Out("r1", "kept")),
            (Case("r2", "remove", "language"), Out("r2", "pruned", "language")),
            (Case("r3", "remove"), Out("r3", "kept")));
        Assert.Equal(2, s.MissedPrunes);
        Assert.Equal(1, s.MissedByRule["language"]);
        Assert.Equal(1, s.MissedByRule["(no rule given)"]);
    }

    [Fact]
    public void Not_checked_excluded_from_n()
    {
        var s = Summarize(
            (Case("k1", "keep"), Out("k1", "not checked")),
            (Case("k2", "keep"), Out("k2", "kept")));
        Assert.Equal((1, 1), (s.KeepChecked, s.NotChecked));
    }

    [Fact]
    public void Unsure_counts_as_kept()
    {
        var s = Summarize((Case("k1", "keep"), Out("k1", "kept", reason: "unsure: language")));
        Assert.Equal((1, 0), (s.KeepChecked, s.AnyRuleFalsePrunes));
        Assert.Contains("unsure: language", EvalReport.Render(s));
    }

    [Fact]
    public void Prefilter_removed_keep_case_is_counted()
    {
        var s = Summarize((Case("k1", "keep"), Out("k1", "kept", prefilter: "title")));
        Assert.Equal(1, s.PrefilterRemovedKeep);
        Assert.Contains("prefilter removed a keep case: 1", EvalReport.Render(s));
    }

    [Fact]
    public void Rate_line_format()
    {
        var s = Summarize(
            (Case("k1", "keep"), Out("k1", "pruned", "language")),
            (Case("k2", "keep"), Out("k2", "kept")));
        var text = EvalReport.Render(s);
        Assert.Contains("language: 1 false prunes of 2 keep cases (50.0%, 95% CI 9.5% to 90.5%)", text);
        Assert.Contains("role: 0 false prunes of 2 keep cases (0.0%, 95% CI 0.0% to 65.8%)", text);
        Assert.Contains("any rule: 1 false prunes of 2 keep cases (50.0%, 95% CI 9.5% to 90.5%)", text);
        Assert.Contains("spent: $0.0123", text);
        var none = EvalReport.Render(Summarize((Case("r1", "remove"), Out("r1", "pruned", "role"))));
        Assert.Contains("language: 0 false prunes of 0 keep cases (no data)", none);
    }

    [Fact]
    public void Case_table_lists_each_case_with_mismatch()
    {
        var text = EvalReport.Render(Summarize(
            (Case("k1", "keep"), Out("k1", "pruned", "language", "requires Fortran")),
            (Case("r1", "remove", "cloud"), Out("r1", "pruned", "cloud"))));
        Assert.Contains("| id | source | expected | expected rule | outcome | pruned by | reason | quote | prefilter | answers | mismatch |", text);
        Assert.Contains("| k1 | synthetic | keep | - | pruned | language | requires Fortran | a quote | - | called | yes |", text);
        Assert.Contains("| r1 | synthetic | remove | cloud | pruned | cloud | - | a quote | - | called | no |", text);
    }

    [Fact]
    public void Render_has_no_em_dash()
    {
        var text = EvalReport.Render(Summarize((Case("k1", "keep"), Out("k1", "pruned", "language", "x — y"))));
        Assert.DoesNotContain("—", text);
    }
}
