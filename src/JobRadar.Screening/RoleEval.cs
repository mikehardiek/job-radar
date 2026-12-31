using System.Globalization;
using System.Text;
using System.Text.Json;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;

namespace JobRadar.Screening;

/// <summary>One labeled posting of the eval file.</summary>
public sealed record RoleEvalCase(string Id, string Title, string Company, string? Location, string Description, string Expected);

/// <summary>One case's result. <see cref="Outcome"/> is <c>pass</c>, <c>flagged unsure</c>, <c>removed</c> or <c>not checked</c>.</summary>
public sealed record RoleEvalRow(
    string Id, string? Family, bool? QuoteVerified, string? VerifierAnswer, string Outcome, string Expected, bool Mismatch);

public sealed record RoleEvalReport(IReadOnlyList<RoleEvalRow> Rows, int FalseRemovals, int MissedRemovals, int NotChecked, decimal SpentUsd);

/// <summary>
/// Runs labeled postings through the same role check and second check as the screening service, with no database. The
/// outcome is decided as if live. A case whose call fails, gives an invalid answer or is left by the cap is not checked.
/// </summary>
public static class RoleEval
{
    public const string Keep = "keep";
    public const string Remove = "remove";
    private const string Removed = "removed";
    private const string NotChecked = "not checked";

    /// <summary>Reads JSON lines (blank lines skipped); throws <see cref="FormatException"/> naming the line on a bad one.</summary>
    public static List<RoleEvalCase> ReadCases(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var cases = new List<RoleEvalCase>();
        var n = 0;
        foreach (var line in lines)
        {
            n++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string Req(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
                    ? s : throw new FormatException($"'{name}' must be a non-empty string");
                var location = root.TryGetProperty("location", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                var expected = Req("expected");
                if (expected is not (Keep or Remove)) throw new FormatException("'expected' must be \"keep\" or \"remove\"");
                cases.Add(new(Req("id"), Req("title"), Req("company"), location, Req("description"), expected));
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
            {
                throw new FormatException($"line {n}: {e.Message}");
            }
        }
        return cases;
    }

    /// <param name="delay">The wait before a retry; null uses <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    public static async Task<RoleEvalReport> RunAsync(
        IEnumerable<RoleEvalCase> cases, IScreeningModel model, RoleSettings roles, ScreeningOptions options, SpendCap cap, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);
        if (!ModelPricing.TryGet(options.Model, out var prices)) throw new ArgumentException(ModelPricing.UnpricedMessage(options.Model), nameof(options));
        var rows = new List<RoleEvalRow>();
        var run = new EvalRun(model, prices, options, cap, delay ?? Task.Delay);
        foreach (var c in cases) rows.Add(await RunOneAsync(c, run, roles, ct));
        return new(rows,
            rows.Count(r => r.Expected == Keep && r.Outcome == Removed),
            rows.Count(r => r.Expected == Remove && r.Outcome is not (Removed or NotChecked)),
            rows.Count(r => r.Outcome == NotChecked),
            cap.Spent);
    }

    /// <summary>One eval run's calls, and whether any of them has returned an answer, as the service tracks it.</summary>
    private sealed class EvalRun(IScreeningModel model, ModelPrices prices, ScreeningOptions options, SpendCap cap,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        public bool HasAnswered { get; private set; }

        public ScreeningOptions Options => options;

        /// <summary>The call and its classification, or null when the cap refused it.</summary>
        public async Task<(ModelResult Result, ScreeningClassification Class)?> CallAsync(
            ModelRequest request, Func<string, bool> parses, CancellationToken ct)
        {
            if (await CappedCall.TryAsync(model, prices, request, cap, options.TransportRetries, delay, ct) is not { } result) return null;
            if (ScreeningClassifier.IsAnswer(result)) HasAnswered = true;
            return (result, ScreeningClassifier.Classify(result, parses, HasAnswered));
        }
    }

    private static async Task<RoleEvalRow> RunOneAsync(RoleEvalCase c, EvalRun run, RoleSettings roles, CancellationToken ct)
    {
        var fields = new PostingFields(c.Title, c.Company, c.Location, [], [], null, null, null, null, null, null, null, c.Description);
        var evidence = ScreeningRequests.Evidence(fields);
        RoleEvalRow Unchecked(string? family) => new(c.Id, family, null, null, NotChecked, c.Expected, Mismatch: false);

        var roleCall = await run.CallAsync(ScreeningRequests.Role(fields, run.Options), t => RoleAnswer.TryParse(t, out _), ct);
        if (roleCall is not { } rc || rc.Class.State != ScreeningStates.Ok) return Unchecked(null);
        RoleAnswer.TryParse(rc.Result.Text!, out var role);
        var roleQuoteOk = QuoteCheck.Verifies(role!.Quote, evidence);

        // The role answer is in hand here (a failed role call returned above), so the role check is never exhausted.
        var decision = RoleDecision.Decide(role, roleQuoteOk, false, null, false, false, roles, live: true);
        RoleVerifierAnswer? verifier = null;
        var verifierQuoteOk = false;
        if (decision.Kind == RoleOutcomeKind.NeedsVerifier)
        {
            var verifyCall = await run.CallAsync(ScreeningRequests.Verify(fields, run.Options), t => RoleVerifierAnswer.TryParse(t, out _), ct);
            if (verifyCall is not { } vc || vc.Class.State != ScreeningStates.Ok) return Unchecked(role.Family);
            RoleVerifierAnswer.TryParse(vc.Result.Text!, out verifier);
            verifierQuoteOk = QuoteCheck.Verifies(verifier!.Quote, evidence);
            decision = RoleDecision.Decide(role, roleQuoteOk, false, verifier, verifierQuoteOk, false, roles, live: true);
        }

        var outcome = decision.Kind switch
        {
            RoleOutcomeKind.Removed => Removed,
            RoleOutcomeKind.Pass => "pass",
            _ => "flagged unsure",
        };
        var mismatch = (c.Expected == Keep) == (outcome == Removed);
        return new(c.Id, role.Family, roleQuoteOk, verifier?.MostlyWritesCode, outcome, c.Expected, mismatch);
    }

    /// <summary>The rows as a markdown table, then the summary line.</summary>
    public static string Render(RoleEvalReport r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var sb = new StringBuilder();
        sb.AppendLine("| id | family | quote verified | second check | outcome | expected | mismatch |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
        foreach (var row in r.Rows)
        {
            var quote = row.QuoteVerified is { } q ? (q ? "yes" : "no") : "-";
            sb.AppendLine($"| {Cell(row.Id)} | {row.Family ?? "-"} | {quote} | {row.VerifierAnswer ?? "-"} | {row.Outcome} | {row.Expected} | {(row.Mismatch ? "yes" : "no")} |");
        }
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"false removals: {r.FalseRemovals}, missed removals: {r.MissedRemovals}, not checked: {r.NotChecked}, ${r.SpentUsd:F4}"));
        return sb.ToString();
    }

    private static string Cell(string s) => s.Replace("|", "\\|", StringComparison.Ordinal).Replace('\n', ' ');
}
