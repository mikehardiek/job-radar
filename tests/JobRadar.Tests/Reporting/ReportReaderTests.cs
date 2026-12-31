using JobRadar.Core.Profiles;
using JobRadar.Core.Reporting;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Ingest.Reporting;
using JobRadar.Tests.Data;
using JobRadar.Tests.Ingest;
using JobRadar.Tests.Screening;
using Microsoft.Data.SqlClient;

namespace JobRadar.Tests.Reporting;

/// <summary>The report model read from synthetic jobs and canned Screenings rows. Nothing here calls a model.</summary>
public sealed class ReportReaderTests : ScoredWorldBase, IClassFixture<SqlFixture>
{
    private static readonly ReportBudget Budget = new(5.00m, 30.00m);

    public ReportReaderTests(SqlFixture db) : base(db)
    {
    }

    private async Task<ReportModel> ReadAsync(Profile profile, long? runId = null, int top = 200)
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        var model = await ReportReader.ReadAsync(conn, profile, ScreeningInputs.Default, Budget, runId, top, Ct);
        Assert.NotNull(model);
        return model;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task No_run_gives_null()
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        Assert.Null(await ReportReader.ReadAsync(conn, Shadow, ScreeningInputs.Default, Budget, null, 200, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Counts_come_from_latest_run_counts_json()
    {
        await AddSnapshotAsync(Now.AddDays(-1), """{"prefilter":{"openJobs":5,"removedBy":{"title":1}}}""");
        await AddSnapshotAsync(Now, """
            {
              "prefilter": { "openJobs": 90, "removedBy": { "title": 50 } },
              "prefilterAfterScreening": { "openJobs": 100, "removedBy": { "title": 40, "location": 12 },
                "ruleOutcomes": { "language": { "removed": 2, "pending": 1 } } },
              "screening": { "roleCalls": 9, "verifyCalls": 2, "factCalls": 8, "ruleCalls": 1, "failedCalls": 1, "leftForCap": 3, "spentUsd": 0.0123 }
            }
            """);

        var m = await ReadAsync(Shadow);

        Assert.Equal(100, m.Counts.OpenJobs);
        Assert.Equal(new Dictionary<string, int> { ["location"] = 12, ["title"] = 40 }, m.Counts.PrefilterRemovedBy);
        Assert.Equal(9, m.Counts.Calls["roleCalls"]);
        Assert.Equal(3, m.Counts.Calls["leftForCap"]);
        Assert.Equal(2, m.Counts.RuleOutcomes["language"]["removed"]);
        Assert.Equal(0.0123m, m.Spend.RunUsd);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Earlier_run_is_read_by_id()
    {
        var first = await AddSnapshotAsync(Now.AddDays(-1), """{"prefilter":{"openJobs":5}}""");
        await AddSnapshotAsync(Now, """{"prefilter":{"openJobs":9}}""");
        Assert.Equal(5, (await ReadAsync(Shadow, first)).Counts.OpenJobs);
        Assert.Equal(first, (await ReadAsync(Shadow, first)).Run.Id);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rule_pending_job_listed_as_kept()
    {
        // The role passed and the enforcing language rule waits for its second check.
        var (job, _) = await FortranJobAsync();
        await AddSnapshotAsync(Now);
        await RunAsync(LanguageOn, Now);
        Assert.Equal(VerdictValues.StatePendingRecheck, (await VerdictAsync(job)).State);

        var m = await ReadAsync(LanguageOn);

        var row = Assert.Single(m.Ranked);
        Assert.Equal("still checking a rule", row.State);
        Assert.Equal(1, m.RankedTotal);
        Assert.Equal(0, m.Counts.StillChecking);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Role_pending_job_counted_as_still_checking()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, SalesRoleAnswer);
        await AddSnapshotAsync(Now);
        await RunAsync(RoleOn, Now);

        var m = await ReadAsync(RoleOn);

        Assert.Empty(m.Ranked);
        Assert.Equal(1, m.Counts.StillChecking);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Ranked_in_score_then_newest_then_id_order()
    {
        var low = await AddJobAsync(title: "Low");
        var olderTie = await AddJobAsync(title: "Older tie", posted: Now.AddDays(-5));
        var newerTie = await AddJobAsync(title: "Newer tie", posted: Now.AddDays(-1));
        var idTieA = await AddJobAsync(title: "Id tie A", posted: Now.AddDays(-5));
        var high = await AddJobAsync(title: "High");
        foreach (var j in new[] { low, olderTie, newerTie, idTieA, high }) await SeedScreenedAsync(j);
        await AddSnapshotAsync(Now);
        await RunAsync(Shadow, Now);
        await ExecAsync($"UPDATE Verdicts SET Score = 10 WHERE JobId IN ({olderTie}, {newerTie}, {idTieA})");
        await ExecAsync($"UPDATE Verdicts SET Score = 1 WHERE JobId = {low}");
        await ExecAsync($"UPDATE Verdicts SET Score = 50 WHERE JobId = {high}");

        var m = await ReadAsync(Shadow);

        Assert.Equal(["High", "Newer tie", "Older tie", "Id tie A", "Low"], m.Ranked.Select(r => r.Title));
        Assert.Equal([1, 2, 3, 4, 5], m.Ranked.Select(r => r.Position));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Ranked_row_shows_key_facts_flags_and_age()
    {
        var job = await AddJobAsync(firstSeen: Now.AddHours(-30), posted: Now.AddHours(-30));
        await SeedScreenedAsync(job, travel: "yes");
        await AddSnapshotAsync(Now);
        await RunAsync(Shadow, Now);

        var row = Assert.Single((await ReadAsync(Shadow)).Ranked);

        Assert.Equal(["stack: Python, PostgreSQL", "agent: none", "employer: direct", "salary published: yes"], row.KeyFacts);
        Assert.Contains("heavy travel", row.Flags);
        Assert.Equal(1, row.AgeDays);
        Assert.Contains("heavy travel (-4)", row.ScoreReasons);
        Assert.Equal("kept", row.State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Top_limits_rows_not_totals()
    {
        for (var i = 0; i < 3; i++) await SeedScreenedAsync(await AddJobAsync());
        await AddSnapshotAsync(Now);
        await RunAsync(Shadow, Now);

        var m = await ReadAsync(Shadow, top: 2);

        Assert.Equal(2, m.Ranked.Count);
        Assert.Equal(3, m.RankedTotal);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rule_removal_quote_joined_from_fact_row()
    {
        var job = await FortranRemovedAsync(title: "Fortran Engineer");
        await AddSnapshotAsync(Now);
        await RunAsync(LanguageOn, Now);
        Assert.Equal((VerdictValues.StateRemoved, PruneRules.Language), ((await VerdictAsync(job)).State, (await VerdictAsync(job)).RemovedBy));

        var m = await ReadAsync(LanguageOn);

        var r = Assert.Single(m.Removals);
        // The original quote, with its capital letter, not the normalized candidate quote.
        Assert.Equal((PruneRules.Language, "Fortran Engineer", "requires Fortran", FortranQuote), (r.RemovedBy, r.Title, r.Reason, r.Quote));
        Assert.Empty(m.AgencyRemovals);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Role_removal_quote_joined_from_role_row()
    {
        var job = await AddJobAsync(title: "Sales Lead");
        await SeedAsync(job, ScreeningKinds.Role, SalesRoleAnswer);
        await SeedAsync(job, ScreeningKinds.Verify, SalesVerifierNo, minutes: 1);
        await AddSnapshotAsync(Now);
        await RunAsync(RoleOn, Now);

        var r = Assert.Single((await ReadAsync(RoleOn)).Removals);

        Assert.Equal(("role", "Sales Lead", "you will own the sales pipeline"), (r.RemovedBy, r.Title, r.Quote));
    }

    [Fact]
    public void Unknown_rule_key_falls_back_to_candidate_quote()
    {
        var location = new RuleCandidate(PruneRules.Location, "location not eligible", RuleCandidates.FactKindA, "location_options",
            "onsite in example city", "Example City", null);
        Assert.Equal("onsite in example city", ReportReader.QuoteFor(location, ScreeningKinds.ScreenA, FactFixtures.AJson()));
        var language = location with { Rule = PruneRules.Language, FactKind = RuleCandidates.FactKindB, CandidateKey = "languages_required[0]", Quote = "5 years of python" };
        Assert.Equal("5+ years of Python", ReportReader.QuoteFor(language, ScreeningKinds.ScreenB, FactFixtures.BJson()));
        Assert.Equal("5 years of python", ReportReader.QuoteFor(language, null, null));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Agency_employer_marks_removal_lower_confidence()
    {
        await FortranRemovedAsync(employer: "agency_named_client", title: "Agency Engineer");
        await FortranRemovedAsync(employer: "direct", title: "Direct Engineer");
        await AddSnapshotAsync(Now);
        await RunAsync(LanguageOn, Now);

        var m = await ReadAsync(LanguageOn);

        Assert.Equal("Direct Engineer", Assert.Single(m.Removals).Title);
        Assert.Equal("Agency Engineer", Assert.Single(m.AgencyRemovals).Title);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Spend_shows_run_today_and_month_against_budget()
    {
        // The run started 2026-11-20 15:30 UTC: its run day began 10:00 that day, its month on 2026-11-01.
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, BackendRole, cost: 0.5m, createdAt: new DateTimeOffset(2026, 10, 31, 23, 0, 0, TimeSpan.Zero));
        await SeedAsync(job, ScreeningKinds.Role, BackendRole, cost: 0.25m, createdAt: new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero));
        await SeedAsync(job, ScreeningKinds.Role, BackendRole, cost: 0.125m, createdAt: new DateTimeOffset(2026, 11, 20, 9, 59, 0, TimeSpan.Zero));
        await SeedAsync(job, ScreeningKinds.Role, "", cost: 0.0625m, createdAt: new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero), state: ScreeningStates.Retry);
        await SeedAsync(job, ScreeningKinds.Role, BackendRole, cost: 0.03125m, createdAt: new DateTimeOffset(2026, 11, 20, 14, 0, 0, TimeSpan.Zero));
        await AddSnapshotAsync(Now, """{"screening":{"spentUsd":0.01}}""");

        var s = (await ReadAsync(Shadow)).Spend;

        Assert.Equal(new ReportSpend(0.01m, 0.09375m, 0.46875m, 5.00m, 30.00m), s);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Two_reports_on_same_data_are_identical()
    {
        await SeedScreenedAsync(await AddJobAsync());
        await FortranRemovedAsync(title: "Fortran Engineer");
        await AddSnapshotAsync(Now, """{"prefilter":{"openJobs":2}}""");
        await RunAsync(LanguageOn, Now);

        var first = ReportMarkdown.Render(await ReadAsync(LanguageOn));
        var second = ReportMarkdown.Render(await ReadAsync(LanguageOn));

        Assert.Equal(first, second);
        Assert.Contains("Fortran Engineer", first);
    }
}
