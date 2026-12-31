using JobRadar.Data.Entities;
using JobRadar.Worker;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Data;

public class RenormalizeCommandTests(SqlFixture fixture) : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = TestCli.Run([.. args, "--connection", fixture.ConnectionString], o, e);
        return (code, o.ToString(), e.ToString());
    }

    private static DecisionRow Decision(string company, string companyNorm, DecisionScope scope = DecisionScope.Company,
        string? title = null, string? titleNorm = null, DecisionKind kind = DecisionKind.Exclude)
        => new() { Scope = scope, Company = company, CompanyNorm = companyNorm, Title = title, TitleNorm = titleNorm, Kind = kind, Reason = "r" };

    private static ApplicationRow Application(string company, string companyNorm, string title, string titleNorm)
        => new() { Company = company, CompanyNorm = companyNorm, Title = title, TitleNorm = titleNorm, Status = ApplicationStatus.Applied, Source = "ui" };

    private async Task<(List<DecisionRow> D, List<ApplicationRow> A)> SeedAsync(DecisionRow[] decisions, params ApplicationRow[] applications)
    {
        await using var db = fixture.NewContext();
        await db.Decisions.ExecuteDeleteAsync(Ct);
        await db.Applications.IgnoreQueryFilters().ExecuteDeleteAsync(Ct);
        db.Decisions.AddRange(decisions);
        db.Applications.AddRange(applications);
        await db.SaveChangesAsync(Ct);
        return ([.. decisions], [.. applications]);
    }

    private async Task<(List<(long, string, string?)> D, List<(long, string, string)> A)> SnapshotAsync()
    {
        await using var db = fixture.NewContext();
        var d = await db.Decisions.OrderBy(x => x.Id).Select(x => new { x.Id, x.CompanyNorm, x.TitleNorm }).ToListAsync(Ct);
        var a = await db.Applications.OrderBy(x => x.Id).Select(x => new { x.Id, x.CompanyNorm, x.TitleNorm }).ToListAsync(Ct);
        return (d.Select(x => (x.Id, x.CompanyNorm, x.TitleNorm)).ToList(), a.Select(x => (x.Id, x.CompanyNorm, x.TitleNorm)).ToList());
    }

    private async Task AssertUnchangedAsync((List<(long, string, string?)> D, List<(long, string, string)> A) before)
    {
        var after = await SnapshotAsync();
        Assert.Equal(before.D, after.D);
        Assert.Equal(before.A, after.A);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stale_rows_are_updated_in_both_tables_and_a_second_run_changes_nothing()
    {
        var (d, a) = await SeedAsync(
            [
                Decision("Co-op Bank", "-op bank"),
                Decision("Globex", "globex"),
                Decision("Lowe\u2019s", "lowe\u2019s", DecisionScope.Req, "Senior\u200B Engineer ", "senior\u200B engineer"),
            ],
            Application("AT & T", "at & t", "Engineer", "engineer"),
            Application("Initech", "initech", "Lead", "lead"));

        var (code, output, err) = Run("db", "renormalize");
        Assert.True(code == 0, err);
        Assert.Contains("updated: decisions 2, applications 1", output);

        var snap = await SnapshotAsync();
        Assert.Equal((d[0].Id, "co op bank", (string?)null), snap.D[0]);
        Assert.Equal((d[1].Id, "globex", (string?)null), snap.D[1]);
        Assert.Equal((d[2].Id, "lowes", (string?)"senior engineer"), snap.D[2]);
        Assert.Equal((a[0].Id, "at&t", "engineer"), snap.A[0]);
        Assert.Equal((a[1].Id, "initech", "lead"), snap.A[1]);

        var again = Run("db", "renormalize");
        Assert.True(again.Code == 0, again.Err);
        Assert.Contains("updated: decisions 0, applications 0", again.Out);
        await AssertUnchangedAsync(snap);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Renormalize_updates_removed_applications()
    {
        var (_, a) = await SeedAsync([], Application("AT & T", "at & t", "Engineer", "engineer"));
        await using (var db = fixture.NewContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE Applications SET DeletedAt = SYSUTCDATETIME() WHERE Id = {a[0].Id}", Ct);
        }

        var (code, output, err) = Run("db", "renormalize");
        Assert.True(code == 0, err);
        Assert.Contains("applications 1", output);

        await using var check = fixture.NewContext();
        var row = await check.Applications.IgnoreQueryFilters().SingleAsync(x => x.Id == a[0].Id, Ct);
        Assert.Equal("at&t", row.CompanyNorm);
        Assert.NotNull(row.DeletedAt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Collision_is_refused_with_both_ids_and_nothing_changes()
    {
        var (d, _) = await SeedAsync(
            [Decision("Coca-Cola", "coca-cola"), Decision("Coca Cola", "coca cola"), Decision("Hooli Inc", "hooli inc")],
            Application("Hooli Inc", "hooli inc", "Engineer", "engineer"));
        var before = await SnapshotAsync();

        var (code, _, err) = Run("db", "renormalize");

        Assert.Equal(1, code);
        Assert.Contains($"{d[0].Id}, {d[1].Id}", err);
        Assert.DoesNotContain("Unexpected failure", err);
        await AssertUnchangedAsync(before);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Collision_under_database_collation_is_refused()
    {
        // Full-width A differs ordinally but the case- and width-insensitive collation treats it as equal.
        var (d, _) = await SeedAsync([Decision("Acme", "acme"), Decision("\uFF21cme Inc", "\uFF41cme inc")]);
        var before = await SnapshotAsync();

        var (code, _, err) = Run("db", "renormalize");

        Assert.Equal(1, code);
        Assert.Contains($"{d[0].Id}, {d[1].Id}", err);
        await AssertUnchangedAsync(before);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Different_scope_title_or_kind_is_not_a_collision()
    {
        await SeedAsync(
        [
            Decision("Coca-Cola", "coca-cola"),
            Decision("Coca Cola", "coca cola", kind: DecisionKind.Note),
            Decision("Coca Cola", "coca cola", DecisionScope.Req, "Engineer", "engineer"),
            Decision("Coca-Cola", "coca-cola", DecisionScope.Req, "Senior Engineer", "senior engineer"),
        ]);

        var (code, output, err) = Run("db", "renormalize");

        Assert.True(code == 0, err);
        Assert.Contains("updated: decisions 2, applications 0", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rows_swapping_values_are_updated()
    {
        await SeedAsync([Decision("Beta Co", "alpha"), Decision("Alpha Co", "beta")]);

        var (code, output, err) = Run("db", "renormalize");

        Assert.True(code == 0, err);
        Assert.Contains("updated: decisions 2, applications 0", output);
        var snap = await SnapshotAsync();
        Assert.Equal(["beta", "alpha"], snap.D.Select(x => x.Item2));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Empty_new_company_norm_is_refused_with_the_row_id()
    {
        var (_, a) = await SeedAsync([Decision("Globex Co", "globex co")], Application(". , .", "x", "Engineer", "engineer"));
        var before = await SnapshotAsync();

        var (code, _, err) = Run("db", "renormalize");

        Assert.Equal(1, code);
        Assert.Contains($"Applications row {a[0].Id}", err);
        Assert.Contains("empty", err);
        await AssertUnchangedAsync(before);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Dry_run_reports_counts_and_writes_nothing()
    {
        await SeedAsync([Decision("Co-op Bank", "-op bank")], Application("AT & T", "at & t", "Engineer", "engineer"));
        var before = await SnapshotAsync();

        var (code, output, err) = Run("db", "renormalize", "--dry-run");

        Assert.True(code == 0, err);
        Assert.Contains("would update: decisions 1, applications 1", output);
        await AssertUnchangedAsync(before);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Dry_run_reports_collisions_and_writes_nothing()
    {
        var (d, _) = await SeedAsync([Decision("Coca-Cola", "coca-cola"), Decision("Coca Cola", "coca cola")]);
        var before = await SnapshotAsync();

        var (code, output, err) = Run("db", "renormalize", "--dry-run");

        Assert.Equal(1, code);
        Assert.Contains("would update: decisions 1, applications 0", output);
        Assert.Contains($"{d[0].Id}, {d[1].Id}", err);
        await AssertUnchangedAsync(before);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Collision_only_the_unique_index_sees_is_refused_cleanly()
    {
        // SQL Server's collation treats "maersk" and "m\u00E6rsk" as equal but the shared in-memory comparer
        // does not, so this exercises the save-time catch: exit 1, nothing written.
        await SeedAsync(
            [Decision("Maersk", "maersk"), Decision("M\u00E6rsk Co", "m\u00E6rsk co")],
            Application("Globex Co", "globex co", "Engineer", "engineer"));
        var before = await SnapshotAsync();

        var (code, _, err) = Run("db", "renormalize");

        Assert.Equal(1, code);
        Assert.DoesNotContain("Unexpected failure", err);
        Assert.Contains("nothing was written", err);
        Assert.Contains("unique index", err);
        await AssertUnchangedAsync(before);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Collision_only_the_unique_index_sees_is_reported_with_ids_by_dry_run_and_real_run(bool dryRun)
    {
        // The dry run performs the same save, so it sees what only the unique index sees.
        // The collation treats the ae ligature and "ae" as equal; the in-memory comparer does not.
        var (d, _) = await SeedAsync(
            [
                Decision("Æon Labs", "æon labs"),
                Decision("Aeon-Labs", "aeon-labs"),
                Decision("Mærsk Co", "mærsk co"),
                Decision("Maersk", "maersk"),
            ]);
        var before = await SnapshotAsync();

        var (code, output, err) = dryRun ? Run("db", "renormalize", "--dry-run") : Run("db", "renormalize");

        Assert.Equal(1, code);
        Assert.Contains("would update: decisions 2, applications 0", output);
        Assert.DoesNotContain("Unexpected failure", err);
        Assert.Contains("unique index", err);
        Assert.Contains($"{d[0].Id}, {d[1].Id}", err);
        Assert.Contains($"{d[2].Id}, {d[3].Id}", err);
        Assert.Contains("Refused: nothing was written.", err);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(err, "Refused"));
        await AssertUnchangedAsync(before);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Dry_run_without_collisions_still_writes_nothing_after_the_trial_save()
    {
        await SeedAsync([Decision("Beta Co", "alpha"), Decision("Alpha Co", "beta")]);
        var before = await SnapshotAsync();

        var (code, output, err) = Run("db", "renormalize", "--dry-run");

        Assert.True(code == 0, err);
        Assert.Contains("would update: decisions 2, applications 0", output);
        await AssertUnchangedAsync(before);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sharp_s_collision_is_reported_with_both_ids_by_the_shared_comparer()
    {
        var (d, _) = await SeedAsync([Decision("Strasse", "strasse"), Decision("Stra\u00DFe Co", "stra\u00DFe co")]);
        var before = await SnapshotAsync();

        var (code, _, err) = Run("db", "renormalize");

        Assert.Equal(1, code);
        Assert.Contains($"{d[0].Id}, {d[1].Id}", err);
        Assert.DoesNotContain("unique index", err);
        await AssertUnchangedAsync(before);
    }

    private async Task<(long Job, long Copy)> SeedActionAndCopyAsync()
    {
        await using var db = fixture.NewContext();
        await db.JobActions.ExecuteDeleteAsync(Ct);
        await db.Applications.ExecuteDeleteAsync(Ct);
        await db.PostingCopies.ExecuteDeleteAsync(Ct);
        await db.Decisions.ExecuteDeleteAsync(Ct);
        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var job = new JobRow
        {
            AtsType = "greenhouse", AtsId = "renorm-" + Guid.NewGuid().ToString("N"), Tenant = "example", Url = "https://careers.example.test/renorm",
            Company = "AT & T", CompanyNorm = "at&t", Title = "Engineer", TitleNorm = "engineer", FirstSeen = now, StapplyLastSeen = now,
            StapplyLastSeenSnapshot = now, Status = JobStatus.Open, RowHash = new string('0', 64),
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        var copy = new PostingCopyRow
        {
            JobId = job.Id, Company = "AT & T", CompanyNorm = "at & t", Title = "Senior\u200B Engineer ", TitleNorm = "senior\u200B engineer",
            Url = "", DescriptionText = "", CapturedAt = now, Source = PostingCopySources.Manual,
        };
        db.PostingCopies.Add(copy);
        await db.SaveChangesAsync(Ct);
        db.JobActions.Add(new JobActionRow
        {
            JobId = job.Id, Action = JobActionKinds.Interested, At = now, CompanyNorm = "at & t", TitleNorm = "engineer old", PostingCopyId = copy.Id,
        });
        await db.SaveChangesAsync(Ct);
        return (job.Id, copy.Id);
    }

    private async Task CleanActionAndCopyAsync(long job)
    {
        await using var db = fixture.NewContext();
        await db.JobActions.ExecuteDeleteAsync(Ct);
        await db.PostingCopies.ExecuteDeleteAsync(Ct);
        await db.Jobs.Where(j => j.Id == job).ExecuteDeleteAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stale_job_actions_and_posting_copies_are_updated_and_a_second_run_changes_nothing()
    {
        var (job, copy) = await SeedActionAndCopyAsync();
        try
        {
            var dry = Run("db", "renormalize", "--dry-run");
            Assert.True(dry.Code == 0, dry.Err);
            Assert.Contains("job actions 1, posting copies 1", dry.Out);
            await using (var db = fixture.NewContext())
            {
                Assert.Equal("at & t", (await db.JobActions.AsNoTracking().SingleAsync(Ct)).CompanyNorm);
                Assert.Equal("at & t", (await db.PostingCopies.AsNoTracking().SingleAsync(Ct)).CompanyNorm);
            }

            var (code, output, err) = Run("db", "renormalize");
            Assert.True(code == 0, err);
            Assert.Contains("updated: decisions 0, applications 0, jobs 0, job actions 1, posting copies 1", output);
            await using (var db = fixture.NewContext())
            {
                // The mark's key comes from its own posting copy (the title when it was marked), never from the job's title now.
                var action = await db.JobActions.AsNoTracking().SingleAsync(a => a.JobId == job, Ct);
                Assert.Equal(("at&t", "senior engineer"), (action.CompanyNorm, action.TitleNorm));
                var stored = await db.PostingCopies.AsNoTracking().SingleAsync(c => c.Id == copy, Ct);
                Assert.Equal(("at&t", "senior engineer"), (stored.CompanyNorm, stored.TitleNorm));
            }

            var again = Run("db", "renormalize");
            Assert.True(again.Code == 0, again.Err);
            Assert.Contains("job actions 0, posting copies 0", again.Out);
        }
        finally
        {
            await CleanActionAndCopyAsync(job);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_mark_without_a_copy_keeps_its_key_when_the_job_title_changed()
    {
        var (job, _) = await SeedActionAndCopyAsync();
        try
        {
            await using (var db = fixture.NewContext())
            {
                await db.JobActions.ExecuteDeleteAsync(Ct);
                await db.PostingCopies.ExecuteDeleteAsync(Ct);
                // The job was retitled after the pass; its own norms are current.
                await db.Jobs.Where(j => j.Id == job).ExecuteUpdateAsync(
                    u => u.SetProperty(j => j.Title, "Staff Engineer").SetProperty(j => j.TitleNorm, "staff engineer"), Ct);
                db.JobActions.Add(new JobActionRow
                {
                    JobId = job, Action = JobActionKinds.Passed, At = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero),
                    CompanyNorm = "at&t", TitleNorm = "engineer",
                });
                await db.SaveChangesAsync(Ct);
            }

            var (code, output, err) = Run("db", "renormalize");
            Assert.True(code == 0, err);
            Assert.Contains("job actions 0", output);
            await using (var db = fixture.NewContext())
            {
                var action = await db.JobActions.AsNoTracking().SingleAsync(Ct);
                Assert.Equal(("at&t", "engineer"), (action.CompanyNorm, action.TitleNorm));

                // Only a Normalize change moves it: a stored key the current Normalize would write differently is updated.
                await db.JobActions.ExecuteUpdateAsync(u => u.SetProperty(a => a.TitleNorm, "senior\u200B engineer"), Ct);
            }

            var again = Run("db", "renormalize");
            Assert.True(again.Code == 0, again.Err);
            Assert.Contains("job actions 1", again.Out);
            await using (var db = fixture.NewContext())
            {
                var action = await db.JobActions.AsNoTracking().SingleAsync(Ct);
                Assert.Equal(("at&t", "senior engineer"), (action.CompanyNorm, action.TitleNorm));
            }
        }
        finally
        {
            await CleanActionAndCopyAsync(job);
        }
    }
}
