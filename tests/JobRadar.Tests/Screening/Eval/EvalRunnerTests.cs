using JobRadar.Core.Ingest;
using JobRadar.Data.Entities;
using JobRadar.Screening;
using JobRadar.Screening.Eval;
using JobRadar.Tests.Data;
using JobRadar.Tests.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Screening.Eval;

/// <summary>The eval over linked jobs (screened through the live service with an explicit job set) and in memory, with a fake model.</summary>
public sealed class EvalRunnerTests : ScoredWorldBase, IClassFixture<SqlFixture>
{
    public EvalRunnerTests(SqlFixture db) : base(db)
    {
    }

    private static List<EvalCase> Sample() => EvalCase.Read(EvalFixtures.SampleLines());

    /// <summary>A job carrying the case's title, company, location and text, then one prefilter pass; returns the case linked to it.</summary>
    private async Task<EvalCase> LinkAsync(EvalCase c)
    {
        var job = await AddJobAsync(c.Fields.Location ?? "Remote, US", Workplace.Remote, title: c.Fields.Title, company: c.Fields.Company, text: c.Fields.Description);
        return c with { JobId = job };
    }

    private Task<EvalRunResult> RunAsync(IReadOnlyList<EvalCase> cases, FakeScreeningModel model, decimal maxUsd = 1m, ScreeningOptions? options = null) =>
        EvalRunner.RunAsync(Db.ConnectionString, cases, model, EvalFixtures.Profile(), options ?? EvalFixtures.Options(), maxUsd, null,
            TimeProvider.System, Ct, (_, _) => Task.CompletedTask);

    [Fact, Trait("Category", "Integration")]
    public async Task Dry_run_prices_linked_case_from_stored_text()
    {
        // The stored description is long; one label line carries a short text, the other the stored text itself.
        var stored = "Case syn-01.\nResponsibilities:\n" + string.Concat(Enumerable.Repeat("You will build services in Python and review code. ", 400));
        var c = Sample()[0];
        var job = await AddJobAsync(c.Fields.Location ?? "Remote, US", Workplace.Remote, title: c.Fields.Title, company: c.Fields.Company, text: stored);
        var shortLine = c with { JobId = job, Fields = c.Fields with { Description = "Case syn-01. Short." } };
        var fullLine = c with { JobId = job, Fields = c.Fields with { Description = stored } };

        var fromShort = await EvalRunner.PriceAsync(Db.ConnectionString, [shortLine], EvalFixtures.Profile(), EvalFixtures.Options(), null, Ct);
        var fromFull = await EvalRunner.PriceAsync(Db.ConnectionString, [fullLine], EvalFixtures.Profile(), EvalFixtures.Options(), null, Ct);

        Assert.Equal(1, fromShort.Linked);
        Assert.True(fromFull.AtMost > 0m);
        Assert.Equal(fromFull.AtMost, fromShort.AtMost);
    }

