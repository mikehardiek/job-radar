using System.Text.Json;
using JobRadar.App.Actions;
using JobRadar.App.Applications;
using JobRadar.App.Inbox;
using JobRadar.Data.Entities;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

public sealed class LinkJobTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly DateOnly Day = new(2026, 11, 20);

    public LinkJobTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps() => new(Db.ConnectionString, Clock, new ApplicationOptions());

    private InboxService Inbox => new(Db.ConnectionString, Clock);

    private ActionService Actions => new(Db.ConnectionString, Clock);

    private async Task<long> ManualAsync(string company = "Invented Labs", string title = "Platform Engineer", string text = "") =>
        (await Apps().CreateManualAsync(new ManualApplicationInput(company, title, null, null, Day, text), "test", Ct)).Application.Id;

    private async Task<ApplicationRow> RowAsync(long id)
    {
        await using var db = Db.NewContext();
        return await db.Applications.IgnoreQueryFilters().AsNoTracking().SingleAsync(a => a.Id == id, Ct);
    }

    private async Task<List<ChangeLogRow>> LogAsync(string tool)
    {
        await using var db = Db.NewContext();
        return await db.ChangeLog.AsNoTracking().Where(r => r.Tool == tool).OrderBy(r => r.Id).ToListAsync(Ct);
    }

    private async Task<int> LogCountAsync()
    {
        await using var db = Db.NewContext();
        return await db.ChangeLog.CountAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Link_sets_the_job_captures_the_posting_and_takes_it_off_the_shortlist()
    {
        var id = await ManualAsync();
        var oldCopy = (await RowAsync(id)).PostingCopyId!.Value;
        var job = await AddKeptAsync(company: "Invented Labs", title: "Platform Engineer", hash: "lk1", text: "<p>Build things.</p>");
        await Actions.MarkInterestedAsync(job, Ct);
        long markCopy;
        await using (var db = Db.NewContext()) markCopy = (await db.JobActions.SingleAsync(a => a.JobId == job, Ct)).PostingCopyId!.Value;
        Assert.Contains(job, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));

        var linked = await Apps().LinkJobAsync(id, job, "link_job", Ct);

        Assert.True(linked.Changed);
        Assert.Equal(job, linked.JobId);
        Assert.Equal(job, linked.Application.JobId);
        Assert.False(linked.Application.ManualNeeded);
        var row = await RowAsync(id);
        Assert.Equal(job, row.JobId);
        Assert.Equal(markCopy, row.PostingCopyId);
        Assert.Equal("Invented Labs", row.Company);
        Assert.Equal("Platform Engineer", row.Title);
        await using (var db = Db.NewContext()) Assert.False(await db.PostingCopies.AnyAsync(c => c.Id == oldCopy, Ct));
        Assert.DoesNotContain(job, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        var log = Assert.Single(await LogAsync("link_job"));
        Assert.Equal(id, log.ApplicationId);
        Assert.Equal(job, log.JobId);
        Assert.Equal("unlink_job", log.UndoWith);
        var previous = JsonDocument.Parse(log.PreviousJson!).RootElement;
        Assert.Equal(JsonValueKind.Null, previous.GetProperty("job_id").ValueKind);
        Assert.Equal(oldCopy, previous.GetProperty("posting_copy_id").GetInt64());

        var again = await Apps().LinkJobAsync(id, job, "link_job", Ct);

        Assert.False(again.Changed);
        Assert.Equal(job, again.JobId);
        Assert.Single(await LogAsync("link_job"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Link_keeps_a_copy_that_has_text()
    {
        var id = await ManualAsync(text: "Pasted posting text.");
        var oldCopy = (await RowAsync(id)).PostingCopyId!.Value;
        var job = await AddKeptAsync(company: "Invented Labs", hash: "lk2");

        var linked = await Apps().LinkJobAsync(id, job, "test", Ct);

        Assert.True(linked.Changed);
        var row = await RowAsync(id);
        Assert.Equal(job, row.JobId);
        Assert.Equal(oldCopy, row.PostingCopyId);
        Assert.Equal("Pasted posting text.", (await Apps().GetAsync(id, Ct)).Posting!.DescriptionText);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Link_refusals_in_order()
    {
        var job = await AddKeptAsync(company: "Invented Labs", hash: "lr1");
        var other = await AddKeptAsync(company: "Invented Labs", title: "Data Engineer", hash: "lr2");
        var elsewhere = await AddKeptAsync(company: "Northwind Lattice", title: "Staff Engineer", hash: "lr3");
        var id = await ManualAsync();

        // Not visible.
        var removed = await ManualAsync(title: "Removed Role");
        await Apps().DeleteApplicationAsync(removed, "test", Ct);
        var before = await LogCountAsync();
        var hidden = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().LinkJobAsync(removed, job, "test", Ct));
        Assert.Equal($"Application {removed} does not exist.", hidden.Message);

        // No such job.
        var noJob = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().LinkJobAsync(id, 999_999_999, "test", Ct));
        Assert.Equal("Job 999999999 does not exist.", noJob.Message);

        // Linked to another job.
        var linkedElsewhere = await ManualAsync(title: "Linked Role");
        await Apps().LinkJobAsync(linkedElsewhere, other, "test", Ct);
        before = await LogCountAsync();
        var already = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().LinkJobAsync(linkedElsewhere, job, "test", Ct));
        Assert.Equal($"Application {linkedElsewhere} is already linked to job {other}. Call unlink_job first.", already.Message);

        // A lead.
        var lead = (await Apps().CreateLeadAsync(new LeadInput("Invented Labs", "Lead Role", null, Day, null, null), "test", Ct)).Application.Id;
        var isLead = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().LinkJobAsync(lead, job, "test", Ct));
        Assert.Equal($"Application {lead} is a lead. Set its status first; a lead has no applied date.", isLead.Message);

        // Another company.
        var company = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().LinkJobAsync(id, elsewhere, "test", Ct));
        Assert.Equal($"Job {elsewhere} is at Northwind Lattice, not Invented Labs; only a job at the application's company can be linked.", company.Message);

        // The job has a visible application.
        var taken = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().LinkJobAsync(id, other, "test", Ct));
        Assert.Equal($"Job {other} already has application {linkedElsewhere}. If that one is a duplicate, delete it with delete_application first.", taken.Message);

        // The job has a removed application.
        await Apps().DeleteApplicationAsync(linkedElsewhere, "test", Ct);
        before = await LogCountAsync();
        var stamped = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().LinkJobAsync(id, other, "test", Ct));
        Assert.Equal(ApplicationService.RemovedApplicationMessage(other, linkedElsewhere), stamped.Message);
        Assert.Equal(
            $"Job {other} belongs to application {linkedElsewhere}, which was removed. Restore it with restore_removed (kind application, item_id {linkedElsewhere}), then change it; nothing was marked.",
            stamped.Message);

        Assert.Equal(before, await LogCountAsync());
        Assert.Null((await RowAsync(id)).JobId);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unlink_clears_the_job_keeps_the_copy_and_the_job_counts_as_not_applied()
    {
        var id = await ManualAsync();
        var job = await AddKeptAsync(company: "Invented Labs", hash: "ul1", text: "<p>Build things.</p>");
        await Actions.MarkInterestedAsync(job, Ct);
        await Apps().LinkJobAsync(id, job, "test", Ct);
        var copy = (await RowAsync(id)).PostingCopyId;
        Assert.Equal(JobState.Applied, (await Inbox.DetailAsync(job, Ct))!.State);

        var unlinked = await Apps().UnlinkJobAsync(id, "unlink_job", Ct);

        Assert.True(unlinked.Changed);
        Assert.Equal(job, unlinked.JobId);
        Assert.Null(unlinked.Application.JobId);
        var row = await RowAsync(id);
        Assert.Null(row.JobId);
        Assert.Equal(copy, row.PostingCopyId);
        Assert.NotEqual(JobState.Applied, (await Inbox.DetailAsync(job, Ct))!.State);
        Assert.Contains(job, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        var log = Assert.Single(await LogAsync("unlink_job"));
        Assert.Equal(job, log.JobId);
        Assert.Equal("link_job", log.UndoWith);
        Assert.Equal(job, JsonDocument.Parse(log.PreviousJson!).RootElement.GetProperty("job_id").GetInt64());

        var again = await Apps().UnlinkJobAsync(id, "unlink_job", Ct);

        Assert.False(again.Changed);
        Assert.Null(again.JobId);
        Assert.Single(await LogAsync("unlink_job"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Apply_after_unlink_captures_a_fresh_copy_and_the_job_counts_as_applied()
    {
        var first = await ManualAsync();
        var job = await AddKeptAsync(company: "Invented Labs", hash: "uc1", text: "<p>Build things.</p>");
        await Actions.MarkInterestedAsync(job, Ct);
        await Apps().LinkJobAsync(first, job, "test", Ct);
        var held = (await RowAsync(first)).PostingCopyId!.Value;
        await Apps().UnlinkJobAsync(first, "test", Ct);

        var applied = await Apps().ApplyToJobAsync(job, new AppliedInput(null, Day), "test", Ct);

        Assert.True(applied.Created);
        var row = await RowAsync(applied.Application.Id);
        Assert.Equal(job, row.JobId);
        Assert.NotNull(row.PostingCopyId);
        Assert.NotEqual(held, row.PostingCopyId);
        Assert.Equal(held, (await RowAsync(first)).PostingCopyId);
        Assert.Equal(JobState.Applied, (await Inbox.DetailAsync(job, Ct))!.State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Link_after_unlink_of_another_application_captures_a_fresh_copy()
    {
        var first = await ManualAsync();
        var second = await ManualAsync(title: "Second Role");
        var job = await AddKeptAsync(company: "Invented Labs", hash: "uc2", text: "<p>Build things.</p>");
        await Actions.MarkInterestedAsync(job, Ct);
        await Apps().LinkJobAsync(first, job, "test", Ct);
        var held = (await RowAsync(first)).PostingCopyId!.Value;
        await Apps().UnlinkJobAsync(first, "test", Ct);

        var linked = await Apps().LinkJobAsync(second, job, "test", Ct);

        Assert.True(linked.Changed);
        var row = await RowAsync(second);
        Assert.Equal(job, row.JobId);
        Assert.NotNull(row.PostingCopyId);
        Assert.NotEqual(held, row.PostingCopyId);
        Assert.Equal(held, (await RowAsync(first)).PostingCopyId);
        Assert.Equal(JobState.Applied, (await Inbox.DetailAsync(job, Ct))!.State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Apply_to_a_job_whose_application_is_removed_is_refused_with_the_restore_message()
    {
        var job = await AddKeptAsync(company: "Invented Labs", hash: "ar1");
        var id = (await Apps().ApplyToJobAsync(job, new AppliedInput(null, Day), "test", Ct)).Application.Id;
        await Apps().DeleteApplicationAsync(id, "test", Ct);
        var before = await LogCountAsync();

        Assert.Equal(id, await Apps().RemovedApplicationForJobAsync(job, Ct));
        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().ApplyToJobAsync(job, new AppliedInput(null, Day), "mark_applied", Ct));

        Assert.Equal(ApplicationService.RemovedApplicationMessage(job, id), ex.Message);
        Assert.Equal(before, await LogCountAsync());
        await Apps().RestoreAsync(RemovedKind.Application, id, null, "test", Ct);
        Assert.Null(await Apps().RemovedApplicationForJobAsync(job, Ct));
        Assert.False((await Apps().ApplyToJobAsync(job, new AppliedInput(null, Day), "test", Ct)).Created);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unlink_wrong_job_then_link_another_replaces_the_job_copy()
    {
        var wrong = await AddKeptAsync(company: "Invented Labs", title: "Platform Engineer", hash: "rw1", text: "<p>Wrong posting.</p>");
        var right = await AddKeptAsync(company: "Invented Labs", title: "Data Engineer", hash: "rw2", text: "<p>Right posting.</p>");
        var id = (await Apps().ApplyToJobAsync(wrong, new AppliedInput(null, Day), "mark_applied", Ct)).Application.Id;
        var wrongCopy = (await RowAsync(id)).PostingCopyId!.Value;
        await Apps().UnlinkJobAsync(id, "unlink_job", Ct);

        var linked = await Apps().LinkJobAsync(id, right, "link_job", Ct);

        Assert.True(linked.Changed);
        var row = await RowAsync(id);
        Assert.Equal(right, row.JobId);
        Assert.NotEqual(wrongCopy, row.PostingCopyId);
        await using (var db = Db.NewContext())
        {
            var copy = await db.PostingCopies.AsNoTracking().SingleAsync(c => c.Id == row.PostingCopyId, Ct);
            Assert.Equal(right, copy.JobId);
            Assert.False(await db.PostingCopies.AnyAsync(c => c.Id == wrongCopy, Ct));
        }
        Assert.Contains("Right posting.", (await Apps().GetAsync(id, Ct)).Posting!.DescriptionText);
        Assert.NotEqual(JobState.Applied, (await Inbox.DetailAsync(wrong, Ct))!.State);
        Assert.Equal(JobState.Applied, (await Inbox.DetailAsync(right, Ct))!.State);
        var log = Assert.Single(await LogAsync("link_job"));
        Assert.Equal(wrongCopy, JsonDocument.Parse(log.PreviousJson!).RootElement.GetProperty("posting_copy_id").GetInt64());
    }
    [Fact, Trait("Category", "Integration")]
    public async Task Manual_linked_to_wrong_job_then_unlinked_and_linked_again_takes_the_new_jobs_copy()
    {
        var id = await ManualAsync();
        var wrong = await AddKeptAsync(company: "Invented Labs", title: "Platform Engineer", hash: "rw3", text: "<p>Wrong posting.</p>");
        var right = await AddKeptAsync(company: "Invented Labs", title: "Data Engineer", hash: "rw4", text: "<p>Right posting.</p>");
        await Actions.MarkInterestedAsync(wrong, Ct);
        long markCopy;
        await using (var db = Db.NewContext()) markCopy = (await db.JobActions.SingleAsync(a => a.JobId == wrong, Ct)).PostingCopyId!.Value;
        await Apps().LinkJobAsync(id, wrong, "test", Ct);
        Assert.Equal(markCopy, (await RowAsync(id)).PostingCopyId);
        await Apps().UnlinkJobAsync(id, "test", Ct);

        var linked = await Apps().LinkJobAsync(id, right, "test", Ct);

        Assert.True(linked.Changed);
        var row = await RowAsync(id);
        Assert.Equal(right, row.JobId);
        await using (var db = Db.NewContext())
        {
            Assert.Equal(right, (await db.PostingCopies.AsNoTracking().SingleAsync(c => c.Id == row.PostingCopyId, Ct)).JobId);
            // The interested mark still uses the wrong job's copy, so it stays.
            Assert.True(await db.PostingCopies.AnyAsync(c => c.Id == markCopy, Ct));
        }
        Assert.Contains("Right posting.", (await Apps().GetAsync(id, Ct)).Posting!.DescriptionText);
        Assert.NotEqual(JobState.Applied, (await Inbox.DetailAsync(wrong, Ct))!.State);
        Assert.Contains(wrong, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        Assert.Equal(JobState.Applied, (await Inbox.DetailAsync(right, Ct))!.State);
    }
}
