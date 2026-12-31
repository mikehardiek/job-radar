using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace JobRadar.Data.Auth;

public class AuthDesignTimeFactory : IDesignTimeDbContextFactory<AuthDbContext>
{
    private const string DefaultConnection =
        @"Server=(localdb)\MSSQLLocalDB;Database=JobRadarDesign;Trusted_Connection=True;TrustServerCertificate=True";

    public AuthDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("JOBRADAR_DESIGN_SQL");
        return AuthDbContext.Create(string.IsNullOrWhiteSpace(connection) ? DefaultConnection : connection);
    }
}
