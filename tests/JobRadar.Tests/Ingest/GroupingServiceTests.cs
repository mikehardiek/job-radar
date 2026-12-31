using JobRadar.Core.Ingest;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

public sealed class GroupingServiceTests : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 15, 30, 0, TimeSpan.Zero);
    private static readonly string Body = GroupText.Text(1);

    private readonly SqlFixture _db;
    private int _ids;

    public GroupingServiceTests(SqlFixture db)
    {
        _db = db;
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM JobDescriptions; DELETE FROM Jobs;");
    }

    private async Task<long> AddAsync(
        string? text = null,
        string? req = null,
        string? internalId = null,
        string ats = "greenhouse",
        string title = "Senior Software Engineer",
        DateTimeOffset? firstSeen = null,
        int misses = 0,
        string status = JobStatus.Open,
        DateTimeOffset? closedAt = null,
        long? groupId = null)
    {
        var n = ++_ids;
        var job = new JobRow
        {
            AtsType = ats, AtsId = $"g-{n}", Tenant = "example", Url = $"https://careers.example.com/jobs?gh_jid={n}",
            Company = "Example Co", CompanyNorm = Normalize.Company("Example Co"), Title = title, TitleNorm = Normalize.Title(title),
            RequisitionId = req, InternalJobId = internalId, FirstSeen = firstSeen ?? Now.AddDays(-30), StapplyLastSeen = Now,
            StapplyLastSeenSnapshot = Now, StapplyMisses = misses, Status = status, ClosedAt = closedAt, PostingGroupId = groupId,
            RowHash = new string('0', 64),
        };
        await using var db = _db.NewContext();
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        if (text is not null)
        {
            var sig = MinHash.Compute(text);
            db.JobDescriptions.Add(new JobDescriptionRow
            {
                JobId = job.Id, Compressed = null, DescriptionHash = DescriptionHash.Compute(text),
                Length = DescriptionHash.Normalize(text).Length, MinHash = sig is null ? null : MinHash.ToBytes(sig), FetchedAt = Now,
            });
            await db.SaveChangesAsync(Ct);
        }
        return job.Id;
    }

    private static string City(string city) => $"Location: {city}. {Body}";

    private async Task<GroupingResult> RecomputeAsync(DateTimeOffset asOf, bool commit = true, GroupingLimits? limits = null)
    {
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        var result = await GroupingService.RecomputeAsync(conn, tx, asOf, Ct, limits);
        if (commit) await tx.CommitAsync(Ct);
        else await tx.RollbackAsync(Ct);
        return result;
    }

    private async Task<Dictionary<long, (long? Group, long? RepostOf)>> StateAsync()
    {
        await using var db = _db.NewContext();
        return await db.Jobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => (j.PostingGroupId, j.RepostOfId), Ct);
    }

    private async Task ExecAsync(FormattableString sql)
    {
        await using var db = _db.NewContext();
        await db.Database.ExecuteSqlAsync(sql, Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recompute_writes_groups_and_repost_links_then_a_second_recompute_changes_nothing()
    {
        var a = await AddAsync($"Location: Minneapolis, MN. {Body}", req: "R-100");
        var b = await AddAsync($"Location: Saint Paul, MN. {Body}", req: "R-100");
        var c = await AddAsync($"Location: Denver, CO. {Body}", req: "R-100");
        var oldText = GroupText.Text(2);
        var target = await AddAsync(oldText, firstSeen: Now.AddDays(-20), misses: 1);
        var repost = await AddAsync(oldText + " Apply today.", firstSeen: Now.AddDays(-1));
        var other = await AddAsync(Body, title: "Widget Software Engineer");
        var closed = await AddAsync(Body, req: "R-100", status: JobStatus.Closed, closedAt: Now.AddDays(-200), groupId: 999);

        var first = await RecomputeAsync(Now);

        var s = await StateAsync();
        Assert.Equal((a, (long?)null), (s[a].Group!.Value, s[a].RepostOf));
        Assert.Equal(a, s[b].Group);
        Assert.Equal(a, s[c].Group);
        Assert.Equal(target, s[target].Group);
        Assert.Equal((repost, target), (s[repost].Group!.Value, s[repost].RepostOf!.Value));   // similar enough to group, but a repost
        Assert.Equal(other, s[other].Group);
        Assert.Equal(999, s[closed].Group);
        Assert.Equal((6, 4, 6, 1, 0), (first.OpenJobs, first.Groups, first.Updated, first.Reposts, first.DegradedPartitions.Count));

        var again = await RecomputeAsync(Now);

        Assert.Equal(s, await StateAsync());
        Assert.Equal((6, 4, 0, 1), (again.OpenJobs, again.Groups, again.Updated, again.Reposts));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Greenhouse_groups_on_the_internal_id_and_other_sources_on_the_requisition_id()
    {
        // Near-identical texts with different hashes: they group only through a shared req.
        var g1 = await AddAsync(City("Minneapolis, MN"), req: "1", internalId: "4001");
        var g2 = await AddAsync(City("Saint Paul, MN"), req: "1", internalId: "4002");
        var g3 = await AddAsync(City("Denver, CO"), req: "1", internalId: "4001");
        var w1 = await AddAsync(City("Bloomington, MN"), req: "R-5", internalId: "a", ats: "workday");
        var w2 = await AddAsync(City("Edina, MN"), req: "R-5", internalId: "b", ats: "workday");

        await RecomputeAsync(Now);

        var s = await StateAsync();
        Assert.Equal(g1, s[g1].Group);
        Assert.Equal(g2, s[g2].Group);
        Assert.Equal(g1, s[g3].Group);
        Assert.Equal(w1, s[w1].Group);
        Assert.Equal(w1, s[w2].Group);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task The_group_id_is_stable_when_the_smallest_member_closes()
    {
        var a = await AddAsync($"Location: Minneapolis, MN. {Body}", req: "R-100");
        var b = await AddAsync($"Location: Saint Paul, MN. {Body}", req: "R-100");
        await RecomputeAsync(Now);
        await ExecAsync($"UPDATE Jobs SET Status = 'closed', ClosedAt = {Now} WHERE Id = {a}");
        var c = await AddAsync($"Location: Denver, CO. {Body}", req: "R-100");

        await RecomputeAsync(Now.AddDays(1));

        var s = await StateAsync();
        Assert.Equal(a, s[a].Group);
        Assert.Equal(a, s[b].Group);
        Assert.Equal(a, s[c].Group);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task An_open_owner_moved_to_another_title_leaves_its_id_with_the_mates_left_behind()
    {
        var a = await AddAsync(City("Minneapolis, MN"), req: "R-100");
        var b = await AddAsync(City("Saint Paul, MN"), req: "R-100");
        var c = await AddAsync(City("Denver, CO"), req: "R-100");
        await RecomputeAsync(Now);
        await ExecAsync($"UPDATE Jobs SET TitleNorm = N'widget software engineer' WHERE Id = {a}");

        await RecomputeAsync(Now);

        var s = await StateAsync();
        Assert.Equal(a, s[b].Group);
        Assert.Equal(a, s[c].Group);
        Assert.Equal(c + 1, s[a].Group);   // its own id is taken: the next id above every job and group id
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_member_retitled_into_an_earlier_partition_never_takes_the_id_from_the_members_left_behind()
    {
        // Review probe P4: group of 11 whose owner closes; one member is retitled into a partition sorting first.
        var ids = new List<long>();
        for (var i = 0; i < 11; i++) ids.Add(await AddAsync(City($"Office {i}"), req: "R-100"));
        await RecomputeAsync(Now);
        var owner = ids[0];
        var moved = ids[9];
        await ExecAsync($"UPDATE Jobs SET Status = 'closed', ClosedAt = {Now} WHERE Id = {owner}");
        await ExecAsync($"UPDATE Jobs SET TitleNorm = N'backend engineer' WHERE Id = {moved}");

        await RecomputeAsync(Now.AddDays(1));

        var s = await StateAsync();
        Assert.All(ids.Where(id => id != moved), id => Assert.Equal(owner, s[id].Group));
        Assert.Equal(moved, s[moved].Group);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task The_link_is_cleared_when_the_target_returns_within_7_days()
    {
        var oldText = GroupText.Text(2);
        var target = await AddAsync(oldText, firstSeen: Now.AddDays(-20), misses: 1);
        var repost = await AddAsync(oldText + " Apply today.", firstSeen: Now.AddDays(-1));
        await RecomputeAsync(Now);
        Assert.Equal(target, (await StateAsync())[repost].RepostOf);

        await ExecAsync($"UPDATE Jobs SET StapplyMisses = 0 WHERE Id = {target}");
        var cleared = await RecomputeAsync(Now.AddDays(1));

        var s = await StateAsync();
        Assert.Null(s[repost].RepostOf);
        Assert.Equal(target, s[repost].Group);   // no longer a repost, so the two group
        Assert.Equal(0, cleared.Reposts);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task The_link_is_kept_when_the_target_returns_after_the_7_day_window()
    {
        var oldText = GroupText.Text(2);
        var target = await AddAsync(oldText, firstSeen: Now.AddDays(-20), misses: 1);
        var repost = await AddAsync(oldText + " Apply today.", firstSeen: Now.AddDays(-1));
        await RecomputeAsync(Now);

        await ExecAsync($"UPDATE Jobs SET StapplyMisses = 0 WHERE Id = {target}");
        var late = await RecomputeAsync(Now.AddDays(8));

        var s = await StateAsync();
        Assert.Equal(target, s[repost].RepostOf);
        Assert.Equal(repost, s[repost].Group);   // still a repost, so still apart from its target
        Assert.Equal(1, late.Reposts);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_closed_target_is_found_only_within_60_days()
    {
        var oldText = GroupText.Text(3);
        var recent = await AddAsync(oldText, firstSeen: Now.AddDays(-90), status: JobStatus.Closed, closedAt: Now.AddDays(-59));
        var repost = await AddAsync(oldText + " Apply today.", firstSeen: Now.AddDays(-1));
        await RecomputeAsync(Now);
        Assert.Equal(recent, (await StateAsync())[repost].RepostOf);

        await ExecAsync($"UPDATE Jobs SET ClosedAt = {Now.AddDays(-61)} WHERE Id = {recent}");
        await RecomputeAsync(Now);
        Assert.Null((await StateAsync())[repost].RepostOf);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_rolled_back_recompute_leaves_jobs_unchanged()
    {
        await AddAsync(City("Minneapolis, MN"), req: "R-1");
        await AddAsync(City("Saint Paul, MN"), req: "R-1");
        var before = await StateAsync();

        await RecomputeAsync(Now, commit: false);

        Assert.Equal(before, await StateAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_partition_over_the_cap_groups_by_exact_text_only_and_is_reported()
    {
        var a = await AddAsync(City("Minneapolis, MN"), req: "R-100");
        var b = await AddAsync(City("Saint Paul, MN"), req: "R-100");
        var c = await AddAsync(Body, req: "R-200");
        var d = await AddAsync(Body, req: "R-300");
        var other = await AddAsync(City("Denver, CO"), req: "R-1", title: "Widget Software Engineer");
        var other2 = await AddAsync(City("Edina, MN"), req: "R-1", title: "Widget Software Engineer");

        var result = await RecomputeAsync(Now, limits: new GroupingLimits(MaxPartitionOpen: 3, MaxCandidatePairs: 1_000));

        var s = await StateAsync();
        Assert.Equal(a, s[a].Group);
        Assert.Equal(b, s[b].Group);   // same req and similar text, but the partition is over the cap
        Assert.Equal(c, s[c].Group);
        Assert.Equal(c, s[d].Group);   // equal hash still groups
        Assert.Equal(other, s[other2].Group);
        var degraded = Assert.Single(result.DegradedPartitions);
        Assert.Equal(new DegradedPartition(Normalize.Company("Example Co"), Normalize.Title("Senior Software Engineer"), 4), degraded);
    }
}
