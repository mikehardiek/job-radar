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

/// <summary>Exit codes, spend after a throw, missing keys, unpriced models and the lock.</summary>
public sealed class ScreenCliErrorTests : ScreenCliTestBase
{
    [Fact, Trait("Category", "Integration")]
    public async Task Run_exit_code_does_not_depend_on_a_screening_stop()
    {
        using var w = await WorldAsync();
        // A connection that never opens (a refused key has its own error: Run_with_a_refused_key_...).
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed());

        var (code, output, err) = TestCli.Run(
            Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey), ("Screening:MaxConsecutiveErrors", "1")),
            WhenKeyed(model), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("stopped after repeated API errors", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_that_completes_exits_0_and_records_no_writer_fault()
    {
        using var w = await WorldAsync();
        Ingest(w);

        var (code, _, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(SalesModel()),
            "screen", "role", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        Assert.False(counts.RootElement.GetProperty("screening").GetProperty("writerFaulted").GetBoolean());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screening_that_throws_still_prints_and_records_its_spend()
    {
        using var w = await WorldAsync();
        Ingest(w);

        // The row's cost does not fit its column, so every insert fails and the screening throws after paying for the call.
        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(UnstorableModel()),
            "screen", "role", "--connection", w.ConnectionString);

        Assert.Equal(2, code);
        Assert.Contains("screening failed: ", err);
        Assert.Contains("screen role: 1 role checks, 0 second checks, 0 fact reads, 0 rule checks, 0 rechecked, 0 failed, 0 left for the cap, 0 without description, $100000.0000", output);
        Assert.Contains("a database write failed during the run", output);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        var screening = counts.RootElement.GetProperty("screening");
        Assert.Equal(100_000m, screening.GetProperty("spentUsd").GetDecimal());
        Assert.True(screening.GetProperty("writerFaulted").GetBoolean());
        Assert.False(string.IsNullOrEmpty(counts.RootElement.GetProperty("screeningError").GetString()));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_whose_screening_throws_still_prints_and_records_its_spend()
    {
        using var w = await WorldAsync();

        var (code, output, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey)),
            WhenKeyed(UnstorableModel()), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("screening: 1 role checks", output);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        Assert.Equal(100_000m, counts.RootElement.GetProperty("screening").GetProperty("spentUsd").GetDecimal());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Role_summary_reports_a_writer_fault(bool faulted)
    {
        using var output = new StringWriter();

        Cli.WriteScreeningSummary("screen role", new ScreeningResult(1, 0, 0, 0, 0, 0, 0, false, faulted, 0m), output);

        const string line = "a database write failed during the run; the jobs after it are left for the next run";
        if (faulted) Assert.Contains(line, output.ToString());
        else Assert.DoesNotContain(line, output.ToString());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_runs_with_fake_model_and_prints_summary()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var model = SalesModel();

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "screen", "role", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("screen role: 1 role checks, 1 second checks, 0 fact reads, 0 rule checks, 0 rechecked, 0 failed, 0 left for the cap, 0 without description, $0.", output);
        Assert.Contains("1 would remove", output);
        Assert.DoesNotContain("stopped after repeated API errors", output);
        Assert.DoesNotContain(SentinelKey, output + err);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(VerdictValues.StateFlagged, (await VerdictAsync(w, "s1")).State);

        var run = await LastRunAsync(w);
        Assert.Equal((RunValues.TriggerOnDemand, RunValues.StateSucceeded), (run.Trigger, run.State));
        Assert.Null(run.SnapshotGeneratedAt);
        using var counts = JsonDocument.Parse(run.CountsJson!);
        Assert.Equal(1, counts.RootElement.GetProperty("screening").GetProperty("roleCalls").GetInt32());
        Assert.Equal(1, counts.RootElement.GetProperty("prefilterAfterScreening").GetProperty("roleOutcomes").GetProperty("wouldRemove").GetInt32());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_with_unpriced_model_exits_1_without_calling_the_factory()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var runs = await RunCountAsync(w);
        var factoryCalls = 0;

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey), ("Screening:Model", "other-model")),
            (_, _) => { factoryCalls++; return SalesModel(); }, "screen", "role", "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains("No prices for model 'other-model'; screening runs only with a priced model.", err);
        Assert.Equal(0, factoryCalls);
        Assert.Equal(runs, await RunCountAsync(w));
        Assert.DoesNotContain(SentinelKey, output + err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_with_unpriced_model_skips_screening_and_ingests()
    {
        using var w = await WorldAsync();
        var factoryCalls = 0;

        var (code, output, err) = TestCli.Run(
            Settings(w, ("Screening:Enabled", "true"), ("Screening:Model", "other-model"), ("Anthropic:ApiKey", SentinelKey)),
            (_, _) => { factoryCalls++; return SalesModel(); }, "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("screening skipped: No prices for model 'other-model'", output);
        Assert.Contains("run succeeded", output);
        Assert.Equal(0, factoryCalls);
        Assert.DoesNotContain(SentinelKey, output + err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Missing_key_exits_1_without_echoing_secrets()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var runs = await RunCountAsync(w);
        var model = SalesModel();

        var (code, output, err) = TestCli.Run(Settings(w), WhenKeyed(model), "screen", "role", "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains(ApiKey.ConfigurationKey, err);
        Assert.Contains(ApiKey.EnvironmentName, err);
        Assert.Contains("user secrets", err);
        Assert.DoesNotContain(SentinelKey, output + err);
        Assert.Empty(model.Requests);
        Assert.Equal(runs, await RunCountAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_apply_needs_no_key_and_applies_profile_change()
    {
        using var w = await WorldAsync();
        Ingest(w);
        Assert.Equal(0, TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(SalesModel()),
            "screen", "role", "--connection", w.ConnectionString).Code);
        Assert.Equal(VerdictValues.StateFlagged, (await VerdictAsync(w, "s1")).State);

        var profile = JsonNode.Parse(TestProfiles.FixtureJson())!;
        profile["rules"] = new JsonObject { ["enabled"] = new JsonArray("role") };
        await w.SeedProfileAsync(profile.ToJsonString(), Ct);

        var (code, output, err) = TestCli.Run(Settings(w), "screen", "apply", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("1 removed", output);
        var v = await VerdictAsync(w, "s1");
        Assert.Equal((VerdictValues.StateRemoved, "role"), (v.State, v.RemovedBy));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_reports_busy_when_locked()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var model = SalesModel();

        await using (var held = await RunLock.TryAcquireAsync(w.ConnectionString, Ct))
        {
            Assert.NotNull(held);
            var (code, _, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
                "screen", "role", "--connection", w.ConnectionString);
            Assert.Equal(1, code);
            Assert.Contains(IngestRun.BusyMessage, err);
        }

        Assert.Empty(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_skips_screening_when_disabled()
    {
        using var w = await WorldAsync();
        var model = SalesModel();

        var (code, _, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), (_, _) => model, "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Empty(model.Requests);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        Assert.False(counts.RootElement.TryGetProperty("screening", out _));
        Assert.False(counts.RootElement.TryGetProperty("prefilterAfterScreening", out _));
    }
}
