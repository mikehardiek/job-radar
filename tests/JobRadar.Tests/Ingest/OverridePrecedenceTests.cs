using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Ingest;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using JobRadar.Tests.Screening;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>
/// AI verdicts rebuilt from stored Screenings rows at every prefilter pass, and the precedence of a prefilter removal
/// over them. Screenings rows are seeded directly; nothing here calls a model.
/// </summary>
public sealed class OverridePrecedenceTests : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 15, 30, 0, TimeSpan.Zero);
    private static readonly Profile Shadow = TestProfiles.LoadFixture();
    private static readonly Profile Enabled = Shadow with { Rules = new RuleSwitches(new HashSet<string>(["role"], StringComparer.Ordinal)) };
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Reason = "not a software role: sales or presales";
    private const string SalesRole = """{"role_family":"sales_or_presales","writes_code_share":"little","confidence":"high","quote":"you will own the sales pipeline"}""";
    private const string VerifierNo = """{"mostly_writes_code":"no","quote":"you will own the sales pipeline"}""";

    private readonly SqlFixture _db;
    private int _ids;

    public OverridePrecedenceTests(SqlFixture db)
    {
        _db = db;
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM Screenings; DELETE FROM VerdictChanges; DELETE FROM Verdicts; DELETE FROM JobDescriptions; DELETE FROM Jobs;");
    }

    private async Task<long> AddJobAsync(DateTimeOffset? posted = null)
    {
        var n = ++_ids;
        var job = new JobRow
        {
            AtsType = "greenhouse", AtsId = $"o-{n}", Tenant = "example", Url = $"https://careers.example.com/jobs?gh_jid={n}",
            Company = "Example Co", CompanyNorm = Normalize.Company("Example Co"), Title = "Senior Software Engineer",
            TitleNorm = Normalize.Title("Senior Software Engineer"), Location = "Remote - US", LocationCountriesJson = "[\"US\"]",
            CountryIso = "US", Workplace = Workplace.Remote, PostedAt = posted ?? Now.AddDays(-2), DescriptionMd5 = new string('1', 32),
            FirstSeen = Now.AddDays(-3), StapplyLastSeen = Now, StapplyLastSeenSnapshot = Now, Status = JobStatus.Open,
            RowHash = new string('0', 64),
        };
        await using var db = _db.NewContext();
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        db.JobDescriptions.Add(new JobDescriptionRow
        {
            JobId = job.Id, Compressed = [1, 2, 3], Length = 5000, DescriptionHash = Hash, FetchedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private async Task<long> SeedAsync(
        long job, string kind, string json, bool? quoteVerified = true, string hash = Hash, string state = ScreeningStates.Ok,
        bool countsAsAttempt = true, string? model = null, string? promptVersion = null, int minutes = 0, string? checksJson = null,
        string? rule = null)
    {
        var fact = kind is ScreeningKinds.ScreenA or ScreeningKinds.ScreenB;
        await using var db = _db.NewContext();
        var row = new ScreeningRow
        {
            JobId = job, Kind = kind, Rule = kind == ScreeningKinds.Verify ? rule ?? "role" : null, DescriptionHash = hash,
            Model = model ?? ScreeningKey.DefaultModel,
            PromptVersion = promptVersion ?? kind switch
            {
                ScreeningKinds.Verify when rule is not null && rule != "role" => ScreeningKey.RuleVerifyPromptVersion(rule),
                ScreeningKinds.Verify => ScreeningKey.RoleVerifyPromptVersion,
                ScreeningKinds.ScreenA => ScreeningKey.ScreenAPromptVersion,
                ScreeningKinds.ScreenB => ScreeningKey.ScreenBPromptVersion(Shadow.Stack),
                _ => ScreeningKey.RolePromptVersion,
            },
            State = state, CountsAsAttempt = countsAsAttempt, StopReason = "end_turn",
            ResultJson = state == ScreeningStates.Ok ? json : null,
            QuoteVerified = state == ScreeningStates.Ok && !fact ? quoteVerified : null,
            ChecksJson = state == ScreeningStates.Ok ? checksJson : null,
            CreatedAt = Now.AddMinutes(minutes),
        };
        db.Screenings.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    /// <summary>A job with a verdict (one shadow pass) and a removable sales answer confirmed by the second check.</summary>
    private async Task<long> SalesJobAsync()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole);
        await SeedAsync(job, ScreeningKinds.Verify, VerifierNo, minutes: 1);
        return job;
    }

    private async Task<PrefilterRunResult> RunAsync(
        Profile profile, DateTimeOffset now, ScreeningInputs? screening = null, IReadOnlySet<string>? readSources = null)
    {
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        var result = await PrefilterService.RunAsync(conn, tx, 42,
            new PrefilterRunInputs(profile, new HashSet<(string, string)>(), now, readSources, screening), Ct);
        await tx.CommitAsync(Ct);
        return result;
    }

    private async Task<VerdictRow> VerdictAsync(long job)
    {
        await using var db = _db.NewContext();
        return await db.Verdicts.AsNoTracking().SingleAsync(v => v.JobId == job, Ct);
    }

    private async Task<List<VerdictChangeRow>> ChangesAsync(long job)
    {
        await using var db = _db.NewContext();
        return await db.VerdictChanges.AsNoTracking().Where(c => c.JobId == job).OrderBy(c => c.Id).ToListAsync(Ct);
    }

    private async Task ExecAsync(FormattableString sql)
    {
        await using var db = _db.NewContext();
        await db.Database.ExecuteSqlAsync(sql, Ct);
    }

    private static void AssertNoOverride(VerdictRow v)
        => Assert.Equal(((string?)null, (string?)null, (string?)null, (string?)null),
            (v.OverrideState, v.OverrideReason, v.OverrideRemovedBy, v.OverrideFlagsJson));

    [Fact, Trait("Category", "Integration")]
    public async Task Override_flagged_survivor_shows_flagged()
    {
        var job = await SalesJobAsync();

        var r = await RunAsync(Shadow, Now);

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, (string?)null, (string?)null, (string?)null),
            (v.State, v.NotScreenedReason, v.RemovedBy, v.RemovedReason));
        Assert.Equal(VerdictValues.StateFlagged, v.OverrideState);
        Assert.Null(v.OverrideRemovedBy);
        Assert.Equal($"[\"would remove: {Reason}\"]", v.OverrideFlagsJson);
        Assert.Equal(1, r.RoleOutcomes[RoleOutcomeKind.WouldRemove]);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Enabled_rule_removes_with_reason()
    {
        var job = await SalesJobAsync();

        var r = await RunAsync(Enabled, Now);

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateRemoved, "role", Reason, (string?)null), (v.State, v.RemovedBy, v.RemovedReason, v.NotScreenedReason));
        Assert.Equal((VerdictValues.StateRemoved, "role", Reason, (string?)null),
            (v.OverrideState, v.OverrideRemovedBy, v.OverrideReason, v.OverrideFlagsJson));
        Assert.Equal(((string?)null, (string?)null), (v.PrefilterRemovedBy, v.PrefilterReason));
        Assert.Equal(1, r.VerdictChanges);
        var c = Assert.Single(await ChangesAsync(job));
        Assert.Equal((VerdictValues.StateNotScreened, VerdictValues.StateRemoved, "role", Reason), (c.FromState, c.ToState, c.ToRemovedBy, c.ToReason));
        Assert.Equal(1, r.RoleOutcomes[RoleOutcomeKind.Removed]);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Disabling_rule_restores_job()
    {
        var job = await SalesJobAsync();
        await RunAsync(Enabled, Now);

        var r = await RunAsync(Shadow, Now.AddHours(1));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, (string?)null, (string?)null), (v.State, v.RemovedBy, v.RemovedReason));
        Assert.Equal(1, r.VerdictChanges);
        var c = (await ChangesAsync(job))[^1];
        Assert.Equal((VerdictValues.StateRemoved, "role", VerdictValues.StateFlagged, (string?)null),
            (c.FromState, c.FromRemovedBy, c.ToState, c.ToRemovedBy));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Family_taken_off_list_restores_job()
    {
        var job = await SalesJobAsync();
        await RunAsync(Enabled, Now);
        var notSales = Enabled with { Roles = new RoleSettings([.. RoleFamilies.SampleRemove.Where(f => f != "sales_or_presales")]) };

        await RunAsync(notSales, Now.AddHours(1));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateNotScreened, PrefilterService.AwaitingScreen, (string?)null), (v.State, v.NotScreenedReason, v.RemovedBy));
        AssertNoOverride(v);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Changed_stored_text_clears_override()
    {
        var job = await SalesJobAsync();
        await RunAsync(Enabled, Now);
        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {OtherHash} WHERE JobId = {job}");

        await RunAsync(Enabled, Now.AddHours(1));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateNotScreened, PrefilterService.AwaitingScreen, (string?)null), (v.State, v.NotScreenedReason, v.RemovedBy));
        AssertNoOverride(v);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Failed_fetch_with_moved_md5_keeps_no_override()
    {
        var job = await SalesJobAsync();
        await RunAsync(Enabled, Now);
        Assert.Equal("role", (await VerdictAsync(job)).RemovedBy);
        await ExecAsync($"UPDATE JobDescriptions SET FetchFailed = 1 WHERE JobId = {job}");
        await ExecAsync($"UPDATE Jobs SET DescriptionMd5 = {new string('2', 32)} WHERE Id = {job}");

        await RunAsync(Enabled, Now.AddHours(1));

        var v = await VerdictAsync(job);
        AssertNoOverride(v);
        Assert.NotEqual("role", v.RemovedBy);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Role_outcome_counts_skip_jobs_the_prefilter_removed()
    {
        var removedByAi = await SalesJobAsync();
        var notChecked = await AddJobAsync();
        var survivor = await AddJobAsync();
        await RunAsync(Enabled, Now);
        var stale = Now.AddDays(-(Shadow.Freshness.MaxPostingAgeDays + 10));
        await ExecAsync($"UPDATE Jobs SET PostedAt = {stale} WHERE Id IN ({removedByAi}, {notChecked})");

        var r = await RunAsync(Enabled, Now.AddHours(1));

        Assert.Equal("stale_posting", (await VerdictAsync(removedByAi)).PrefilterRemovedBy);
        Assert.Equal("stale_posting", (await VerdictAsync(notChecked)).PrefilterRemovedBy);
        Assert.Null((await VerdictAsync(survivor)).PrefilterRemovedBy);
        Assert.Equal(0, r.RoleOutcomes.GetValueOrDefault(RoleOutcomeKind.Removed));
        Assert.Equal(1, r.RoleOutcomes.GetValueOrDefault(RoleOutcomeKind.NeedsRoleCheck));
        Assert.Equal(1, r.RoleOutcomes.Values.Sum());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Prefilter_removal_beats_override()
    {
        var job = await SalesJobAsync();
        await RunAsync(Enabled, Now);
        await ExecAsync($"UPDATE Jobs SET PostedAt = {Now.AddDays(-(Shadow.Freshness.MaxPostingAgeDays + 10))} WHERE Id = {job}");

        var r = await RunAsync(Enabled, Now.AddHours(1));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateRemoved, "stale_posting", "stale_posting"), (v.State, v.RemovedBy, v.PrefilterRemovedBy));
        Assert.Equal(v.PrefilterReason, v.RemovedReason);
        Assert.Equal((VerdictValues.StateRemoved, "role"), (v.OverrideState, v.OverrideRemovedBy));   // stored, not shown
        Assert.Equal(1, r.VerdictChanges);
        var c = (await ChangesAsync(job))[^1];
        Assert.Equal(("role", "stale_posting"), (c.FromRemovedBy, c.ToRemovedBy));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stale_override_does_not_return_after_prefilter_stops()
    {
        var job = await SalesJobAsync();
        await RunAsync(Enabled, Now);
        await ExecAsync($"UPDATE Jobs SET PostedAt = {Now.AddDays(-(Shadow.Freshness.MaxPostingAgeDays + 10))} WHERE Id = {job}");
        await RunAsync(Enabled, Now.AddHours(1));
        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {OtherHash} WHERE JobId = {job}");
        await ExecAsync($"UPDATE Jobs SET PostedAt = {Now.AddDays(-1)} WHERE Id = {job}");

        await RunAsync(Enabled, Now.AddHours(2));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateNotScreened, (string?)null), (v.State, v.RemovedBy));
        AssertNoOverride(v);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Current_override_returns_when_prefilter_stops()
    {
        var job = await SalesJobAsync();
        await RunAsync(Enabled, Now);
        await ExecAsync($"UPDATE Jobs SET PostedAt = {Now.AddDays(-(Shadow.Freshness.MaxPostingAgeDays + 10))} WHERE Id = {job}");
        await RunAsync(Enabled, Now.AddHours(1));
        await ExecAsync($"UPDATE Jobs SET PostedAt = {Now.AddDays(-1)} WHERE Id = {job}");

        await RunAsync(Enabled, Now.AddHours(2));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateRemoved, "role", Reason), (v.State, v.RemovedBy, v.RemovedReason));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Identical_pass_writes_nothing()
    {
        var flagged = await AddJobAsync();
        var removed = await SalesJobAsync();
        var kept = await AddJobAsync();
        await SeedAsync(flagged, ScreeningKinds.Role, SalesRole, quoteVerified: false);
        await SeedAsync(flagged, ScreeningKinds.ScreenA, AJson(travel: "yes"), checksJson: Checks("travel_heavy"), minutes: 1);
        await SeedScreenedAsync(kept);
        await RunAsync(Enabled, Now);
        var before = (await VerdictAsync(removed), await VerdictAsync(flagged), await VerdictAsync(kept));
        Assert.Equal((VerdictValues.StateKept, VerdictValues.StateFlagged), (before.Item3.State, before.Item2.State));
        var changes = (await ChangesAsync(removed)).Count + (await ChangesAsync(flagged)).Count + (await ChangesAsync(kept)).Count;

        var r = await RunAsync(Enabled, Now.AddHours(1));

        Assert.Equal((0, 0, 0, 0), (r.VerdictsInserted, r.VerdictsUpdated, r.VerdictChanges, r.OverridesUpdated));
        Assert.Equal(changes, (await ChangesAsync(removed)).Count + (await ChangesAsync(flagged)).Count + (await ChangesAsync(kept)).Count);
        Assert.Equivalent(before, (await VerdictAsync(removed), await VerdictAsync(flagged), await VerdictAsync(kept)), strict: true);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Role_answer_without_second_check_is_pending_then_flagged_when_attempts_run_out()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole);

        await RunAsync(Enabled, Now);
        var pending = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StatePendingRecheck, VerdictValues.StatePendingRecheck, (string?)null),
            (pending.State, pending.OverrideState, pending.RemovedBy));

        await SeedAsync(job, ScreeningKinds.Verify, "", state: ScreeningStates.Retry, minutes: 1);
        await SeedAsync(job, ScreeningKinds.Verify, "", state: ScreeningStates.Retry, countsAsAttempt: false, minutes: 2);
        await RunAsync(Enabled, Now.AddHours(1));
        Assert.Equal(VerdictValues.StatePendingRecheck, (await VerdictAsync(job)).State);   // a transport error is not an attempt

        await SeedAsync(job, ScreeningKinds.Verify, "", state: ScreeningStates.Retry, minutes: 3);
        await RunAsync(Enabled, Now.AddHours(2));
        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, "[\"role unsure, read it\"]", (string?)null), (v.State, v.OverrideFlagsJson, v.RemovedBy));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rows_of_another_model_or_prompt_version_are_ignored()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole, model: "some-other-model");
        await SeedAsync(job, ScreeningKinds.Role, SalesRole, promptVersion: "role-v0");
        await SeedAsync(job, ScreeningKinds.Role, SalesRole, hash: OtherHash);
        await SeedAsync(job, ScreeningKinds.Verify, VerifierNo);

        await RunAsync(Enabled, Now);
        AssertNoOverride(await VerdictAsync(job));

        // The configured model picks its own rows.
        await RunAsync(Enabled, Now.AddHours(1), new ScreeningInputs("some-other-model", 2));
        Assert.Equal(VerdictValues.StatePendingRecheck, (await VerdictAsync(job)).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Exhausted_role_check_shows_flagged_after_pass()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, "", state: ScreeningStates.Retry);
        await SeedAsync(job, ScreeningKinds.Role, "", state: ScreeningStates.Retry, countsAsAttempt: false, minutes: 1);

        await RunAsync(Shadow, Now);
        AssertNoOverride(await VerdictAsync(job));   // one counted attempt of two: still awaiting the role check

        await SeedAsync(job, ScreeningKinds.Role, "", state: ScreeningStates.Retry, minutes: 2);
        var r = await RunAsync(Shadow, Now.AddHours(1));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, VerdictValues.StateFlagged, "[\"role not checked, read it\"]", (string?)null),
            (v.State, v.OverrideState, v.OverrideFlagsJson, v.OverrideRemovedBy));
        Assert.Equal(1, r.RoleOutcomes[RoleOutcomeKind.FlaggedUnsure]);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unparsable_ok_role_row_flags_not_checked()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole);
        await SeedAsync(job, ScreeningKinds.Verify, VerifierNo, minutes: 1);
        await SeedAsync(job, ScreeningKinds.Role, "{\"role_family\": 7}", minutes: 2);

        await RunAsync(Enabled, Now);

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, "[\"role not checked, read it\"]", (string?)null),
            (v.State, v.OverrideFlagsJson, v.OverrideRemovedBy));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Verify_older_than_role_answer_is_ignored()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole);
        await SeedAsync(job, ScreeningKinds.Verify, VerifierNo, minutes: 1);
        // The newer role row is stored with an older CreatedAt: only the Id order counts.
        await SeedAsync(job, ScreeningKinds.Role, SalesRole, minutes: -5);

        await RunAsync(Enabled, Now);
        var pending = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StatePendingRecheck, VerdictValues.StatePendingRecheck), (pending.State, pending.OverrideState));

        await SeedAsync(job, ScreeningKinds.Verify, VerifierNo, minutes: -10);
        await RunAsync(Enabled, Now.AddHours(1));
        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateRemoved, "role", Reason), (v.State, v.OverrideRemovedBy, v.OverrideReason));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Failed_verifies_before_role_answer_do_not_exhaust()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole);
        await SeedAsync(job, ScreeningKinds.Verify, "", state: ScreeningStates.Retry, minutes: 1);
        await SeedAsync(job, ScreeningKinds.Verify, "", state: ScreeningStates.Retry, minutes: 2);
        await SeedAsync(job, ScreeningKinds.Role, SalesRole, minutes: 3);

        await RunAsync(Enabled, Now);

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StatePendingRecheck, VerdictValues.StatePendingRecheck), (v.State, v.OverrideState));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Latest_ok_role_answer_wins()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole);
        await SeedAsync(job, ScreeningKinds.Verify, VerifierNo);
        await SeedAsync(job, ScreeningKinds.Role,
            """{"role_family":"backend_fullstack_frontend","writes_code_share":"most","confidence":"high","quote":"you will build services"}""", minutes: 5);
        await SeedAsync(job, ScreeningKinds.Role, "", state: ScreeningStates.Retry, minutes: 9);

        await RunAsync(Enabled, Now);

        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateNotScreened, v.State);
        AssertNoOverride(v);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task New_verdict_shows_its_ai_outcome_in_its_first_pass()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, SalesRole);
        await SeedAsync(job, ScreeningKinds.Verify, VerifierNo, minutes: 1);

        var r = await RunAsync(Enabled, Now);

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateRemoved, "role", Reason, (string?)null), (v.State, v.RemovedBy, v.RemovedReason, v.NotScreenedReason));
        Assert.Equal((VerdictValues.StateRemoved, "role"), (v.OverrideState, v.OverrideRemovedBy));
        Assert.Equal(((string?)null, Now), (v.PrefilterRemovedBy, v.UpdatedAt));
        Assert.Equal((1, 0, 0), (r.VerdictsInserted, r.VerdictsUpdated, r.VerdictChanges));
        Assert.Empty(await ChangesAsync(job));   // creating a verdict is not logged

        var again = await RunAsync(Enabled, Now.AddHours(1));
        Assert.Equal((0, 0, 0, 0), (again.VerdictsInserted, again.VerdictsUpdated, again.VerdictChanges, again.OverridesUpdated));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Frozen_job_follows_the_rebuilt_override_and_keeps_its_prefilter_columns()
    {
        var job = await SalesJobAsync();
        await RunAsync(Enabled, Now);
        var before = await VerdictAsync(job);
        Assert.Equal("role", before.RemovedBy);
        // A change the prefilter would act on (stale) must not be seen: the source is not read in this pass.
        await ExecAsync($"UPDATE Jobs SET PostedAt = {Now.AddDays(-(Shadow.Freshness.MaxPostingAgeDays + 10))} WHERE Id = {job}");
        var later = Now.AddHours(1);

        var r = await RunAsync(Shadow, later, readSources: new HashSet<string>(["lever"], StringComparer.Ordinal));

        Assert.Equal(1, r.Frozen);
        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, (string?)null, (string?)null, (string?)null),
            (v.State, v.NotScreenedReason, v.RemovedBy, v.RemovedReason));
        Assert.Equal((before.PrefilterRemovedBy, before.PrefilterReason, before.PrefilterFlagsJson),
            (v.PrefilterRemovedBy, v.PrefilterReason, v.PrefilterFlagsJson));
        Assert.Equal(later, v.UpdatedAt);
        Assert.Equal((1, 1), (r.VerdictChanges, r.VerdictsUpdated));
        var c = (await ChangesAsync(job))[^1];
        Assert.Equal((VerdictValues.StateRemoved, "role", VerdictValues.StateFlagged, (string?)null, later),
            (c.FromState, c.FromRemovedBy, c.ToState, c.ToRemovedBy, c.ChangedAt));

        // A frozen job removed by the prefilter stays removed by it, whatever the override says.
        await ExecAsync($"UPDATE Verdicts SET PrefilterRemovedBy = 'title', PrefilterReason = N'title rule' WHERE JobId = {job}");
        await RunAsync(Enabled, Now.AddHours(2), readSources: new HashSet<string>(["lever"], StringComparer.Ordinal));
        v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateRemoved, "title", "title rule", "title"), (v.State, v.RemovedBy, v.RemovedReason, v.PrefilterRemovedBy));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task An_override_only_change_moves_UpdatedAt()
    {
        var job = await AddJobAsync();
        await RunAsync(Shadow, Now.AddHours(-1));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole, quoteVerified: false);
        await RunAsync(Shadow, Now);
        var unsure = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, "[\"role unsure, read it\"]", Now), (unsure.State, unsure.OverrideFlagsJson, unsure.UpdatedAt));
        await SeedAsync(job, ScreeningKinds.Role, SalesRole, minutes: 5);
        await SeedAsync(job, ScreeningKinds.Verify, VerifierNo, minutes: 6);

        var r = await RunAsync(Shadow, Now.AddHours(1));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, $"[\"would remove: {Reason}\"]", Now.AddHours(1)), (v.State, v.OverrideFlagsJson, v.UpdatedAt));
        Assert.Equal((0, 0, 1), (r.VerdictsUpdated, r.VerdictChanges, r.OverridesUpdated));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Decide_reports_only_jobs_with_usable_text()
    {
        var withText = await AddJobAsync();
        var failed = await AddJobAsync();
        var noHash = await AddJobAsync();
        var closed = await AddJobAsync();
        await ExecAsync($"UPDATE JobDescriptions SET FetchFailed = 1 WHERE JobId = {failed}");
        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = NULL WHERE JobId = {noHash}");
        await ExecAsync($"UPDATE Jobs SET Status = 'closed', ClosedAt = {Now} WHERE Id = {closed}");

        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        var d = await AiVerdicts.DecideAsync(conn, null, Enabled, ScreeningInputs.Default, Ct);

        Assert.Equal([withText], d.Keys.ToArray());
        Assert.Equal(RoleOutcomeKind.NeedsRoleCheck, d[withText].Role.Kind);
        Assert.Equal((FactKindState.Missing, FactKindState.Missing), (d[withText].Facts.A, d[withText].Facts.B));
    }

    // ---------------------------------------------------------------- full screening facts (requests A and B)

    private const string BackendRole = """{"role_family":"backend_fullstack_frontend","writes_code_share":"most","confidence":"high","quote":"you will build services"}""";
    private const string PartlyRead = "facts partly read";
    private const string NotRead = "facts not read, read it";

    /// <summary>Request A with no flag but <c>travel_heavy</c> set to <paramref name="travel"/>.</summary>
    private static string AJson(string travel = "no")
    {
        var n = JsonNode.Parse(FactFixtures.AJson())!;
        n["employer_type"]!["value"] = "direct";
        n["contract_or_w2"]!["value"] = "no";
        n["seniority_fit"]!["value"] = "ic_senior";
        n["travel_heavy"]!["value"] = travel;
        var json = n.ToJsonString();
        Assert.True(ScreenAAnswer.TryParse(json, out _));
        return json;
    }

    /// <summary>Request B with no flag but <c>devrel</c> set to <paramref name="devrel"/>; its stack hits are the fixture's.</summary>
    private static string BJson(string devrel = "no")
    {
        var n = JsonNode.Parse(FactFixtures.BJson())!;
        n["mostly_mentoring"]!["value"] = "no";
        n["staff_scope"]!["value"] = "none";
        n["devrel"]!["value"] = devrel;
        var json = n.ToJsonString();
        Assert.True(ScreenBAnswer.TryParse(json, out _));
        return json;
    }

    /// <summary>Stored checks where the given keys (and the fixture's two stack hits) verified.</summary>
    private static string Checks(params string[] verified) => Checks(FactChecks.Version, verified);

    private static string Checks(int version, params string[] verified)
    {
        var ok = new Dictionary<string, bool>(StringComparer.Ordinal) { ["stack_hits[0]"] = true, ["stack_hits[1]"] = true };
        foreach (var key in verified) ok[key] = true;
        return new CheckedFacts(version, ok, false).ToJson();
    }

    /// <summary>A passing role answer, A with heavy travel and a neutral B, all for the current key.</summary>
    private async Task SeedScreenedAsync(long job)
    {
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(travel: "yes"), checksJson: Checks("travel_heavy"), minutes: 1);
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(), checksJson: Checks(), minutes: 2);
    }

    private async Task<IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)>> DecideAsync(Profile profile)
    {
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        return await AiVerdicts.DecideAsync(conn, null, profile, ScreeningInputs.Default, Ct);
    }

    private static void AssertOverride(VerdictRow v, string state, params string[] flags)
    {
        Assert.Equal((state, state, (string?)null), (v.State, v.OverrideState, v.OverrideRemovedBy));
        Assert.Equal(flags, JsonSerializer.Deserialize<string[]>(v.OverrideFlagsJson!));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Screened_pass_job_shows_kept_with_flags()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);

        var r = await RunAsync(Shadow, Now);

        AssertOverride(await VerdictAsync(job), VerdictValues.StateKept, "heavy travel");
        Assert.Equal(1, r.FactOutcomes[FactsSummary.Read]);
        Assert.Equal(1, r.FactOutcomes.Values.Sum());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Role_unsure_screened_job_stays_flagged_with_both_flags()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, SalesRole, quoteVerified: false);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(travel: "yes"), checksJson: Checks("travel_heavy"), minutes: 1);
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(devrel: "yes"), checksJson: Checks("devrel"), minutes: 2);

        await RunAsync(Enabled, Now);

        AssertOverride(await VerdictAsync(job), VerdictValues.StateFlagged, "role unsure, read it", "heavy travel", "devrel");
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Only_a_read_shows_kept_partly_read()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(travel: "yes"), checksJson: Checks("travel_heavy"), minutes: 1);

        var r = await RunAsync(Shadow, Now);

        AssertOverride(await VerdictAsync(job), VerdictValues.StateKept, "heavy travel", PartlyRead);
        Assert.Equal(1, r.FactOutcomes[FactsSummary.PartlyRead]);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Exhausted_b_keeps_a_flags_and_flags_not_read()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(travel: "yes"), checksJson: Checks("travel_heavy"), minutes: 1);
        await SeedAsync(job, ScreeningKinds.ScreenB, "", state: ScreeningStates.Retry, minutes: 2);
        await SeedAsync(job, ScreeningKinds.ScreenB, "", state: ScreeningStates.Retry, countsAsAttempt: false, minutes: 3);

        await RunAsync(Shadow, Now);
        AssertOverride(await VerdictAsync(job), VerdictValues.StateKept, "heavy travel", PartlyRead, "AI read failed, will retry");   // one counted attempt of two

        await SeedAsync(job, ScreeningKinds.ScreenB, "", state: ScreeningStates.Retry, minutes: 4);
        var r = await RunAsync(Shadow, Now.AddHours(1));

        AssertOverride(await VerdictAsync(job), VerdictValues.StateFlagged, "heavy travel", NotRead);
        Assert.Equal(1, r.FactOutcomes[FactsSummary.NotRead]);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unparsable_ok_fact_row_flags_not_read()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        await SeedAsync(job, ScreeningKinds.ScreenA, "{\"travel_heavy\": 7}", checksJson: Checks("travel_heavy"), minutes: 3);

        await RunAsync(Shadow, Now);

        AssertOverride(await VerdictAsync(job), VerdictValues.StateFlagged, NotRead);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Old_check_version_flags_not_read()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(travel: "yes"), checksJson: Checks(FactChecks.Version + 1, "travel_heavy"), minutes: 1);
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(devrel: "yes"), checksJson: Checks("devrel"), minutes: 2);

        await RunAsync(Shadow, Now);

        AssertOverride(await VerdictAsync(job), VerdictValues.StateFlagged, "devrel", NotRead);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stack_name_change_shows_partly_read()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        await RunAsync(Shadow, Now);
        AssertOverride(await VerdictAsync(job), VerdictValues.StateKept, "heavy travel");
        var renamed = Shadow with
        {
            Stack = new StackSettings([.. Shadow.Stack.Items.Select(i => i.Name == "Go" ? new StackItem("Golang", []) : i)]),
        };
        Assert.NotEqual(ScreeningKey.ScreenBPromptVersion(Shadow.Stack), ScreeningKey.ScreenBPromptVersion(renamed.Stack));

        await RunAsync(renamed, Now.AddHours(1));

        AssertOverride(await VerdictAsync(job), VerdictValues.StateKept, "heavy travel", PartlyRead);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stack_alias_change_changes_hits_without_new_rows()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        var noAlias = Shadow with
        {
            Stack = new StackSettings([.. Shadow.Stack.Items.Select(i => i.Name == "PostgreSQL" ? i with { Aliases = [] } : i)]),
        };
        Assert.Equal(ScreeningKey.ScreenBPromptVersion(Shadow.Stack), ScreeningKey.ScreenBPromptVersion(noAlias.Stack));

        var before = (await DecideAsync(Shadow))[job].Facts;
        var after = (await DecideAsync(noAlias))[job].Facts;

        Assert.Equal([new StackHit("Python", "required"), new StackHit("PostgreSQL", "preferred")], before.StackHits);
        Assert.Equal((FactKindState.Read, FactKindState.Read), (after.A, after.B));
        Assert.Equal([new StackHit("Python", "required")], after.StackHits);
        await using var db = _db.NewContext();
        Assert.Equal(3, await db.Screenings.CountAsync(s => s.JobId == job, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Changed_stored_text_drops_facts()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        await RunAsync(Shadow, Now);
        Assert.Equal(VerdictValues.StateKept, (await VerdictAsync(job)).State);
        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {OtherHash} WHERE JobId = {job}");

        var r = await RunAsync(Shadow, Now.AddHours(1));

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateNotScreened, PrefilterService.AwaitingScreen), (v.State, v.NotScreenedReason));
        AssertNoOverride(v);
        Assert.Empty(r.FactOutcomes);   // the role answer is for the old text too, so the job is not a facts job
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Fact_counts_cover_only_jobs_whose_role_allows_facts()
    {
        var pass = await AddJobAsync();
        await SeedAsync(pass, ScreeningKinds.Role, BackendRole);          // pass, no facts yet: not screened
        var waiting = await AddJobAsync();
        await SeedAsync(waiting, ScreeningKinds.Role, SalesRole);         // waits for a second check
        var wouldRemove = await AddJobAsync();
        await SeedAsync(wouldRemove, ScreeningKinds.Role, SalesRole);
        await SeedAsync(wouldRemove, ScreeningKinds.Verify, VerifierNo, minutes: 1);
        await AddJobAsync();                                              // no role answer yet

        var r = await RunAsync(Shadow, Now);

        Assert.Equal(4, r.RoleOutcomes.Values.Sum());
        Assert.Equal(new Dictionary<FactsSummary, int> { [FactsSummary.NotScreened] = 1 }, r.FactOutcomes);
    }

    // ---------------------------------------------------------------- prune rules

    private const string FortranQuote = "5 years of Fortran required";
    private const string FortranEvidence = "Requirements:\n5 years of Fortran required\nWe offer snacks.\n";
    private const string LanguageAgrees =
        """{"languages":[{"language":"Fortran","required":true,"alternative_accepted":false,"main_language":"yes","quote":"5 years of Fortran required"}]}""";

    private static PruneSettings LanguagePrune(params string[] required) =>
        new([PruneRules.Language], new LanguageLists([.. required.Select(n => new StackItem(n, []))], [], []), [], []);

    private static readonly Profile LanguageShadow = Shadow with { Prune = LanguagePrune("Fortran") };
    private static readonly Profile LanguageOn = On(LanguageShadow);

    private static Profile On(Profile p) =>
        p with { Rules = new RuleSwitches(new HashSet<string>([PruneRules.Language], StringComparer.Ordinal)) };

    /// <summary>Request B whose languages are <paramref name="items"/> equal hard-required Fortran items with the same quote.</summary>
    private static string FortranBJson(int items = 1)
    {
        var node = JsonNode.Parse(BJson())!;
        var langs = new JsonArray();
        for (var i = 0; i < items; i++)
        {
            langs.Add(new JsonObject
            {
                ["language"] = "Fortran", ["hard_requirement"] = true, ["is_primary"] = false, ["years_required"] = 5,
                ["equivalent_accepted"] = false, ["section"] = "required", ["quote"] = FortranQuote,
            });
        }
        node["languages_required"] = langs;
        node["stack_hits"] = new JsonArray();
        node["cloud"]!["clouds_named"] = new JsonArray();
        node["cloud"]!["value"] = "not_mentioned";
        node["cloud"]!["quote"] = null;
        node["iac_years_required"]!["quote"] = null;
        var json = node.ToJsonString();
        Assert.True(ScreenBAnswer.TryParse(json, out _));
        return json;
    }

    /// <summary>B's current checks against <see cref="FortranEvidence"/>; <paramref name="unverified"/> keys made unverified.</summary>
    private static CheckedFacts FortranChecks(int items = 1, params string[] unverified)
    {
        Assert.True(ScreenBAnswer.TryParse(FortranBJson(items), out var b));
        var checks = FactChecks.CheckB(b!, FortranEvidence, false);
        var ok = checks.QuoteOk.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        foreach (var key in unverified) ok[key] = false;
        return checks with { QuoteOk = ok };
    }

    /// <summary>A passing role answer, a neutral A and a B with Fortran hard-required; returns the job and B's row Id.</summary>
    private async Task<(long Job, long B)> FortranJobAsync(int items = 1, CheckedFacts? checks = null)
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(), checksJson: Checks(), minutes: 1);
        var b = await SeedAsync(job, ScreeningKinds.ScreenB, FortranBJson(items), checksJson: (checks ?? FortranChecks(items)).ToJson(), minutes: 2);
        return (job, b);
    }

    /// <summary>The candidate the rebuild finds for <paramref name="job"/> under <paramref name="profile"/>.</summary>
    private async Task<RuleCandidate> CandidateAsync(long job, Profile profile) =>
        Assert.Single((await DecideAsync(profile))[job].Facts.Candidates);

    /// <summary>The checks a rule verify call stores for <paramref name="c"/> on fact row <paramref name="factRow"/>.</summary>
    private static VerifyChecks AgreeingChecks(RuleCandidate c, long factRow)
    {
        Assert.True(PruneVerifierAnswer.TryParse(PruneRules.Language, LanguageAgrees, out var answer));
        return VerifyChecks.Compute(PruneRules.Language, answer, c, factRow, FortranEvidence, LanguagePrune("Fortran"));
    }

    private Task<long> SeedLanguageVerifyAsync(long job, string checksJson, int minutes = 3, string rule = PruneRules.Language,
        string hash = Hash, string? model = null, string? promptVersion = null)
        => SeedAsync(job, ScreeningKinds.Verify, LanguageAgrees, quoteVerified: true, hash: hash, model: model,
            promptVersion: promptVersion, minutes: minutes, checksJson: checksJson, rule: rule);

    private async Task<int> ScreeningRowsAsync(long job)
    {
        await using var db = _db.NewContext();
        return await db.Screenings.CountAsync(s => s.JobId == job, Ct);
    }

    private static string[] FlagsOf(VerdictRow v) =>
        v.OverrideFlagsJson is null ? [] : JsonSerializer.Deserialize<string[]>(v.OverrideFlagsJson)!;

    private static void AssertNotRemoved(VerdictRow v)
    {
        Assert.NotEqual(VerdictValues.StateRemoved, v.State);
        Assert.NotEqual(VerdictValues.StateRemoved, v.OverrideState);
        Assert.Null(v.OverrideRemovedBy);
        Assert.Null(v.RemovedBy);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Enabling_a_rule_removes_with_no_new_calls()
    {
        var (job, b) = await FortranJobAsync();
        var c = await CandidateAsync(job, LanguageShadow);
        Assert.Equal(("languages_required[0]", "requires Fortran"), (c.CandidateKey, c.Reason));
        await SeedLanguageVerifyAsync(job, AgreeingChecks(c, b).ToJson());
        var rows = await ScreeningRowsAsync(job);

        var shadow = await RunAsync(LanguageShadow, Now);
        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, VerdictValues.StateFlagged, (string?)null, "requires Fortran"),
            (v.State, v.OverrideState, v.OverrideRemovedBy, v.OverrideReason));
        Assert.Equal("would remove: requires Fortran", FlagsOf(v)[0]);
        Assert.Equal(1, shadow.RuleOutcomes[PruneRules.Language][RuleOutcomeKind.WouldRemove]);

        var on = await RunAsync(LanguageOn, Now.AddHours(1));
        v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateRemoved, VerdictValues.StateRemoved, PruneRules.Language, PruneRules.Language, "requires Fortran"),
            (v.State, v.OverrideState, v.OverrideRemovedBy, v.RemovedBy, v.RemovedReason));
        Assert.Equal(1, on.RuleOutcomes[PruneRules.Language][RuleOutcomeKind.Removed]);
        Assert.Equal(rows, await ScreeningRowsAsync(job));
        Assert.Contains("; rules: 0 pending, 0 need a re-read, 0 unsure (flagged), 0 would remove (flagged), 1 removed; ", IngestRun.RoleOutcomeLine(on));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Disabling_a_rule_restores_kept()
    {
        var (job, b) = await FortranJobAsync();
        await SeedLanguageVerifyAsync(job, AgreeingChecks(await CandidateAsync(job, LanguageShadow), b).ToJson());
        await RunAsync(LanguageOn, Now);
        Assert.Equal(VerdictValues.StateRemoved, (await VerdictAsync(job)).State);

        await RunAsync(LanguageShadow, Now.AddHours(1));
        var v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal(VerdictValues.StateFlagged, v.State);

        await RunAsync(Shadow, Now.AddHours(2));
        v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal(VerdictValues.StateKept, v.State);
        Assert.DoesNotContain("would remove: requires Fortran", FlagsOf(v));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task New_B_row_after_agreeing_check_goes_back_to_pending()
    {
        var (job, b) = await FortranJobAsync();
        await SeedLanguageVerifyAsync(job, AgreeingChecks(await CandidateAsync(job, LanguageShadow), b).ToJson());
        await RunAsync(LanguageOn, Now);
        Assert.Equal(VerdictValues.StateRemoved, (await VerdictAsync(job)).State);

        // A re-read B row: the same answer and checks, a higher Id than the stored second check.
        await SeedAsync(job, ScreeningKinds.ScreenB, FortranBJson(), checksJson: FortranChecks().ToJson(), minutes: 4);

        var r = await RunAsync(LanguageOn, Now.AddHours(1));
        var v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal((VerdictValues.StatePendingRecheck, VerdictValues.StatePendingRecheck), (v.State, v.OverrideState));
        Assert.Equal(1, r.RuleOutcomes[PruneRules.Language][RuleOutcomeKind.Pending]);

        // In shadow a pending rule changes no state.
        await RunAsync(LanguageShadow, Now.AddHours(2));
        v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateKept, v.State);
        Assert.DoesNotContain("would remove: requires Fortran", FlagsOf(v));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Version_bump_moving_candidate_to_next_item_does_not_reuse_agreement()
    {
        const int OldVersion = 2;
        Assert.True(OldVersion < FactChecks.Version);
        var bothPlaced = FortranChecks(items: 2);
        var (job, b) = await FortranJobAsync(items: 2, checks: bothPlaced with { Version = OldVersion });
        // The second check written before the upgrade, for the item-0 candidate the old checks gave.
        var first = FactsOutcome.From(new StoredFacts(null, null, null, false, 0),
            new StoredFacts(b, FortranBJson(2), bothPlaced.ToJson(), true, 0), 2, Shadow.Stack, LanguagePrune("Fortran")).Candidates.Single();
        Assert.Equal("languages_required[0]", first.CandidateKey);
        var verify = await SeedLanguageVerifyAsync(job, (AgreeingChecks(first, b) with { TextVersion = OldVersion }).ToJson());

        await RunAsync(LanguageOn, Now);
        AssertNotRemoved(await VerdictAsync(job));   // old fact checks: B is not read

        // The recheck rewrites B's checks on the same row; item 0 no longer verifies, so the candidate moves to item 1.
        var moved = FortranChecks(items: 2, "languages_required[0]");
        await ExecAsync($"UPDATE Screenings SET ChecksJson = {moved.ToJson()} WHERE Id = {b}");
        var c = await CandidateAsync(job, LanguageOn);
        Assert.Equal(("languages_required[1]", first.Quote, first.Subject, first.Branch), (c.CandidateKey, c.Quote, c.Subject, c.Branch));

        var r = await RunAsync(LanguageOn, Now.AddHours(1));
        var v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal(VerdictValues.StatePendingRecheck, v.State);
        Assert.Equal(1, r.RuleOutcomes[PruneRules.Language][RuleOutcomeKind.Pending]);

        // Even with its text checks brought to the current version, the item-0 check does not count for item 1.
        await ExecAsync($"UPDATE Screenings SET ChecksJson = {AgreeingChecks(first, b).ToJson()} WHERE Id = {verify}");
        await RunAsync(LanguageOn, Now.AddHours(2));
        v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal(VerdictValues.StatePendingRecheck, v.State);

        // Control: a second check for the item-1 candidate removes.
        await ExecAsync($"UPDATE Screenings SET ChecksJson = {AgreeingChecks(c, b).ToJson()} WHERE Id = {verify}");
        await RunAsync(LanguageOn, Now.AddHours(3));
        Assert.Equal(VerdictValues.StateRemoved, (await VerdictAsync(job)).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Adding_a_language_to_profile_gives_pending_without_calls()
    {
        var (job, _) = await FortranJobAsync();
        var cobolOnly = On(Shadow with { Prune = LanguagePrune("COBOL") });
        var rows = await ScreeningRowsAsync(job);
        await RunAsync(cobolOnly, Now);
        Assert.Equal(VerdictValues.StateKept, (await VerdictAsync(job)).State);

        var shadow = await RunAsync(Shadow with { Prune = LanguagePrune("COBOL", "Fortran") }, Now.AddHours(1));
        Assert.Equal(VerdictValues.StateKept, (await VerdictAsync(job)).State);   // a pending shadow rule changes nothing
        Assert.Equal(0, shadow.VerdictChanges);
        Assert.Equal(1, shadow.RuleOutcomes[PruneRules.Language][RuleOutcomeKind.Pending]);

        await RunAsync(On(Shadow with { Prune = LanguagePrune("COBOL", "Fortran") }), Now.AddHours(2));
        var v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal(VerdictValues.StatePendingRecheck, v.State);
        Assert.Equal(rows, await ScreeningRowsAsync(job));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Verify_row_of_another_rule_is_not_used()
    {
        var (job, b) = await FortranJobAsync();
        var checks = AgreeingChecks(await CandidateAsync(job, LanguageShadow), b).ToJson();
        await SeedLanguageVerifyAsync(job, checks, rule: PruneRules.Cloud);
        await SeedLanguageVerifyAsync(job, checks, rule: PruneRules.Cloud, promptVersion: ScreeningKey.RuleVerifyPromptVersion(PruneRules.Language));
        await SeedLanguageVerifyAsync(job, checks, rule: PruneRules.Clearance, promptVersion: ScreeningKey.RuleVerifyPromptVersion(PruneRules.Language));

        var outcome = (await DecideAsync(LanguageOn))[job];
        Assert.Equal(RuleOutcomeKind.Pending, Assert.Single(outcome.Rules).Kind);
        await RunAsync(LanguageOn, Now);
        var v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal(VerdictValues.StatePendingRecheck, v.State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Verify_rows_of_role_rule_are_not_read_as_prune_rules()
    {
        var (job, b) = await FortranJobAsync();
        var checks = AgreeingChecks(await CandidateAsync(job, LanguageShadow), b).ToJson();
        await SeedLanguageVerifyAsync(job, checks, rule: "role", promptVersion: ScreeningKey.RuleVerifyPromptVersion(PruneRules.Language));
        await SeedLanguageVerifyAsync(job, checks, rule: "role", promptVersion: ScreeningKey.RoleVerifyPromptVersion, minutes: 4);

        var outcome = (await DecideAsync(LanguageOn))[job];
        Assert.Equal(RoleOutcomeKind.Pass, outcome.Role.Kind);
        Assert.Equal(RuleOutcomeKind.Pending, Assert.Single(outcome.Rules).Kind);
        await RunAsync(LanguageOn, Now);
        AssertNotRemoved(await VerdictAsync(job));

        // And a prune rule's second check is not read as the role's: a sales job keeps waiting for its role second check.
        var sales = await AddJobAsync();
        await SeedAsync(sales, ScreeningKinds.Role, SalesRole);
        await SeedAsync(sales, ScreeningKinds.Verify, VerifierNo, minutes: 1, rule: PruneRules.Language,
            promptVersion: ScreeningKey.RoleVerifyPromptVersion);
        await SeedAsync(sales, ScreeningKinds.Verify, VerifierNo, minutes: 2, rule: PruneRules.Language);
        Assert.Equal(RoleOutcomeKind.NeedsVerifier, (await DecideAsync(On(Enabled with { Prune = LanguagePrune("Fortran") })))[sales].Role.Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Verify_row_for_other_hash_model_or_prompt_version_is_ignored()
    {
        var (job, b) = await FortranJobAsync();
        var checks = AgreeingChecks(await CandidateAsync(job, LanguageShadow), b).ToJson();
        await SeedLanguageVerifyAsync(job, checks, hash: OtherHash);
        await SeedLanguageVerifyAsync(job, checks, model: "some-other-model");
        await SeedLanguageVerifyAsync(job, checks, promptVersion: "verify-language-v0");
        await SeedLanguageVerifyAsync(job, checks, promptVersion: ScreeningKey.RuleVerifyPromptVersion(PruneRules.Language).ToUpperInvariant());

        Assert.Equal(RuleOutcomeKind.Pending, Assert.Single((await DecideAsync(LanguageOn))[job].Rules).Kind);
        await RunAsync(LanguageOn, Now);
        var v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal(VerdictValues.StatePendingRecheck, v.State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Verify_checks_of_old_version_never_agree()
    {
        var (job, b) = await FortranJobAsync();
        var current = AgreeingChecks(await CandidateAsync(job, LanguageShadow), b);
        await SeedLanguageVerifyAsync(job, (current with { Version = VerifyChecks.CurrentVersion - 1 }).ToJson());
        await SeedLanguageVerifyAsync(job, (current with { TextVersion = FactChecks.Version - 1 }).ToJson(), minutes: 4);
        await SeedLanguageVerifyAsync(job, (current with { Version = VerifyChecks.CurrentVersion + 1 }).ToJson(), minutes: 5);

        Assert.Equal(RuleOutcomeKind.Pending, Assert.Single((await DecideAsync(LanguageOn))[job].Rules).Kind);
        await RunAsync(LanguageOn, Now);
        var v = await VerdictAsync(job);
        AssertNotRemoved(v);
        Assert.Equal(VerdictValues.StatePendingRecheck, v.State);
    }

    [Fact]
    public void Outcome_line_sums_rule_outcomes_over_rules()
    {
        var p = new PrefilterRunResult(0, 0, new Dictionary<string, int>(), 0, 0, 0, 0)
        {
            RuleOutcomes = new Dictionary<string, IReadOnlyDictionary<RuleOutcomeKind, int>>
            {
                [PruneRules.Language] = new Dictionary<RuleOutcomeKind, int> { [RuleOutcomeKind.Pending] = 1, [RuleOutcomeKind.Unsure] = 2 },
                [PruneRules.Cloud] = new Dictionary<RuleOutcomeKind, int> { [RuleOutcomeKind.WouldRemove] = 3, [RuleOutcomeKind.Kept] = 9 },
                [PruneRules.Clearance] = new Dictionary<RuleOutcomeKind, int> { [RuleOutcomeKind.Removed] = 4, [RuleOutcomeKind.Pending] = 5 },
                [PruneRules.Seniority] = new Dictionary<RuleOutcomeKind, int> { [RuleOutcomeKind.NeedsReread] = 7 },
            },
        };
        Assert.Contains("not screened; rules: 6 pending, 7 need a re-read, 2 unsure (flagged), 3 would remove (flagged), 4 removed; 0 verdicts changed by AI overrides",
            IngestRun.RoleOutcomeLine(p));
    }

    // ---------------------------------------------------------------- inputs of the location and salary rules

    [Fact, Trait("Category", "Integration")]
    public async Task Rebuild_reads_the_prefilter_inputs_into_the_rule_context()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        Assert.Equal((null, null), ((await DecideAsync(Shadow))[job].Facts.Context!.GroupLocation, (await DecideAsync(Shadow))[job].Facts.Context!.PayBasis));

        await RunAsync(Shadow, Now);

        var context = (await DecideAsync(Shadow))[job].Facts.Context!;
        Assert.Equal(("eligible", "open", Shadow.Metro, Shadow.Salary), (context.GroupLocation, context.PayBasis, context.Metro, context.Salary));
    }

    // ---------------------------------------------------------------- the location rule

    private static readonly Profile LocationShadow = Shadow with
    {
        Prune = new PruneSettings([PruneRules.Location], new LanguageLists([], [], []), [], []),
    };

    /// <summary>Request A whose only arrangement is on site in Austin, with its quote verified.</summary>
    private static (string Json, string Checks) AustinA()
    {
        var n = JsonNode.Parse(AJson())!;
        n["location_options"] = new JsonArray(new JsonObject
        {
            ["kind"] = "onsite", ["places"] = new JsonArray("Austin, TX"), ["country"] = "US",
            ["allowed_states"] = new JsonArray(), ["excluded_states"] = new JsonArray(), ["quote"] = "On site in Austin",
        });
        var json = n.ToJsonString();
        Assert.True(ScreenAAnswer.TryParse(json, out _));
        return (json, Checks("location_options[0]"));
    }

    /// <summary>An on-site Austin job with a short description (so step 2 keeps it as cannot tell), screened, A on site in Austin.</summary>
    private async Task<long> AustinJobAsync(long? group = null, bool keeper = false)
    {
        var job = await AddJobAsync();
        await ExecAsync($"UPDATE Jobs SET Location = 'Austin, TX', Workplace = 'Onsite', PostingGroupId = {group}, IsGroupKeeper = {keeper} WHERE Id = {job}");
        await ExecAsync($"UPDATE JobDescriptions SET Length = 100 WHERE JobId = {job}");
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        var (json, checks) = AustinA();
        await SeedAsync(job, ScreeningKinds.ScreenA, json, checksJson: checks, minutes: 1);
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(), checksJson: Checks(), minutes: 2);
        return job;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Location_candidate_counts_in_the_first_pass()
    {
        var job = await AustinJobAsync();

        // The first pass writes GroupLocation and its rebuild already sees it: the candidate exists (it needs a re-read,
        // as this A row has no fields hash).
        var first = await RunAsync(LocationShadow, Now);

        Assert.Equal("ineligible", (await VerdictAsync(job)).GroupLocation);
        Assert.Equal(1, first.RuleOutcomes[PruneRules.Location][RuleOutcomeKind.NeedsReread]);
        var c = Assert.Single((await DecideAsync(LocationShadow))[job].Facts.Candidates);
        Assert.Equal(("location_options", "location not eligible", "on site in austin"), (c.CandidateKey, c.Reason, c.Quote));
        AssertNotRemoved(await VerdictAsync(job));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Onsite_keeper_with_remote_member_is_never_a_location_candidate()
    {
        var keeper = await AustinJobAsync(group: 900, keeper: true);
        var copy = await AddJobAsync();   // "Remote - US", same group
        await ExecAsync($"UPDATE Jobs SET PostingGroupId = 900 WHERE Id = {copy}");

        await RunAsync(LocationShadow, Now);

        var v = await VerdictAsync(copy);
        Assert.Equal("dedupe", v.PrefilterRemovedBy);
        Assert.Equal("eligible", (await VerdictAsync(keeper)).GroupLocation);
        Assert.Empty((await DecideAsync(LocationShadow))[keeper].Facts.Candidates);
    }
}
