using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using JobRadar.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>The screening, prefilter and recheck steps a run calls under its lock.</summary>
public sealed class IngestRunStepTests : IngestRunTestBase
{
    [Fact, Trait("Category", "Integration")]
    public async Task Screening_step_runs_under_the_lock()
    {
        using var w = await WorldAsync();
        var calls = new List<long>();
        var lockFree = true;
        ScreeningStep step = async (runId, profile, ct) =>
        {
            calls.Add(runId);
            await using var other = await RunLock.TryAcquireAsync(w.ConnectionString, ct);
            lockFree = other is not null;
            return new Dictionary<string, object> { ["roleCalls"] = 3 };
        };
        w.Publish(BaseSnapshot());
        w.Clock.Now = SnapA.AddHours(1);

        var outcome = await w.NewRun(screening: step).ExecuteAsync(new RunRequest(Ok), Ct);

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        Assert.Equal([outcome.RunId!.Value], calls);
        Assert.False(lockFree, "the screening step ran without the run lock");
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        using (var counts = JsonDocument.Parse(run.CountsJson!))
        {
            var root = counts.RootElement;
            Assert.Equal(3, root.GetProperty("screening").GetProperty("roleCalls").GetInt32());
            var after = root.GetProperty("prefilterAfterScreening");
            Assert.Equal(0, after.GetProperty("overridesUpdated").GetInt32());
            Assert.True(after.GetProperty("roleOutcomes").TryGetProperty("needsRoleCheck", out _));
            Assert.True(after.GetProperty("factOutcomes").TryGetProperty("partlyRead", out _));
            var language = after.GetProperty("ruleOutcomes").GetProperty("language");
            Assert.Equal(["kept", "needsReread", "pending", "removed", "unsure", "wouldRemove"], language.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal(0, language.GetProperty("removed").GetInt32());
            Assert.True(after.GetProperty("ruleOutcomes").TryGetProperty("seniority", out _));
            Assert.True(after.GetProperty("ruleOutcomes").TryGetProperty("location", out _));
            Assert.True(after.GetProperty("ruleOutcomes").TryGetProperty("salary", out _));
            Assert.True(root.GetProperty("prefilter").TryGetProperty("roleOutcomes", out _));
            Assert.True(root.GetProperty("prefilter").TryGetProperty("overridesUpdated", out _));
            Assert.False(root.TryGetProperty("screeningError", out _));
        }

        // A prefilter-only pass on the processed snapshot does not screen.
        var again = await w.NewRun(screening: step).ExecuteAsync(new RunRequest(Ok), Ct);
        Assert.Equal(RunValues.StateAlreadyProcessed, again.State);
        Assert.Single(calls);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screening_step_failure_keeps_run_state()
    {
        using var w = await WorldAsync();
        ScreeningStep step = (_, _, _) => throw new InvalidOperationException("screening exploded");
        w.Publish(BaseSnapshot());
        w.Clock.Now = SnapA.AddHours(1);

        var outcome = await w.NewRun(screening: step).ExecuteAsync(new RunRequest(Ok), Ct);

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        using var counts = JsonDocument.Parse(run.CountsJson!);
        Assert.Contains("screening exploded", outcome.ScreeningError);
        Assert.Contains("screening exploded", counts.RootElement.GetProperty("screeningError").GetString());
        Assert.Equal(6, counts.RootElement.GetProperty(GuardService.UsEngCountKey).GetInt32());
        Assert.Equal(VerdictValues.StateNotScreened, (await VerdictAsync(w, "g1")).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_and_prefilter_step_failure_commits_the_pass_and_exits_2()
    {
        using var w = await WorldAsync();
        Assert.Equal(0, (await RunOnAsync(w, BaseSnapshot())).ExitCode);
        ScreeningStep step = (_, _, _) => throw new InvalidOperationException("screening exploded");

        var outcome = await w.NewRun().ScreenAndPrefilterAsync(step, Ct);

        Assert.Equal((IngestRun.ExitUnexpected, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        Assert.Contains("screening exploded", outcome.ScreeningError);
        Assert.StartsWith("role outcomes: ", outcome.Message);
        Assert.Contains("; fact outcomes: 0 read, 0 partly read, 0 not read (flagged), ", outcome.Message);
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        using (var counts = JsonDocument.Parse(run.CountsJson!))
        {
            Assert.Contains("screening exploded", counts.RootElement.GetProperty("screeningError").GetString());
            Assert.True(counts.RootElement.TryGetProperty("prefilterAfterScreening", out _));
        }

        var apply = await w.NewRun().ScreenAndPrefilterAsync(null, Ct);
        Assert.Equal((0, (string?)null), (apply.ExitCode, apply.ScreeningError));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_step_runs_under_the_lock_before_each_prefilter_pass()
    {
        using var w = await WorldAsync();
        var calls = new List<string>();
        var problems = new List<string>();
        var recheck = w.ProbingRecheck(calls, problems);
        ScreeningStep step = (_, _, _) =>
        {
            calls.Add("screening");
            return Task.FromResult<IReadOnlyDictionary<string, object>>(new Dictionary<string, object>());
        };
        w.Publish(BaseSnapshot());
        w.Clock.Now = SnapA.AddHours(1);

        // A new snapshot: stage B, then the pass after the screening step.
        Assert.Equal(0, (await w.NewRun(screening: step, recheck: recheck).ExecuteAsync(new RunRequest(Ok), Ct)).ExitCode);
        Assert.Equal(["recheck", "screening", "recheck"], calls);

        // An already processed snapshot: the prefilter-only pass.
        Assert.Equal(RunValues.StateAlreadyProcessed, (await w.NewRun(recheck: recheck).ExecuteAsync(new RunRequest(Ok), Ct)).State);
        Assert.Equal(4, calls.Count);

        // screen apply (no step) and screen role (a step): the recheck runs before the pass, after the step.
        Assert.Equal(0, (await w.NewRun(recheck: recheck).ScreenAndPrefilterAsync(null, Ct)).ExitCode);
        Assert.Equal(0, (await w.NewRun(recheck: recheck).ScreenAndPrefilterAsync(step, Ct)).ExitCode);
        Assert.Equal(["recheck", "screening", "recheck", "recheck", "recheck", "screening", "recheck"], calls);
        Assert.Empty(problems);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_failure_after_a_paid_step_still_records_its_spend()
    {
        using var w = await WorldAsync();
        Assert.Equal(0, (await RunOnAsync(w, BaseSnapshot())).ExitCode);
        RecheckStep failing = (_, _) => throw new InvalidOperationException("recheck exploded");

        // A screen command: the command fails as before, and the step's counts are in the run row.
        var outcome = await w.NewRun(recheck: failing).ScreenAndPrefilterAsync(SpendingStep(), Ct);

        Assert.Equal((IngestRun.ExitUnexpected, RunValues.StateFailed), (outcome.ExitCode, outcome.State));
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateFailed, run.State);
        Assert.Contains("recheck exploded", run.Error);
        using (var counts = JsonDocument.Parse(run.CountsJson!))
        {
            Assert.Equal(0.25m, counts.RootElement.GetProperty("screening").GetProperty("spentUsd").GetDecimal());
            Assert.False(counts.RootElement.TryGetProperty("prefilterAfterScreening", out _));
        }

        // Inside run (stage B rechecks fine, the recheck after the screening fails): the run keeps its state, and both
        // the spend and the error are recorded.
        var calls = 0;
        RecheckStep failsAfterStageB = (_, _) => ++calls == 1 ? Task.FromResult(0) : throw new InvalidOperationException("recheck exploded");
        w.Publish(BaseSnapshot().With(Snap(1)));
        w.Clock.Now = Snap(1).AddHours(1);
        var screened = await w.NewRun(screening: SpendingStep(), recheck: failsAfterStageB).ExecuteAsync(new RunRequest(Ok), Ct);

        Assert.Equal((0, RunValues.StateSucceeded), (screened.ExitCode, screened.State));
        Assert.Contains("recheck exploded", screened.ScreeningError);
        using var runCounts = JsonDocument.Parse((await RunRowAsync(w, screened.RunId!.Value)).CountsJson!);
        Assert.Equal(0.25m, runCounts.RootElement.GetProperty("screening").GetProperty("spentUsd").GetDecimal());
        Assert.Contains("recheck exploded", runCounts.RootElement.GetProperty(IngestRun.ScreeningErrorKey).GetString());
    }
}
