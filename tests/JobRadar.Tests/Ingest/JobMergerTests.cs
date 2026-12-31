using System.Text;
using JobRadar.Core.Ingest;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace JobRadar.Tests.Ingest;

/// <summary>Stages rows and merges them in one transaction, as stage B does.</summary>
internal sealed class MergeHarness(string connectionString)
{
    public static readonly string[] AllSources = ["greenhouse", "workday", "workable", "lever"];
    private long _run;

    public Staging? LastStaging { get; private set; }

    public static DateTimeOffset Snap(int day) => StageRow.Base.AddDays(day);

    public async Task<MergeResult> MergeAsync(
        DateTimeOffset snapshot,
        IEnumerable<StapplyRow> rows,
        IEnumerable<(string Ats, string AtsId)>? presence = null,
        IReadOnlyDictionary<(string, string), string>? status = null,
        IReadOnlyDictionary<(string, string), long>? totals = null,
        IEnumerable<string>? ok = null,
        IEnumerable<string>? read = null,
        int closeDays = 14,
        CancellationToken ct = default)
    {
        var runId = ++_run;
        var list = rows.ToList();
        var staging = new Staging(connectionString);
        LastStaging = staging;
        await staging.WriteRowsAsync(runId, list, ct);
        await staging.WritePresenceAsync(runId, presence ?? [], ct);

        totals ??= list.GroupBy(r => (r.AtsType, TenantKeys.JobKey(r.Tenant, Normalize.Company(r.Company))))
            .ToDictionary(g => g.Key, g => (long)g.Count());
        status ??= totals.Keys.Where(k => k.Item1 != "workable").Append(("workable", TenantKeys.WorkableStatusKey))
            .Distinct().ToDictionary(k => k, _ => "ok");

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        var result = await JobMerger.MergeAsync(conn, tx, new MergeContext(
            runId, snapshot,
            new HashSet<string>(ok ?? AllSources, StringComparer.Ordinal),
            new HashSet<string>(read ?? AllSources, StringComparer.Ordinal),
            status, totals, closeDays), ct);
        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>Every Jobs column of every row, as JSON, for before/after comparisons.</summary>
    public async Task<string> JobsJsonAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Jobs ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES";
        var sb = new StringBuilder();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) sb.Append(r.GetString(0));
        return sb.ToString();
    }

    public async Task ClearAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Jobs; DELETE FROM TenantCounts; DELETE FROM IngestStageJobs; DELETE FROM IngestStagePresence;";
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

