using JobRadar.App.Auth;
using JobRadar.Data.Auth;
using JobRadar.Data.Backup;
using JobRadar.Data.Files;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

[Trait("Category", "Integration")]
public sealed class UserSetupTests : IClassFixture<SqlFixture>
{
    // Synthetic; not a real credential.
    private const string GoodPassword = "synthetic-test-passphrase-1";

    private readonly SqlFixture _f;

    public UserSetupTests(SqlFixture f)
    {
        _f = f;
        using var auth = NewAuth(f.ConnectionString);
        auth.Database.Migrate();
        auth.Users.ExecuteDelete();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static AuthDbContext NewAuth(string connection)
        => AuthDbContext.Create(connection);

    [Fact]
    public async Task Create_makes_one_user_without_an_authenticator()
    {
        await UserSetup.CreateAsync(_f.ConnectionString, "tester", GoodPassword, Ct);

        await using var auth = NewAuth(_f.ConnectionString);
        var user = Assert.Single(await auth.Users.ToListAsync(Ct));
        Assert.Equal("tester", user.UserName);
        Assert.False(user.TwoFactorEnabled);
        Assert.NotEqual(GoodPassword, user.PasswordHash);
        Assert.Equal(0, await auth.UserTokens.CountAsync(Ct));
    }

    [Fact]
    public async Task Second_create_refused()
    {
        await UserSetup.CreateAsync(_f.ConnectionString, "tester", GoodPassword, Ct);
        var ex = await Assert.ThrowsAsync<UserSetupException>(
            () => UserSetup.CreateAsync(_f.ConnectionString, "other", GoodPassword, Ct));
        Assert.Contains("already exists", ex.Message);

        await using var auth = NewAuth(_f.ConnectionString);
        Assert.Equal(1, await auth.Users.CountAsync(Ct));
    }

    [Fact]
    public async Task A_simple_word_is_an_accepted_password()
    {
        await UserSetup.CreateAsync(_f.ConnectionString, "tester", "tulip", Ct);

        await using var auth = NewAuth(_f.ConnectionString);
        Assert.Equal(1, await auth.Users.CountAsync(Ct));
    }

    [Fact]
    public async Task Empty_password_refused()
    {
        await Assert.ThrowsAsync<UserSetupException>(
            () => UserSetup.CreateAsync(_f.ConnectionString, "tester", "", Ct));

        await using var auth = NewAuth(_f.ConnectionString);
        Assert.Equal(0, await auth.Users.CountAsync(Ct));
    }

    [Fact]
    public async Task Auth_tables_not_in_backup()
    {
        await UserSetup.CreateAsync(_f.ConnectionString, "tester", GoodPassword, Ct);

        Assert.DoesNotContain(BackupTables.Ordered, t => t.Name.StartsWith("AspNet", StringComparison.Ordinal));
        using var auth = NewAuth("Server=unused");
        var identityTypes = new HashSet<Type>(auth.Model.GetEntityTypes().Select(e => e.ClrType));
        Assert.DoesNotContain(BackupTables.Ordered, t => identityTypes.Contains(t.EntityType));
        Assert.DoesNotContain(BackupTables.NotBackedUp, identityTypes.Contains);

        var root = Path.Combine(Path.GetTempPath(), "jobradar-auth-" + Guid.NewGuid().ToString("N"));
        try
        {
            await new BackupService(_f.NewContext).ExportAsync(new FolderFileStore(root), "b", Ct);
            var all = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList();
            Assert.NotEmpty(all);
            Assert.DoesNotContain(all, n => Path.GetFileName(n).Contains("AspNet", StringComparison.OrdinalIgnoreCase));
            foreach (var file in all)
            {
                Assert.DoesNotContain("PasswordHash", await File.ReadAllTextAsync(file, Ct));
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Db_migrate_creates_auth_tables()
    {
        var connection = SqlFixture.NewDatabaseConnectionString();
        try
        {
            var (o, e) = (new StringWriter(), new StringWriter());
            var code = TestCli.Run(["db", "migrate", "--connection", connection], o, e);
            Assert.True(code == 0, e.ToString());

            await using var auth = NewAuth(connection);
            Assert.Equal(0, await auth.Users.CountAsync(Ct));
            Assert.Contains(await auth.Database.GetAppliedMigrationsAsync(Ct), m => m.EndsWith("AuthInitial", StringComparison.Ordinal));
        }
        finally
        {
            SqlFixture.Drop(connection);
        }
    }
}
