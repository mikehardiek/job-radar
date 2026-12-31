using JobRadar.Core.Ingest;
using JobRadar.Core.Screening;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Screening;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Screening;

/// <summary>
/// The screening writer after an insert failure: rows already paid for are kept, the failure stops new calls through
/// <c>onFault</c>, and <see cref="ScreeningWriter.CompleteAsync"/> surfaces the insert exception. The failing insert is a
/// row whose Kind breaks the check constraint.
/// </summary>
public sealed class ScreeningWriterTests : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 15, 30, 0, TimeSpan.Zero);
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private readonly SqlFixture _db;

    public ScreeningWriterTests(SqlFixture db)
    {
        _db = db;
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM Screenings; DELETE FROM VerdictChanges; DELETE FROM Verdicts; DELETE FROM JobDescriptions; DELETE FROM Jobs;");
    }

    private async Task<long> AddJobAsync()
    {
        var job = new JobRow
        {
            AtsType = "greenhouse", AtsId = "w-1", Tenant = "example", Url = "https://careers.example.com/jobs?gh_jid=1",
            Company = "Example Co", CompanyNorm = Normalize.Company("Example Co"), Title = "Senior Software Engineer",
            TitleNorm = Normalize.Title("Senior Software Engineer"), Location = "Remote - US", LocationCountriesJson = "[\"US\"]",
            CountryIso = "US", Workplace = Workplace.Remote, PostedAt = Now.AddDays(-2), DescriptionMd5 = new string('1', 32),
            FirstSeen = Now.AddDays(-3), StapplyLastSeen = Now, StapplyLastSeenSnapshot = Now, Status = JobStatus.Open,
            RowHash = new string('0', 64),
        };
        await using var db = _db.NewContext();
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private static ScreeningRow Row(long job, int attempt, string kind = ScreeningKinds.Role) => new()
    {
        JobId = job, Kind = kind, DescriptionHash = Hash, Model = ScreeningKey.DefaultModel, PromptVersion = ScreeningKey.RolePromptVersion,
        State = ScreeningStates.Ok, CountsAsAttempt = true, StopReason = "end_turn", ResultJson = "{}", QuoteVerified = true,
        Attempt = attempt, CostUsd = 0.001m, CreatedAt = Now,
    };

    private async Task<List<int>> StoredAttemptsAsync()
    {
        await using var db = _db.NewContext();
        return await db.Screenings.AsNoTracking().OrderBy(s => s.Attempt).Select(s => s.Attempt).ToListAsync(Ct);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact, Trait("Category", "Integration")]
    public async Task Checks_json_is_written_and_null_stays_null()
    {
        var job = await AddJobAsync();
        var writer = new ScreeningWriter(_db.ConnectionString);
        var withChecks = Row(job, 1, ScreeningKinds.ScreenA);
        withChecks.ChecksJson = "{\"version\":1,\"note\":\"Zürich\"}";
        writer.Add(withChecks);
        writer.Add(Row(job, 2));
        await writer.CompleteAsync();

        await using var db = _db.NewContext();
        var rows = await db.Screenings.AsNoTracking().OrderBy(s => s.Attempt).ToListAsync(Ct);
        Assert.Equal("{\"version\":1,\"note\":\"Zürich\"}", rows[0].ChecksJson);
        Assert.Null(rows[1].ChecksJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rows_added_after_fault_are_saved_on_complete()
    {
        var job = await AddJobAsync();
        var faulted = NewSignal();
        var writer = new ScreeningWriter(_db.ConnectionString, () => faulted.TrySetResult());

        writer.Add(Row(job, 1, kind: "bogus"));
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        writer.Add(Row(job, 2));
        writer.Add(Row(job, 3));

        await Assert.ThrowsAsync<SqlException>(writer.CompleteAsync);
        Assert.Equal([2, 3], await StoredAttemptsAsync());
        Assert.Equal(2, writer.Written);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rows_queued_behind_the_failed_row_are_saved()
    {
        var job = await AddJobAsync();
        var writer = new ScreeningWriter(_db.ConnectionString);

        writer.Add(Row(job, 1));
        writer.Add(Row(job, 2, kind: "bogus"));
        for (var i = 3; i <= 20; i++) writer.Add(Row(job, i));

        await Assert.ThrowsAsync<SqlException>(writer.CompleteAsync);
        Assert.Equal([1, .. Enumerable.Range(3, 18)], await StoredAttemptsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Complete_throws_the_insert_exception()
    {
        var job = await AddJobAsync();
        var faulted = NewSignal();
        var writer = new ScreeningWriter(_db.ConnectionString, () => faulted.TrySetResult());

        writer.Add(Row(job, 1, kind: "bogus"));
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        writer.Add(Row(job, 2));   // never throws, even after the fault

        var ex = await Assert.ThrowsAsync<SqlException>(writer.CompleteAsync);
        Assert.Contains("CK_Screenings_Kind", ex.Message, StringComparison.Ordinal);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Writer_without_fault_stores_every_row()
    {
        var job = await AddJobAsync();
        var faults = 0;
        var writer = new ScreeningWriter(_db.ConnectionString, () => faults++);

        writer.Add(Row(job, 1));
        writer.Add(Row(job, 2));
        await writer.CompleteAsync();

        Assert.Equal((0, 2), (faults, writer.Written));
        Assert.Equal([1, 2], await StoredAttemptsAsync());
    }
}
