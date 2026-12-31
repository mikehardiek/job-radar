using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace JobRadar.Data;

public class DesignTimeFactory : IDesignTimeDbContextFactory<JobRadarDbContext>
{
    private const string DefaultConnection =
        @"Server=(localdb)\MSSQLLocalDB;Database=JobRadarDesign;Trusted_Connection=True;TrustServerCertificate=True";

    public JobRadarDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("JOBRADAR_DESIGN_SQL");
        if (string.IsNullOrWhiteSpace(connection))
        {
            connection = DefaultConnection;
        }

        return new JobRadarDbContext(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connection).Options);
    }
}
