using JobRadar.App.Auth;
using JobRadar.Tests.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Tests.App;

[Trait("Category", "Integration")]
public class UserCliTests
{
    private const string Password = "synthetic-test-passphrase-1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SqlFixture> NewMigratedAsync()
    {
        var f = new SqlFixture();
        await using var auth = UserSetupTests.NewAuth(f.ConnectionString);
        await auth.Database.MigrateAsync(Ct);
        return f;
    }

    private static (int Code, string Out, string Err) Run(string connection, string stdin, params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = TestCli.Run([.. args, "--connection", connection], o, e, new StringReader(stdin));
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task User_create_reads_password_from_stdin_not_args()
    {
        using var f = await NewMigratedAsync();

        var (code, o, e) = Run(f.ConnectionString, Password + "\n" + Password + "\n", "user", "create", "--name", "tester");
        Assert.True(code == 0, e);
        Assert.Contains("User created", o);
        Assert.DoesNotContain("otpauth", o);
        Assert.DoesNotContain(Password, o + e);

        var again = Run(f.ConnectionString, Password + "\n" + Password + "\n", "user", "create", "--name", "tester");
        Assert.Equal(1, again.Code);
        Assert.Contains("already exists", again.Err);

        // The password is not an option.
        var viaArgs = Run(f.ConnectionString, "", "user", "create", "--name", "x", "--password", Password);
        Assert.Equal(1, viaArgs.Code);
    }

    [Fact]
    public async Task User_create_with_mismatched_confirmation_is_an_error()
    {
        using var f = await NewMigratedAsync();

        var (code, _, e) = Run(f.ConnectionString, Password + "\n" + Password + "x\n", "user", "create", "--name", "tester");
        Assert.Equal(1, code);
        Assert.Contains("do not match", e);
        await using var auth = UserSetupTests.NewAuth(f.ConnectionString);
        Assert.Equal(0, await auth.Users.CountAsync(Ct));
    }

    [Fact]
    public async Task There_is_no_reset_totp_command()
    {
        using var f = await NewMigratedAsync();
        await UserSetup.CreateAsync(f.ConnectionString, "tester", Password, Ct);

        Assert.NotEqual(0, Run(f.ConnectionString, "", "user", "reset-totp", "--name", "tester").Code);
    }

    private static async Task<(string? Hash, string? Stamp, bool Old, bool New)> PasswordStateAsync(string connection, string oldPassword, string newPassword)
    {
        await using var provider = UserSetup.BuildServices(connection);
        await using var scope = provider.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = (await users.FindByNameAsync("tester"))!;
        return (user.PasswordHash, user.SecurityStamp, await users.CheckPasswordAsync(user, oldPassword), await users.CheckPasswordAsync(user, newPassword));
    }

    [Fact]
    public async Task User_set_password_reads_stdin_replaces_the_password_and_ends_sessions()
    {
        const string next = "another-synthetic-passphrase-2";
        using var f = await NewMigratedAsync();
        await UserSetup.CreateAsync(f.ConnectionString, "tester", Password, Ct);
        var before = await PasswordStateAsync(f.ConnectionString, Password, next);
        Assert.True(before.Old);

        var (code, o, e) = Run(f.ConnectionString, next + "\n" + next + "\n", "user", "set-password", "--name", "tester");

        Assert.True(code == 0, e);
        Assert.DoesNotContain(next, o + e);
        var after = await PasswordStateAsync(f.ConnectionString, Password, next);
        Assert.False(after.Old);
        Assert.True(after.New);
        // A new security stamp: cookies issued before it stop validating.
        Assert.NotEqual(before.Stamp, after.Stamp);

        // The password is not an option.
        Assert.Equal(1, Run(f.ConnectionString, "", "user", "set-password", "--name", "tester", "--password", next).Code);
    }

    [Fact]
    public async Task User_set_password_refuses_an_empty_or_mismatched_password_and_an_unknown_user()
    {
        using var f = await NewMigratedAsync();
        await UserSetup.CreateAsync(f.ConnectionString, "tester", Password, Ct);
        var before = await PasswordStateAsync(f.ConnectionString, Password, "x");

        var empty = Run(f.ConnectionString, "\n\n", "user", "set-password", "--name", "tester");
        Assert.Equal(1, empty.Code);

        var mismatch = Run(f.ConnectionString, "long-enough-passphrase-a\nlong-enough-passphrase-b\n", "user", "set-password", "--name", "tester");
        Assert.Equal(1, mismatch.Code);
        Assert.Contains("do not match", mismatch.Err);

        var nobody = Run(f.ConnectionString, "long-enough-passphrase-a\nlong-enough-passphrase-a\n", "user", "set-password", "--name", "nobody");
        Assert.Equal(1, nobody.Code);
        Assert.Contains("No user named", nobody.Err);

        var after = await PasswordStateAsync(f.ConnectionString, Password, "x");
        Assert.Equal(before.Hash, after.Hash);
        Assert.Equal(before.Stamp, after.Stamp);
        Assert.True(after.Old);
    }

    [Fact]
    public async Task User_set_password_also_lifts_a_lockout()
    {
        const string next = "another-synthetic-passphrase-3";
        using var f = await NewMigratedAsync();
        await UserSetup.CreateAsync(f.ConnectionString, "tester", Password, Ct);
        await using (var auth = UserSetupTests.NewAuth(f.ConnectionString))
        {
            await auth.Users.ExecuteUpdateAsync(
                s => s.SetProperty(u => u.LockoutEnd, DateTimeOffset.UtcNow.AddMinutes(15)).SetProperty(u => u.AccessFailedCount, 4), Ct);
        }

        var (code, _, e) = Run(f.ConnectionString, next + "\n" + next + "\n", "user", "set-password", "--name", "tester");

        Assert.True(code == 0, e);
        await using var read = UserSetupTests.NewAuth(f.ConnectionString);
        var user = await read.Users.AsNoTracking().SingleAsync(Ct);
        Assert.True(user.LockoutEnd is null || user.LockoutEnd <= DateTimeOffset.UtcNow);
        Assert.Equal(0, user.AccessFailedCount);
    }
}
