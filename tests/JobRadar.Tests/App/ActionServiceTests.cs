using JobRadar.App.Actions;
using JobRadar.App.Applications;
using JobRadar.App.Inbox;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

public sealed class ActionServiceTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly InboxFilter All = new(false, false, false, null, []);

    public ActionServiceTests(SqlFixture db) : base(db)
    {
    }

    private InboxService Inbox => new(Db.ConnectionString, Clock);
    private ActionService Actions => new(Db.ConnectionString, Clock);

    private async Task<List<JobActionRow>> ActionRowsAsync()
    {
        await using var db = Db.NewContext();
        return await db.JobActions.AsNoTracking().ToListAsync(Ct);
    }

    private async Task<List<DecisionRow>> DecisionRowsAsync()
    {
        await using var db = Db.NewContext();
        return await db.Decisions.AsNoTracking().ToListAsync(Ct);
    }

    private async Task<int> CopyCountAsync()
    {
        await using var db = Db.NewContext();
        return await db.PostingCopies.CountAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Interested_captures_posting_copy_and_key()
    {
        var job = await AddKeptAsync(hash: "hh1", company: "Example Co", title: "Senior Software Engineer", text: "<p>Build things for us.</p>");
        await ExecAsync($"UPDATE Jobs SET SalarySummary = '120k to 140k', ApplyUrl = 'https://example.test/apply' WHERE Id = {job}");

        await Actions.MarkInterestedAsync(job, Ct);

        var row = Assert.Single(await ActionRowsAsync());
        Assert.Equal(job, row.JobId);
        Assert.Equal(JobActionKinds.Interested, row.Action);
        Assert.Equal(Normalize.Company("Example Co"), row.CompanyNorm);
        Assert.Equal(Normalize.Title("Senior Software Engineer"), row.TitleNorm);
        Assert.Equal(H("hh1"), row.DescriptionHash);
        Assert.NotNull(row.PostingCopyId);
        await using var db = Db.NewContext();
        var copy = await db.PostingCopies.AsNoTracking().SingleAsync(c => c.Id == row.PostingCopyId, Ct);
        Assert.Equal(job, copy.JobId);
        Assert.Equal(PostingCopySources.Job, copy.Source);
        Assert.Equal("Senior Software Engineer", copy.Title);
        Assert.Equal("Example Co", copy.Company);
        Assert.Equal("120k to 140k", copy.PaySummary);
        Assert.Equal("https://example.test/apply", copy.ApplyUrl);
        Assert.Equal(H("hh1"), copy.DescriptionHash);
        Assert.Contains("Build things for us.", copy.DescriptionText);
        Assert.Contains("Build things for us.", copy.DescriptionHtml);
        Assert.Equal(Now, copy.CapturedAt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Interested_copy_uses_the_formatted_posting()
    {
        var job = await AddKeptAsync(hash: "hh1", text: "Build things for us. Item one");
        await ExecAsync($"INSERT INTO PostingFormats (JobId, Html, DescriptionHash, FetchedAt) VALUES ({job}, {"<p style=\"x\">Build things for us.</p><ul><li>Item one</li></ul>"}, {H("hh1")}, {Now})");

        await Actions.MarkInterestedAsync(job, Ct);

        await using var db = Db.NewContext();
        var copy = await db.PostingCopies.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("<p>Build things for us.</p><ul><li>Item one</li></ul>", copy.DescriptionHtml);
        Assert.Equal("Build things for us. Item one", copy.DescriptionText);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Interested_twice_is_one_row()
    {
        var job = await AddKeptAsync();

        await Task.WhenAll(Actions.MarkInterestedAsync(job, Ct), Actions.MarkInterestedAsync(job, Ct));
        await Actions.MarkInterestedAsync(job, Ct);

        Assert.Single(await ActionRowsAsync());
        Assert.Equal(1, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Pass_twice_is_one_row()
    {
        var job = await AddKeptAsync();

        await Task.WhenAll(Actions.PassAsync(job, true, Ct), Actions.PassAsync(job, true, Ct));
        await Actions.PassAsync(job, true, Ct);

        var row = Assert.Single(await ActionRowsAsync());
        Assert.Equal(JobActionKinds.Passed, row.Action);
        Assert.Single(await DecisionRowsAsync());
        Assert.Equal(0, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Pass_with_exclude_upserts_company_decision_and_records_its_id()
    {
        var job = await AddKeptAsync(company: "Acme Widgets");

        await Actions.PassAsync(job, true, Ct);

        var decision = Assert.Single(await DecisionRowsAsync());
        Assert.Equal(DecisionScope.Company, decision.Scope);
        Assert.Equal(DecisionKind.Exclude, decision.Kind);
        Assert.Equal(Normalize.Company("Acme Widgets"), decision.CompanyNorm);
        Assert.Null(decision.TitleNorm);
        Assert.Equal(decision.Id, Assert.Single(await ActionRowsAsync()).DecisionId);

        // An exclude row that already existed is reused and not recorded, so undo keeps it.
        var other = await AddKeptAsync(company: "Acme Widgets", title: "Other Role", hash: "z1");
        var otherPass = await Actions.PassAsync(other, true, Ct);
        Assert.Single(await DecisionRowsAsync());
        var otherRow = (await ActionRowsAsync()).Single(r => r.JobId == other);
        Assert.Null(otherRow.DecisionId);
        await Actions.UndoAsync(other, otherPass, Ct);
        Assert.Single(await DecisionRowsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Undo_deletes_action_and_only_the_decision_it_created()
    {
        var job = await AddKeptAsync(company: "Acme Widgets");
        var kept = await AddKeptAsync(company: "Other Co", hash: "k1");
        await using (var db = Db.NewContext())
        {
            db.Decisions.Add(new DecisionRow
            {
                Scope = DecisionScope.Company, Company = "Other Co", CompanyNorm = Normalize.Company("Other Co"), Kind = DecisionKind.Exclude,
                Reason = "earlier", Date = new DateOnly(2026, 1, 1),
            });
            await db.SaveChangesAsync(Ct);
        }

        var jobPass = await Actions.PassAsync(job, true, Ct);
        var keptPass = await Actions.PassAsync(kept, true, Ct);
        Assert.Equal(2, (await DecisionRowsAsync()).Count);
        await Actions.UndoAsync(job, jobPass, Ct);
        await Actions.UndoAsync(kept, keptPass, Ct);

        Assert.Empty(await ActionRowsAsync());
        var left = Assert.Single(await DecisionRowsAsync());
        Assert.Equal(Normalize.Company("Other Co"), left.CompanyNorm);
        Assert.Contains(job, (await Inbox.ListAsync(All, 10, null, Ct)).Items.Select(i => i.JobId));

        // Undoing an interested mark removes its posting copy; undo of nothing is harmless.
        var mark = await Actions.MarkInterestedAsync(job, Ct);
        Assert.Equal(1, await CopyCountAsync());
        await Actions.UndoAsync(job, mark, Ct);
        Assert.False((await Actions.UndoAsync(job, mark, Ct)).Undone);
        Assert.Equal(0, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Marking_a_job_that_closed_since_load_still_records()
    {
        var a = await AddKeptAsync(hash: "c1");
        var b = await AddKeptAsync(hash: "c2", title: "Other Role");
        await SetStatusAsync(a, JobStatus.Closed);
        await SetStatusAsync(b, JobStatus.Closed);

        await Actions.MarkInterestedAsync(a, Ct);
        await Actions.PassAsync(b, false, Ct);

        var rows = await ActionRowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(H("c1"), rows.Single(r => r.JobId == a).DescriptionHash);
        Assert.NotNull(rows.Single(r => r.JobId == a).PostingCopyId);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Not_for_me_turns_interested_into_passed()
    {
        var job = await AddKeptAsync();
        await Actions.MarkInterestedAsync(job, Ct);

        await Actions.NotForMeAsync(job, Ct);

        var row = Assert.Single(await ActionRowsAsync());
        Assert.Equal(JobActionKinds.Passed, row.Action);
        Assert.Null(row.PostingCopyId);
        Assert.Equal(0, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Shortlist_shows_one_entry_per_key_pointing_at_an_open_copy_and_marks_closed()
    {
        var a = await AddKeptAsync(hash: "s1", score: 70);
        var copy = await AddKeptAsync(hash: "s1", score: 60, location: "Austin, TX");
        var solo = await AddKeptAsync(hash: "s2", title: "Other Role", score: 50);
        await Actions.MarkInterestedAsync(a, Ct);
        await Actions.MarkInterestedAsync(solo, Ct);

        var both = await Inbox.ShortlistAsync(Ct);
        Assert.Equal([a, solo], both.Select(i => i.JobId)); // best first: 70 before 50
        Assert.All(both, i => Assert.Equal(JobActionKinds.Interested, i.Action));

        // The marked posting closes: the entry points at the open copy and is not shown closed.
        await SetStatusAsync(a, JobStatus.Closed);
        await SetStatusAsync(solo, JobStatus.Closed);
        var list = await Inbox.ShortlistAsync(Ct);
        Assert.Equal(2, list.Count);
        var entry = list.Single(i => i.JobId == copy);
        Assert.False(entry.Closed);
        var soloEntry = list.Single(i => i.JobId == solo);
        Assert.True(soloEntry.Closed);

        // Everything closes: the entry stays on the marked job and shows closed.
        await SetStatusAsync(copy, JobStatus.Closed);
        var closedAll = await Inbox.ShortlistAsync(Ct);
        Assert.Equal(2, closedAll.Count);
        Assert.All(closedAll, i => Assert.True(i.Closed));
        Assert.Contains(closedAll, i => i.JobId == a);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Shortlist_is_best_first_with_ties_by_newest_mark()
    {
        var low = await AddKeptAsync(hash: "o1", title: "Role A", score: 40);
        var high = await AddKeptAsync(hash: "o2", title: "Role B", score: 80);
        var tieOld = await AddKeptAsync(hash: "o3", title: "Role C", score: 60);
        var tieNew = await AddKeptAsync(hash: "o4", title: "Role D", score: 60);
        foreach (var job in new[] { low, high, tieOld, tieNew }) await Actions.MarkInterestedAsync(job, Ct);
        // The lowest score was marked last: recency only breaks ties.
        await ExecAsync($"UPDATE JobActions SET At = {Now.AddHours(-3)} WHERE JobId = {high}");
        await ExecAsync($"UPDATE JobActions SET At = {Now.AddHours(-2)} WHERE JobId = {tieOld}");
        await ExecAsync($"UPDATE JobActions SET At = {Now.AddHours(-1)} WHERE JobId = {tieNew}");

        Assert.Equal([high, tieNew, tieOld, low], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
    }

    /// <summary>Job 1 marked interested then closed; job 2 is an open true copy, so the shortlist entry points at job 2.</summary>
    private async Task<(long Marked, long Copy)> ShortlistOnOpenCopyAsync()
    {
        var marked = await AddKeptAsync(hash: "t1", company: "Acme Widgets");
        await Actions.MarkInterestedAsync(marked, Ct);
        await SetStatusAsync(marked, JobStatus.Closed);
        var copy = await AddKeptAsync(hash: "t1", company: "Acme Widgets");
        Assert.Equal([copy], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        return (marked, copy);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Not_for_me_on_an_open_true_copy_passes_the_covering_mark_and_undo_restores_it()
    {
        var (marked, copy) = await ShortlistOnOpenCopyAsync();
        var before = Assert.Single(await ActionRowsAsync());

        var token = await Actions.NotForMeAsync(copy, Ct);

        Assert.Empty(await Inbox.ShortlistAsync(Ct));
        var row = Assert.Single(await ActionRowsAsync());
        Assert.Equal(marked, row.JobId);
        Assert.Equal(JobActionKinds.Passed, row.Action);
        Assert.DoesNotContain(copy, (await Inbox.ListAsync(All, 10, null, Ct)).Items.Select(i => i.JobId));

        var undo = await Actions.UndoAsync(copy, token, Ct);

        Assert.True(undo.Undone);
        Assert.Equal([copy], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        var restored = Assert.Single(await ActionRowsAsync());
        Assert.Equal(marked, restored.JobId);
        Assert.Equal(JobActionKinds.Interested, restored.Action);
        Assert.Equal(before.At, restored.At);
        Assert.NotNull(restored.PostingCopyId);
        Assert.Equal(1, await CopyCountAsync());
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pass_on_an_open_true_copy_passes_the_covering_mark_and_undo_restores_it(bool excludeCompany)
    {
        var (marked, copy) = await ShortlistOnOpenCopyAsync();

        var token = await Actions.PassAsync(copy, excludeCompany, Ct);

        Assert.Empty(await Inbox.ShortlistAsync(Ct));
        var row = Assert.Single(await ActionRowsAsync());
        Assert.Equal(marked, row.JobId);
        Assert.Equal(JobActionKinds.Passed, row.Action);
        Assert.Equal(excludeCompany ? 1 : 0, (await DecisionRowsAsync()).Count);

        var undo = await Actions.UndoAsync(copy, token, Ct);

        Assert.True(undo.Undone);
        Assert.Equal(excludeCompany, undo.DecisionRemoved);
        Assert.Empty(await DecisionRowsAsync());
        Assert.Equal([copy], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        Assert.Equal(JobActionKinds.Interested, Assert.Single(await ActionRowsAsync()).Action);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Undo_of_not_for_me_on_the_marked_job_puts_it_back_on_the_shortlist()
    {
        var job = await AddKeptAsync();
        await Actions.MarkInterestedAsync(job, Ct);

        var token = await Actions.NotForMeAsync(job, Ct);
        await Actions.UndoAsync(job, token, Ct);

        Assert.Equal([job], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        Assert.DoesNotContain(job, (await Inbox.ListAsync(All, 10, null, Ct)).Items.Select(i => i.JobId));
    }

    /// <summary>Inserts a mark row directly, as an older build could have left it.</summary>
    private async Task AddMarkRowAsync(long jobId, string action, DateTimeOffset at)
    {
        await using var db = Db.NewContext();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, Ct);
        var hash = await db.JobDescriptions.AsNoTracking().Where(d => d.JobId == jobId).Select(d => d.DescriptionHash).SingleAsync(Ct);
        db.JobActions.Add(new JobActionRow
        {
            JobId = jobId, Action = action, At = at, CompanyNorm = job.CompanyNorm, TitleNorm = job.TitleNorm, DescriptionHash = hash,
        });
        await db.SaveChangesAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Marking_an_open_copy_already_covered_by_an_interested_mark_adds_no_second_mark()
    {
        var (marked, copy) = await ShortlistOnOpenCopyAsync();

        var token = await Actions.MarkInterestedAsync(copy, Ct);

        Assert.Null(token);
        var row = Assert.Single(await ActionRowsAsync());
        Assert.Equal(marked, row.JobId);
        Assert.Equal([copy], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        // Then Not for me clears the entry for good.
        await Actions.NotForMeAsync(copy, Ct);
        Assert.Empty(await Inbox.ShortlistAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Not_for_me_passes_every_interested_mark_covering_the_job_and_undo_restores_them_all()
    {
        // Scenario (a): an older build let the open copy get its own interested mark next to the original's.
        var (marked, copy) = await ShortlistOnOpenCopyAsync();
        await AddMarkRowAsync(copy, JobActionKinds.Interested, Now.AddMinutes(5));
        var before = (await ActionRowsAsync()).OrderBy(r => r.JobId).ToList();

        var token = await Actions.NotForMeAsync(copy, Ct);

        Assert.Empty(await Inbox.ShortlistAsync(Ct));
        Assert.All(await ActionRowsAsync(), r => Assert.Equal(JobActionKinds.Passed, r.Action));
        Assert.Equal(2, (await ActionRowsAsync()).Count);

        Assert.True((await Actions.UndoAsync(copy, token, Ct)).Undone);
        var after = (await ActionRowsAsync()).OrderBy(r => r.JobId).ToList();
        Assert.Equal(before.Select(r => (r.JobId, r.Action, r.At)), after.Select(r => (r.JobId, r.Action, r.At)));
        Assert.Equal([copy], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        Assert.Equal(marked, after[0].JobId);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_passed_row_already_on_the_copy_does_not_block_passing_the_covering_mark(bool excludeCompany)
    {
        // Scenario (b): an earlier bug wrote a Passed row on the open copy and left the original's interested mark.
        var (marked, copy) = await ShortlistOnOpenCopyAsync();
        await AddMarkRowAsync(copy, JobActionKinds.Passed, Now.AddMinutes(5));
        Assert.Equal([copy], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));

        var token = await Actions.PassAsync(copy, excludeCompany, Ct);

        Assert.Empty(await Inbox.ShortlistAsync(Ct));
        Assert.Equal(JobActionKinds.Passed, (await ActionRowsAsync()).Single(r => r.JobId == marked).Action);
        Assert.Equal(excludeCompany ? 1 : 0, (await DecisionRowsAsync()).Count);

        // Undo restores exactly what was there: the interested mark, and the old Passed row on the copy untouched.
        var undo = await Actions.UndoAsync(copy, token, Ct);
        Assert.True(undo.Undone);
        Assert.Equal(excludeCompany, undo.DecisionRemoved);
        Assert.Empty(await DecisionRowsAsync());
        var rows = await ActionRowsAsync();
        Assert.Equal(JobActionKinds.Interested, rows.Single(r => r.JobId == marked).Action);
        var old = rows.Single(r => r.JobId == copy);
        Assert.Equal(JobActionKinds.Passed, old.Action);
        Assert.Equal(Now.AddMinutes(5), old.At);
        Assert.Equal([copy], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_second_undo_of_the_same_action_changes_nothing()
    {
        var (marked, copy) = await ShortlistOnOpenCopyAsync();
        var token = await Actions.NotForMeAsync(copy, Ct);
        Assert.True((await Actions.UndoAsync(copy, token, Ct)).Undone);
        var restored = Assert.Single(await ActionRowsAsync());

        var again = await Actions.UndoAsync(copy, token, Ct);

        Assert.False(again.Undone);
        var row = Assert.Single(await ActionRowsAsync());
        Assert.Equal((marked, JobActionKinds.Interested, restored.At, restored.PostingCopyId), (row.JobId, row.Action, row.At, row.PostingCopyId));
        Assert.Equal([copy], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));

        // The same on the marked job itself, and for a pass from the inbox.
        var job = await AddKeptAsync(hash: "u2", title: "Other Role");
        await Actions.MarkInterestedAsync(job, Ct);
        var notForMe = await Actions.NotForMeAsync(job, Ct);
        await Actions.UndoAsync(job, notForMe, Ct);
        Assert.False((await Actions.UndoAsync(job, notForMe, Ct)).Undone);
        Assert.Contains(job, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        var inboxJob = await AddKeptAsync(hash: "u3", title: "Third Role");
        var pass = await Actions.PassAsync(inboxJob, false, Ct);
        await Actions.UndoAsync(inboxJob, pass, Ct);
        await Actions.MarkInterestedAsync(inboxJob, Ct);
        Assert.False((await Actions.UndoAsync(inboxJob, pass, Ct)).Undone);
        Assert.Equal(JobActionKinds.Interested, (await ActionRowsAsync()).Single(r => r.JobId == inboxJob).Action);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_repeat_that_changes_nothing_returns_no_undo_token()
    {
        var job = await AddKeptAsync(hash: "n1");
        var other = await AddKeptAsync(hash: "n2", title: "Other Role");

        Assert.NotNull(await Actions.MarkInterestedAsync(job, Ct));
        Assert.Null(await Actions.MarkInterestedAsync(job, Ct));
        var pass = await Actions.PassAsync(other, false, Ct);
        Assert.NotNull(pass);
        Assert.Null(await Actions.PassAsync(other, false, Ct));
        Assert.Null(await Actions.NotForMeAsync(other, Ct));

        // The first action's token still undoes it.
        Assert.True((await Actions.UndoAsync(other, pass, Ct)).Undone);
        Assert.Contains(other, (await Inbox.ListAsync(All, 10, null, Ct)).Items.Select(i => i.JobId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Detail_reports_the_jobs_state_and_its_application()
    {
        var job = await AddKeptAsync(hash: "st1");
        Assert.Equal((JobState.New, (long?)null), await StateAsync(job));

        await Actions.MarkInterestedAsync(job, Ct);
        Assert.Equal((JobState.Interested, (long?)null), await StateAsync(job));
        // An open true copy is on the shortlist through the original's mark.
        await SetStatusAsync(job, JobStatus.Closed);
        var copy = await AddKeptAsync(hash: "st1");
        Assert.Equal((JobState.Interested, (long?)null), await StateAsync(copy));

        await Actions.NotForMeAsync(copy, Ct);
        Assert.Equal((JobState.Passed, (long?)null), await StateAsync(job));
        Assert.Equal((JobState.Passed, (long?)null), await StateAsync(copy));

        var apps = new ApplicationService(Db.ConnectionString, Clock, new ApplicationOptions());
        var applied = (await apps.ApplyToJobAsync(job, new AppliedInput(null, new DateOnly(2026, 11, 20)), "test", Ct)).Application;
        Assert.Equal((JobState.Applied, (long?)applied.Id), await StateAsync(job));
        Assert.Equal((JobState.Applied, (long?)applied.Id), await StateAsync(copy));
    }

    private async Task<(JobState, long?)> StateAsync(long jobId)
    {
        var detail = await Inbox.DetailAsync(jobId, Ct);
        return (detail!.State, detail.ApplicationId);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Ui_never_writes_verdicts()
    {
        var job = await AddKeptAsync(company: "Acme Widgets", hash: "v1");
        var other = await AddKeptAsync(hash: "v2", title: "Other Role");
        var before = await VerdictChecksumAsync();

        await Actions.MarkInterestedAsync(job, Ct);
        Assert.Equal(before, await VerdictChecksumAsync());
        var notForMe = await Actions.NotForMeAsync(job, Ct);
        Assert.Equal(before, await VerdictChecksumAsync());
        var pass = await Actions.PassAsync(other, true, Ct);
        Assert.Equal(before, await VerdictChecksumAsync());
        await Actions.UndoAsync(other, pass, Ct);
        await Actions.UndoAsync(job, notForMe, Ct);
        Assert.Equal(before, await VerdictChecksumAsync());
        await Inbox.ListAsync(All, 10, null, Ct);
        await Inbox.DetailAsync(job, Ct);
        await Inbox.ShortlistAsync(Ct);
        Assert.Equal(before, await VerdictChecksumAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Shortlist_drops_an_entry_when_an_application_matches_the_stored_key_after_the_text_changed()
    {
        var a = await AddKeptAsync(hash: "k1");
        await Actions.MarkInterestedAsync(a, Ct);
        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {H("k9")} WHERE JobId = {a}");
        Assert.Equal([a], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));

        await using (var db = Db.NewContext())
        {
            var posting = new PostingCopyRow
            {
                Title = "Senior Software Engineer", Company = "Example Co", CompanyNorm = Normalize.Company("Example Co"),
                TitleNorm = Normalize.Title("Senior Software Engineer"), Url = "https://example.test/j", DescriptionText = "x",
                DescriptionHash = H("k1"), CapturedAt = Now, Source = PostingCopySources.Manual,
            };
            db.PostingCopies.Add(posting);
            await db.SaveChangesAsync(Ct);
            db.Applications.Add(new ApplicationRow
            {
                Company = "Example Co", CompanyNorm = posting.CompanyNorm, Title = "Senior Software Engineer", TitleNorm = posting.TitleNorm,
                Status = ApplicationStatus.Applied, PostingCopyId = posting.Id, Source = "ui",
            });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Empty(await Inbox.ShortlistAsync(Ct));
    }
    [Fact, Trait("Category", "Integration")]
    public async Task Passing_a_job_keeps_the_copy_a_removed_application_uses()
    {
        var apps = new ApplicationService(Db.ConnectionString, Clock, new ApplicationOptions { DeadAfterDays = 21 });
        var job = await AddKeptAsync(hash: "rm1");
        await Actions.MarkInterestedAsync(job, Ct);
        var app = (await apps.ApplyToJobAsync(job, new AppliedInput("Backend", new DateOnly(2026, 11, 19)), "test", Ct)).Application.Id;
        long copy;
        await using (var db = Db.NewContext())
        {
            copy = (await db.Applications.AsNoTracking().SingleAsync(a => a.Id == app, Ct)).PostingCopyId!.Value;
            Assert.Equal(copy, (await db.JobActions.AsNoTracking().SingleAsync(Ct)).PostingCopyId);
        }

        await ExecAsync($"UPDATE Applications SET DeletedAt = SYSUTCDATETIME() WHERE Id = {app}");
        await Actions.PassAsync(job, false, Ct);

        await using var check = Db.NewContext();
        Assert.True(await check.PostingCopies.AnyAsync(c => c.Id == copy, Ct));
    }
}
