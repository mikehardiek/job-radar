using JobRadar.Data;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>
/// Uses only this class's own fixture database; the test that adds a migration row removes it in a finally. Tests in one
/// class run one at a time, so no other test sees the row.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DatabaseGateTests(SqlFixture db) : IClassFixture<SqlFixture>
{
    private const string UnknownMigration = "99991231235959_FromANewerProgram";

    private readonly MovableTime _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Ready_when_migrations_match()
        => await new DatabaseGate(db.ConnectionString, _time).EnsureReadyAsync(TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("${user_config.connection_string}")]
    public async Task No_connection_string_message(string? connection)
    {
        var e = await Assert.ThrowsAsync<McpException>(
            () => new DatabaseGate(connection, _time).EnsureReadyAsync(TestContext.Current.CancellationToken));
        Assert.Equal("No database connection string is configured. See docs/mcp.md.", e.Message);
    }

    [Theory]
    [InlineData("Server=(localdb)\\MSSQLLocalDB;Nonsense=1")]
    [InlineData("not a connection string")]
    public async Task Malformed_connection_string_message(string connection)
    {
        var e = await Assert.ThrowsAsync<McpException>(
            () => new DatabaseGate(connection, _time).EnsureReadyAsync(TestContext.Current.CancellationToken));
        Assert.Equal("The configured connection string is not valid.", e.Message);
    }

    [Fact]
    public async Task Success_is_cached_from_the_start_of_its_check()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new DatabaseGate(db.ConnectionString, _time);

        await gate.EnsureReadyAsync(ct);

        // The cached success has expired. Each clock read now moves 30 seconds on: a check that took that long.
        // Its success must count from when it started.
        var start = _time.Origin + TimeSpan.FromSeconds(61);
        _time.Set(start);
        _time.StepPerRead = TimeSpan.FromSeconds(30);
        await gate.EnsureReadyAsync(ct);
        _time.StepPerRead = TimeSpan.Zero;

        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync(
            "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ({0}, '10.0.0');", [UnknownMigration], ct);
        try
        {
            // 61 seconds after the check started (31 after it ended): no longer cached, so the new row is seen.
            _time.Set(start + TimeSpan.FromSeconds(61));
            var e = await Assert.ThrowsAsync<McpException>(() => gate.EnsureReadyAsync(ct));
            Assert.Equal(DatabaseGate.OlderProgram, e.Message);
        }
        finally
        {
            await context.Database.ExecuteSqlRawAsync(
                "DELETE FROM __EFMigrationsHistory WHERE MigrationId = {0};", [UnknownMigration], CancellationToken.None);
        }
    }

    [Fact]
    public async Task Unreachable_message_then_recovers()
    {
        var bad = new SqlConnectionStringBuilder(db.ConnectionString)
        {
            DataSource = @"(localdb)\JobRadarNoSuchInstance",
            ConnectTimeout = 3,
        }.ConnectionString;

        var e = await Assert.ThrowsAsync<McpException>(
            () => new DatabaseGate(bad, _time).EnsureReadyAsync(TestContext.Current.CancellationToken));
        Assert.Equal("The database is unreachable. Is LocalDB running?", e.Message);

        await new DatabaseGate(db.ConnectionString, _time).EnsureReadyAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Needs_migrating_message_when_database_is_behind()
    {
        var behind = SqlFixture.NewDatabaseConnectionString();
        try
        {
            await using (var context = new JobRadarDbContext(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(behind).Options))
            {
                // Only the first migration applied: the database is behind this build.
                var first = context.Database.GetMigrations().First();
                await context.GetService<IMigrator>().MigrateAsync(first, TestContext.Current.CancellationToken);
            }

            var e = await Assert.ThrowsAsync<McpException>(
                () => new DatabaseGate(behind, _time).EnsureReadyAsync(TestContext.Current.CancellationToken));
            Assert.Equal("The database needs migrating: run jobradar db migrate.", e.Message);
        }
        finally
        {
            SqlFixture.Drop(behind);
        }
    }

    [Fact]
    public async Task Older_program_message_when_database_has_an_unknown_migration()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new DatabaseGate(db.ConnectionString, _time);
        await gate.EnsureReadyAsync(ct);

        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync(
            "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ({0}, '10.0.0');", [UnknownMigration], ct);
        try
        {
            // A success is cached for 60 seconds.
            _time.Advance(TimeSpan.FromSeconds(59));
            await gate.EnsureReadyAsync(ct);

            _time.Advance(TimeSpan.FromSeconds(2));
            var e = await Assert.ThrowsAsync<McpException>(() => gate.EnsureReadyAsync(ct));
            Assert.Equal(@"This program is older than the database. Run scripts\publish.ps1 again.", e.Message);

            // A failure is not cached: the next call checks again.
            await Assert.ThrowsAsync<McpException>(() => gate.EnsureReadyAsync(ct));
        }
        finally
        {
            await context.Database.ExecuteSqlRawAsync(
                "DELETE FROM __EFMigrationsHistory WHERE MigrationId = {0};", [UnknownMigration], CancellationToken.None);
        }

        await gate.EnsureReadyAsync(ct);
    }

    private sealed class MovableTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public DateTimeOffset Origin { get; } = now;

        /// <summary>How far the clock moves after each read.</summary>
        public TimeSpan StepPerRead { get; set; }

        public void Advance(TimeSpan by) => _now += by;

        public void Set(DateTimeOffset to) => _now = to;

        public override DateTimeOffset GetUtcNow()
        {
            var now = _now;
            _now += StepPerRead;
            return now;
        }
    }
}
