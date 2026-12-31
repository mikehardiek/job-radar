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

/// <summary>
/// <c>screen role</c>, <c>screen apply</c> and the role check inside <c>run</c>, through the CLI with a fake model. The
/// environment reader of the test settings returns null and no test supplies the real adapter, so nothing here can reach
/// the API.
/// </summary>
public abstract class ScreenCliTestBase
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    private protected static readonly DateTimeOffset T0 = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A key-shaped value that must never be echoed. It is not a real key.</summary>
    private protected const string SentinelKey = "test-key-not-real-0123456789";

    private protected const string SalesText =
        "About the role. You will own the sales pipeline for the region and run product demos for prospects. "
        + "You will partner with account executives on renewals. ";

    private protected const string SalesRole =
        """{"role_family":"sales_or_presales","writes_code_share":"little","confidence":"high","quote":"you will own the sales pipeline"}""";
    private protected const string VerifierNo = """{"mostly_writes_code":"no","quote":"partner with account executives on renewals"}""";

    private protected static async Task<IngestWorld> WorldAsync()
    {
        var w = new IngestWorld(T0);
        await w.SeedProfileAsync(ct: Ct);
        w.Publish(new FixtureSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Slices = { ["greenhouse"] = [new("s1", Description: SalesText + FixtureJob.TextFor("s1"))] },
            TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
        });
        return w;
    }

    private protected static Dictionary<string, string?> Settings(IngestWorld w, params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Ingest:SourceFolder"] = w.SourceDir,
            ["Ingest:ArchiveFolder"] = w.ArchiveDir,
            ["Ingest:DuckDbTempDirectory"] = Path.Combine(w.Root, "duckdb-tmp"),
            ["Ingest:DuckDbThreads"] = "1",
            ["Ingest:DuckDbMemoryLimit"] = "256MB",
        };
        foreach (var (key, value) in extra) settings[key] = value;
        return settings;
    }

    private protected static FakeScreeningModel SalesModel()
        => new(fallback: r => FakeScreeningModel.Ok(r.Kind == ScreeningKinds.Role ? SalesRole : VerifierNo));

    /// <summary>
    /// The fake, but only when a key resolves through the reader the CLI hands over (in tests it returns null, so only a
    /// configuration key counts), the same way the shipped factory resolves it.
    /// </summary>
    private protected static Func<IConfiguration, Func<string, EnvironmentVariableTarget, string?>, IScreeningModel?> WhenKeyed(FakeScreeningModel model)
        => (c, environment) => ApiKey.Resolve(c, environment) is null ? null : model;

    /// <summary>
    /// Answers like <see cref="SalesModel"/> but with a cost too large for its column (decimal(10,6)), so storing the row
    /// fails and the screening step throws.
    /// </summary>
    private protected static FakeScreeningModel UnstorableModel()
        => new(fallback: _ => new ModelResult(SalesRole, "end_turn", 1000, 100, 0, 0, 100_000m, UsageKnown: true, Error: null));

    private protected static async Task<VerdictRow> VerdictAsync(IngestWorld w, string atsId)
    {
        await using var db = w.Db();
        var id = (await db.Jobs.AsNoTracking().SingleAsync(j => j.AtsId == atsId, Ct)).Id;
        return await db.Verdicts.AsNoTracking().SingleAsync(v => v.JobId == id, Ct);
    }

    private protected static async Task<RunRow> LastRunAsync(IngestWorld w)
    {
        await using var db = w.Db();
        return await db.Runs.AsNoTracking().OrderByDescending(r => r.Id).FirstAsync(Ct);
    }

    private protected static async Task<int> RunCountAsync(IngestWorld w)
    {
        await using var db = w.Db();
        return await db.Runs.CountAsync(Ct);
    }

    private protected static void Ingest(IngestWorld w)
    {
        var (code, _, err) = TestCli.Run(Settings(w), "run", "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
    }

    private protected const string SoftwareRole =
        """{"role_family":"backend_fullstack_frontend","writes_code_share":"most","confidence":"high","quote":"Staff Software Engineer"}""";

    private protected const string FactsText = FactFixtures.EvidenceA + "\n" + FactFixtures.EvidenceB;

    private protected static async Task<IngestWorld> FactsWorldAsync()
    {
        var w = new IngestWorld(T0);
        await w.SeedProfileAsync(ct: Ct);
        w.Publish(new FixtureSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Slices = { ["greenhouse"] = [new("s1", Description: FactsText + " " + FixtureJob.TextFor("s1"))] },
            TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
        });
        return w;
    }

    /// <summary>Answers each request by its kind with the synthetic role and fact answers.</summary>
    private protected static FakeScreeningModel FactsModel()
        => new(fallback: r => FakeScreeningModel.Ok(r.Kind switch
        {
            ScreeningKinds.Role => SoftwareRole,
            ScreeningKinds.ScreenA => FactFixtures.AJson(),
            ScreeningKinds.ScreenB => FactFixtures.BJson(),
            _ => throw new InvalidOperationException($"unexpected {r.Kind} call"),
        }));

    private protected static string[] KindsOf(FakeScreeningModel model) => [.. model.Requests.Select(q => q.Kind).Order(StringComparer.Ordinal)];

    // ---- screen rules, and the recheck before every rebuild ----

    private protected const string RulesRole =
        """{"role_family":"backend_fullstack_frontend","writes_code_share":"most","confidence":"high","quote":"5 years of Fortran required"}""";

    /// <summary>The language rule enforcing and the clearance rule in shadow, Fortran required, and a posting that has both.</summary>
    private protected static async Task<IngestWorld> RulesWorldAsync()
    {
        var w = new IngestWorld(T0);
        var profile = JsonNode.Parse(TestProfiles.FixtureJson())!;
        profile["prune"] = new JsonObject
        {
            ["rules"] = new JsonArray(PruneRules.Language, PruneRules.Clearance),
            ["languages"] = new JsonObject { ["required"] = new JsonArray("Fortran") },
        };
        profile["rules"] = new JsonObject { ["enabled"] = new JsonArray(PruneRules.Language) };
        await w.SeedProfileAsync(profile.ToJsonString(), Ct);
        PublishRules(w, DateTimeOffset.UtcNow.AddHours(-1));
        return w;
    }

    private protected static void PublishRules(IngestWorld w, DateTimeOffset generatedAt) => w.Publish(new FixtureSnapshot
    {
        GeneratedAt = generatedAt,
        Slices = { ["greenhouse"] = [new("s1", Description: RuleFixtures.Text + FixtureJob.TextFor("s1"))] },
        TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
    });

    /// <summary>Answers the role check, the facts reads and both rules' second checks.</summary>
    private protected static FakeScreeningModel RulesModel()
        => new(fallback: r => FakeScreeningModel.Ok(r.Kind switch
        {
            ScreeningKinds.Role => RulesRole,
            ScreeningKinds.ScreenA => RuleFixtures.ClearanceAJson(),
            ScreeningKinds.ScreenB => RuleFixtures.FortranBJson(),
            ScreeningKinds.Verify when r.SystemPrompt == ScreeningPrompts.RuleVerify(PruneRules.Clearance) => RuleFixtures.ClearanceAgrees,
            ScreeningKinds.Verify when r.SystemPrompt == ScreeningPrompts.RuleVerify(PruneRules.Language) => RuleFixtures.LanguageAgrees,
            _ => throw new InvalidOperationException($"unexpected {r.Kind} call"),
        }));

    private protected static int RuleCalls(FakeScreeningModel model) => model.Requests.Count(q => q.Kind == ScreeningKinds.Verify);

    /// <summary>The rules world after <c>screen role</c> and <c>screen facts</c>.</summary>
    private protected static async Task<(IngestWorld World, FakeScreeningModel Model, Dictionary<string, string?> Key)> ReadRulesWorldAsync()
    {
        var w = await RulesWorldAsync();
        Ingest(w);
        var model = RulesModel();
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(model), "screen", "role", "--connection", w.ConnectionString).Code);
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(model), "screen", "facts", "--connection", w.ConnectionString).Code);
        return (w, model, key);
    }

    /// <summary>The rules world with s1 removed by the language rule and flagged by the clearance rule.</summary>
    private protected static async Task<(IngestWorld World, FakeScreeningModel Model, Dictionary<string, string?> Key)> RemovedRulesWorldAsync()
    {
        var (w, model, key) = await ReadRulesWorldAsync();
        var (code, _, err) = TestCli.Run(key, WhenKeyed(model), "screen", "rules", "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        var v = await VerdictAsync(w, "s1");
        Assert.Equal((VerdictValues.StateRemoved, PruneRules.Language), (v.State, v.RemovedBy));
        return (w, model, key);
    }

    /// <summary>Moves every stored fact and rule second-check row to the previous check version, as an upgrade finds them.</summary>
    private protected static async Task BumpCheckVersionsAsync(IngestWorld w)
    {
        var old = FactChecks.Version - 1;
        await using var db = w.Db();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE Screenings SET ChecksJson = JSON_MODIFY(ChecksJson, '$.version', {old}) WHERE Kind IN ('screen_a', 'screen_b')", Ct);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE Screenings SET ChecksJson = JSON_MODIFY(ChecksJson, '$.text_version', {old}) WHERE Kind = 'verify' AND [Rule] <> 'role'", Ct);
        Assert.Equal(4, await StaleRowsAsync(w));
    }

    /// <summary>Fact and rule second-check rows whose stored check version is not the current one.</summary>
    private protected static async Task<int> StaleRowsAsync(IngestWorld w)
    {
        await using var db = w.Db();
        var rows = await db.Screenings.AsNoTracking()
            .Where(s => s.ChecksJson != null && (s.Kind == ScreeningKinds.ScreenA || s.Kind == ScreeningKinds.ScreenB || (s.Kind == ScreeningKinds.Verify && s.Rule != "role")))
            .Select(s => new { s.Kind, s.ChecksJson }).ToListAsync(Ct);
        return rows.Count(r => JsonDocument.Parse(r.ChecksJson!).RootElement
            .GetProperty(r.Kind == ScreeningKinds.Verify ? "text_version" : "version").GetInt32() != FactChecks.Version);
    }

    private protected static async Task<(string State, string? Override, string? RemovedBy, string? Reason, string? Flags, int Changes)> StateAsync(IngestWorld w)
    {
        var v = await VerdictAsync(w, "s1");
        await using var db = w.Db();
        return (v.State, v.OverrideState, v.RemovedBy, v.OverrideReason, v.OverrideFlagsJson, await db.VerdictChanges.CountAsync(Ct));
    }
}