    private async Task<int> RowsAsync()
    {
        await using var db = Db.NewContext();
        return await db.Screenings.CountAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Linked_and_in_memory_paths_agree_on_every_fixture_case()
    {
        var linked = new List<EvalCase>();
        foreach (var c in Sample()) linked.Add(await LinkAsync(c));
        await RunAsync(EvalFixtures.Profile(), Now);

        var db = await RunAsync(linked, EvalFixtures.Model());
        var memory = await RunAsync(Sample(), EvalFixtures.Model());

        foreach (var c in Sample())
        {
            var a = db.Outcomes.Single(o => o.CaseId == c.Id);
            var b = memory.Outcomes.Single(o => o.CaseId == c.Id);
            Assert.True((a.Outcome, a.PrunedBy, a.Reason) == (b.Outcome, b.PrunedBy, b.Reason),
                $"{c.Id}: linked {a.Outcome}/{a.PrunedBy}/{a.Reason}, in memory {b.Outcome}/{b.PrunedBy}/{b.Reason}");
            Assert.Equal(EvalFixtures.Expected[c.Id], (a.Outcome, a.PrunedBy));
            Assert.Equal(a.Quote, b.Quote);
        }
        Assert.All(db.Outcomes, o => Assert.Equal("called", o.AnswerSource));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Linked_case_with_stored_answers_makes_no_call()
    {
        var c = await LinkAsync(Sample().Single(x => x.Id == "syn-04"));
        await RunAsync(EvalFixtures.Profile(), Now);
        await RunAsync([c], EvalFixtures.Model());
        var rows = await RowsAsync();

        var model = EvalFixtures.Model();
        var again = await RunAsync([c], model);

        Assert.Empty(model.Requests);
        Assert.Equal(rows, await RowsAsync());
        var o = Assert.Single(again.Outcomes);
        Assert.Equal(("pruned", "language", "stored"), (o.Outcome, o.PrunedBy, o.AnswerSource));
        Assert.Equal(0m, again.SpentUsd);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Linked_case_screens_only_missing_rows()
    {
        var c = await LinkAsync(Sample().Single(x => x.Id == "syn-01"));
        await RunAsync(EvalFixtures.Profile(), Now);
        var first = EvalFixtures.Model();
        await new ScreeningService(Db.ConnectionString, first, EvalFixtures.Options(), TimeProvider.System, (_, _) => Task.CompletedTask)
            .RunAsync(EvalFixtures.Profile(), null, new ScreeningLimits(1m, null, ScreeningPasses.Role, OnlyJobs: [c.JobId!.Value]), Ct);
        Assert.Equal([ScreeningKinds.Role], first.Requests.Select(r => r.Kind));

        var model = EvalFixtures.Model();
        var r = await RunAsync([c], model);

        Assert.Equal([ScreeningKinds.ScreenA, ScreeningKinds.ScreenB], model.Requests.Select(q => q.Kind).Order(StringComparer.Ordinal));
        Assert.Equal(("kept", "mixed"), (r.Outcomes[0].Outcome, r.Outcomes[0].AnswerSource));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Linked_prefilter_removed_keep_case_reports_prefilter_reason()
    {
        var c = await LinkAsync(Sample().Single(x => x.Id == "syn-02"));
        await RunAsync(EvalFixtures.Profile(), Now);
        await ExecAsync($"UPDATE Verdicts SET PrefilterRemovedBy = 'title', PrefilterReason = 'title', State = 'removed', RemovedBy = 'title', RemovedReason = 'title' WHERE JobId = {c.JobId}");

        var r = await RunAsync([c], EvalFixtures.Model());

        var o = Assert.Single(r.Outcomes);
        Assert.Equal(("kept", "title"), (o.Outcome, o.PrefilterRemovedBy));
        var summary = EvalReport.Summarize([c], r.Outcomes, r.SpentUsd);
        Assert.Equal(1, summary.PrefilterRemovedKeep);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Closed_linked_job_falls_back_to_line_text()
    {
        var c = await LinkAsync(Sample().Single(x => x.Id == "syn-04"));
        await RunAsync(EvalFixtures.Profile(), Now);
        await ExecAsync($"UPDATE Jobs SET Status = 'closed' WHERE Id = {c.JobId}");

        var r = await RunAsync([c], EvalFixtures.Model());

        var o = Assert.Single(r.Outcomes);
        Assert.Equal(("pruned", "language", "called"), (o.Outcome, o.PrunedBy, o.AnswerSource));
        Assert.Contains(r.Notes, n => n.Contains("syn-04", StringComparison.Ordinal) && n.Contains("line's own text", StringComparison.Ordinal));
        Assert.Equal(0, await RowsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task One_cap_covers_both_paths()
    {
        var linked = await LinkAsync(Sample().Single(x => x.Id == "syn-01"));
        var memory = Sample().Single(x => x.Id == "syn-02");
        await RunAsync(EvalFixtures.Profile(), Now);

        var none = await RunAsync([linked, memory], EvalFixtures.Model(), maxUsd: 0m);
        Assert.All(none.Outcomes, o => Assert.Equal("not checked", o.Outcome));
        Assert.Equal(0m, none.SpentUsd);

        var model = EvalFixtures.Model();
        var r = await RunAsync([linked, memory], model, maxUsd: 1m);
        Assert.All(r.Outcomes, o => Assert.Equal("kept", o.Outcome));
        Assert.Equal(model.Requests.Count * FakeScreeningModel.Ok("{}").CostUsd, r.SpentUsd);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Budget_limits_both_paths()
    {
        // The day's budget bounds the linked part and the in-memory part alike.
        var linked = await LinkAsync(Sample().Single(x => x.Id == "syn-01"));
        var memory = Sample().Single(x => x.Id == "syn-02");
        await RunAsync(EvalFixtures.Profile(), Now);
        var options = EvalFixtures.Options();
        options.DailyBudgetUsd = 0m;
        var model = EvalFixtures.Model();

        var r = await RunAsync([linked, memory], model, options: options);

        Assert.All(r.Outcomes, o => Assert.Equal("not checked", o.Outcome));
        Assert.Empty(model.Requests);
        Assert.Equal(0, await RowsAsync());
    }

    private async Task<decimal> SpentTodayAsync()
    {
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        return await SpendBudget.SpentAsync(conn, SpendBudget.RunDayStart(DateTimeOffset.UtcNow), Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task In_memory_calls_count_against_the_budget()
    {
        var before = await SpentTodayAsync();

        var r = await RunAsync([Sample().Single(x => x.Id == "syn-02")], EvalFixtures.Model());

        Assert.True(r.SpentUsd > 0m);
        var after = await SpentTodayAsync();
        Assert.Equal(before + r.SpentUsd, after);

        // With the day's budget exactly spent, the next in-memory eval makes no call.
        var options = EvalFixtures.Options();
        options.DailyBudgetUsd = after;
        var model = EvalFixtures.Model();
        var again = await RunAsync([Sample().Single(x => x.Id == "syn-01")], model, options: options);
        Assert.Empty(model.Requests);
        Assert.Equal("not checked", Assert.Single(again.Outcomes).Outcome);
        Assert.Equal(after, await SpentTodayAsync());
    }
}
