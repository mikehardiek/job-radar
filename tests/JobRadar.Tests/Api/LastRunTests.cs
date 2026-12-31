using System.Text.Json;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;
using static JobRadar.Tests.Api.GraphQLClient;

namespace JobRadar.Tests.Api;

/// <summary>The header's last run and last backup over HTTP (read only; runs are started through Claude's connector).</summary>
[Trait("Category", "Integration")]
public sealed class LastRunTests(ApiFactory api) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var db = api.Sql.NewContext();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM Runs;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<HttpClient> SignedInAsync()
    {
        var client = api.NewClient();
        await api.SignInAsync(client);
        return client;
    }

    private async Task<long> AddRunAsync(DateTimeOffset startedAt, string state, DateTimeOffset? finishedAt = null)
    {
        await using var db = api.Sql.NewContext();
        var run = new RunRow
        {
            Kind = RunValues.KindOnDemand, Trigger = RunValues.TriggerOnDemand, StartedAt = startedAt, FinishedAt = finishedAt, State = state,
            ManifestCountsJson = "{}", SchemaVersion = "1", SchemaColumnsJson = "[]",
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync(Ct);
        return run.Id;
    }

    [Fact]
    public async Task Last_backup_is_null_until_one_is_recorded_then_reports_time_and_only_the_folder_name()
    {
        using var client = await SignedInAsync();
        await using (var db = api.Sql.NewContext())
        {
            await db.Database.ExecuteSqlRawAsync("DELETE FROM BackupStatus;", Ct);
        }

        Assert.Equal(JsonValueKind.Null, (await DataAsync(client, "{ lastBackup { at name } }", ct: Ct)).GetProperty("lastBackup").ValueKind);

        var at = new DateTimeOffset(2026, 11, 30, 10, 31, 5, TimeSpan.Zero);
        await using (var db = api.Sql.NewContext())
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO BackupStatus (Id, LastBackupAt, LastBackupFolder) VALUES (1, {at}, {@"D:\backups\2026-11-30"});", Ct);
        }

        var last = (await DataAsync(client, "{ lastBackup { at name } }", ct: Ct)).GetProperty("lastBackup");
        Assert.Equal(at, last.GetProperty("at").GetDateTimeOffset());
        // Only the backup's own folder name: the API never shows where on disk backups live.
        Assert.Equal("2026-11-30", last.GetProperty("name").GetString());
        var sdl = await SchemaSnapshotTests.PrintSchemaAsync();
        var type = sdl[sdl.IndexOf("type BackupInfo", StringComparison.Ordinal)..];
        Assert.DoesNotContain("folder", type[..type.IndexOf('}')], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Last_run_reports_latest_and_latest_succeeded()
    {
        using var client = await SignedInAsync();
        var none = (await DataAsync(client, "{ lastRun { latest { id } latestSucceeded { id } } }", ct: Ct)).GetProperty("lastRun");
        Assert.Equal(JsonValueKind.Null, none.GetProperty("latest").ValueKind);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("latestSucceeded").ValueKind);

        var day = new DateTimeOffset(2026, 11, 20, 2, 0, 0, TimeSpan.Zero);
        var older = await AddRunAsync(day.AddDays(-1), RunValues.StateSucceeded, day.AddDays(-1).AddMinutes(40));
        var good = await AddRunAsync(day, RunValues.StateSucceeded, day.AddMinutes(35));
        var failed = await AddRunAsync(day.AddHours(2), RunValues.StateFailed, day.AddHours(2).AddMinutes(1));
        Assert.NotEqual(older, good);

        var last = (await DataAsync(client, "{ lastRun { latest { id state startedAt finishedAt } latestSucceeded { id state startedAt finishedAt } } }", ct: Ct))
            .GetProperty("lastRun");
        Assert.Equal(failed, last.GetProperty("latest").GetProperty("id").GetInt64());
        Assert.Equal("failed", last.GetProperty("latest").GetProperty("state").GetString());
        var succeeded = last.GetProperty("latestSucceeded");
        Assert.Equal(good, succeeded.GetProperty("id").GetInt64());
        Assert.Equal(day, succeeded.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(day.AddMinutes(35), succeeded.GetProperty("finishedAt").GetDateTimeOffset());
    }
}
