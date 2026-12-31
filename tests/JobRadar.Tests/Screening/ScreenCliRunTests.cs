using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Screening;
using JobRadar.Tests.Ingest;
using JobRadar.Worker;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests.Screening;

/// <summary>The run command with screening on or off, option parsing and spend caps.</summary>
public sealed class ScreenCliRunTests : ScreenCliTestBase
{
    [Fact, Trait("Category", "Integration")]
    public async Task Run_screens_when_enabled_and_continues_without_a_key()
    {
        using var w = await WorldAsync();

        var noKey = TestCli.Run(Settings(w, ("Screening:Enabled", "true")), WhenKeyed(SalesModel()), "run", "--connection", w.ConnectionString);
        Assert.True(noKey.Code == 0, noKey.Err);
        Assert.Contains(ApiKey.EnvironmentName, noKey.Out + noKey.Err);
        Assert.Contains("run succeeded", noKey.Out);

        // A new snapshot, so the next run ingests again and screens.
        w.Publish(new FixtureSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
            Slices = { ["greenhouse"] = [new("s1", Description: SalesText + FixtureJob.TextFor("s1"))] },
            TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
        });
        var model = SalesModel();
        var (code, output, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey)),
            WhenKeyed(model), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.DoesNotContain(SentinelKey, output + err);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(VerdictValues.StateFlagged, (await VerdictAsync(w, "s1")).State);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        Assert.Equal(1, counts.RootElement.GetProperty("screening").GetProperty("roleCalls").GetInt32());
        Assert.Equal(1, counts.RootElement.GetProperty("prefilterAfterScreening").GetProperty("roleOutcomes").GetProperty("wouldRemove").GetInt32());
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("--max-usd", "-1")]
    [InlineData("--max-usd", "abc")]
    [InlineData("--max-usd", "0,5")]
    [InlineData("--max-usd", "1,000")]
    [InlineData("--max", "0")]
    public async Task Bad_screen_role_options_exit_1(string option, string value)
    {
        using var w = await WorldAsync();
        Ingest(w);
        var model = SalesModel();

        var (code, _, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "screen", "role", option, value, "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains(option, err);
        Assert.Empty(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Zero_cap_makes_no_calls()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var model = SalesModel();

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "screen", "role", "--max-usd", "0", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Empty(model.Requests);
        Assert.Contains("screen role: 0 role checks, 0 second checks, 0 fact reads, 0 rule checks, 0 rechecked, 0 failed, 1 left for the cap, 0 without description, $0.0000", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Max_usd_is_read_the_same_in_any_culture()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var model = SalesModel();
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        (int Code, string Out, string Err) result;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            result = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
                "screen", "role", "--max-usd", "0.50", "--connection", w.ConnectionString);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
        }

        Assert.True(result.Code == 0, result.Err);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_step_failure_applies_the_pass_and_exits_2()
    {
        using var w = await WorldAsync();
        Ingest(w);

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(UnstorableModel()),
            "screen", "role", "--connection", w.ConnectionString);

        Assert.Equal(2, code);
        Assert.Contains("screening failed: ", err);
        Assert.Contains("screen role: role outcomes: ", output);
        var run = await LastRunAsync(w);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        using var counts = JsonDocument.Parse(run.CountsJson!);
        Assert.False(string.IsNullOrEmpty(counts.RootElement.GetProperty("screeningError").GetString()));
        Assert.True(counts.RootElement.TryGetProperty("prefilterAfterScreening", out _));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_prints_the_spend_when_the_pass_after_it_fails()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var armed = 0;
        // The first call makes every later Verdicts update fail, so the role check returns and the prefilter pass after it fails.
        var model = new FakeScreeningModel(fallback: r =>
        {
            if (Interlocked.Exchange(ref armed, 1) == 0)
            {
                using var conn = new SqlConnection(w.ConnectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER TR_Verdicts_Break ON Verdicts AFTER UPDATE AS THROW 50000, 'verdict update refused by test', 1;";
                cmd.ExecuteNonQuery();
            }
            return FakeScreeningModel.Ok(r.Kind == ScreeningKinds.Role ? SalesRole : VerifierNo);
        });

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "screen", "role", "--connection", w.ConnectionString);

        Assert.Equal(2, code);
        Assert.Contains("screen role: 1 role checks, 1 second checks, 0 fact reads, 0 rule checks, 0 rechecked, 0 failed, 0 left for the cap, 0 without description, $0.", output);
        Assert.Contains("screen role failed", err);
        Assert.DoesNotContain(SentinelKey, output + err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Profile_seed_suggests_screen_apply_only_when_roles_or_rules_change()
    {
        using var w = await WorldAsync();
        var file = Path.Combine(w.Root, "profile.json");
        string Seed(Action<JsonNode>? change = null)
        {
            var node = JsonNode.Parse(IngestWorld.FixtureProfileJson())!;
            change?.Invoke(node);
            File.WriteAllText(file, node.ToJsonString());
            var (code, output, err) = TestCli.Run(Settings(w), "profile", "seed", "--file", file, "--connection", w.ConnectionString);
            Assert.True(code == 0, err);
            return output;
        }

        Assert.DoesNotContain("screen apply", Seed());
        Assert.Contains("jobradar screen apply", Seed(n => n["rules"] = new JsonObject { ["enabled"] = new JsonArray("role") }));
        Assert.DoesNotContain("screen apply", Seed(n => n["rules"] = new JsonObject { ["enabled"] = new JsonArray("role") }));
        Assert.Contains("jobradar screen apply", Seed(n =>
        {
            n["rules"] = new JsonObject { ["enabled"] = new JsonArray("role") };
            n["roles"] = new JsonObject { ["removeFamilies"] = new JsonArray("sales_or_presales") };
        }));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_prints_role_check_failure_and_still_exits_0()
    {
        using var w = await WorldAsync();

        var (code, output, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey)),
            WhenKeyed(UnstorableModel()), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("run succeeded", output);
        Assert.Contains("screening failed: ", output + err);
        Assert.DoesNotContain(SentinelKey, output + err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_with_a_refused_key_prints_and_records_a_key_error_and_still_exits_0()
    {
        using var w = await WorldAsync();
        var refused = new FakeScreeningModel(fallback: _ =>
            FakeScreeningModel.Failed("""AnthropicUnauthorizedException: {"type":"authentication_error","message":"invalid x-api-key"}""", FailureKind.Rejected, 401));

        var (code, output, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey)),
            WhenKeyed(refused), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("run succeeded", output);
        Assert.Contains("screening failed: the Anthropic API key was refused (HTTP 401)", err);
        Assert.Contains("invalid x-api-key", err);
        Assert.Contains("Anthropic:ApiKey", err);
        Assert.DoesNotContain(SentinelKey, output + err);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        Assert.StartsWith("the Anthropic API key was refused (HTTP 401)", counts.RootElement.GetProperty("screeningError").GetString());
        Assert.Equal(1, counts.RootElement.GetProperty("screening").GetProperty("failedCalls").GetInt32());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_with_a_refused_key_exits_2_with_a_key_error()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var refused = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("invalid x-api-key", FailureKind.Rejected, 401));

        var (code, _, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(refused),
            "screen", "role", "--connection", w.ConnectionString);

        Assert.Equal(2, code);
        Assert.Contains("screening failed: the Anthropic API key was refused (HTTP 401)", err);
    }

    // ---- The ATS fields hash on an upgrade ----

    private const string ManagerRole =
        """{"role_family":"backend_fullstack_frontend","writes_code_share":"most","confidence":"high","quote":"You will manage a team of five engineers"}""";

    /// <summary>A world whose posting makes a people manager, with the seniority rule active in shadow, after role and facts reads.</summary>
    private static async Task<(IngestWorld World, FakeScreeningModel Model, Dictionary<string, string?> Key)> ManagerWorldAsync()
    {
        var w = new IngestWorld(T0);
        var profile = JsonNode.Parse(TestProfiles.FixtureJson())!;
        profile["prune"] = new JsonObject { ["rules"] = new JsonArray(PruneRules.Seniority) };
        await w.SeedProfileAsync(profile.ToJsonString(), Ct);
        w.Publish(new FixtureSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Slices = { ["greenhouse"] = [new("s1", Description: RuleFixtures.ManagerText + FixtureJob.TextFor("s1"))] },
            TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
        });
        Ingest(w);
        var model = new FakeScreeningModel(fallback: r => FakeScreeningModel.Ok(r.Kind switch
        {
            ScreeningKinds.Role => ManagerRole,
            ScreeningKinds.ScreenA => RuleFixtures.ManagerAJson(),
            ScreeningKinds.ScreenB => FactFixtures.BJson(),
            _ => throw new InvalidOperationException($"unexpected {r.Kind} call"),
        }));
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(model), "screen", "role", "--connection", w.ConnectionString).Code);
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(model), "screen", "facts", "--connection", w.ConnectionString).Code);
        return (w, model, key);
    }

    /// <summary>Clears every stored fields hash, as rows written before the hash existed.</summary>
    private static async Task ForgetFieldsHashesAsync(IngestWorld w)
    {
        await using var db = w.Db();
        await db.Database.ExecuteSqlAsync($"UPDATE Screenings SET FieldsHash = NULL", Ct);
    }

    private static async Task<(string State, string? RemovedBy, string? Reason, string? OverrideState, string? OverrideRemovedBy, string? OverrideReason, string? Flags)> FullStateAsync(IngestWorld w)
    {
        var v = await VerdictAsync(w, "s1");
        return (v.State, v.RemovedBy, v.RemovedReason, v.OverrideState, v.OverrideRemovedBy, v.OverrideReason, v.OverrideFlagsJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Upgrade_with_hashless_rows_changes_nothing_while_rules_inactive()
    {
        var (w, model, key) = await RemovedRulesWorldAsync();
        using var world = w;
        await ForgetFieldsHashesAsync(w);
        var before = await FullStateAsync(w);
        var calls = model.Requests.Count;

        var recheck = TestCli.Run(key, WhenKeyed(model), "screen", "recheck", "--connection", w.ConnectionString);
        Assert.True(recheck.Code == 0, recheck.Err);
        var apply = TestCli.Run(key, WhenKeyed(model), "screen", "apply", "--connection", w.ConnectionString);
        Assert.True(apply.Code == 0, apply.Err);

        Assert.Equal(before, await FullStateAsync(w));
        Assert.Equal(calls, model.Requests.Count);
        Assert.Contains("0 need a re-read", apply.Out);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Active_field_rule_on_hashless_rows_counts_need_a_reread_without_calls()
    {
        var (w, model, key) = await ManagerWorldAsync();
        using var world = w;
        await ForgetFieldsHashesAsync(w);
        var calls = model.Requests.Count;

        var (code, _, err) = TestCli.Run(key, WhenKeyed(model), "screen", "apply", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Equal(calls, model.Requests.Count);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        var seniority = counts.RootElement.GetProperty("prefilterAfterScreening").GetProperty("ruleOutcomes").GetProperty(PruneRules.Seniority);
        Assert.Equal((1, 0), (seniority.GetProperty("needsReread").GetInt32(), seniority.GetProperty("pending").GetInt32()));
        Assert.NotEqual(VerdictValues.StateRemoved, (await VerdictAsync(w, "s1")).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_apply_prints_need_a_reread_count()
    {
        var (w, model, key) = await ManagerWorldAsync();
        using var world = w;
        var current = TestCli.Run(key, WhenKeyed(model), "screen", "apply", "--connection", w.ConnectionString);
        Assert.Contains("rules: 1 pending, 0 need a re-read, ", current.Out);
        await ForgetFieldsHashesAsync(w);

        var (code, output, err) = TestCli.Run(key, WhenKeyed(model), "screen", "apply", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("rules: 0 pending, 1 need a re-read, 0 unsure (flagged), ", output);
    }

    // ---------------------------------------------------------------- the spend budget

    private static async Task<decimal> SpentAsync(IngestWorld w)
    {
        await using var db = w.Db();
        return await db.Screenings.SumAsync(s => s.CostUsd, Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_summary_names_budget_when_it_set_the_cap()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var model = SalesModel();

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey), ("Screening:DailyBudgetUsd", "0")),
            WhenKeyed(model), "screen", "role", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("budget: $0.0000 left of the daily budget, so the cap was $0.0000", output);
        Assert.Empty(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_summary_says_nothing_of_the_budget_when_the_run_cap_is_smaller()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(SalesModel()),
            "screen", "role", "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        Assert.DoesNotContain("budget:", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_counts_include_cap_and_limit()
    {
        using var w = await WorldAsync();
        var (code, _, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey)),
            WhenKeyed(SalesModel()), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        var screening = counts.RootElement.GetProperty("screening");
        Assert.Equal(0.50m, screening.GetProperty("capUsd").GetDecimal());
        Assert.Equal("run cap", screening.GetProperty("capLimit").GetString());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_then_screen_rules_never_exceed_daily_budget()
    {
        // Two commands back to back share one day's budget.
        using var w = await RulesWorldAsync();
        var model = RulesModel();
        // Enough for a few calls by their worst-case reservations, not for every call of the run and the rules pass.
        const decimal budget = 0.012m;
        var settings = Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey),
            ("Screening:DailyBudgetUsd", budget.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var run = TestCli.Run(settings, WhenKeyed(model), "run", "--connection", w.ConnectionString);
        Assert.True(run.Code == 0, run.Err);
        var afterRun = await SpentAsync(w);
        var rules = TestCli.Run(settings, WhenKeyed(model), "screen", "rules", "--connection", w.ConnectionString);
        Assert.True(rules.Code == 0, rules.Err);

        var total = await SpentAsync(w);
        // Each call reserves its worst case first and costs less than that here, so the budget is never passed.
        Assert.True(total <= budget, $"spent {total} of a {budget} budget");
        Assert.True(afterRun > 0 && afterRun <= total);
    }
}
