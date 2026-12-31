using JobRadar.Core.Ingest;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

public sealed class RemoteStateVerdictTests : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 15, 30, 0, TimeSpan.Zero);
    private readonly SqlFixture _db;

    public RemoteStateVerdictTests(SqlFixture db)
    {
        _db = db;
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM VerdictChanges; DELETE FROM Verdicts; DELETE FROM JobDescriptions; DELETE FROM Jobs; DELETE FROM Decisions;");
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Open_remote_job_limited_to_another_state_gets_a_remote_state_verdict()
    {
        var job = new JobRow
        {
            AtsType = "greenhouse", AtsId = "rs-1", Tenant = "example", Url = "https://careers.example.com/jobs?gh_jid=1",
            Company = "Example Co", CompanyNorm = Normalize.Company("Example Co"), Title = "Senior Software Engineer",
            TitleNorm = Normalize.Title("Senior Software Engineer"), Location = "Remote - Texas",
            LocationCountriesJson = "[\"US\"]", CountryIso = "US", Workplace = Workplace.Remote,
            FirstSeen = Now.AddDays(-3), StapplyLastSeen = Now, StapplyLastSeenSnapshot = Now, Status = JobStatus.Open,
            RowHash = new string('0', 64),
        };
        await using (var db = _db.NewContext())
        {
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            db.JobDescriptions.Add(new JobDescriptionRow { JobId = job.Id, Compressed = [1, 2, 3], Length = 5000, FetchedAt = Now });
            await db.SaveChangesAsync(Ct);
        }

        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        await PrefilterService.RunAsync(conn, tx, 42,
            new PrefilterRunInputs(TestProfiles.LoadFixture(), new HashSet<(string, string)>(), Now), Ct);
        await tx.CommitAsync(Ct);

        await using var read = _db.NewContext();
        var v = await read.Verdicts.AsNoTracking().SingleAsync(x => x.JobId == job.Id, Ct);
        Assert.Equal(VerdictValues.StateRemoved, v.State);
        Assert.Equal("remote_state", v.RemovedBy);
        Assert.Equal("remote limited to TX; home state MN", v.RemovedReason);
    }
}
