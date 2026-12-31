using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Data;

/// <summary>
/// Stored CompanyNorm/TitleNorm written by an older Normalize must not be
/// silently mixed with new ones. Imports refuse; restore stays byte-faithful but tells the user.
/// </summary>
public sealed class StaleNormsTests(SqlFixture fixture) : IClassFixture<SqlFixture>, IDisposable
{
    private const string StaleMessage = "Stored normalized names are out of date; run `db renormalize` first.";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jobradar-stale-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static DecisionRow Decision(string company, string companyNorm, DecisionScope scope = DecisionScope.Company,
        string? title = null, string? titleNorm = null)
        => new() { Scope = scope, Company = company, CompanyNorm = companyNorm, Title = title, TitleNorm = titleNorm, Kind = DecisionKind.Exclude, Reason = "r" };

    private static async Task SeedAsync(SqlFixture f, params DecisionRow[] decisions)
    {
        await using var db = f.NewContext();
        await db.Applications.ExecuteDeleteAsync(Ct);
        await db.Decisions.ExecuteDeleteAsync(Ct);
        await db.Profiles.ExecuteDeleteAsync(Ct);
        db.Decisions.AddRange(decisions);
        await db.SaveChangesAsync(Ct);
    }

    private async Task<(int Decisions, int Applications)> CountsAsync()
    {
        await using var db = fixture.NewContext();
        return (await db.Decisions.CountAsync(Ct), await db.Applications.CountAsync(Ct));
    }

    private string WriteFile(string name, string json)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, json);
        return path;
    }

    private const string DecisionsFile = """
        { "decisions": [
          { "scope": "company", "company": "Co-op Bank", "kind": "exclude", "reason": "r" },
          { "scope": "company", "company": "Globex", "kind": "exclude", "reason": "r" }
        ] }
        """;

    private const string TrackerFile = """
        [ { "company": "Initech", "title": "Platform Engineer", "status": "applied" } ]
        """;

    [Fact, Trait("Category", "Integration")]
    public async Task Import_decisions_refuses_when_a_stored_company_norm_is_stale()
    {
        // "-op bank" is what an older Normalize stored for "Co-op Bank"; the current one gives "co op bank".
        await SeedAsync(fixture, Decision("Co-op Bank", "-op bank"));
        var file = WriteFile("d.json", DecisionsFile);

        var (code, output, err) = TestCli.Run("import", "decisions", "--file", file, "--connection", fixture.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains(StaleMessage, err);
        Assert.DoesNotContain("added", output);
        Assert.Equal((1, 0), await CountsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Import_decisions_refuses_when_a_stored_title_norm_is_stale()
    {
        await SeedAsync(fixture, Decision("Globex", "globex", DecisionScope.Req, "Senior​ Engineer", "senior​ engineer"));
        var file = WriteFile("d.json", DecisionsFile);

        var (code, _, err) = TestCli.Run("import", "decisions", "--file", file, "--connection", fixture.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains(StaleMessage, err);
        Assert.Equal((1, 0), await CountsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Import_decisions_runs_after_renormalize_and_skips_the_existing_decision()
    {
        await SeedAsync(fixture, Decision("Co-op Bank", "-op bank"));
        var file = WriteFile("d.json", DecisionsFile);
        Assert.Equal(0, TestCli.Run("db", "renormalize", "--connection", fixture.ConnectionString).Code);

        var (code, output, err) = TestCli.Run("import", "decisions", "--file", file, "--connection", fixture.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("added 1, skipped 1", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Import_decisions_with_current_norms_is_not_refused()
    {
        await SeedAsync(fixture, Decision("Co-op Bank", "co op bank"));
        var file = WriteFile("d.json", DecisionsFile);

        var (code, output, err) = TestCli.Run("import", "decisions", "--file", file, "--connection", fixture.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("added 1, skipped 1", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Import_tracker_refuses_when_a_stored_decision_norm_is_stale()
    {
        await SeedAsync(fixture, Decision("Co-op Bank", "-op bank"));
        var file = WriteFile("t.json", TrackerFile);

        var (code, _, err) = TestCli.Run(["import", "tracker", "--file", file, "--connection", fixture.ConnectionString]);

        Assert.Equal(1, code);
        Assert.Contains(StaleMessage, err);
        Assert.Equal((1, 0), await CountsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_of_a_backup_with_stale_norms_succeeds_byte_faithfully_and_says_to_renormalize()
    {
        await SeedAsync(fixture, Decision("Co-op Bank", "-op bank"), Decision("Globex", "globex"));
        Assert.Equal(0, TestCli.Run("backup", "export", "--to", _dir, "--name", "bk", "--connection", fixture.ConnectionString).Code);
        using var b = new SqlFixture();

        var (code, output, err) = TestCli.Run("backup", "restore", "--from", _dir, "--name", "bk", "--connection", b.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("backup restored", output);
        Assert.Contains("run `db renormalize`", output);
        await using var db = b.NewContext();
        Assert.Equal(["-op bank", "globex"], await db.Decisions.OrderBy(d => d.Id).Select(d => d.CompanyNorm).ToListAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_of_a_current_backup_prints_no_renormalize_notice()
    {
        await SeedAsync(fixture, Decision("Co-op Bank", "co op bank"));
        Assert.Equal(0, TestCli.Run("backup", "export", "--to", _dir, "--name", "bk", "--connection", fixture.ConnectionString).Code);
        using var b = new SqlFixture();

        var (code, output, err) = TestCli.Run("backup", "restore", "--from", _dir, "--name", "bk", "--connection", b.ConnectionString);

        Assert.True(code == 0, err);
        Assert.DoesNotContain("renormalize", output + err);
    }
}
