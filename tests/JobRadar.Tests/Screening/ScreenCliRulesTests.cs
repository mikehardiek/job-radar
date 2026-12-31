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

/// <summary>screen rules, and the recheck before every rebuild.</summary>
public sealed class ScreenCliRulesTests : ScreenCliTestBase
{
    [Fact, Trait("Category", "Integration")]
    public async Task Screen_rules_prints_summary_and_outcome_line()
    {
        var (w, model, key) = await ReadRulesWorldAsync();
        using var world = w;

        var (code, output, err) = TestCli.Run(key, WhenKeyed(model), "screen", "rules", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains(
            "screen rules: 0 role checks, 0 second checks, 0 fact reads, 2 rule checks, 0 rechecked, 0 failed, 0 left for the cap, 0 without description, $0.",
            output);
        Assert.Contains("rules: 0 pending, 0 need a re-read, 0 unsure (flagged), 1 would remove (flagged), 1 removed; ", output);
        Assert.Equal(2, RuleCalls(model));
        var v = await VerdictAsync(w, "s1");
        Assert.Equal((VerdictValues.StateRemoved, PruneRules.Language), (v.State, v.RemovedBy));
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        Assert.Equal(2, counts.RootElement.GetProperty("screening").GetProperty("ruleCalls").GetInt32());
        Assert.DoesNotContain(SentinelKey, output + err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_rules_refuses_unpriced_model()
    {
        using var w = await RulesWorldAsync();
        Ingest(w);
        var runs = await RunCountAsync(w);
        var factoryCalls = 0;

        var (code, _, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey), ("Screening:Model", "other-model")),
            (_, _) => { factoryCalls++; return RulesModel(); }, "screen", "rules", "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains("No prices for model 'other-model'; screening runs only with a priced model.", err);
        Assert.Equal(0, factoryCalls);
        Assert.Equal(runs, await RunCountAsync(w));
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("nonsense", "unknown rule")]
    [InlineData(PruneRules.Cloud, "not active")]
    public async Task Unknown_rule_option_is_rejected(string rule, string message)
    {
        var (w, model, key) = await ReadRulesWorldAsync();
        using var world = w;
        var runs = await RunCountAsync(w);
        var calls = model.Requests.Count;

        var (code, _, err) = TestCli.Run(key, WhenKeyed(model), "screen", "rules", "--rule", rule, "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains(rule, err);
        Assert.Contains(message, err, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(calls, model.Requests.Count);
        Assert.Equal(runs, await RunCountAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_rules_rechecks_before_selecting()
    {
        var (w, model, key) = await RemovedRulesWorldAsync();
        using var world = w;
        var before = await StateAsync(w);
        var calls = model.Requests.Count;
        await BumpCheckVersionsAsync(w);

        var (code, output, err) = TestCli.Run(key, WhenKeyed(model), "screen", "rules", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("screen rules: 0 role checks, 0 second checks, 0 fact reads, 0 rule checks, 4 rechecked, ", output);
        Assert.Equal(calls, model.Requests.Count);
        Assert.Equal(0, await StaleRowsAsync(w));
        Assert.Equal(before, await StateAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_includes_rules_pass_when_enabled()
    {
        using var w = await RulesWorldAsync();
        var model = RulesModel();

        var (code, output, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey)),
            WhenKeyed(model), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("screening: 1 role checks, 0 second checks, 2 fact reads, 2 rule checks, 0 rechecked, 0 failed", output);
        Assert.Equal(2, RuleCalls(model));
        var v = await VerdictAsync(w, "s1");
        Assert.Equal((VerdictValues.StateRemoved, PruneRules.Language), (v.State, v.RemovedBy));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Apply_after_version_bump_does_not_flag_read_jobs()
    {
        var (w, _, _) = await RemovedRulesWorldAsync();
        using var world = w;
        var before = await StateAsync(w);
        await BumpCheckVersionsAsync(w);

        var (code, output, err) = TestCli.Run(Settings(w), "screen", "apply", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("fact outcomes: 1 read, 0 partly read, 0 not read (flagged)", output);
        Assert.Equal(0, await StaleRowsAsync(w));
        Assert.Equal(before, await StateAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_after_version_bump_does_not_flag_read_jobs()
    {
        var (w, _, _) = await RemovedRulesWorldAsync();
        using var world = w;
        var before = await StateAsync(w);

        // An already processed snapshot: the prefilter-only pass.
        await BumpCheckVersionsAsync(w);
        var (code, output, err) = TestCli.Run(Settings(w), "run", "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        Assert.Contains("run already_processed", output);
        Assert.Equal(0, await StaleRowsAsync(w));
        Assert.Equal(before, await StateAsync(w));

        // A new snapshot with the same posting: stage B.
        await BumpCheckVersionsAsync(w);
        PublishRules(w, DateTimeOffset.UtcNow.AddMinutes(-30));
        (code, output, err) = TestCli.Run(Settings(w), "run", "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        Assert.Contains("run succeeded", output);
        Assert.Equal(0, await StaleRowsAsync(w));
        Assert.Equal(before, await StateAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Workday_lookup_after_version_bump_does_not_flag_read_jobs()
    {
        var (w, _, _) = await RemovedRulesWorldAsync();
        using var world = w;
        var before = await StateAsync(w);
        await BumpCheckVersionsAsync(w);

        // No Workday job to look up: the lookup sends no request, and its prefilter pass still runs.
        var (code, output, err) = TestCli.Run(Settings(w), "workday", "lookup", "--max", "5", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("workday lookup succeeded", output);
        Assert.Equal(0, await StaleRowsAsync(w));
        Assert.Equal(before, await StateAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_without_api_key_still_rechecks()
    {
        var (w, _, _) = await RemovedRulesWorldAsync();
        using var world = w;
        var before = await StateAsync(w);
        await BumpCheckVersionsAsync(w);
        PublishRules(w, DateTimeOffset.UtcNow.AddMinutes(-30));

        var (code, output, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true")), WhenKeyed(RulesModel()),
            "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("screening skipped: ", output);
        Assert.Contains("run succeeded", output);
        Assert.Equal(0, await StaleRowsAsync(w));
        Assert.Equal(before, await StateAsync(w));
    }
}
