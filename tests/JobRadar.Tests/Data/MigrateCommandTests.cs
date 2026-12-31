using JobRadar.Data.Entities;
using JobRadar.Worker;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Data;

// Each test owns its database: a successful downgrade drops the tables.
public class MigrateCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (int Code, string Out, string Err) Run(SqlFixture f, params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = TestCli.Run([.. args, "--connection", f.ConnectionString], o, e);
        return (code, o.ToString(), e.ToString());
    }

    private static async Task<IReadOnlyList<string>> AppliedAsync(SqlFixture f)
    {
        await using var db = f.NewContext();
        return [.. await db.Database.GetAppliedMigrationsAsync(Ct)];
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Downgrade_with_data_is_refused_and_changes_nothing()
    {
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
        {
            db.Decisions.Add(new DecisionRow { Scope = DecisionScope.Company, Company = "Acme", CompanyNorm = "acme", Kind = DecisionKind.Note, Reason = "r" });
            await db.SaveChangesAsync(Ct);
        }

        var before = await AppliedAsync(f);
        var (code, _, err) = Run(f, "db", "migrate", "--to", "0");

        Assert.Equal(1, code);
        Assert.Contains("Decisions", err);
        Assert.Equal(before, await AppliedAsync(f));
        await using var check = f.NewContext();
        Assert.Equal(1, await check.Decisions.CountAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Downgrade_of_an_empty_database_is_allowed()
    {
        using var f = new SqlFixture();
        var (code, _, err) = Run(f, "db", "migrate", "--to", "0");

        Assert.True(code == 0, err);
        Assert.Empty(await AppliedAsync(f));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unknown_migration_name_is_a_validation_error()
    {
        using var f = new SqlFixture();
        var before = await AppliedAsync(f);
        var (code, _, err) = Run(f, "db", "migrate", "--to", "20200101000000_DoesNotExist");

        Assert.Equal(1, code);
        Assert.Contains("20200101000000_DoesNotExist", err);
        Assert.DoesNotContain("Unexpected failure", err);
        Assert.Equal(before, await AppliedAsync(f));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Migrating_to_the_current_migration_by_name_succeeds()
    {
        using var f = new SqlFixture();
        var latest = (await AppliedAsync(f))[^1];
        await using (var db = f.NewContext())
        {
            db.Decisions.Add(new DecisionRow { Scope = DecisionScope.Company, Company = "Acme", CompanyNorm = "acme", Kind = DecisionKind.Note, Reason = "r" });
            await db.SaveChangesAsync(Ct);
        }

        var (code, _, err) = Run(f, "db", "migrate", "--to", latest);
        Assert.True(code == 0, err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Migrate_creates_the_schema_in_a_database_that_does_not_exist_yet()
    {
        var connection = SqlFixture.NewDatabaseConnectionString();
        try
        {
            var (code, output, err) = TestCli.Run("db", "migrate", "--connection", connection);
            Assert.True(code == 0, err);
            Assert.Contains("Database is up to date.", output);

            await using var db = new JobRadar.Data.JobRadarDbContext(
                new DbContextOptionsBuilder<JobRadar.Data.JobRadarDbContext>().UseSqlServer(connection).Options);
            Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync(Ct));
            Assert.Equal(0, await db.Decisions.CountAsync(Ct));
            Assert.Equal(0, await db.Applications.CountAsync(Ct));
            Assert.Equal(0, await db.Profiles.CountAsync(Ct));
        }
        finally
        {
            SqlFixture.Drop(connection);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Migrate_warns_and_exits_1_when_the_database_is_ahead_of_the_code()
    {
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES ('29990101000000_FromTheFuture', '10.0.0')", Ct);
        }

        var before = await AppliedAsync(f);
        var (code, output, err) = Run(f, "db", "migrate");

        Assert.Equal(1, code);
        Assert.Contains("ahead", err);
        Assert.Contains("29990101000000_FromTheFuture", err);
        Assert.DoesNotContain("up to date", output);
        Assert.Equal(before, await AppliedAsync(f));
    }
}
