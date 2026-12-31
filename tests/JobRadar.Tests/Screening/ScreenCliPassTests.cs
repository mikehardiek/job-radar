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

/// <summary>Passes run through the CLI: facts, recheck, apply, and stops on API errors or rejections.</summary>
public sealed class ScreenCliPassTests : ScreenCliTestBase
{
    [Fact, Trait("Category", "Integration")]
    public async Task Screen_facts_end_to_end_shows_kept()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var model = FactsModel();
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(model), "screen", "role", "--connection", w.ConnectionString).Code);
        Assert.Equal([ScreeningKinds.Role], KindsOf(model));

        var (code, output, err) = TestCli.Run(key, WhenKeyed(model), "screen", "facts", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("screen facts: 0 role checks, 0 second checks, 2 fact reads, 0 rule checks, 0 rechecked, 0 failed, 0 left for the cap, 0 without description, $0.", output);
        Assert.Contains("fact outcomes: 1 read, 0 partly read, 0 not read (flagged), 0 not screened", output);
        Assert.Equal(3, model.Requests.Count);
        var v = await VerdictAsync(w, "s1");
        Assert.Equal(VerdictValues.StateKept, v.State);
        var flags = JsonSerializer.Deserialize<string[]>(v.OverrideFlagsJson!)!;
        foreach (var flag in new[]
        {
            "agency, client not named", "contract or W2", "heavy travel", "staff-level",
            "mostly mentoring", "devrel", "org-wide scope",
        })
            Assert.Contains(flag, flags);
        Assert.DoesNotContain(flags, f => f.Contains("read it", StringComparison.Ordinal) || f.StartsWith("unverified", StringComparison.Ordinal));
        Assert.DoesNotContain(SentinelKey, output + err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_makes_no_fact_calls()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var model = FactsModel();

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "screen", "role", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Equal([ScreeningKinds.Role], KindsOf(model));
        Assert.Contains("screen role: 1 role checks, 0 second checks, 0 fact reads, 0 rule checks, 0 rechecked, 0 failed", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_with_screening_enabled_runs_all_passes_and_job_is_kept()
    {
        using var w = await FactsWorldAsync();
        var model = FactsModel();

        var (code, output, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey)),
            WhenKeyed(model), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("screening: 1 role checks, 0 second checks, 2 fact reads, 0 rule checks, 0 rechecked, 0 failed", output);
        Assert.Equal(3, model.Requests.Count);
        Assert.Equal(VerdictValues.StateKept, (await VerdictAsync(w, "s1")).State);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        Assert.Equal(2, counts.RootElement.GetProperty("screening").GetProperty("factCalls").GetInt32());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_recheck_needs_no_key()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(FactsModel()), "screen", "role", "--connection", w.ConnectionString).Code);
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(FactsModel()), "screen", "facts", "--connection", w.ConnectionString).Code);
        await using (var db = w.Db())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE Screenings SET ChecksJson = NULL WHERE Kind IN ('screen_a', 'screen_b')", Ct);
        }
        var factoryCalls = 0;

        var (code, output, err) = TestCli.Run(Settings(w), (_, _) => { factoryCalls++; return null; },
            "screen", "recheck", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Equal(0, factoryCalls);
        Assert.Contains("screen recheck: 2 rechecked", output);
        Assert.Contains("fact outcomes: 1 read", output);
        Assert.Equal(VerdictValues.StateKept, (await VerdictAsync(w, "s1")).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_recheck_runs_with_an_unpriced_model()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(FactsModel()), "screen", "role", "--connection", w.ConnectionString).Code);
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(FactsModel()), "screen", "facts", "--connection", w.ConnectionString).Code);
        await using (var db = w.Db())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE Screenings SET ChecksJson = NULL WHERE Kind IN ('screen_a', 'screen_b')", Ct);
        }

        var (code, output, err) = TestCli.Run(Settings(w, ("Screening:Model", "other-model")), (_, _) => null,
            "screen", "recheck", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.DoesNotContain("No prices", err);
        Assert.Contains("screen recheck: 0 rechecked", output);   // the stored rows are another model's key
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_recheck_failure_prints_no_count()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(FactsModel()), "screen", "role", "--connection", w.ConnectionString).Code);
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(FactsModel()), "screen", "facts", "--connection", w.ConnectionString).Code);
        await using (var db = w.Db())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE Screenings SET ChecksJson = NULL WHERE Kind IN ('screen_a', 'screen_b')", Ct);
            // The recheck's UPDATE now fails, so the step throws.
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Screenings WITH NOCHECK ADD CONSTRAINT CK_Test_NoChecks CHECK (ChecksJson IS NULL)", Ct);
        }

        var (code, output, err) = TestCli.Run(Settings(w), (_, _) => null, "screen", "recheck", "--connection", w.ConnectionString);

        Assert.Equal(2, code);
        // The recheck before the prefilter pass fails the same way, so no pass runs on the stale checks and the command fails.
        Assert.Contains("screen recheck failed", err);
        Assert.Equal(RunValues.StateFailed, (await LastRunAsync(w)).State);
        Assert.DoesNotContain("rechecked", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_facts_with_unpriced_model_exits_1_without_calling_the_factory()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var factoryCalls = 0;

        var (code, _, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey), ("Screening:Model", "other-model")),
            (_, _) => { factoryCalls++; return FactsModel(); }, "screen", "facts", "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains("No prices for model 'other-model'; screening runs only with a priced model.", err);
        Assert.Equal(0, factoryCalls);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Apply_prints_fact_counts()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);

        var (code, output, err) = TestCli.Run(Settings(w), "screen", "apply", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("fact outcomes: 0 read, 0 partly read, 0 not read (flagged), 0 not screened", output);
    }

    [Fact]
    public void Summary_names_each_kind_stopped_on_rejections()
    {
        using var output = new StringWriter();
        var r = new ScreeningResult(1, 0, 2, 0, 3, 0, 0, false, false, 0m) { RejectedKinds = [ScreeningKinds.ScreenB] };

        Cli.WriteScreeningSummary("screen facts", r, output);

        Assert.Contains("screen_b calls stopped after repeated request rejections", output.ToString());
        Assert.DoesNotContain("stopped after repeated API errors", output.ToString());
    }

    [Fact]
    public void Summary_names_each_kind_stopped_on_its_own_errors()
    {
        using var output = new StringWriter();
        var r = new ScreeningResult(1, 0, 2, 0, 3, 0, 0, false, false, 0m) { ErrorStoppedKinds = [ScreeningKinds.ScreenB] };

        Cli.WriteScreeningSummary("screen facts", r, output);

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("screen_b calls stopped after repeated API errors", lines);
        Assert.DoesNotContain("stopped after repeated API errors", lines);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_stopped_on_api_errors_exits_3()
    {
        using var w = await WorldAsync();
        Ingest(w);
        // A connection that never opens (a refused key exits 2 with its own error: Screen_role_with_a_refused_key_...).
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed());

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey), ("Screening:MaxConsecutiveErrors", "1")),
            WhenKeyed(model), "screen", "role", "--connection", w.ConnectionString);

        Assert.True(code == Cli.ExitScreeningStopped, $"exit {code}: {err}");
        Assert.Equal(3, Cli.ExitScreeningStopped);
        Assert.Contains("stopped after repeated API errors", output);
        Assert.Contains("screen role: role outcomes: ", output);
        Assert.DoesNotContain(SentinelKey, output + err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_facts_stopped_on_api_errors_exits_3()
    {
        using var w = await FactsWorldAsync();
        Ingest(w);
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey), ("Screening:MaxConsecutiveErrors", "1"));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(FactsModel()), "screen", "role", "--connection", w.ConnectionString).Code);
        // A answers; B fails, which at a limit of 1 stops the run.
        var model = new FakeScreeningModel(fallback: r => r.Kind == ScreeningKinds.ScreenA
            ? FakeScreeningModel.Ok(FactFixtures.AJson())
            : FakeScreeningModel.Failed("timed out", FailureKind.MaybeBilled));

        var (code, output, err) = TestCli.Run(key, WhenKeyed(model), "screen", "facts", "--connection", w.ConnectionString);

        Assert.True(code == Cli.ExitScreeningStopped, $"exit {code}: {err}");
        Assert.Contains("stopped after repeated API errors", output);
        Assert.Contains("fact outcomes: ", output);
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        var screening = counts.RootElement.GetProperty("screening");
        Assert.True(screening.GetProperty("stoppedOnErrors").GetBoolean());
        Assert.Empty(screening.GetProperty("errorStoppedKinds").EnumerateArray());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screen_role_with_a_kind_stopped_on_rejections_exits_3()
    {
        using var w = new IngestWorld(T0);
        await w.SeedProfileAsync(ct: Ct);
        w.Publish(new FixtureSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Slices =
            {
                ["greenhouse"] = [.. new[] { "s1", "s2", "s3" }.Select(id => new FixtureJob(id, Description: SalesText + FixtureJob.TextFor(id)))],
            },
            TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
        });
        Ingest(w);
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("bad request", FailureKind.Rejected, 400));

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "screen", "role", "--connection", w.ConnectionString);

        Assert.True(code == Cli.ExitScreeningStopped, $"exit {code}: {err}");
        Assert.Equal(ScreeningService.PreAnswerRejectionLimit, model.Requests.Count);
        Assert.Contains("role calls stopped after repeated request rejections", output);
        Assert.DoesNotContain("stopped after repeated API errors", output);
    }
}
