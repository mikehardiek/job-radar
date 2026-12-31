using JobRadar.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;

namespace JobRadar.Mcp;

/// <summary>
/// Checked before every tool call: the database is reachable and its latest applied migration is this build's latest.
/// A success is trusted for <see cref="SuccessLifetime"/>; a failure is not kept, so the next call checks again (the user
/// may have started LocalDB, migrated or published in between). Outcomes are dated by when their check started, so a slow
/// success never outlives a failure from a check that started after it.
/// </summary>
public sealed class DatabaseGate(string? connectionString, TimeProvider time)
{
    public static readonly TimeSpan SuccessLifetime = TimeSpan.FromSeconds(60);

    public const string NoConnection = "No database connection string is configured. See docs/mcp.md.";
    public const string Unreachable = "The database is unreachable. Is LocalDB running?";
    public const string NeedsMigrating = "The database needs migrating: run jobradar db migrate.";
    public const string OlderProgram = @"This program is older than the database. Run scripts\publish.ps1 again.";
    public const string InvalidConnection = "The configured connection string is not valid.";

    private readonly Lock _gate = new();
    private DateTimeOffset? _readyAt;
    private DateTimeOffset? _failedAt;

    public async Task EnsureReadyAsync(CancellationToken ct)
    {
        if (!McpSettings.IsGiven(connectionString))
        {
            throw new McpException(NoConnection);
        }

        var started = time.GetUtcNow();
        lock (_gate)
        {
            if (_readyAt is { } at && started - at < SuccessLifetime)
            {
                return;
            }
        }

        try
        {
            await CheckAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            lock (_gate)
            {
                if (_failedAt is null || started > _failedAt)
                {
                    _failedAt = started;
                }

                if (_readyAt is { } at && started >= at)
                {
                    _readyAt = null;
                }
            }

            throw;
        }

        lock (_gate)
        {
            if ((_readyAt is null || started > _readyAt) && (_failedAt is null || started > _failedAt))
            {
                _readyAt = started;
            }
        }
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        List<string> applied;
        List<string> known;
        try
        {
            await using var db = new JobRadarDbContext(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connectionString).Options);
            applied = [.. await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)];
            known = [.. db.Database.GetMigrations()];
        }
        catch (SqlException)
        {
            throw new McpException(Unreachable);
        }
        catch (ArgumentException)
        {
            // A malformed string (an unknown keyword, a bad value); the message would name parts of it.
            throw new McpException(InvalidConnection);
        }

        if (applied.Count == 0 || !string.Equals(applied[^1], known[^1], StringComparison.Ordinal))
        {
            var knownSet = known.ToHashSet(StringComparer.Ordinal);
            throw new McpException(applied.Any(m => !knownSet.Contains(m)) ? OlderProgram : NeedsMigrating);
        }
    }
}
