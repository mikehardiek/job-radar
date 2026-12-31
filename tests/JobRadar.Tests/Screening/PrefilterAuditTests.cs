using JobRadar.Core.Ingest;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Screening;
using JobRadar.Tests.Data;
using JobRadar.Tests.Ingest;
using JobRadar.Tests.Screening.Eval;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Screening;

/// <summary>The prefilter audit sample, run and rates over LocalDB with a fake model.</summary>
public sealed class PrefilterAuditTests : ScoredWorldBase, IClassFixture<SqlFixture>
{
    public PrefilterAuditTests(SqlFixture db) : base(db)
    {
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM PrefilterAudits;");
    }

    /// <summary>A job with a verdict, written by hand, whose prefilter removal is <paramref name="reason"/>.</summary>
    private async Task<long> RemovedAsync(string reason, int postedDaysAgo = 2, string? text = null)
    {
        var job = await AddJobAsync(posted: Now.AddDays(-postedDaysAgo), text: text);
        await using var db = Db.NewContext();
        db.Verdicts.Add(new VerdictRow
        {
            JobId = job, State = VerdictValues.StateRemoved, PrefilterRemovedBy = reason, PrefilterReason = reason, RemovedBy = reason,
            RemovedReason = reason, PrefilterFlagsJson = "[]", UpdatedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
        return job;
    }

    private async Task<IReadOnlyList<(long JobId, string RemovedBy)>> SampleAsync(int size)
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        return await PrefilterAudit.SampleAsync(conn, size, Ct);
    }

    private async Task AuditRowAsync(long job, string reason, DateTimeOffset at)
    {
        await using var db = Db.NewContext();
        db.PrefilterAudits.Add(new PrefilterAuditRow { JobId = job, RemovedBy = reason, SampledAt = at });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<PrefilterAuditRow>> AuditRowsAsync()
    {
        await using var db = Db.NewContext();
        return await db.PrefilterAudits.AsNoTracking().OrderBy(a => a.Id).ToListAsync(Ct);
    }

    private async Task<IReadOnlyList<JobRadar.Core.Reporting.AuditRate>> RatesAsync(Profile profile, DateTimeOffset? now)
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        return await PrefilterAudit.RatesAsync(conn, profile, ScreeningInputs.Default, now, Ct);
    }

    private Task<AuditRunResult> AuditAsync(FakeScreeningModel model, int size = 10, decimal maxUsd = 1m, ScreeningOptions? options = null, long? runId = 9) =>
        PrefilterAudit.RunAsync(Db.ConnectionString, model, options ?? EvalFixtures.Options(), EvalFixtures.Profile(), runId, size, maxUsd,
            TimeProvider.System, Ct, (_, _) => Task.CompletedTask);

    // Long enough that the prefilter does not keep it as a short description.
    private static readonly string SoftwareText = "Case syn-01.\nResponsibilities:\nYou will build services in Python.\n"
        + string.Concat(Enumerable.Repeat("We ship small changes often and review each other's code. ", 40));

    // ---------------------------------------------------------------- sample

    [Fact, Trait("Category", "Integration")]
    public async Task Sample_round_robins_reasons_in_order()
    {
        var t1 = await RemovedAsync("title", 1);
        var t2 = await RemovedAsync("title", 2);
        var l1 = await RemovedAsync("location", 3);
        var rs1 = await RemovedAsync("remote_state", 4);
        var s1 = await RemovedAsync("salary", 5);
        await RemovedAsync("salary", 6);

        var sample = await SampleAsync(5);

        Assert.Equal([(t1, "title"), (l1, "location"), (rs1, "remote_state"), (s1, "salary"), (t2, "title")], sample);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sample_skips_unaudited_reasons()
    {
        foreach (var reason in new[] { "decision", "dedupe", "stale_posting", "ingest_filter", "unconfirmed_gone" }) await RemovedAsync(reason);
        var title = await RemovedAsync("title");
        Assert.Equal([(title, "title")], await SampleAsync(10));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sample_skips_already_audited_jobs()
    {
        var a = await RemovedAsync("title", 1);
        var b = await RemovedAsync("title", 2);
        await AuditRowAsync(a, "title", Now);
        Assert.Equal([(b, "title")], await SampleAsync(10));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sample_skips_jobs_without_text()
    {
        var a = await RemovedAsync("title", 1);
        var b = await RemovedAsync("title", 2);
        await ExecAsync($"UPDATE JobDescriptions SET FetchFailed = 1 WHERE JobId = {a}");
        Assert.Equal([(b, "title")], await SampleAsync(10));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sample_skips_jobs_kept_by_the_prefilter()
    {
        await AddJobAsync();
        await RunAsync(Shadow, Now);
        Assert.Empty(await SampleAsync(10));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sample_is_deterministic()
    {
        for (var i = 0; i < 4; i++) await RemovedAsync(i % 2 == 0 ? "title" : "salary", i);
        Assert.Equal(await SampleAsync(3), await SampleAsync(3));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sample_takes_newest_first_within_reason()
    {
        var old = await RemovedAsync("location", 9);
        var fresh = await RemovedAsync("location", 1);
        Assert.Equal([(fresh, "location"), (old, "location")], await SampleAsync(10));
    }

    // ---------------------------------------------------------------- run

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_screens_prefilter_removed_jobs_and_records_membership()
    {
        var job = await RemovedAsync("title", text: SoftwareText);
        var model = EvalFixtures.Model();

        var r = await AuditAsync(model);

        Assert.Equal((1, 1), (r.Sampled, r.ByReason["title"]));
        Assert.Equal(["role", "screen_a", "screen_b"], model.Requests.Select(EvalFixtures.KeyOf));
        var row = Assert.Single(await AuditRowsAsync());
        Assert.Equal((job, (long?)9, "title"), (row.JobId, row.RunId, row.RemovedBy));
        Assert.True(r.SpentUsd > 0);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_never_changes_a_verdict()
    {
        // A real prefilter removal (an onsite job abroad), audited, then the next pass: the removal still wins.
        var job = await AddJobAsync("Paris, France", Workplace.Onsite, text: SoftwareText);
        await RunAsync(Shadow, Now);
        var before = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateRemoved, before.State);
        Assert.Contains(before.PrefilterRemovedBy, PrefilterAudit.Reasons);

        await AuditAsync(EvalFixtures.Model());
        await RunAsync(EvalFixtures.Profile(), Now.AddHours(1));

        var after = await VerdictAsync(job);
        Assert.Equal((before.State, before.RemovedBy, before.RemovedReason, before.PrefilterRemovedBy, before.PrefilterReason),
            (after.State, after.RemovedBy, after.RemovedReason, after.PrefilterRemovedBy, after.PrefilterReason));
        Assert.Equal(VerdictValues.StateKept, after.OverrideState);   // the AI columns of the audited job may change
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_reuses_stored_rows()
    {
        var job = await RemovedAsync("title", text: SoftwareText);
        await new ScreeningService(Db.ConnectionString, EvalFixtures.Model(), EvalFixtures.Options(), TimeProvider.System, (_, _) => Task.CompletedTask)
            .RunAsync(EvalFixtures.Profile(), null, new ScreeningLimits(1m, null, ScreeningPasses.Role, OnlyJobs: [job]), Ct);
        var model = EvalFixtures.Model();

        await AuditAsync(model);

        Assert.Equal(["screen_a", "screen_b"], model.Requests.Select(EvalFixtures.KeyOf).Order(StringComparer.Ordinal));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_respects_its_cap_and_the_budget()
    {
        await RemovedAsync("title", 1, SoftwareText);
        var model = EvalFixtures.Model();
        var r = await AuditAsync(model, maxUsd: 0m);
        Assert.Empty(model.Requests);
        // A cap of zero draws nothing, so no job is recorded as audited without its calls.
        Assert.Equal(0, r.Sampled);
        Assert.Empty(await AuditRowsAsync());

        await RemovedAsync("title", 2, SoftwareText.Replace("syn-01", "syn-02", StringComparison.Ordinal));
        var options = EvalFixtures.Options();
        options.DailyBudgetUsd = 0m;
        var budgeted = EvalFixtures.Model();
        var b = await AuditAsync(budgeted, maxUsd: 1m, options: options);
        Assert.Empty(budgeted.Requests);
        Assert.Equal(0, b.Sampled);
        Assert.Empty(await AuditRowsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_retries_undecided_audited_jobs_in_the_rate_window()
    {
        // Audited before with no calls made (a cap or budget ran out mid-audit): the next audit screens it again.
        var job = await RemovedAsync("title", 1, SoftwareText);
        await AuditRowAsync(job, "title", DateTimeOffset.UtcNow.AddDays(-1));
        // Outside the window: left alone.
        var old = await RemovedAsync("title", 2, SoftwareText.Replace("syn-01", "syn-02", StringComparison.Ordinal));
        await AuditRowAsync(old, "title", DateTimeOffset.UtcNow.AddDays(-PrefilterAudit.RateDays - 1));
        var model = EvalFixtures.Model();

        var r = await AuditAsync(model);

        Assert.Equal((0, 1), (r.Sampled, r.Retried));
        Assert.Equal(["role", "screen_a", "screen_b"], model.Requests.Select(EvalFixtures.KeyOf));
        Assert.Equal(2, (await AuditRowsAsync()).Count);

        // Decided now: a later audit retries nothing.
        var again = EvalFixtures.Model();
        var r2 = await AuditAsync(again);
        Assert.Equal((0, 0), (r2.Sampled, r2.Retried));
        Assert.Empty(again.Requests);
    }

    // ---------------------------------------------------------------- rates

    /// <summary>A title-audited job whose AI decision is confirmed (a sales role, second check agreeing), wrong (a software role, facts read) or cannot tell.</summary>
    private async Task<long> AuditedAsync(string kind, DateTimeOffset sampledAt)
    {
        var job = await AddJobAsync();
        switch (kind)
        {
            case AuditOutcome.Confirmed:
                await SeedAsync(job, ScreeningKinds.Role, SalesRoleAnswer);
                await SeedAsync(job, ScreeningKinds.Verify, SalesVerifierNo, minutes: 1);
                break;
            case AuditOutcome.Wrong:
                await SeedScreenedAsync(job);
                break;
        }
        await AuditRowAsync(job, "title", sampledAt);
        return job;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rate_counts_wrong_over_confirmed_plus_wrong()
    {
        await AuditedAsync(AuditOutcome.Confirmed, Now);
        await AuditedAsync(AuditOutcome.Wrong, Now);
        await AuditedAsync(AuditOutcome.Confirmed, Now);

        var rate = Assert.Single(await RatesAsync(Shadow, Now));

        Assert.Equal(("title", 3, 1, 0), (rate.Reason, rate.Audited, rate.Wrong, rate.CannotTell));
        Assert.Equal(RateInterval.Wilson(1, 3), (rate.Rate, rate.Low, rate.High));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cannot_tell_is_outside_n()
    {
        await AuditedAsync(AuditOutcome.Confirmed, Now);
        await AuditedAsync(AuditOutcome.CannotTell, Now);
        await AuditedAsync(AuditOutcome.CannotTell, Now);

        var rate = Assert.Single(await RatesAsync(Shadow, Now));

        Assert.Equal((1, 0, 2), (rate.Audited, rate.Wrong, rate.CannotTell));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rows_older_than_thirty_days_are_left_out()
    {
        await AuditedAsync(AuditOutcome.Wrong, Now.AddDays(-31));
        await AuditedAsync(AuditOutcome.Confirmed, Now.AddDays(-29));

        var rate = Assert.Single(await RatesAsync(Shadow, Now));

        Assert.Equal((1, 0), (rate.Audited, rate.Wrong));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lower_bound_above_five_percent_marks_check_this_step()
    {
        for (var i = 0; i < 3; i++) await AuditedAsync(AuditOutcome.Wrong, Now);
        var flagged = Assert.Single(await RatesAsync(Shadow, Now));
        Assert.True(flagged.Low > 0.05);
        Assert.True(flagged.CheckThisStep);

        await ExecAsync($"DELETE FROM PrefilterAudits");
        for (var i = 0; i < 2; i++) await AuditedAsync(AuditOutcome.Confirmed, Now);
        Assert.False(Assert.Single(await RatesAsync(Shadow, Now)).CheckThisStep);
    }

    /// <summary>The software text of case <paramref name="caseId"/> with a base pay sentence of <paramref name="min"/> to <paramref name="max"/>.</summary>
    private static string PayText(string caseId, int min, int max) =>
        SoftwareText.Replace("syn-01", caseId, StringComparison.Ordinal) + $"\nCompensation:\nThe base pay range is {min:N0} to {max:N0} USD.\n";

    /// <summary>Request A answering the base range of <paramref name="text"/>'s pay sentence (or none).</summary>
    private static string PayA(int? min, int? max)
    {
        var n = System.Text.Json.Nodes.JsonNode.Parse(EvalFixtures.NeutralA())!;
        if (min is { } lo && max is { } hi)
            n["salary"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
            {
                ["min"] = lo, ["max"] = hi, ["currency"] = "USD", ["period"] = "year", ["kind"] = "base",
                ["places"] = new System.Text.Json.Nodes.JsonArray(), ["quote"] = $"base pay range is {lo:N0} to {hi:N0} USD",
            });
        return n.ToJsonString();
    }

    /// <summary>The eval profile with the salary rule in <c>prune.rules</c> (shadow), so salary removals are judged.</summary>
    private static readonly Profile SalaryOn = EvalFixtures.Profile() with
    {
        Prune = EvalFixtures.Profile().Prune with { Rules = [.. EvalFixtures.Profile().Prune.Rules, PruneRules.Salary] },
    };

    [Fact, Trait("Category", "Integration")]
    public async Task Rates_judge_salary_removals_from_stored_A()
    {
        // Fixture floor 120000: below, within, and no range read.
        await RemovedAsync("salary", 1, PayText("syn-01", 95_000, 115_000));
        await RemovedAsync("salary", 2, PayText("syn-02", 130_000, 150_000));
        await RemovedAsync("salary", 3, PayText("syn-09", 95_000, 115_000));
        // Every case a software role with neutral B; A answers the case's range (syn-09: none read).
        var model = new FakeScreeningModel(fallback: r => r.Kind switch
        {
            ScreeningKinds.Role => FakeScreeningModel.Ok(BackendRole),
            ScreeningKinds.ScreenB => FakeScreeningModel.Ok(EvalFixtures.B()),
            _ => FakeScreeningModel.Ok(EvalFixtures.CaseOf(r) switch
            {
                "syn-01" => PayA(95_000, 115_000),
                "syn-02" => PayA(130_000, 150_000),
                _ => PayA(null, null),
            }),
        });
        await AuditAsync(model);

        var rate = Assert.Single(await RatesAsync(SalaryOn, null));

        Assert.Equal(("salary", 2, 1, 1), (rate.Reason, rate.Audited, rate.Wrong, rate.CannotTell));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Salary_removal_without_A_cannot_tell()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await AuditRowAsync(job, "salary", Now);

        var rate = Assert.Single(await RatesAsync(SalaryOn, Now));

        Assert.Equal(("salary", 0, 0, 1), (rate.Reason, rate.Audited, rate.Wrong, rate.CannotTell));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Location_audit_without_the_location_rule_cannot_tell()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        await AuditRowAsync(job, "location", Now);

        var rate = Assert.Single(await RatesAsync(Shadow, Now));

        Assert.Equal(("location", 0, 1), (rate.Reason, rate.Audited, rate.CannotTell));
        Assert.Equal("location: 0 wrong of 0 (no data), 1 cannot tell", rate.Line());
    }
}
