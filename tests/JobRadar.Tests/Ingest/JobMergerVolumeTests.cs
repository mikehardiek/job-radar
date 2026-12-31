using System.Diagnostics;
using JobRadar.Core.Ingest;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;

namespace JobRadar.Tests.Ingest;

/// <summary>Not skipped: runs in CI on LocalDB.</summary>
public sealed class JobMergerVolumeTests : IClassFixture<SqlFixture>
{
    private const int Rows = 200_000;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly SqlFixture _db;

    public JobMergerVolumeTests(SqlFixture db) => _db = db;

    private static IEnumerable<StapplyRow> Snapshot(int offset, int changedEvery)
    {
        for (var i = offset; i < offset + Rows; i++)
        {
            var row = StageRow.Make($"vol-{i}", tenant: $"tenant-{i % 2000}", company: $"Example {i % 2000} Co",
                postedAt: StageRow.Base.AddDays(-(i % 30)), requisitionId: $"R-{i}");
            yield return changedEvery > 0 && i % changedEvery == 0 ? row with { Url = row.Url + "&embed=js" } : row;
        }
    }

    private async Task<(MergeResult Result, TimeSpan Elapsed)> StageAndMergeAsync(long runId, DateTimeOffset snap, IEnumerable<StapplyRow> rows,
        IEnumerable<(string, string)>? presence = null)
    {
        var staging = new Staging(_db.ConnectionString);
        Assert.Equal(Rows, await staging.WriteRowsAsync(runId, rows, Ct));
        if (presence is not null) await staging.WritePresenceAsync(runId, presence, Ct);

        var status = Enumerable.Range(0, 2000).ToDictionary(t => ("greenhouse", $"tenant-{t}"), _ => "ok");
        var totals = Enumerable.Range(0, 2000).ToDictionary(t => ("greenhouse", $"tenant-{t}"), _ => (long)(Rows / 2000));

        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        var sw = Stopwatch.StartNew();
        var result = await JobMerger.MergeAsync(conn, tx, new MergeContext(runId, snap,
            new HashSet<string> { "greenhouse" }, new HashSet<string> { "greenhouse" }, status, totals, 14), Ct);
        await tx.CommitAsync(Ct);
        sw.Stop();
        return (result, sw.Elapsed);
    }

    [Fact, Trait("Category", "volume")]
    public async Task Two_hundred_thousand_staged_rows_merge_in_under_two_minutes()
    {
        var (first, firstTime) = await StageAndMergeAsync(1, MergeHarness.Snap(1), Snapshot(0, 0));
        Assert.Equal(Rows, first.Inserted);
        Assert.True(firstTime < Limit, $"insert merge took {firstTime}");

        // Next snapshot: 10,000 jobs leave the survivors (5,000 still in the slice as presence, 5,000 gone), 10,000 new,
        // every 4th row changed, plus 300,000 presence ids that match no job.
        var presence = Enumerable.Range(0, 5_000).Select(i => ("greenhouse", $"vol-{i}"))
            .Concat(Enumerable.Range(0, 300_000).Select(i => ("greenhouse", $"filtered-{i}")));
        var (second, secondTime) = await StageAndMergeAsync(2, MergeHarness.Snap(2), Snapshot(10_000, 4), presence);
        Assert.Equal(10_000, second.Inserted);
        Assert.Equal(5_000, second.MissesCounted);
        Assert.Equal((Rows - 10_000) / 4, second.Updated);
        Assert.True(secondTime < Limit, $"update merge took {secondTime}");
        TestContext.Current.TestOutputHelper?.WriteLine($"insert merge {firstTime}, update merge {secondTime}");
    }
}
