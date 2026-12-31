using JobRadar.Data.Entities;
using JobRadar.Tests.Data;
using JobRadar.Tests.Ingest;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

/// <summary>A clock that always reads the same instant.</summary>
internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>ScoredWorldBase plus the app tables cleaned between tests and helpers to seed kept jobs.</summary>
public abstract class AppWorldBase : ScoredWorldBase, IAsyncLifetime
{
    private protected AppWorldBase(SqlFixture db) : base(db)
    {
    }

    private protected TimeProvider Clock { get; } = new FixedTime(Now);

    public async ValueTask InitializeAsync()
    {
        await CleanAsync();
        // The stored profile the rank and the answers' prompt versions were built from.
        await using var db = Db.NewContext();
        var json = TestProfiles.FixtureJson();
        var row = await db.Profiles.FindAsync([1], Ct);
        if (row is null) db.Profiles.Add(new ProfileRow { Id = 1, Json = json, UpdatedAtUtc = DateTime.UtcNow });
        else row.Json = json;
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync() => await CleanAsync();

    private async Task CleanAsync()
    {
        await using var db = Db.NewContext();
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM JobActions; DELETE FROM PostingCopies; DELETE FROM Decisions;", Ct);
    }

    /// <summary>A description hash as the 64-character column stores it.</summary>
    private protected static string H(string s) => s.PadRight(64, '0');

    /// <summary>An open job with a verdict that has a score (kept by default) and a description hash.</summary>
    private protected async Task<long> AddKeptAsync(
        int score = 50, string title = "Senior Software Engineer", string company = "Example Co", string? hash = "h1",
        string state = VerdictValues.StateKept, string? reasonsJson = "[]", string? flagsJson = null, string? text = null,
        DateTimeOffset? firstSeen = null, DateTimeOffset? posted = null, string location = "Remote - US")
    {
        var job = await AddJobAsync(title: title, company: company, text: text, firstSeen: firstSeen, posted: posted, location: location);
        await using var db = Db.NewContext();
        await db.Database.ExecuteSqlAsync($"UPDATE JobDescriptions SET DescriptionHash = {(hash is null ? null : H(hash))} WHERE JobId = {job}", Ct);
        db.Verdicts.Add(new VerdictRow
        {
            JobId = job, State = state, Score = score, ScoreReasonsJson = reasonsJson, PrefilterFlagsJson = flagsJson, UpdatedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
        return job;
    }

    private protected async Task<long> AddRemovedAsync(string title = "Sales Manager")
    {
        var job = await AddJobAsync(title: title);
        await using var db = Db.NewContext();
        db.Verdicts.Add(new VerdictRow
        {
            JobId = job, State = VerdictValues.StateRemoved, RemovedBy = "title", RemovedReason = "title", PrefilterRemovedBy = "title",
            PrefilterReason = "title", UpdatedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
        return job;
    }

    private protected async Task SetStatusAsync(long job, string status) =>
        await ExecAsync($"UPDATE Jobs SET Status = {status} WHERE Id = {job}");

    private protected async Task<long?> VerdictChecksumAsync()
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM Verdicts;";
        var v = await cmd.ExecuteScalarAsync(Ct);
        return v is null or DBNull ? null : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
    }
}
