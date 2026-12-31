using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Ingest;
using JobRadar.Core.Profiles;
using JobRadar.Core.Ranking;
using JobRadar.Core.Screening;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using JobRadar.Tests.Screening;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>
/// Scores written by every prefilter pass that rebuilds the AI verdicts. Screenings rows are seeded directly;
/// nothing here calls a model.
/// </summary>
public sealed class RankStepTests : ScoredWorldBase, IClassFixture<SqlFixture>
{
    public RankStepTests(SqlFixture db) : base(db)
    {
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Kept_and_flagged_jobs_get_scores()
    {
        var kept = await AddJobAsync();
        var travel = await AddJobAsync();
        var flagged = await AddJobAsync();
        await SeedScreenedAsync(kept);
        await SeedScreenedAsync(travel, travel: "yes");
        // An A answer that no longer parses: A is exhausted, so the job is flagged and only B's facts score.
        await SeedAsync(flagged, ScreeningKinds.Role, BackendRole);
        await SeedAsync(flagged, ScreeningKinds.ScreenA, "{}", Checks(), minutes: 1);
        await SeedAsync(flagged, ScreeningKinds.ScreenB, BJson(), Checks(), minutes: 2);
        await AddSnapshotAsync(Now.AddDays(10));

        await RunAsync(Shadow, Now);

        var k = await VerdictAsync(kept);
        Assert.Equal(VerdictValues.StateKept, k.State);
        Assert.Equal(BaseReasons, Reasons(k));
        Assert.Equal(24 + 6 + 6 + 5 - 6, k.Score);
        var t = await VerdictAsync(travel);
        Assert.Equal([.. BaseReasons, "heavy travel (-4)"], Reasons(t));
        Assert.Equal(24 + 6 + 6 + 5 - 6 - 4, t.Score);
        var f = await VerdictAsync(flagged);
        Assert.Equal(VerdictValues.StateFlagged, f.State);
        Assert.Equal(["stack hits 2 (+24)", "no agent work (+6)", "IaC mentioned (-6)"], Reasons(f));
        Assert.Equal(24, f.Score);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Jobs_get_their_resolved_pay_saved_and_a_readable_pay_counts_as_published()
    {
        var fromAi = await AddJobAsync();
        var hourly = await AddJobAsync();
        await SeedScreenedAsync(fromAi);
        await SeedScreenedAsync(hourly);
        await using (var db = Db.NewContext())
        {
            var j = await db.Jobs.SingleAsync(x => x.Id == hourly, Ct);
            (j.SalaryMin, j.SalaryMax, j.SalaryCurrency, j.SalaryPeriod) = (60, 75, "USD", "HOUR");
            await db.SaveChangesAsync(Ct);
        }
        await AddSnapshotAsync(Now.AddDays(10));

        await RunAsync(Shadow, Now);

        // No salary fields: the AI's verified base salary item. Posting fields: they win, hourly times 2,080.
        await using var check = Db.NewContext();
        var a = await check.JobPay.SingleAsync(x => x.JobId == fromAi, Ct);
        Assert.Equal(("ok", "ai", 100_000), (a.Status, a.Source, a.YearMin));
        Assert.True(a.YearMax >= a.YearMin);
        var h = await check.JobPay.SingleAsync(x => x.JobId == hourly, Ct);
        Assert.Equal(("ok", "board", 124_800, 156_000, "HOUR"), (h.Status, h.Source, h.YearMin, h.YearMax, h.StatedPeriod));
        Assert.Contains("salary published (+5)", Reasons(await VerdictAsync(fromAi)));
        Assert.Contains("salary published (+5)", Reasons(await VerdictAsync(hourly)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Pay_points_read_usd_base_pay_only()
    {
        var usd = await AddJobAsync();
        var eur = await AddJobAsync();
        var low = await AddJobAsync();
        foreach (var (job, min, max, currency) in new[] { (usd, 150_000, 155_000, "USD"), (eur, 150_000, 155_000, "EUR"), (low, 125_000, 135_000, "USD") })
        {
            await SeedScreenedAsync(job);
            await using var db = Db.NewContext();
            var j = await db.Jobs.SingleAsync(x => x.Id == job, Ct);
            (j.SalaryMin, j.SalaryMax, j.SalaryCurrency, j.SalaryPeriod) = (min, max, currency, "YEAR");
            await db.SaveChangesAsync(Ct);
        }
        await AddSnapshotAsync(Now.AddDays(10));
        var profile = Shadow with
        {
            Rank = new RankSettings(RankWeights.Default with { PayLowTop = -3, PayHighBottom = 3 }) { Pay = new RankPay(140_000, 150_000) },
        };

        await RunAsync(profile, Now);

        Assert.Contains("pay bottom $150k or more (+3)", Reasons(await VerdictAsync(usd)));
        Assert.DoesNotContain(Reasons(await VerdictAsync(eur)), r => r.StartsWith("pay ", StringComparison.Ordinal));
        Assert.Contains("pay top $140k or less (-3)", Reasons(await VerdictAsync(low)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Grouped_stack_reasons_are_written()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        await AddSnapshotAsync(Now.AddDays(10));
        var items = Shadow.Stack.Items.Select(i => i.Name switch
        {
            "Python" => i with { Group = "Lang", Points = 10 },
            "PostgreSQL" => i with { Group = "DB", Points = 4 },
            _ => i,
        }).ToList();

        await RunAsync(Shadow with { Stack = new StackSettings(items) }, Now);

        var reasons = Reasons(await VerdictAsync(job));
        Assert.Contains("stack: Python (+10)", reasons);
        Assert.Contains("stack: PostgreSQL (+4)", reasons);
        Assert.DoesNotContain(reasons, r => r.StartsWith("stack hits", StringComparison.Ordinal));
    }

    private async Task<int> PayStepAsync(Profile profile)
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        var outcomes = await AiVerdicts.DecideAsync(conn, tx, profile, ScreeningInputs.Default, Ct);
        var written = await PayStep.ApplyAsync(conn, tx, profile, ScreeningInputs.Default, [], outcomes, Ct);
        await tx.CommitAsync(Ct);
        return written;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Pay_rows_follow_closed_jobs_are_written_only_on_change_and_go_with_their_verdict()
    {
        var closed = await AddJobAsync();
        var gone = await AddJobAsync();
        await SeedScreenedAsync(closed);
        await using (var db = Db.NewContext())
        {
            var j = await db.Jobs.SingleAsync(x => x.Id == closed, Ct);
            (j.SalaryMin, j.SalaryMax, j.SalaryCurrency, j.SalaryPeriod) = (95_000, 105_000, "USD", "YEAR");
            await db.SaveChangesAsync(Ct);
        }
        await AddSnapshotAsync(Now.AddDays(10));
        await RunAsync(Shadow, Now);
        await ExecAsync($"UPDATE Jobs SET Status = 'closed' WHERE Id = {closed}");

        // A closed job is recomputed from its stored fields: a board change shows on the next pass.
        await ExecAsync($"UPDATE Jobs SET SalaryMax = 115000 WHERE Id = {closed}");
        Assert.True(await PayStepAsync(Shadow) >= 1);
        await using (var check = Db.NewContext())
            Assert.Equal((95_000, 115_000, "board"), await check.JobPay.Where(x => x.JobId == closed).Select(x => ValueTuple.Create(x.YearMin!.Value, x.YearMax!.Value, x.Source!)).SingleAsync(Ct));

        // Nothing changed: nothing is written.
        Assert.Equal(0, await PayStepAsync(Shadow));

        // A row whose verdict is gone is deleted.
        await ExecAsync($"DELETE FROM Verdicts WHERE JobId = {gone}");
        Assert.True(await PayStepAsync(Shadow) >= 1);
        await using (var check = Db.NewContext())
            Assert.False(await check.JobPay.AnyAsync(x => x.JobId == gone, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Job_pay_check_constraints_reject_an_ok_row_without_bounds_and_unknown_values()
    {
        var job = await AddJobAsync();
        await Assert.ThrowsAsync<SqlException>(() => ExecAsync(
            $"INSERT INTO JobPay (JobId, Status, HasBonus, HasEquity, Conflict) VALUES ({job}, 'ok', 0, 0, 0)"));
        await Assert.ThrowsAsync<SqlException>(() => ExecAsync(
            $"INSERT INTO JobPay (JobId, Status, HasBonus, HasEquity, Conflict) VALUES ({job}, 'maybe', 0, 0, 0)"));
        await Assert.ThrowsAsync<SqlException>(() => ExecAsync(
            $"INSERT INTO JobPay (JobId, Status, YearMin, YearMax, Currency, Shape, Kind, Source, Choice, HasBonus, HasEquity, Conflict) VALUES ({job}, 'ok', 200, 100, 'USD', 'range', 'base', 'board', 'board', 0, 0, 0)"));
        await ExecAsync($"INSERT INTO JobPay (JobId, Status, HasBonus, HasEquity, Conflict) VALUES ({job}, 'none', 0, 0, 0)");
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rule_pending_job_is_ranked()
    {
        // The role passed and an enforcing rule waits for its second check, so the job counts as kept.
        var prune = new PruneSettings([PruneRules.Language], new LanguageLists([new StackItem("Fortran", [])], [], []), [], []);
        var profile = Shadow with { Prune = prune, Rules = new RuleSwitches(new HashSet<string>([PruneRules.Language], StringComparer.Ordinal)) };
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(), Checks(), minutes: 1);
        var b = JsonNode.Parse(BJson())!;
        b["languages_required"] = new JsonArray(new JsonObject
        {
            ["language"] = "Fortran", ["hard_requirement"] = true, ["is_primary"] = false, ["years_required"] = 5,
            ["equivalent_accepted"] = false, ["section"] = "required", ["quote"] = "5 years of Fortran required",
        });
        // No stack item or cloud beside Fortran, so the requirement is a candidate rather than an "alongside" flag.
        b["stack_hits"] = new JsonArray();
        b["cloud"]!["clouds_named"] = new JsonArray();
        b["cloud"]!["value"] = "not_mentioned";
        b["cloud"]!["quote"] = null;
        b["iac_years_required"]!["quote"] = null;
        Assert.True(ScreenBAnswer.TryParse(b.ToJsonString(), out var parsed));
        var checks = FactChecks.CheckB(parsed!, "Requirements:\n5 years of Fortran required\nWe offer snacks.\n", false);
        await SeedAsync(job, ScreeningKinds.ScreenB, b.ToJsonString(), checks.ToJson(), minutes: 2, profile: profile);

        var r = await RunAsync(profile, Now);

        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StatePendingRecheck, v.State);
        Assert.NotNull(v.Score);
        Assert.Equal(1, r.Ranked);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Role_pending_job_has_no_score()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, SalesRoleAnswer);

        await RunAsync(RoleOn, Now);

        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StatePendingRecheck, v.State);
        Assert.Null(v.Score);
        Assert.Null(v.ScoreReasonsJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Removed_job_has_no_score()
    {
        var byPrefilter = await AddJobAsync("Paris, France", Workplace.Onsite);
        await SeedScreenedAsync(byPrefilter);
        var byAi = await AddJobAsync();
        await SeedAsync(byAi, ScreeningKinds.Role, SalesRoleAnswer);
        await SeedAsync(byAi, ScreeningKinds.Verify, SalesVerifierNo, minutes: 1);

        await RunAsync(RoleOn, Now);

        var p = await VerdictAsync(byPrefilter);
        Assert.Equal((VerdictValues.StateRemoved, VerdictValues.StateKept), (p.State, p.OverrideState));
        Assert.Null(p.Score);
        var a = await VerdictAsync(byAi);
        Assert.Equal((VerdictValues.StateRemoved, "role"), (a.State, a.RemovedBy));
        Assert.Null(a.Score);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Not_screened_job_has_no_score()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now);
        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateNotScreened, v.State);
        Assert.Null(v.Score);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Score_cleared_when_job_is_removed_later()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        await RunAsync(Shadow, Now);
        Assert.NotNull((await VerdictAsync(job)).Score);

        await ExecAsync($"UPDATE Jobs SET Location = 'Paris, France', Workplace = 'Onsite', LocationCountriesJson = '[\"FR\"]', CountryIso = 'FR' WHERE Id = {job}");
        var r = await RunAsync(Shadow, Now.AddHours(1));

        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateRemoved, v.State);
        Assert.Null(v.Score);
        Assert.Null(v.ScoreReasonsJson);
        Assert.Equal(1, r.Ranked);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Scores_identical_a_day_later()
    {
        // The clock moves a day, the snapshot does not, so the age and the score stay.
        var job = await AddJobAsync(firstSeen: Now.AddHours(-30));
        await SeedScreenedAsync(job);
        await AddSnapshotAsync(Now);
        await RunAsync(Shadow, Now);
        var first = await VerdictAsync(job);
        Assert.Contains("age 1 to 3 days (+6)", Reasons(first));

        await RunAsync(Shadow, Now.AddDays(1));

        var second = await VerdictAsync(job);
        Assert.Equal((first.Score, first.ScoreReasonsJson), (second.Score, second.ScoreReasonsJson));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Check_location_reads_prefilter_cannot_tell_flag()
    {
        var unclear = await AddJobAsync("Bloomington", Workplace.Onsite);
        var clear = await AddJobAsync();
        await SeedScreenedAsync(unclear);
        await SeedScreenedAsync(clear);

        await RunAsync(Shadow, Now);

        var u = await VerdictAsync(unclear);
        Assert.Contains("cannot tell:", u.PrefilterFlagsJson!, StringComparison.Ordinal);
        Assert.Contains("check location (-10)", Reasons(u));
        Assert.DoesNotContain("check location (-10)", Reasons(await VerdictAsync(clear)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Repost_reads_repost_of_id()
    {
        var original = await AddJobAsync();
        var repost = await AddJobAsync();
        await SeedScreenedAsync(repost);
        await ExecAsync($"UPDATE Jobs SET RepostOfId = {original} WHERE Id = {repost}");

        await RunAsync(Shadow, Now);

        var reasons = Reasons(await VerdictAsync(repost));
        Assert.Equal(
            ["stack hits 2 (+24)", "no agent work (+6)", "direct employer (+6)", "salary published (+5)", "repost (-3)", "IaC mentioned (-6)"],
            reasons);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unchanged_scores_write_nothing()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        var first = await RunAsync(Shadow, Now);
        Assert.Equal(1, first.Ranked);
        var updatedAt = (await VerdictAsync(job)).UpdatedAt;

        var second = await RunAsync(Shadow, Now.AddHours(2));

        Assert.Equal(0, second.Ranked);
        Assert.Equal(updatedAt, (await VerdictAsync(job)).UpdatedAt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rank_moves_no_updated_at_and_logs_no_change()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        await RunAsync(Shadow, Now);
        var before = await VerdictAsync(job);

        var heavier = Shadow with { Rank = new RankSettings(RankWeights.Default with { StackHit = 1 }) };
        var r = await RunAsync(heavier, Now.AddHours(1));

        var after = await VerdictAsync(job);
        Assert.Equal(1, r.Ranked);
        Assert.Equal(0, r.VerdictChanges);
        Assert.Equal((before.State, before.UpdatedAt), (after.State, after.UpdatedAt));
        Assert.Contains("stack hits 2 (+2)", Reasons(after));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Weight_change_rescored_by_apply_without_calls()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var model = FactsModel();
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(model), "screen", "role", "--connection", w.ConnectionString).Code);
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(model), "screen", "facts", "--connection", w.ConnectionString).Code);
        var before = await VerdictAsync(w, "s1");
        Assert.NotNull(before.Score);
        Assert.Contains("stack hits 2 (+24)", JsonSerializer.Deserialize<string[]>(before.ScoreReasonsJson!)!);
        var calls = model.Requests.Count;

        var node = JsonNode.Parse(TestProfiles.FixtureJson())!;
        node["rank"] = JsonNode.Parse("""{ "weights": { "stackHit": 1 } }""");
        await w.SeedProfileAsync(node.ToJsonString(), Ct);
        var (code, _, err) = TestCli.Run(key, WhenKeyed(model), "screen", "apply", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Equal(calls, model.Requests.Count);
        var after = await VerdictAsync(w, "s1");
        Assert.Equal(before.Score - 22, after.Score);
        Assert.Contains("stack hits 2 (+2)", JsonSerializer.Deserialize<string[]>(after.ScoreReasonsJson!)!);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Prefilter_counts_include_ranked()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var run = await LastRunAsync(w);
        using var counts = JsonDocument.Parse(run.CountsJson!);
        Assert.Equal(0, counts.RootElement.GetProperty("prefilter").GetProperty("ranked").GetInt32());
    }
}
