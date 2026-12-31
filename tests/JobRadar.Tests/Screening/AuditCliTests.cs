using System.Text.Json;
using JobRadar.Ingest;
using JobRadar.Tests.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Screening;

/// <summary><c>audit prefilter</c>, the audit inside <c>run</c> and its rates in the report, through the CLI with a fake model.</summary>
public sealed class AuditCliTests : ScreenCliTestBase
{
    /// <summary>A world with s1, whose published pay is below the floor (removed by the prefilter for salary, after its text is fetched), and s2, kept; both with sales text.</summary>
    private static async Task<IngestWorld> LowPayWorldAsync()
    {
        var w = new IngestWorld(T0);
        await w.SeedProfileAsync(ct: Ct);
        w.Publish(new FixtureSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Slices =
            {
                ["greenhouse"] =
                [
                    new("s1", Description: SalesText + FixtureJob.TextFor("s1"), SalaryMin: 50_000, SalaryMax: 60_000, SalaryCurrency: "USD", SalaryPeriod: "YEAR"),
                    new("s2", Description: SalesText + FixtureJob.TextFor("s2")),
                ],
            },
            TenantStatus = [("greenhouse", "example", "Example Co", "ok")],
        });
        return w;
    }

    /// <summary>The world after one run, with s1 removed by the prefilter for <c>title</c> (set by hand) so the role check can judge it.</summary>
    private static async Task<IngestWorld> TitleRemovedWorldAsync()
    {
        var w = await WorldAsync();
        Ingest(w);
        await using var db = w.Db();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE Verdicts SET PrefilterRemovedBy = 'title', PrefilterReason = 'title', State = 'removed', RemovedBy = 'title', RemovedReason = 'title'", Ct);
        return w;
    }

    private static async Task<int> AuditRowsAsync(IngestWorld w)
    {
        await using var db = w.Db();
        return await db.PrefilterAudits.CountAsync(Ct);
    }

    private static async Task<int> ScreeningRowsAsync(IngestWorld w)
    {
        await using var db = w.Db();
        return await db.Screenings.CountAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_dry_run_makes_no_call_and_writes_no_row()
    {
        using var w = await TitleRemovedWorldAsync();
        var model = SalesModel();

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "audit", "prefilter", "--dry-run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("audit prefilter (dry run): 1 jobs drawn (title 1), 0 need no call", output);
        Assert.Empty(model.Requests);
        Assert.Equal((0, 0), (await AuditRowsAsync(w), await ScreeningRowsAsync(w)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_refuses_when_run_lock_is_held()
    {
        using var w = await TitleRemovedWorldAsync();
        await using var held = await RunLock.TryAcquireAsync(w.ConnectionString, Ct);
        Assert.NotNull(held);

        var (code, _, err) = TestCli.Run(Settings(w), "audit", "prefilter", "--dry-run", "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains(IngestRun.BusyMessage, err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_refuses_an_unpriced_model()
    {
        using var w = await TitleRemovedWorldAsync();
        var (code, _, err) = TestCli.Run(Settings(w, ("Screening:Model", "unpriced-model")), "audit", "prefilter", "--dry-run", "--connection", w.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains("unpriced-model", err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_rate_line_format()
    {
        using var w = await TitleRemovedWorldAsync();
        var model = SalesModel();

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "audit", "prefilter", "--max-usd", "0.05", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("audit prefilter: 1 jobs drawn (title 1), 0 retried, 0 without description", output);
        // A sales role confirmed by the second check: the AI would remove the job too.
        Assert.Contains("title: 0 wrong of 1 (0.0%, 95% CI 0.0% to 79.3%), 0 cannot tell", output);
        Assert.Equal(1, await AuditRowsAsync(w));
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Report_shows_audit_rates()
    {
        using var w = await TitleRemovedWorldAsync();
        var key = Settings(w, ("Anthropic:ApiKey", SentinelKey));
        Assert.Equal(0, TestCli.Run(key, WhenKeyed(SalesModel()), "audit", "prefilter", "--connection", w.ConnectionString).Code);
        var file = Path.Combine(w.Root, "report.md");

        var (code, _, err) = TestCli.Run(key, "report", "write", "--to", file, "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("- title: 0 wrong of 1 (0.0%, 95% CI 0.0% to 79.3%), 0 cannot tell", File.ReadAllText(file));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Audit_off_by_default_in_run()
    {
        using var w = await LowPayWorldAsync();
        var model = SalesModel();

        var (code, _, err) = TestCli.Run(Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Equal(0, await AuditRowsAsync(w));
        Assert.Equal(2, model.Requests.Count);   // s2's role check and second check only
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        Assert.False(counts.RootElement.TryGetProperty("audit", out _));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_with_audit_enabled_records_audit_counts()
    {
        using var w = await LowPayWorldAsync();
        var model = SalesModel();

        var (code, _, err) = TestCli.Run(
            Settings(w, ("Screening:Enabled", "true"), ("Anthropic:ApiKey", SentinelKey), ("Audit:Enabled", "true")), WhenKeyed(model),
            "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Equal(1, await AuditRowsAsync(w));
        using var counts = JsonDocument.Parse((await LastRunAsync(w)).CountsJson!);
        var audit = counts.RootElement.GetProperty("audit");
        Assert.Equal(1, audit.GetProperty("sampled").GetInt32());
        Assert.Equal(0, audit.GetProperty("retried").GetInt32());
        Assert.Equal(1, audit.GetProperty("byReason").GetProperty("salary").GetInt32());
        Assert.False(counts.RootElement.GetProperty("screening").TryGetProperty("audit", out _));
        Assert.Equal(4, model.Requests.Count);   // s2 by the screening, s1 by the audit
        var v = await VerdictAsync(w, "s1");
        Assert.Equal(("removed", "salary"), (v.State, v.RemovedBy));
    }
}
