using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Data.Auth;

/// <summary>
/// The login store: ASP.NET Core Identity with one user and a password. It shares the database but is a
/// separate context with its own migrations history table, and no <see cref="JobRadarDbContext"/> entity or backup
/// table refers to it, so a backup never carries the password hash.
/// </summary>
public class AuthDbContext(DbContextOptions<AuthDbContext> options) : IdentityDbContext<IdentityUser>(options)
{
    public const string MigrationsHistoryTable = "__AuthMigrationsHistory";

    /// <summary>Configures SQL Server with the auth migrations history table; used by every host of this context.</summary>
    public static void Configure(DbContextOptionsBuilder options, string connectionString)
        => options.UseSqlServer(connectionString, sql => sql.MigrationsHistoryTable(MigrationsHistoryTable));

    public static AuthDbContext Create(string connectionString)
    {
        var builder = new DbContextOptionsBuilder<AuthDbContext>();
        Configure(builder, connectionString);
        return new AuthDbContext(builder.Options);
    }
}
