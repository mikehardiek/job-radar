using JobRadar.Core.Ingest;
using JobRadar.Core.Profiles;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

public sealed class PrefilterServiceTests : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 15, 30, 0, TimeSpan.Zero);
    private static readonly Profile P = TestProfiles.LoadFixture();

    private readonly SqlFixture _db;
    private int _ids;

    public PrefilterServiceTests(SqlFixture db)
    {
        _db = db;
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM VerdictChanges; DELETE FROM Verdicts; DELETE FROM JobDescriptions; DELETE FROM Jobs; DELETE FROM Decisions;");
    }


    private async Task<long> AddAsync(
        string? atsId = null, string company = "Example Co", string title = "Senior Software Engineer",
        string location = "Remote - US", Workplace wp = Workplace.Remote, long? group = null, bool keeper = false,
        int? descriptionLength = 5000, string status = JobStatus.Open, string? req = null)
    {
        var n = ++_ids;
        var job = new JobRow
        {
            AtsType = "greenhouse", AtsId = atsId ?? $"p-{n}", Tenant = "example", Url = $"https://careers.example.com/jobs?gh_jid={n}",
            Company = company, CompanyNorm = Normalize.Company(company), Title = title, TitleNorm = Normalize.Title(title),
            Location = location, LocationCountriesJson = "[\"US\"]", CountryIso = "US", Workplace = wp, RequisitionId = req,
            FirstSeen = Now.AddDays(-3), StapplyLastSeen = Now, StapplyLastSeenSnapshot = Now, Status = status,
            ClosedAt = status == JobStatus.Closed ? Now.AddDays(-1) : null, PostingGroupId = group, IsGroupKeeper = keeper,
            RowHash = new string('0', 64),
        };
        await using var db = _db.NewContext();
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        if (descriptionLength is { } len)
        {
            db.JobDescriptions.Add(new JobDescriptionRow { JobId = job.Id, Compressed = [1, 2, 3], Length = len, FetchedAt = Now });
            await db.SaveChangesAsync(Ct);
        }
        return job.Id;
    }

    private async Task<PrefilterRunResult> RunAsync(
        DateTimeOffset now, IReadOnlySet<(string, string)>? filtered = null, long? runId = 42, bool rebuildAiVerdicts = true,
        IReadOnlySet<string>? readSources = null)
    {
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        var result = await PrefilterService.RunCoreAsync(conn, tx, runId,
            new PrefilterRunInputs(P, filtered ?? new HashSet<(string, string)>(), now, readSources), rebuildAiVerdicts, Ct);
        await tx.CommitAsync(Ct);
        return result;
    }

    private async Task<Dictionary<long, VerdictRow>> VerdictsAsync()
    {
        await using var db = _db.NewContext();
        return await db.Verdicts.AsNoTracking().ToDictionaryAsync(v => v.JobId, Ct);
    }

    private async Task<List<VerdictChangeRow>> ChangesAsync()
    {
        await using var db = _db.NewContext();
        return await db.VerdictChanges.AsNoTracking().OrderBy(c => c.Id).ToListAsync(Ct);
    }

    private async Task ExecAsync(FormattableString sql)
    {
        await using var db = _db.NewContext();
        await db.Database.ExecuteSqlAsync(sql, Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task One_verdict_per_open_job_and_an_identical_second_run_changes_nothing()
    {
        var survivor = await AddAsync();
        var onsite = await AddAsync(location: "Denver, CO", wp: Workplace.Onsite, title: "Backend Engineer");
        var keeper = await AddAsync(title: "Platform Engineer", group: 500, keeper: true, descriptionLength: 1000);
        var longer = await AddAsync(title: "Platform Engineer", group: 500, descriptionLength: 9000);
        var excluded = await AddAsync(company: "Acme", title: "Backend Engineer");
        var widgets = await AddAsync(company: "Acme Widgets", title: "Backend Engineer");
        var filtered = await AddAsync(atsId: "ид-7", title: "Data Platform Engineer");
        var noDescription = await AddAsync(title: "API Engineer", location: "Denver, CO", wp: Workplace.Onsite, descriptionLength: null);
        var closed = await AddAsync(status: JobStatus.Closed, title: "Closed Engineer");
        await using (var db = _db.NewContext())
        {
            db.Decisions.Add(new DecisionRow
            {
                Scope = DecisionScope.Company, Kind = DecisionKind.Exclude, Company = "Acme", CompanyNorm = Normalize.Company("Acme"),
                Reason = "not a fit",
            });
            await db.SaveChangesAsync(Ct);
        }

        var first = await RunAsync(Now, new HashSet<(string, string)> { ("greenhouse", "ид-7") });

        var v = await VerdictsAsync();
        Assert.Equal(8, v.Count);
        Assert.DoesNotContain(closed, v.Keys);
        Assert.Equal((8, 8, 0, 0), (first.OpenJobs, first.VerdictsInserted, first.VerdictsUpdated, first.VerdictChanges));

        Assert.Equal((VerdictValues.StateNotScreened, "awaiting_screen", null, null, null, null, "[]"),
            (v[survivor].State, v[survivor].NotScreenedReason, v[survivor].RemovedBy, v[survivor].RemovedReason,
             v[survivor].PrefilterRemovedBy, v[survivor].PrefilterReason, v[survivor].PrefilterFlagsJson));
        Assert.Equal(Now, v[survivor].UpdatedAt);

        Assert.Equal((VerdictValues.StateRemoved, null, "remote_signal", "no remote or metro signal", "remote_signal", "no remote or metro signal"),
            (v[onsite].State, v[onsite].NotScreenedReason, v[onsite].RemovedBy, v[onsite].RemovedReason,
             v[onsite].PrefilterRemovedBy, v[onsite].PrefilterReason));
        Assert.Equal(VerdictValues.StateNotScreened, v[keeper].State);
        Assert.Equal(("dedupe", $"duplicate of job {keeper}"), (v[longer].RemovedBy, v[longer].RemovedReason));
        Assert.Equal(("decision", "excluded company: not a fit"), (v[excluded].RemovedBy, v[excluded].RemovedReason));
        Assert.Equal(VerdictValues.StateNotScreened, v[widgets].State);
        Assert.Equal(("ingest_filter", "no longer matches the title terms or US filter"), (v[filtered].RemovedBy, v[filtered].RemovedReason));
        Assert.Equal(VerdictValues.StateNotScreened, v[noDescription].State);
        Assert.Equal("[\"cannot tell: no description yet\"]", v[noDescription].PrefilterFlagsJson);
        Assert.Empty(await ChangesAsync());

        await using (var db = _db.NewContext())
        {
            var keepers = await db.Jobs.AsNoTracking().Where(j => j.IsGroupKeeper).Select(j => j.Id).ToListAsync(Ct);
            Assert.Contains(keeper, keepers);
            Assert.DoesNotContain(longer, keepers);
            Assert.DoesNotContain(onsite, keepers);
        }

        var second = await RunAsync(Now.AddHours(1), new HashSet<(string, string)> { ("greenhouse", "ид-7") });

        Assert.Equal((8, 0, 0, 0, 0), (second.OpenJobs, second.VerdictsInserted, second.VerdictsUpdated, second.VerdictChanges, second.KeepersChanged));
        Assert.Empty(await ChangesAsync());
        var again = await VerdictsAsync();
        Assert.All(again.Values, x => Assert.Equal(Now, x.UpdatedAt));
        Assert.Equivalent(v, again, strict: true);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_change_of_effective_verdict_writes_one_change_row()
    {
        var job = await AddAsync(location: "Denver, CO", wp: Workplace.Onsite);
        await RunAsync(Now);
        Assert.Equal(VerdictValues.StateRemoved, (await VerdictsAsync())[job].State);

        await ExecAsync($"UPDATE Jobs SET Workplace = 'Remote' WHERE Id = {job}");
        var later = Now.AddHours(2);
        var r = await RunAsync(later, runId: 77);

        Assert.Equal((0, 1, 1), (r.VerdictsInserted, r.VerdictsUpdated, r.VerdictChanges));
        var c = Assert.Single(await ChangesAsync());
        Assert.Equal((job, 77L, later), (c.JobId, c.RunId!.Value, c.ChangedAt));
        Assert.Equal((VerdictValues.StateRemoved, "remote_signal", "no remote or metro signal"), (c.FromState, c.FromRemovedBy, c.FromReason));
        Assert.Equal((VerdictValues.StateNotScreened, (string?)null, (string?)null), (c.ToState, c.ToRemovedBy, c.ToReason));
        var v = (await VerdictsAsync())[job];
        Assert.Equal((VerdictValues.StateNotScreened, "awaiting_screen", later), (v.State, v.NotScreenedReason, v.UpdatedAt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_flag_only_change_updates_the_row_without_a_change_row()
    {
        var job = await AddAsync(title: "Gizmo Platform Engineer");
        await RunAsync(Now);
        await ExecAsync($"UPDATE Jobs SET Title = N'Senior Software Engineer', TitleNorm = N'senior software engineer' WHERE Id = {job}");

        var r = await RunAsync(Now.AddHours(1));

        Assert.Equal((1, 0), (r.VerdictsUpdated, r.VerdictChanges));
        Assert.Empty(await ChangesAsync());
        var v = (await VerdictsAsync())[job];
        Assert.Equal(("[]", Now.AddHours(1)), (v.PrefilterFlagsJson, v.UpdatedAt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Kept_override_shows_kept_unless_prefilter_removes()
    {
        // Nothing here writes kept, and the AI rebuild would clear it here (no stored text hash), so the
        // pass runs without the rebuild to pin the effective rule alone.
        var job = await AddAsync(location: "Denver, CO", wp: Workplace.Onsite);
        await RunAsync(Now);
        await ExecAsync($"UPDATE Verdicts SET OverrideState = 'kept', OverrideReason = N'user kept it' WHERE JobId = {job}");

        var r = await RunAsync(Now.AddHours(1), rebuildAiVerdicts: false);

        Assert.Equal(0, r.VerdictChanges);
        var v = (await VerdictsAsync())[job];
        Assert.Equal(("kept", "user kept it"), (v.OverrideState, v.OverrideReason));
        Assert.Equal((VerdictValues.StateRemoved, "remote_signal", "no remote or metro signal"), (v.State, v.RemovedBy, v.RemovedReason));

        await ExecAsync($"UPDATE Jobs SET Workplace = 'Remote' WHERE Id = {job}");
        r = await RunAsync(Now.AddHours(2), rebuildAiVerdicts: false);

        Assert.Equal(1, r.VerdictChanges);
        v = (await VerdictsAsync())[job];
        Assert.Equal(("kept", "user kept it"), (v.OverrideState, v.OverrideReason));
        Assert.Equal((VerdictValues.StateKept, (string?)null, (string?)null, (string?)null),
            (v.State, v.NotScreenedReason, v.RemovedBy, v.RemovedReason));
        Assert.Equal(((string?)null, (string?)null), (v.PrefilterRemovedBy, v.PrefilterReason));   // prefilter columns still recomputed
        var c = Assert.Single(await ChangesAsync());
        Assert.Equal((VerdictValues.StateRemoved, "remote_signal", VerdictValues.StateKept, (string?)null),
            (c.FromState, c.FromRemovedBy, c.ToState, c.ToRemovedBy));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Dedupe_keeper_persists_and_stays_sticky_across_runs()
    {
        var first = await AddAsync(title: "Platform Engineer", group: 600, descriptionLength: 1000);
        await RunAsync(Now);
        var newcomer = await AddAsync(title: "Platform Engineer", group: 600, descriptionLength: 9000);

        await RunAsync(Now.AddHours(1));

        var v = await VerdictsAsync();
        Assert.Equal(VerdictValues.StateNotScreened, v[first].State);
        Assert.Equal($"duplicate of job {first}", v[newcomer].RemovedReason);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_reopened_old_keeper_does_not_steal_stickiness()
    {
        // A keeper that closes loses IsGroupKeeper, so on reopening it cannot outrank the current keeper.
        var old = await AddAsync(title: "Platform Engineer", group: 700, descriptionLength: 9000);
        await RunAsync(Now);
        await ExecAsync($"UPDATE Jobs SET Status = 'closed', ClosedAt = {Now} WHERE Id = {old}");
        var current = await AddAsync(title: "Platform Engineer", group: 700, descriptionLength: 1000);
        await RunAsync(Now.AddHours(1));
        await ExecAsync($"UPDATE Jobs SET Status = 'open', ClosedAt = NULL WHERE Id = {old}");

        await RunAsync(Now.AddHours(2));

        var v = await VerdictsAsync();
        Assert.Equal(VerdictValues.StateNotScreened, v[current].State);
        Assert.Equal($"duplicate of job {current}", v[old].RemovedReason);
    }

    // ---------------------------------------------------------------- inputs for the AI rules

    [Fact, Trait("Category", "Integration")]
    public async Task Prefilter_writes_inputs_before_rebuild()
    {
        var remote = await AddAsync();
        var austin = await AddAsync(location: "Austin, TX", wp: Workplace.Onsite, title: "Backend Engineer", descriptionLength: 100);
        var removed = await AddAsync(title: "Widget Engineer");

        await RunAsync(Now);

        var v = await VerdictsAsync();
        Assert.Equal(("eligible", "open"), (v[remote].GroupLocation, v[remote].PayBasis));
        Assert.Equal(("ineligible", "open"), (v[austin].GroupLocation, v[austin].PayBasis));
        Assert.Equal(("eligible", (string?)null), (v[removed].GroupLocation, v[removed].PayBasis));   // removed by the title rule, before the salary step

        // An existing row gets the new inputs in the next pass.
        await ExecAsync($"UPDATE Jobs SET Location = 'Minneapolis, MN' WHERE Id = {austin}");
        await RunAsync(Now.AddHours(1));
        Assert.Equal("eligible", (await VerdictsAsync())[austin].GroupLocation);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Inputs_update_does_not_move_updated_at_or_log_changes()
    {
        var job = await AddAsync(location: "Remote - US", wp: Workplace.Remote);
        await RunAsync(Now);
        var before = (await VerdictsAsync())[job];
        Assert.Equal("eligible", before.GroupLocation);

        await ExecAsync($"UPDATE Verdicts SET GroupLocation = NULL, PayBasis = NULL WHERE JobId = {job}");
        var second = await RunAsync(Now.AddHours(1));

        var after = (await VerdictsAsync())[job];
        Assert.Equal(("eligible", "open"), (after.GroupLocation, after.PayBasis));
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal((0, 0), (second.VerdictsUpdated, second.VerdictChanges));
        Assert.Empty(await ChangesAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unread_source_jobs_keep_stored_inputs()
    {
        var job = await AddAsync(location: "Austin, TX", wp: Workplace.Remote);
        await RunAsync(Now);
        await ExecAsync($"UPDATE Verdicts SET GroupLocation = 'ambiguous', PayBasis = 'multiple' WHERE JobId = {job}");

        await RunAsync(Now.AddHours(1), readSources: new HashSet<string>(["ashby"], StringComparer.Ordinal));

        var v = (await VerdictsAsync())[job];
        Assert.Equal(("ambiguous", "multiple"), (v.GroupLocation, v.PayBasis));
    }
}
