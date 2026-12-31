using JobRadar.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Data;

public sealed class SqlFixture : IDisposable
{
    private const string DefaultServer = @"(localdb)\MSSQLLocalDB";

    // "(localdb)" plus the backslash that starts the instance name.
    private static readonly string LocalDbPrefix = DefaultServer[..(DefaultServer.IndexOf(')') + 2)];

    public SqlFixture()
    {
        ConnectionString = NewDatabaseConnectionString();
        using var db = NewContext();
        db.Database.Migrate();
    }

    /// <summary>A LocalDB (or JOBRADAR_TEST_SQL) connection string for a uniquely named database that does not exist yet.</summary>
    public static string NewDatabaseConnectionString()
    {
        return new SqlConnectionStringBuilder
        {
            DataSource = ResolveServer(Environment.GetEnvironmentVariable("JOBRADAR_TEST_SQL")),
            InitialCatalog = $"JobRadarTest_{Guid.NewGuid():N}",
            IntegratedSecurity = true,
            TrustServerCertificate = true,
        }.ConnectionString;
    }

    /// <summary>
    /// JOBRADAR_TEST_SQL may only name another LocalDB instance; any other value is ignored, so tests can never
    /// create or drop databases on a real server.
    /// </summary>
    public static string ResolveServer(string? overrideValue)
        => overrideValue is not null
           && overrideValue.StartsWith(LocalDbPrefix, StringComparison.OrdinalIgnoreCase)
           && overrideValue.Length > LocalDbPrefix.Length
           && !overrideValue.Contains(';')
            ? overrideValue
            : DefaultServer;

    /// <summary>Drops the database if it exists.</summary>
    public static void Drop(string connectionString)
    {
        using var db = new JobRadarDbContext(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connectionString).Options);
        db.Database.EnsureDeleted();
    }

    public string ConnectionString { get; }

    public JobRadarDbContext NewContext()
        => new(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(ConnectionString).Options);

    public void Dispose() => Drop(ConnectionString);
}
