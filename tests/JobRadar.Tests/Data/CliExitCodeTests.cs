using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Tests.Data;

/// <summary>Configuration and database-state mistakes are exit 1 with a clear message for every command.</summary>
public sealed class CliExitCodeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jobradar-cli-" + Guid.NewGuid().ToString("N"));
    private static string SamplePath => TestProfiles.FixturePath();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public CliExitCodeTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "decisions.json"), """{ "decisions": [] }""");
        File.WriteAllText(Path.Combine(_dir, "tracker.json"), "[]");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Every database command, by key, with its arguments (all files it needs exist).</summary>
    private string[] Command(string key) => key switch
    {
        "db migrate" => ["db", "migrate"],
        "db renormalize" => ["db", "renormalize"],
        "profile seed" => ["profile", "seed", "--file", SamplePath],
        "import decisions" => ["import", "decisions", "--file", Path.Combine(_dir, "decisions.json")],
        "import tracker" => ["import", "tracker", "--file", Path.Combine(_dir, "tracker.json")],
        "export applications" => ["export", "applications", "--to", Path.Combine(_dir, "out.json")],
        "backup export" => ["backup", "export", "--to", _dir, "--name", "bk"],
        "backup restore" => ["backup", "restore", "--from", _dir, "--name", "bk"],
        _ => throw new ArgumentOutOfRangeException(nameof(key)),
    };

    [Theory]
    [InlineData("db migrate")]
    [InlineData("db renormalize")]
    [InlineData("profile seed")]
    [InlineData("import decisions")]
    [InlineData("import tracker")]
    [InlineData("export applications")]
    [InlineData("backup export")]
    [InlineData("backup restore")]
    public void Malformed_connection_string_is_exit_1(string command)
    {
        var (code, _, err) = TestCli.Run([.. Command(command), "--connection", "this is not a connection string"]);
        Assert.Equal(1, code);
        Assert.Contains("Invalid connection string", err);
        Assert.DoesNotContain("Unexpected failure", err);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("db renormalize")]
    [InlineData("profile seed")]
    [InlineData("import decisions")]
    [InlineData("import tracker")]
    [InlineData("export applications")]
    [InlineData("backup export")]
    public void Missing_database_is_exit_1_with_the_migrate_instruction(string command)
    {
        var missing = SqlFixture.NewDatabaseConnectionString();
        try
        {
            var (code, _, err) = TestCli.Run([.. Command(command), "--connection", missing]);
            Assert.Equal(1, code);
            Assert.Contains("Run 'db migrate' first", err);
            Assert.DoesNotContain("Unexpected failure", err);
            Assert.False(File.Exists(Path.Combine(_dir, "out.json")));
        }
        finally
        {
            SqlFixture.Drop(missing);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unmigrated_database_is_exit_1_for_import_profile_export_and_backup()
    {
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, Ct);
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync(Ct));
        }

        foreach (var command in new[] { "profile seed", "import decisions", "import tracker", "export applications", "backup export" })
        {
            var (code, _, err) = TestCli.Run([.. Command(command), "--connection", f.ConnectionString]);
            Assert.True(code == 1, $"{command}: {code} {err}");
            Assert.Contains("no applied migrations", err);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_database_with_pending_migrations_is_exit_1_for_guard_commands()
    {
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
            await db.GetService<IMigrator>().MigrateAsync("20261119205137_Initial", Ct);

        foreach (var args in new[] { new[] { "guard", "status" }, ["guard", "accept", "total"] })
        {
            var (code, _, err) = TestCli.Run([.. args, "--connection", f.ConnectionString]);
            Assert.True(code == 1, $"{string.Join(' ', args)}: {code} {err}");
            Assert.Contains("Run 'db migrate'", err);
            Assert.DoesNotContain("Unexpected failure", err);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_database_with_pending_migrations_is_exit_1_for_application_recovery_commands()
    {
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
            await db.GetService<IMigrator>().MigrateAsync("20261119205137_Initial", Ct);

        foreach (var args in new[]
                 {
                     new[] { "applications", "removed" }, ["applications", "restore", "--kind", "application", "--id", "1"],
                     ["applications", "changes"],
                 })
        {
            var (code, _, err) = TestCli.Run([.. args, "--connection", f.ConnectionString]);
            Assert.True(code == 1, $"{string.Join(' ', args)}: {code} {err}");
            Assert.Contains("Run 'db migrate'", err);
            Assert.DoesNotContain("Unexpected failure", err);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Export_applications_to_a_missing_database_leaves_the_existing_file_byte_identical()
    {
        var target = Path.Combine(_dir, "precious.json");
        byte[] precious = [0x50, 0x52, 0x45, 0x43, 0x49, 0x4F, 0x55, 0x53, 0x0A];
        await File.WriteAllBytesAsync(target, precious, Ct);
        var missing = SqlFixture.NewDatabaseConnectionString();
        try
        {
            var (code, _, _) = TestCli.Run("export", "applications", "--to", target, "--connection", missing);
            Assert.Equal(1, code);
            Assert.Equal(precious, await File.ReadAllBytesAsync(target, Ct));
            Assert.Equal([target], Directory.GetFiles(_dir, "precious*").Concat(Directory.GetFiles(_dir, ".precious*")));
        }
        finally
        {
            SqlFixture.Drop(missing);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Export_applications_replaces_an_existing_file_and_leaves_no_temp_file()
    {
        using var f = new SqlFixture();
        await using (var db = f.NewContext())
        {
            db.Applications.Add(new ApplicationRow
            {
                Company = "Acme", CompanyNorm = "acme", Title = "Engineer", TitleNorm = "engineer",
                Status = ApplicationStatus.Applied, Source = "ui",
            });
            await db.SaveChangesAsync(Ct);
        }

        var target = Path.Combine(_dir, "apps.json");
        await File.WriteAllTextAsync(target, "old content that is longer than nothing", Ct);

        var (code, _, err) = TestCli.Run("export", "applications", "--to", target, "--connection", f.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("\"company\": \"Acme\"", await File.ReadAllTextAsync(target, Ct));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Export_applications_to_a_missing_folder_is_exit_1_naming_the_folder()
    {
        var missingDir = Path.Combine(_dir, "nodir");
        // The folder check comes before the database check; the database named here is never created.
        var (code, _, err) = TestCli.Run("export", "applications", "--to", Path.Combine(missingDir, "x.json"), "--connection", SqlFixture.NewDatabaseConnectionString());
        Assert.Equal(1, code);
        Assert.Contains($"Folder not found: {missingDir}", err);
        Assert.DoesNotContain(".tmp", err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Export_applications_that_fails_to_replace_the_target_keeps_it_and_removes_the_temp_file()
    {
        using var f = new SqlFixture();
        var target = Path.Combine(_dir, "locked.json");
        byte[] precious = [0x50, 0x52, 0x45, 0x43, 0x49, 0x4F, 0x55, 0x53, 0x0A];
        await File.WriteAllBytesAsync(target, precious, Ct);
        File.SetAttributes(target, FileAttributes.ReadOnly);
        try
        {
            var (code, _, _) = TestCli.Run("export", "applications", "--to", target, "--connection", f.ConnectionString);
            Assert.Equal(2, code);
            Assert.Equal(precious, await File.ReadAllBytesAsync(target, Ct));
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        }
        finally
        {
            File.SetAttributes(target, FileAttributes.Normal);
        }
    }
}
