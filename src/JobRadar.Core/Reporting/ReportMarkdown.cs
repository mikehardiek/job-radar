using System.Globalization;
using System.Text;
using JobRadar.Core.Screening;

namespace JobRadar.Core.Reporting;

/// <summary>Renders the report model as markdown (pure: the same model always gives the same text, with no clock read).</summary>
public static class ReportMarkdown
{
    private const string None = "None.";

    /// <summary>The screening counts shown, in order, with their words.</summary>
    private static readonly (string Key, string Words)[] CallWords =
    [
        ("roleCalls", "role checks"), ("verifyCalls", "second checks"), ("factCalls", "fact reads"), ("ruleCalls", "rule checks"),
        ("failedCalls", "failed"), ("leftForCap", "left for the cap"),
    ];

    /// <summary>The rule outcome kinds shown, in order, with their words.</summary>
    private static readonly (string Key, string Words)[] OutcomeWords =
    [
        ("removed", "removed"), ("wouldRemove", "would remove"), ("unsure", "unsure"), ("pending", "pending"),
        ("needsReread", "need a re-read"), ("kept", "kept"),
    ];

    public static string Render(ReportModel m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var sb = new StringBuilder();
        void Line(string s = "") => sb.Append(s).Append('\n');

        Line("# Job Radar report");
        Line();
        var snapshot = m.Run.SnapshotGeneratedAt is { } at ? $", snapshot {Time(at)}" : "";
        Line($"Run {m.Run.Id} ({m.Run.State}), started {Time(m.Run.StartedAt)}{snapshot}.");
        Line();

        Line("## Counts");
        Line();
        var c = m.Counts;
        Line(Inv($"- Open jobs: {c.OpenJobs}"));
        var removedTotal = c.PrefilterRemovedBy.Values.Sum();
        var removedParts = c.PrefilterRemovedBy.Where(kv => kv.Value > 0).OrderBy(kv => PrefilterOrder(kv.Key)).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => Inv($"{kv.Key} {kv.Value}")).ToList();
        Line(Inv($"- Removed by the prefilter: {removedTotal}") + (removedParts.Count > 0 ? $" ({string.Join(", ", removedParts)})" : ""));
        Line("- AI calls this run: " + string.Join(", ", CallWords.Select(w => Inv($"{c.Calls.GetValueOrDefault(w.Key)} {w.Words}"))));
        var rules = c.RuleOutcomes.OrderBy(kv => RuleOrder(kv.Key)).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => (Rule: kv.Key, Parts: OutcomeWords.Where(w => kv.Value.GetValueOrDefault(w.Key) > 0)
                .Select(w => Inv($"{kv.Value[w.Key]} {w.Words}")).ToList()))
            .Where(r => r.Parts.Count > 0).Select(r => $"{r.Rule} {string.Join(", ", r.Parts)}").ToList();
        Line("- Rule outcomes: " + (rules.Count > 0 ? string.Join("; ", rules) : "none"));
        var aiRemoved = m.Removals.Count + m.AgencyRemovals.Count;
        Line(Inv($"- Ranked: {m.RankedTotal}; still checking the role: {c.StillChecking}; not screened: {c.NotScreened}; ")
             + Inv($"removed by AI: {aiRemoved} ({m.AgencyRemovals.Count} on agency postings)"));
        var s = m.Spend;
        Line(Inv($"- Spend: ${s.RunUsd:F4} this run, ${s.TodayUsd:F4} today of the ${s.DailyBudgetUsd:F2} daily budget, ")
             + Inv($"${s.MonthUsd:F4} this month of the ${s.MonthlyBudgetUsd:F2} monthly budget"));
        Line();

        Line("## Ranked jobs");
        Line();
        if (m.Ranked.Count == 0) Line(None);
        else
        {
            if (m.Ranked.Count < m.RankedTotal) { Line(Inv($"Showing the top {m.Ranked.Count} of {m.RankedTotal}.")); Line(); }
            Line("| # | Score | Job | Company | Location | Age | State | Key facts | Flags | Why |");
            Line("|---|---|---|---|---|---|---|---|---|---|");
            foreach (var j in m.Ranked)
            {
                var age = j.AgeDays is { } d ? Inv($"{d} {(d == 1 ? "day" : "days")}") : "unknown";
                Line(Row(Inv($"{j.Position}"), Inv($"{j.Score}"), Link(j.Title, j.Url), Cell(j.Company), Cell(j.Location ?? ""), age,
                    Cell(j.State), Cell(string.Join("; ", j.KeyFacts)), Cell(string.Join("; ", j.Flags)), Cell(string.Join("; ", j.ScoreReasons))));
            }
        }
        Line();

        Line("## Removed by AI");
        Line();
        Removals(m.Removals, Line);
        Line();

        Line("## Removed on agency postings (lower confidence)");
        Line();
        Removals(m.AgencyRemovals, Line);
        Line();

        Line("## Prefilter audit");
        Line();
        if (m.Audit.Count == 0) Line(None);
        else foreach (var a in m.Audit) Line("- " + a.Line());
        return sb.ToString();
    }

    private static void Removals(IReadOnlyList<AiRemoval> removals, Action<string> line)
    {
        if (removals.Count == 0) { line(None); return; }
        var first = true;
        foreach (var group in removals.GroupBy(r => r.RemovedBy, StringComparer.Ordinal)
                     .OrderBy(g => RuleOrder(g.Key)).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            if (!first) line("");
            first = false;
            line($"### {group.Key}");
            line("");
            line("| Job | Company | Reason | Quote |");
            line("|---|---|---|---|");
            foreach (var r in group)
            {
                var quote = string.IsNullOrWhiteSpace(r.Quote) ? "(no quote)" : "\"" + Cell(r.Quote) + "\"";
                line(Row(Link(r.Title, r.Url), Cell(r.Company), Cell(r.Reason), quote));
            }
        }
    }

    /// <summary><c>role</c> first, then the prune rules in rule order; an unknown name after them.</summary>
    private static int RuleOrder(string rule)
    {
        if (rule == "role") return -1;
        for (var i = 0; i < PruneRules.All.Count; i++)
        {
            if (string.Equals(PruneRules.All[i], rule, StringComparison.Ordinal)) return i;
        }
        return int.MaxValue;
    }

    private static readonly string[] PrefilterReasons =
        ["ingest_filter", "title", "stale_posting", "location", "remote_signal", "remote_state", "dedupe", "decision", "salary", "unconfirmed_gone"];

    private static int PrefilterOrder(string reason)
    {
        var i = Array.IndexOf(PrefilterReasons, reason);
        return i < 0 ? int.MaxValue : i;
    }

    private static string Row(params string[] cells) => "| " + string.Join(" | ", cells) + " |";

    /// <summary>
    /// A table cell of third-party text: line breaks (and the spaces around them) folded to one space, then a backslash and a
    /// pipe escaped (the backslash first, so a trailing backslash cannot unescape the pipe), and <c>&amp;</c>, <c>&lt;</c>
    /// and <c>&gt;</c> written as HTML entities, so posting text can never open a tag in a rendered report; <c>[ ] ! ( )</c>
    /// and backticks are backslash-escaped, so it can never form a link, an image or a code span.
    /// </summary>
    private static string Cell(string text)
    {
        var folded = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n')
            {
                pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                while (folded.Length > 0 && folded[^1] == ' ') folded.Length--;
                folded.Append(' ');
                pendingSpace = false;
                if (ch == ' ') continue;
            }
            folded.Append(ch);
        }
        var sb = new StringBuilder(folded.Length);
        foreach (var ch in folded.ToString().Trim())
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '|': sb.Append(@"\|"); break;
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '[' or ']' or '!' or '(' or ')' or '`': sb.Append('\\').Append(ch); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// A markdown link when <paramref name="url"/> is an absolute http or https URL, else the title as plain text. The link
    /// text is a <see cref="Cell"/>; the target has spaces, parentheses, angle brackets, quotes,
    /// backslashes and pipes percent-encoded.
    /// </summary>
    private static string Link(string title, string url)
    {
        var text = Cell(title);
        var trimmed = url.Trim();
        if (trimmed.Any(char.IsControl)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return text;
        var target = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            target.Append(ch switch
            {
                ' ' => "%20", '(' => "%28", ')' => "%29", '<' => "%3C", '>' => "%3E", '"' => "%22", '\\' => "%5C", '|' => "%7C",
                _ => ch.ToString(),
            });
        }
        return $"[{text}]({target})";
    }

    private static string Time(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