public sealed class JobMergerTests : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DateTimeOffset Snap(int day) => MergeHarness.Snap(day);
    private static StapplyRow Row(string id, string? tenant = "example") => StageRow.Make(id, tenant);

    private readonly SqlFixture _db;
    private readonly MergeHarness _h;

    public JobMergerTests(SqlFixture db)
    {
        _db = db;
        _h = new MergeHarness(db.ConnectionString);
        _h.ClearAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    private async Task<JobRow> Job(string atsId, string ats = "greenhouse")
    {
        await using var db = _db.NewContext();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.AtsType == ats && j.AtsId == atsId, Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Insert_maps_every_column_then_reapplying_the_same_snapshot_changes_nothing()
    {
        var fetched = Snap(1).AddHours(-6);
        var a = StageRow.Make("1", postedAt: Snap(-3), fetchedAt: fetched, requisitionId: "R-1") with { ApplyUrl = "https://careers.example.com/apply/1", SourceUpdatedAt = Snap(-1) };
        var b = StageRow.Make("2", company: "Example Co, Inc.", title: "Staff  Software ENGINEER");

        var first = await _h.MergeAsync(Snap(1), [a, b], ct: Ct);
        Assert.Equal(2, first.Inserted);

        var ja = await Job("1");
        Assert.Equal("example", ja.Tenant);
        Assert.Equal(a.Url, ja.Url);
        Assert.Equal(a.ApplyUrl, ja.ApplyUrl);
        Assert.Equal(Normalize.Company(a.Company), ja.CompanyNorm);
        Assert.Equal("[\"Minneapolis, MN\"]", ja.LocationLabelsJson);
        Assert.Equal("[\"US\"]", ja.LocationCountriesJson);
        Assert.Equal(Workplace.Hybrid, ja.Workplace);
        Assert.Equal("R-1", ja.RequisitionId);
        Assert.Equal(120000, ja.SalaryMin);
        Assert.Equal(Snap(-3), ja.PostedAt);
        Assert.Equal(Snap(-1), ja.SourceUpdatedAt);
        Assert.Equal(fetched, ja.FirstSeen);          // FetchedAt ?? SnapshotAt
        Assert.Equal(Snap(1), ja.StapplyLastSeen);
        Assert.Equal(Snap(1), ja.StapplyLastSeenSnapshot);
        Assert.Equal(0, ja.StapplyMisses);
        Assert.Equal(JobStatus.Open, ja.Status);
        Assert.Equal(RowHash.Compute(a), ja.RowHash);
        Assert.Equal(a.DescriptionMd5, ja.DescriptionMd5);
        var jb = await Job("2");
        Assert.Equal(Snap(1), jb.FirstSeen);
        Assert.Equal(Normalize.Title(b.Title), jb.TitleNorm);

        var before = await _h.JobsJsonAsync(Ct);
        var again = await _h.MergeAsync(Snap(1), [a, b], ct: Ct);
        Assert.Equal(before, await _h.JobsJsonAsync(Ct));
        Assert.Equal(new MergeResult(0, 0, 0, 0, 0, 0, 0, 0, again.TenantCountRows), again);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_url_only_change_updates_the_row()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), Row("2")], ct: Ct);
        var before = await Job("1");

        var changed = Row("1") with { Url = "https://careers.example.com/jobs?gh_jid=1&embed=js" };
        var result = await _h.MergeAsync(Snap(2), [changed, Row("2")], ct: Ct);

        Assert.Equal(1, result.Updated);
        var after = await Job("1");
        Assert.Equal(changed.Url, after.Url);
        Assert.Equal(RowHash.Compute(changed), after.RowHash);
        Assert.Equal(before.FirstSeen, after.FirstSeen);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(Snap(2), after.StapplyLastSeenSnapshot);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task An_absent_job_closes_after_two_distinct_snapshots_and_a_repeated_snapshot_counts_once()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), Row("2")], ct: Ct);
        var totals = new Dictionary<(string, string), long> { [("greenhouse", "example")] = 2 }; // no drop: the slice still counts 2

        var r2 = await _h.MergeAsync(Snap(2), [Row("1")], totals: totals, ct: Ct);
        Assert.Equal(1, r2.MissesCounted);
        Assert.Equal(1, (await Job("2")).StapplyMisses);

        var r2Again = await _h.MergeAsync(Snap(2), [Row("1")], totals: totals, ct: Ct);
        Assert.Equal(0, r2Again.MissesCounted);
        var j = await Job("2");
        Assert.Equal(1, j.StapplyMisses);
        Assert.Equal(JobStatus.Open, j.Status);
        Assert.Equal(Snap(2), j.LastMissSnapshot);

        var r3 = await _h.MergeAsync(Snap(3), [Row("1")], totals: totals, ct: Ct);
        Assert.Equal(1, r3.ClosedMissing);
        j = await Job("2");
        Assert.Equal(JobStatus.Closed, j.Status);
        Assert.Equal("missing from 2 snapshots", j.ClosedReason);
        Assert.Equal(Snap(3), j.ClosedAt);
        Assert.Equal(JobStatus.Open, (await Job("1")).Status);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_filtered_but_present_job_is_never_missed()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), Row("2")], ct: Ct);
        foreach (var day in new[] { 2, 3, 4 })
        {
            var r = await _h.MergeAsync(Snap(day), [Row("1")], presence: [("greenhouse", "2")], ct: Ct);
            Assert.Equal(0, r.MissesCounted);
        }

        var j = await Job("2");
        Assert.Equal(JobStatus.Open, j.Status);
        Assert.Equal(0, j.StapplyMisses);
        Assert.Equal(Snap(4), j.StapplyLastSeenSnapshot);
        Assert.Equal(Snap(4), j.StapplyLastSeen);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Blocked_error_not_found_and_absent_tenants_never_miss_and_close_after_14_days_with_the_reason()
    {
        var tenants = new[] { "blockedco", "errorco", "notfoundco", "absentco" };
        await _h.MergeAsync(Snap(1), [Row("keep", "okco"), .. tenants.Select(t => Row(t, t))], ct: Ct);

        var status = new Dictionary<(string, string), string>
        {
            [("greenhouse", "okco")] = "ok",
            [("greenhouse", "blockedco")] = "blocked",
            [("greenhouse", "errorco")] = "error",
            [("greenhouse", "notfoundco")] = "not_found",
        };
        foreach (var day in new[] { 2, 3, 4, 15 })
        {
            var r = await _h.MergeAsync(Snap(day), [Row("keep", "okco")], status: status, ct: Ct);
            Assert.Equal(0, r.MissesCounted);
            Assert.Equal(0, r.ClosedUnconfirmed);   // day 15 is exactly 14 days after last seen: not older
        }
        foreach (var t in tenants)
        {
            var j = await Job(t);
            Assert.Equal(JobStatus.Open, j.Status);
            Assert.Equal(0, j.StapplyMisses);
        }

        var closing = await _h.MergeAsync(Snap(16), [Row("keep", "okco")], status: status, ct: Ct);
        Assert.Equal(4, closing.ClosedUnconfirmed);
        Assert.Equal("not seen for 14 days (board status: blocked)", (await Job("blockedco")).ClosedReason);
        Assert.Equal("not seen for 14 days (board status: error)", (await Job("errorco")).ClosedReason);
        Assert.Equal("not seen for 14 days (board status: not_found)", (await Job("notfoundco")).ClosedReason);
        var absent = await Job("absentco");
        Assert.Equal("not seen for 14 days (board status: unknown)", absent.ClosedReason);
        Assert.Equal(JobStatus.Closed, absent.Status);
        Assert.Equal(Snap(16), absent.ClosedAt);
        Assert.Equal(JobStatus.Open, (await Job("keep")).Status);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sources_not_ok_or_not_read_never_count_misses()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), Row("2")], ct: Ct);
        var totals = new Dictionary<(string, string), long> { [("greenhouse", "example")] = 2 };

        var notOk = await _h.MergeAsync(Snap(2), [Row("1")], totals: totals, ok: ["lever"], ct: Ct);
        Assert.Equal(0, notOk.MissesCounted);
        var notRead = await _h.MergeAsync(Snap(3), [Row("1")], totals: totals, read: ["lever"], ct: Ct);
        Assert.Equal(0, notRead.MissesCounted);
        Assert.Equal(0, (await Job("2")).StapplyMisses);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task An_empty_tenant_closes_after_two_snapshots_once_the_drop_guard_releases()
    {
        await _h.MergeAsync(Snap(1), [Row("1", "emptyco"), Row("2", "emptyco")], ct: Ct);
        var empty = new Dictionary<(string, string), string> { [("greenhouse", "emptyco")] = "empty" };
        var none = new Dictionary<(string, string), long>();

        var r2 = await _h.MergeAsync(Snap(2), [], status: empty, totals: none, ct: Ct);   // 0 < 0.5 × 2: held
        Assert.Equal(1, r2.HeldTenants);
        Assert.Equal(0, r2.MissesCounted);

        var r3 = await _h.MergeAsync(Snap(3), [], status: empty, totals: none, ct: Ct);   // the drop persists: released
        Assert.Equal(0, r3.HeldTenants);
        Assert.Equal(2, r3.MissesCounted);

        var r4 = await _h.MergeAsync(Snap(4), [], status: empty, totals: none, ct: Ct);
        Assert.Equal(2, r4.ClosedMissing);
        Assert.Equal("missing from 2 snapshots", (await Job("1")).ClosedReason);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_three_job_tenant_going_to_zero_is_held_one_snapshot_then_closes()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), Row("2"), Row("3"), Row("x", "otherco")], ct: Ct);
        var status = new Dictionary<(string, string), string> { [("greenhouse", "example")] = "ok", [("greenhouse", "otherco")] = "ok" };

        var r2 = await _h.MergeAsync(Snap(2), [Row("x", "otherco")], status: status, ct: Ct);
        Assert.Equal(1, r2.HeldTenants);
        Assert.Equal(0, r2.MissesCounted);
        Assert.Equal(0, (await Job("1")).StapplyMisses);

        var r3 = await _h.MergeAsync(Snap(3), [Row("x", "otherco")], status: status, ct: Ct);
        Assert.Equal(3, r3.MissesCounted);

        var r4 = await _h.MergeAsync(Snap(4), [Row("x", "otherco")], status: status, ct: Ct);
        Assert.Equal(3, r4.ClosedMissing);
        foreach (var id in new[] { "1", "2", "3" })
            Assert.Equal(JobStatus.Closed, (await Job(id)).Status);
        Assert.Equal(JobStatus.Open, (await Job("x")).Status);
    }

    private static StapplyRow L(string id) => StageRow.Make(id, "leverco", ats: "lever");

    [Fact, Trait("Category", "Integration")]
    public async Task M7_merging_an_older_snapshot_never_moves_stapply_last_seen_backwards()
    {
        await _h.MergeAsync(Snap(2), [Row("1")], ct: Ct);
        await _h.MergeAsync(Snap(1), [Row("1")], ct: Ct);
        var job = await Job("1");
        Assert.Equal((Snap(2), Snap(2)), (job.StapplyLastSeen, job.StapplyLastSeenSnapshot));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task M2_after_a_night_the_source_was_not_read_a_halved_tenant_is_still_held()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), Row("2"), Row("3"), Row("4"), L("L1")], ct: Ct);
        // Night 2: greenhouse not read (lever is, so the snapshot has TenantCounts rows).
        await _h.MergeAsync(Snap(2), [L("L1")], read: ["lever"], ct: Ct);

        // Night 3: greenhouse's tenant halves (4 -> 1) against its last READ snapshot, night 1.
        var status = new Dictionary<(string, string), string> { [("greenhouse", "example")] = "ok", [("lever", "leverco")] = "ok" };
        var r3 = await _h.MergeAsync(Snap(3), [Row("1"), L("L1")], status: status, ct: Ct);
        Assert.Equal(1, r3.HeldTenants);
        Assert.Equal(0, r3.MissesCounted);
        Assert.Equal(0, (await Job("2")).StapplyMisses);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task M2_tenant_counts_of_an_unread_source_survive_a_same_snapshot_rerun_and_prune_per_source()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), L("L1")], ct: Ct);
        await _h.MergeAsync(Snap(1), [Row("1")], read: ["greenhouse"], ct: Ct);   // re-run without lever

        await using (var db = _db.NewContext())
            Assert.Equal(1, await db.TenantCounts.CountAsync(c => c.AtsType == "lever" && c.SnapshotGeneratedAt == Snap(1), Ct));

        // Three more greenhouse-only snapshots: lever keeps its last read snapshot's counts.
        foreach (var day in new[] { 2, 3, 4 })
            await _h.MergeAsync(Snap(day), [Row("1")], read: ["greenhouse"], ct: Ct);
        await using var check = _db.NewContext();
        var rows = await check.TenantCounts.AsNoTracking().ToListAsync(Ct);
        Assert.Equal([Snap(2), Snap(3), Snap(4)], rows.Where(r => r.AtsType == "greenhouse").Select(r => r.SnapshotGeneratedAt).Distinct().Order());
        Assert.Equal([Snap(1)], rows.Where(r => r.AtsType == "lever").Select(r => r.SnapshotGeneratedAt).Distinct());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Tenant_counts_include_zero_rows_for_ok_and_empty_tenants_and_keep_three_snapshots()
    {
        var status = new Dictionary<(string, string), string>
        {
            [("greenhouse", "example")] = "ok",
            [("greenhouse", "zeroco")] = "ok",
            [("greenhouse", "emptyco")] = "empty",
            [("greenhouse", "blockedco")] = "blocked",
        };
        status[("lever", "unreadco")] = "ok";   // lever is not read this time: no fake zero row
        status[("workable", TenantKeys.WorkableStatusKey)] = "ok";
        var totals = new Dictionary<(string, string), long> { [("greenhouse", "example")] = 5, [("workable", "company:example labs")] = 2 };
        foreach (var day in new[] { 1, 2, 3, 4 })
            await _h.MergeAsync(Snap(day), [Row("1")], status: status, totals: totals, read: ["greenhouse", "workable"], ct: Ct);

        await using var db = _db.NewContext();
        var rows = await db.TenantCounts.AsNoTracking().ToListAsync(Ct);
        Assert.Equal([Snap(2), Snap(3), Snap(4)], rows.Select(r => r.SnapshotGeneratedAt).Distinct().Order());
        var latest = rows.Where(r => r.SnapshotGeneratedAt == Snap(4))
            .ToDictionary(r => (r.AtsType, r.TenantKey), r => r.JobCount);
        Assert.Equal(4, latest.Count);
        Assert.Equal(5, latest[("greenhouse", "example")]);
        Assert.Equal(2, latest[("workable", "company:example labs")]);
        Assert.Equal(0, latest[("greenhouse", "zeroco")]);
        Assert.Equal(0, latest[("greenhouse", "emptyco")]);
    }

    // tenant_status has ONE Workable row (ats workable, slug workable) covering every Workable job.
    private static readonly TenantStatusRow WorkableOk = new("workable", TenantDeriver.NormalizeStatusSlug("workable", "workable"), "Workable", "ok");

    private static StapplyRow W(string id, string company) => StageRow.Make(id, tenant: null, ats: "workable", company: company,
        url: $"https://apply.workable.com/j/{id}");

    /// <summary>Status and totals as the run builds them: StatusMap over the real row shape, CompanyTotals over the slice.</summary>
    private static (IReadOnlyDictionary<(string, string), string> Status, IReadOnlyDictionary<(string, string), long> Totals) WorkableInputs(
        TenantStatusRow statusRow, params (string Company, long Count)[] slice)
    {
        var status = TenantKeys.StatusMap([statusRow, new TenantStatusRow("greenhouse", "example", "Example Co", "ok")]);
        var raw = slice.GroupBy(c => c.Company.Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.Sum(c => c.Count));
        var totals = TenantKeys.CompanyTotals(raw).ToDictionary(kv => ("workable", kv.Key), kv => kv.Value);
        return (status, totals);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_workable_job_absent_from_two_snapshots_closes_under_the_source_level_status()
    {
        // Non-ASCII company: the SQL job key (CompanyNorm converted to UTF-8 varchar) must equal the C# key byte for byte.
        const string company = "Exämple Läbs 東京, Inc.";
        await _h.MergeAsync(Snap(1), [W("w1", company), W("w2", company), W("o1", "Other Co")], ct: Ct);
        var (status, totals) = WorkableInputs(WorkableOk, (company, 2), ("Other Co", 1));   // the slice still counts 2

        var r2 = await _h.MergeAsync(Snap(2), [W("w1", company), W("o1", "Other Co")], status: status, totals: totals, ct: Ct);
        Assert.Equal(1, r2.MissesCounted);
        var r3 = await _h.MergeAsync(Snap(3), [W("w1", company), W("o1", "Other Co")], status: status, totals: totals, ct: Ct);
        Assert.Equal(1, r3.ClosedMissing);
        var w2 = await Job("w2", "workable");
        Assert.Equal(JobStatus.Closed, w2.Status);
        Assert.Equal("missing from 2 snapshots", w2.ClosedReason);
        Assert.Equal(JobStatus.Open, (await Job("w1", "workable")).Status);

        await using var db = _db.NewContext();
        var keys = await db.TenantCounts.AsNoTracking().Where(c => c.AtsType == "workable").Select(c => c.TenantKey).Distinct().ToListAsync(Ct);
        Assert.Equal(["company:exämple läbs 東京", "company:other"], keys.Order(StringComparer.Ordinal));   // no company:workable junk row
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_workable_company_going_to_zero_is_held_once_then_closes()
    {
        await _h.MergeAsync(Snap(1), [W("a1", "Example Labs"), W("a2", "Example Labs"), W("a3", "Example Labs"), W("o1", "Other Co")], ct: Ct);
        var (status, totals) = WorkableInputs(WorkableOk, ("Other Co", 1));   // Example Labs vanished from the slice

        var r2 = await _h.MergeAsync(Snap(2), [W("o1", "Other Co")], status: status, totals: totals, ct: Ct);
        Assert.Equal(1, r2.HeldTenants);
        Assert.Equal(0, r2.MissesCounted);
        await using (var db = _db.NewContext())
        {
            var zero = await db.TenantCounts.AsNoTracking()
                .SingleAsync(c => c.AtsType == "workable" && c.TenantKey == "company:example labs" && c.SnapshotGeneratedAt == Snap(2), Ct);
            Assert.Equal(0, zero.JobCount);   // the drop is persisted so the next snapshot can release it
        }

        var r3 = await _h.MergeAsync(Snap(3), [W("o1", "Other Co")], status: status, totals: totals, ct: Ct);
        Assert.Equal(0, r3.HeldTenants);
        Assert.Equal(3, r3.MissesCounted);
        var r4 = await _h.MergeAsync(Snap(4), [W("o1", "Other Co")], status: status, totals: totals, ct: Ct);
        Assert.Equal(3, r4.ClosedMissing);
        Assert.Equal(JobStatus.Open, (await Job("o1", "workable")).Status);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Workable_jobs_never_miss_under_a_blocked_source_status_and_u2_reports_the_source_status()
    {
        await _h.MergeAsync(Snap(1), [W("w1", "Example Labs"), W("w2", "Example Labs")], ct: Ct);
        var (blocked, totals) = WorkableInputs(WorkableOk with { Status = "blocked" }, ("Example Labs", 2));
        var r = await _h.MergeAsync(Snap(2), [W("w1", "Example Labs")], status: blocked, totals: totals, ct: Ct);
        Assert.Equal(0, r.MissesCounted);

        // An ok board on a source that is warned (not in OkSources) never misses, so it reaches U2 with status ok.
        var (ok, _) = WorkableInputs(WorkableOk, ("Example Labs", 2));
        await _h.MergeAsync(Snap(3), [W("w1", "Example Labs")], status: ok, totals: totals, ok: ["greenhouse"], ct: Ct);
        var u2 = await _h.MergeAsync(Snap(16), [W("w1", "Example Labs")], status: ok, totals: totals, ok: ["greenhouse"], ct: Ct);
        Assert.Equal(1, u2.ClosedUnconfirmed);
        Assert.Equal("not seen for 14 days (board status: ok)", (await Job("w2", "workable")).ClosedReason);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task An_over_length_edit_of_an_existing_job_keeps_it_seen_and_unchanged()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), Row("2")], ct: Ct);
        var before = await Job("2");
        var totals = new Dictionary<(string, string), long> { [("greenhouse", "example")] = 2 };
        var edited = StageRow.Make("2", title: new string('x', 1001));

        foreach (var day in new[] { 2, 3, 4 })
        {
            var r = await _h.MergeAsync(Snap(day), [Row("1"), edited], totals: totals, ct: Ct);
            Assert.Equal(0, r.MissesCounted);
            Assert.Equal([new SkippedRow("greenhouse", "2", "Title")], _h.LastStaging!.SkippedRows);
        }

        var after = await Job("2");
        Assert.Equal(JobStatus.Open, after.Status);
        Assert.Equal(0, after.StapplyMisses);
        Assert.Equal(Snap(4), after.StapplyLastSeenSnapshot);
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.RowHash, after.RowHash);
    }

    [Fact]
    public void Staging_limits_match_the_stage_columns()
    {
        using var db = _db.NewContext();
        var entity = db.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model.FindEntityType(typeof(IngestStageJobRow))!;
        var bounded = entity.GetProperties()
            .Where(p => p.ClrType == typeof(string) && p.Name != nameof(IngestStageJobRow.RowHash)
                        && !p.GetColumnType().Contains("max", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name).Order().ToList();
        Assert.Equal(bounded, Staging.Limits.Select(l => l.Column).Order().ToList());
        foreach (var (column, max, by) in Staging.Limits)
        {
            var p = entity.FindProperty(column)!;
            var m = System.Text.RegularExpressions.Regex.Match(p.GetColumnType(), @"^n?(?:var)?char\((\d+)\)$");
            Assert.True(m.Success, p.GetColumnType());
            Assert.Equal(int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), max);
            var utf8 = p.GetCollation() == JobRadar.Data.JobRadarDbContext.BinaryUtf8Collation;
            Assert.Equal(utf8 ? Staging.Measure.Utf8Bytes : Staging.Measure.Utf16, by);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_reopen_keeps_first_seen()
    {
        await _h.MergeAsync(Snap(1), [Row("1"), Row("2")], ct: Ct);
        var totals = new Dictionary<(string, string), long> { [("greenhouse", "example")] = 2 };
        await _h.MergeAsync(Snap(2), [Row("1")], totals: totals, ct: Ct);
        await _h.MergeAsync(Snap(3), [Row("1")], totals: totals, ct: Ct);
        var closed = await Job("2");
        Assert.Equal(JobStatus.Closed, closed.Status);

        var r = await _h.MergeAsync(Snap(4), [Row("1"), StageRow.Make("2", fetchedAt: Snap(4))], ct: Ct);
        Assert.Equal(1, r.Reopened);
        var reopened = await Job("2");
        Assert.Equal(JobStatus.Open, reopened.Status);
        Assert.Null(reopened.ClosedAt);
        Assert.Null(reopened.ClosedReason);
        Assert.Equal(0, reopened.StapplyMisses);
        Assert.Equal(closed.FirstSeen, reopened.FirstSeen);
        Assert.Equal(closed.Id, reopened.Id);
        Assert.Equal(Snap(4), reopened.StapplyLastSeenSnapshot);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_workday_predecessor_passes_on_first_seen()
    {
        StapplyRow Wd(string id, string tenant, string req, DateTimeOffset? fetched = null) => StageRow.Make(id, tenant, ats: "workday",
            url: $"https://{tenant.Split('/')[0]}.myworkdayjobs.com/{tenant.Split('/')[1]}/job/{id}", requisitionId: req, fetchedAt: fetched);

        await _h.MergeAsync(Snap(1), [Wd("a1", "example.wd5/careers", "R-100", Snap(-2)), Wd("b1", "example.wd5/careers", "R-200"),
            Wd("c1", "example.wd5/careers", "R-300")], ct: Ct);
        var a1 = await Job("a1", "workday");
        var c1 = await Job("c1", "workday");

        // c1 is closed long before its edit appears.
        await using (var conn = new SqlConnection(_db.ConnectionString))
        {
            await conn.OpenAsync(Ct);
            await using var cmd = new SqlCommand("UPDATE Jobs SET Status = 'closed', ClosedAt = @at, ClosedReason = 'test' WHERE Id = @id", conn);
            cmd.Parameters.AddWithValue("@at", Snap(-10));
            cmd.Parameters.AddWithValue("@id", c1.Id);
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        await _h.MergeAsync(Snap(5), [
            Wd("a2", "example.wd5/other-site", "R-100"),   // same host and requisition: inherits
            Wd("b2", "elsewhere.wd1/careers", "R-200"),    // other host: new
            Wd("c2", "example.wd5/careers", "R-300"),      // predecessor closed 15 days ago: new
            Wd("b1", "example.wd5/careers", "R-200"),
        ], ct: Ct);

        var a2 = await Job("a2", "workday");
        Assert.Equal(a1.FirstSeen, a2.FirstSeen);
        Assert.Equal(Snap(-2), a2.FirstSeen);
        Assert.Equal(a1.Id, a2.PredecessorJobId);
        var b2 = await Job("b2", "workday");
        Assert.Null(b2.PredecessorJobId);
        Assert.Equal(Snap(5), b2.FirstSeen);
        var c2 = await Job("c2", "workday");
        Assert.Null(c2.PredecessorJobId);
        Assert.Equal(Snap(5), c2.FirstSeen);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Age_unknown_on_insert()
    {
        // First run: dateless jobs are age unknown; a dated job is unknown only when posted 14+ days before first seen.
        await _h.MergeAsync(Snap(1), [Row("dateless"), StageRow.Make("old", postedAt: Snap(-20)), StageRow.Make("fresh", postedAt: Snap(-2))], ct: Ct);
        Assert.True((await Job("dateless")).AgeUnknown);
        Assert.True((await Job("old")).AgeUnknown);
        Assert.False((await Job("fresh")).AgeUnknown);

        // Later run: a dateless job at a known tenant is known; a tenant first seen tonight with 6 jobs is unknown, with 5 it is known.
        var newSix = Enumerable.Range(1, 6).Select(i => Row($"six-{i}", "sixco"));
        var newFive = Enumerable.Range(1, 5).Select(i => Row($"five-{i}", "fiveco"));
        await _h.MergeAsync(Snap(2), [Row("dateless"), StageRow.Make("old", postedAt: Snap(-20)), StageRow.Make("fresh", postedAt: Snap(-2)),
            Row("later"), .. newSix, .. newFive], ct: Ct);
        Assert.False((await Job("later")).AgeUnknown);
        Assert.True((await Job("six-1")).AgeUnknown);
        Assert.False((await Job("five-1")).AgeUnknown);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Over_length_rows_are_skipped_and_listed_and_utf8_ids_merge_byte_exactly()
    {
        var fits = new string('東', 300);          // 900 UTF-8 bytes: the limit
        var tooLong = new string('東', 301);       // 903 bytes, though only 301 chars
        var tenantTooLong = new string('é', 801);  // 1,602 bytes
        StapplyRow Utf8(string id) => StageRow.Make(id, url: "https://careers.example.com/jobs?gh_jid=utf8");
        var rows = new[]
        {
            Utf8(fits),
            Utf8(tooLong),
            Row("t1", tenantTooLong),
            StageRow.Make("t2", title: new string('x', 1001)),
            StageRow.Make("t3", url: "https://careers.example.com/" + new string('a', 2000)),
            Row("ok"),
        };
        var result = await _h.MergeAsync(Snap(1), rows, ct: Ct);

        Assert.Equal(2, result.Inserted);
        var skipped = _h.LastStaging!.SkippedRows;
        Assert.Equal(4, skipped.Count);
        Assert.Contains(skipped, s => s is { Ats: "greenhouse", Column: "AtsId" } && tooLong.StartsWith(s.AtsIdPrefix, StringComparison.Ordinal) && s.AtsIdPrefix.Length < tooLong.Length);
        Assert.Contains(new SkippedRow("greenhouse", "t1", "Tenant"), skipped);
        Assert.Contains(new SkippedRow("greenhouse", "t2", "Title"), skipped);
        Assert.Contains(new SkippedRow("greenhouse", "t3", "Url"), skipped);

        var j = await Job(fits);
        Assert.Equal(fits, j.AtsId);
        // A second merge finds the UTF-8 id again (no duplicate insert, no update).
        var again = await _h.MergeAsync(Snap(1), [Utf8(fits), Row("ok")], ct: Ct);
        Assert.Equal(0, again.Inserted);
        Assert.Equal(0, again.Updated);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Duplicate_ids_in_one_run_keep_the_first_and_list_the_rest()
    {
        var staging = new Staging(_db.ConnectionString);
        var written = await staging.WriteRowsAsync(900, [Row("1"), Row("1") with { Title = "Other" }, Row("2")], Ct);
        Assert.Equal(2, written);
        Assert.Equal([new SkippedRow("greenhouse", "1", "AtsId (duplicate)")], staging.SkippedRows);
        Assert.Equal(1, await staging.WritePresenceAsync(900, [("greenhouse", "9"), ("greenhouse", "9"), ("greenhouse", new string('東', 301))], Ct));
        Assert.Single(staging.SkippedRows);   // an over-length presence id is not a survivor: not listed
        Assert.Equal(1, staging.SkippedPresenceIds);
        await staging.ClearRunAsync(900, Ct);
        await using var db = _db.NewContext();
        Assert.Equal(0, await db.IngestStageJobs.CountAsync(Ct));
        Assert.Equal(0, await db.IngestStagePresence.CountAsync(Ct));
    }
}
