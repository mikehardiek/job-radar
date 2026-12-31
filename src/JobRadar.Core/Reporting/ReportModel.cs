using System.Globalization;

namespace JobRadar.Core.Reporting;

/// <summary>Everything the markdown report shows, read from the database. <see cref="Ranked"/> holds at most the top rows.</summary>
public sealed record ReportModel(
    ReportRun Run,
    ReportCounts Counts,
    IReadOnlyList<RankedJob> Ranked,
    int RankedTotal,
    IReadOnlyList<AiRemoval> Removals,
    IReadOnlyList<AiRemoval> AgencyRemovals,
    ReportSpend Spend,
    IReadOnlyList<AuditRate> Audit);

/// <summary>The run the report is about.</summary>
public sealed record ReportRun(long Id, string State, DateTimeOffset StartedAt, DateTimeOffset? SnapshotGeneratedAt);

/// <summary>
/// The run's counts per stage, from its CountsJson (the last prefilter entry present), plus the current verdicts' tallies.
/// <see cref="Calls"/> holds the screening counts by their CountsJson names; <see cref="RuleOutcomes"/> the count of each
/// outcome kind (camel case) per rule.
/// </summary>
public sealed record ReportCounts(
    int OpenJobs,
    IReadOnlyDictionary<string, int> PrefilterRemovedBy,
    IReadOnlyDictionary<string, int> Calls,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> RuleOutcomes,
    int StillChecking,
    int NotScreened);

/// <summary>One row of the ranked list. <see cref="State"/> is <c>kept</c>, <c>flagged</c> or <c>still checking a rule</c>.</summary>
public sealed record RankedJob(
    int Position,
    int Score,
    string Title,
    string Company,
    string? Location,
    int? AgeDays,
    string State,
    IReadOnlyList<string> KeyFacts,
    IReadOnlyList<string> Flags,
    IReadOnlyList<string> ScoreReasons,
    string Url);

/// <summary>A job the AI removed: the rule (or <c>role</c>), its reason and the quote that decided it (empty when none).</summary>
public sealed record AiRemoval(string RemovedBy, string Title, string Company, string Reason, string Quote, string Url);

/// <summary>The daily and monthly budgets the report shows spend against (the <c>Screening</c> settings).</summary>
public sealed record ReportBudget(decimal DailyUsd, decimal MonthlyUsd);

/// <summary>Money spent on model calls: by the run, since the run day's start and since the month's start, against the budget.</summary>
public sealed record ReportSpend(decimal RunUsd, decimal TodayUsd, decimal MonthUsd, decimal DailyBudgetUsd, decimal MonthlyBudgetUsd);

/// <summary>
/// The prefilter audit's rate for one reason: <see cref="Wrong"/> of <see cref="Audited"/> (the confirmed plus wrong
/// jobs), with a 95% interval; <see cref="CannotTell"/> is counted beside it. NaN values mean no data.
/// </summary>
public sealed record AuditRate(string Reason, int Audited, int Wrong, int CannotTell, double Rate, double Low, double High, bool CheckThisStep)
{
    /// <summary><c>&lt;reason&gt;: &lt;wrong&gt; wrong of &lt;n&gt; (&lt;rate&gt;%, 95% CI &lt;low&gt;% to &lt;high&gt;%), &lt;c&gt; cannot tell</c>.</summary>
    public string Line()
    {
        var rate = double.IsNaN(Rate)
            ? "no data"
            : string.Create(CultureInfo.InvariantCulture, $"{Rate * 100:F1}%, 95% CI {Low * 100:F1}% to {High * 100:F1}%");
        var line = string.Create(CultureInfo.InvariantCulture, $"{Reason}: {Wrong} wrong of {Audited} ({rate}), {CannotTell} cannot tell");
        return CheckThisStep ? line + ", check this step" : line;
    }
}
