using JobRadar.Data;
using JobRadar.Data.Entities;
using JobRadar.Worker;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Data;

public class SchemaTests(SqlFixture fixture) : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string SamplePath => TestProfiles.FixturePath();

    [Fact, Trait("Category", "Integration")]
    public async Task Application_round_trips_with_dates_and_enum()
    {
        await using (var db = fixture.NewContext())
        {
            db.Applications.Add(new ApplicationRow
            {
                Company = "Acme Widgets", CompanyNorm = "acme widgets", Title = "Senior Engineer",
                TitleNorm = "senior engineer", Status = ApplicationStatus.Applied,
                ResumeVariant = "Backend", AppliedOn = new DateOnly(2026, 11, 2), Source = "ui",
            });
            await db.SaveChangesAsync(Ct);
        }

        await using var db2 = fixture.NewContext();
        var a = await db2.Applications.SingleAsync(x => x.CompanyNorm == "acme widgets", Ct);
        Assert.Equal(ApplicationStatus.Applied, a.Status);
        Assert.Equal(new DateOnly(2026, 11, 2), a.AppliedOn);
        Assert.Equal("Backend", a.ResumeVariant);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Status_is_stored_as_text()
    {
        await using (var db = fixture.NewContext())
        {
            db.Applications.Add(new ApplicationRow
            {
                Company = "Globex", CompanyNorm = "globex", Title = "Engineer", TitleNorm = "engineer",
                Status = ApplicationStatus.JobFilled, Source = "ui",
            });
            await db.SaveChangesAsync(Ct);
        }

        await using var db2 = fixture.NewContext();
        var raw = await db2.Database
            .SqlQuery<string>($"SELECT Status AS Value FROM Applications WHERE CompanyNorm = 'globex'")
            .SingleAsync(Ct);
        Assert.Equal("JobFilled", raw);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Profile_id_other_than_1_is_rejected()
    {
        await using var db = fixture.NewContext();
        db.Profiles.Add(new ProfileRow { Id = 2, Json = "{}", UpdatedAtUtc = DateTime.UtcNow });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Duplicate_decision_key_is_rejected()
    {
        static DecisionRow Make() => new()
        {
            Scope = DecisionScope.Company, Company = "Initech", CompanyNorm = "initech",
            Kind = DecisionKind.Exclude, Reason = "synthetic reason",
        };

        await using (var db = fixture.NewContext())
        {
            db.Decisions.Add(Make());
            await db.SaveChangesAsync(Ct);
        }

        await using var db2 = fixture.NewContext();
        db2.Decisions.Add(Make());
        await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Decision_with_empty_company_norm_is_rejected()
    {
        await using var db = fixture.NewContext();
        db.Decisions.Add(new DecisionRow
        {
            Scope = DecisionScope.Company, Company = "X", CompanyNorm = "",
            Kind = DecisionKind.Note, Reason = "synthetic reason",
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Profile_seed_validates()
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        Assert.Equal(0, TestCli.Run(["profile", "seed", "--file", SamplePath, "--connection", fixture.ConnectionString], o, e));

        string before;
        await using (var db = fixture.NewContext())
        {
            before = (await db.Profiles.SingleAsync(Ct)).Json;
        }

        var bad = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(bad, "{}", Ct);
            var (o2, e2) = (new StringWriter(), new StringWriter());
            Assert.Equal(1, TestCli.Run(["profile", "seed", "--file", bad, "--connection", fixture.ConnectionString], o2, e2));
            Assert.NotEmpty(e2.ToString());
        }
        finally
        {
            File.Delete(bad);
        }

        await using var db2 = fixture.NewContext();
        Assert.Equal(before, (await db2.Profiles.SingleAsync(Ct)).Json);
    }

    [Fact, Trait("Category", "Integration")]
    public void Db_migrate_succeeds_on_migrated_database()
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        Assert.Equal(0, TestCli.Run(["db", "migrate", "--connection", fixture.ConnectionString], o, e));
    }

    [Fact, Trait("Category", "Integration")]
    public void Db_migrate_to_named_migration_succeeds()
    {
        // The newest migration in this build, so the test never names one.
        using var db = fixture.NewContext();
        var latest = db.Database.GetMigrations().Last();
        var name = latest[(latest.IndexOf('_') + 1)..];
        var (o, e) = (new StringWriter(), new StringWriter());
        Assert.Equal(0, TestCli.Run(["db", "migrate", "--to", name, "--connection", fixture.ConnectionString], o, e));
    }
}
