using JobRadar.Data.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.App.Auth;

/// <summary>A refused user operation; the message is safe to show on the console.</summary>
public sealed class UserSetupException(string message) : Exception(message);

/// <summary>
/// Creates the one login (a user name and a password). The CLI and the API build their <see cref="UserManager{TUser}"/>
/// through <see cref="BuildServices"/>, so the password rules are defined once.
/// </summary>
public static class UserSetup
{
    public const int MinimumPasswordLength = 1;

    public const int MaxFailedAccessAttempts = 5;
    public static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The Identity rules every host uses (the CLI here, the API at sign-in), so they cannot drift. Password: any non-empty
    /// text (a personal tool reached only from this PC and the owner's tailnet; there is no second factor). Lockout: 5 failed
    /// passwords lock the user for 15 minutes.
    /// </summary>
    public static void ConfigureIdentity(IdentityOptions o)
    {
        o.Password.RequiredLength = MinimumPasswordLength;
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireNonAlphanumeric = false;
        o.User.RequireUniqueEmail = false;
        o.Lockout.MaxFailedAccessAttempts = MaxFailedAccessAttempts;
        o.Lockout.DefaultLockoutTimeSpan = LockoutTime;
        o.Lockout.AllowedForNewUsers = true;
    }

    /// <summary>Services for Identity over <see cref="AuthDbContext"/> with the rules of <see cref="ConfigureIdentity"/>.</summary>
    public static ServiceProvider BuildServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        // The default token providers need data protection; the CLI uses none of its tokens, so keys stay in memory.
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddDbContext<AuthDbContext>(o => AuthDbContext.Configure(o, connectionString));
        services.AddIdentityCore<IdentityUser>(ConfigureIdentity)
            .AddEntityFrameworkStores<AuthDbContext>()
            .AddDefaultTokenProviders();
        return services.BuildServiceProvider();
    }

    public static async Task CreateAsync(
        string connectionString, string userName, string password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UserSetupException("A user name is required.");
        }

        await using var provider = BuildServices(connectionString);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        if (await db.Users.AnyAsync(ct))
        {
            throw new UserSetupException("A user already exists. Only one user is supported; use 'user set-password' to change the password.");
        }

        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = new IdentityUser(userName.Trim());
        var created = await users.CreateAsync(user, password);
        if (!created.Succeeded)
        {
            throw new UserSetupException("The user was not created: " + string.Join(" ", created.Errors.Select(e => e.Description)));
        }
    }

    /// <summary>
    /// Replaces the user's password, checked by the same rules as <see cref="CreateAsync"/>. Through a password reset, so the
    /// security stamp changes and every existing session ends on its next request (the API checks the stamp on every request).
    /// A lockout is lifted too.
    /// </summary>
    public static async Task SetPasswordAsync(string connectionString, string userName, string password, CancellationToken ct)
    {
        await using var provider = BuildServices(connectionString);
        await using var scope = provider.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = await users.FindByNameAsync(userName.Trim())
                   ?? throw new UserSetupException($"No user named '{userName.Trim()}'.");
        ct.ThrowIfCancellationRequested();
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var reset = await users.ResetPasswordAsync(user, token, password);
        if (!reset.Succeeded)
        {
            throw new UserSetupException("The password was not changed: " + string.Join(" ", reset.Errors.Select(e => e.Description)));
        }

        // Locked out by the wrong attempts that led here: the new password works at once.
        var unlock = await users.SetLockoutEndDateAsync(user, null);
        var count = await users.ResetAccessFailedCountAsync(user);
        if (!unlock.Succeeded || !count.Succeeded)
        {
            throw new UserSetupException("The password was changed, but the lockout was not cleared: " +
                                         string.Join(" ", unlock.Errors.Concat(count.Errors).Select(e => e.Description)));
        }
    }
}
