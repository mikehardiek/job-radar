using System.Security.Cryptography;
using JobRadar.App.Actions;
using JobRadar.App.Applications;
using JobRadar.App.Inbox;
using JobRadar.Data.Entities;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

public sealed class ApplicationServiceTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly InboxFilter All = new(false, false, false, null, []);
    private static readonly DateOnly Day = new(2026, 11, 20);
    private static readonly AppliedInput Applied = new("Backend", Day);

    public ApplicationServiceTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps(int deadAfterDays = 21) => new(Db.ConnectionString, Clock, new ApplicationOptions { DeadAfterDays = deadAfterDays });
    private InboxService Inbox => new(Db.ConnectionString, Clock);
    private ActionService Actions => new(Db.ConnectionString, Clock);

    private async Task<int> CopyCountAsync()
    {
        await using var db = Db.NewContext();
        return await db.PostingCopies.CountAsync(Ct);
    }

    private async Task<int> ApplicationCountAsync()
    {
        await using var db = Db.NewContext();
        return await db.Applications.CountAsync(Ct);
    }

    private async Task<int> FileCountAsync()
    {
        await using var db = Db.NewContext();
        return await db.ApplicationFiles.CountAsync(Ct);
    }

    private static DateTimeOffset At(int month, int day) => new(2026, month, day, 12, 0, 0, TimeSpan.Zero);

    private async Task<long> ManualAsync(DateOnly? on = null) =>
        (await Apps().CreateManualAsync(new ManualApplicationInput("Invented Labs", "Platform Engineer", "https://example.test/p", "AI", on ?? Day, "Plain posting text."), "test", Ct)).Application.Id;

    private async Task<ApplicationAnswer> AnswerAsync(long id, string question, string answer) =>
        Assert.Single((await Apps().AddAnswersAsync(id, [new AnswerPair(question, answer)], "test", Ct)).Added);

    private async Task<ApplicationNote> NoteAsync(long id, DateOnly on, string text) =>
        (await Apps().AddNoteOnceAsync(id, on, text, "test", Ct)).Note;

    [Fact, Trait("Category", "Integration")]
    public async Task Applied_creates_application_with_posting_copy_and_links_job()
    {
        var job = await AddKeptAsync(hash: "ap1", text: "<p>Build things.</p>");
        await Actions.MarkInterestedAsync(job, Ct);
        long interestedCopy;
        await using (var db = Db.NewContext()) interestedCopy = (await db.JobActions.SingleAsync(Ct)).PostingCopyId!.Value;

        var summary = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application;

        Assert.Equal(job, summary.JobId);
        Assert.Equal(ApplicationStatus.Applied, summary.Status);
        Assert.Equal(Day, summary.AppliedOn);
        Assert.Equal("Backend", summary.ResumeVariant);
        Assert.False(summary.ManualNeeded);
        await using var read = Db.NewContext();
        var row = await read.Applications.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("ui", row.Source);
        Assert.Equal(interestedCopy, row.PostingCopyId);
        Assert.Equal(1, await CopyCountAsync());

        // A description that changed since the interested copy gets a fresh copy.
        var job2 = await AddKeptAsync(hash: "ap2", title: "Other Role", text: "<p>Old text.</p>");
        await Actions.MarkInterestedAsync(job2, Ct);
        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {H("ap3")} WHERE JobId = {job2}");
        await Apps().ApplyToJobAsync(job2, Applied, "test", Ct);
        var apps = await read.Applications.AsNoTracking().OrderBy(a => a.Id).ToListAsync(Ct);
        Assert.Equal(2, apps.Count);
        var fresh = await read.PostingCopies.AsNoTracking().SingleAsync(c => c.Id == apps[1].PostingCopyId, Ct);
        Assert.Equal(H("ap3"), fresh.DescriptionHash);
        Assert.Equal(3, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Applied_twice_returns_the_same_application()
    {
        var job = await AddKeptAsync(hash: "tw1");
        var service = Apps();

        var both = (await Task.WhenAll(service.ApplyToJobAsync(job, Applied, "test", Ct), service.ApplyToJobAsync(job, Applied, "test", Ct))).Select(r => r.Application).ToArray();
        var third = (await service.ApplyToJobAsync(job, new AppliedInput("AI", Day.AddDays(1)), "test", Ct)).Application;

        Assert.Equal(both[0].Id, both[1].Id);
        Assert.Equal(both[0].Id, third.Id);
        Assert.Equal(Day, third.AppliedOn);
        Assert.Equal(1, await ApplicationCountAsync());
        Assert.Equal(1, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Applied_to_closed_job_uses_interested_copy()
    {
        var job = await AddKeptAsync(hash: "cl1", text: "<p>Original text.</p>");
        await Actions.MarkInterestedAsync(job, Ct);
        await SetStatusAsync(job, JobStatus.Closed);
        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {H("cl2")} WHERE JobId = {job}");

        await Apps().ApplyToJobAsync(job, Applied, "test", Ct);

        await using var db = Db.NewContext();
        var app = await db.Applications.AsNoTracking().SingleAsync(Ct);
        var copy = await db.PostingCopies.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(copy.Id, app.PostingCopyId);
        Assert.Equal(H("cl1"), copy.DescriptionHash);
        Assert.Contains("Original text.", copy.DescriptionText);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Applied_with_no_text_anywhere_has_empty_copy_marked_manual_needed()
    {
        var job = await AddJobAsync();

        var summary = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application;

        Assert.True(summary.ManualNeeded);
        var detail = await Apps().GetAsync(summary.Id, Ct);
        Assert.NotNull(detail.Posting);
        Assert.Equal("", detail.Posting.DescriptionText);
        Assert.True(detail.Summary.ManualNeeded);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Applied_removes_job_from_shortlist_and_copies_from_inbox()
    {
        var a = await AddKeptAsync(hash: "rm1", score: 70);
        var copy = await AddKeptAsync(hash: "rm1", score: 60, location: "Austin, TX");
        var other = await AddKeptAsync(hash: "rm2", title: "Other Role", score: 50);
        await Actions.MarkInterestedAsync(a, Ct);
        Assert.Contains(a, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));

        await Apps().ApplyToJobAsync(a, Applied, "test", Ct);

        Assert.Empty(await Inbox.ShortlistAsync(Ct));
        var inbox = (await Inbox.ListAsync(All, 20, null, Ct)).Items.Select(i => i.JobId).ToList();
        Assert.DoesNotContain(a, inbox);
        Assert.DoesNotContain(copy, inbox);
        Assert.Contains(other, inbox);
    }

    private static LeadInput Lead(string company = "Invented Labs", string? text = null, string? details = null, DateOnly? on = null) =>
        new(company, "Platform Engineer", "https://example.test/lead", on ?? Day, text, details);

    [Fact, Trait("Category", "Integration")]
    public async Task Lead_is_created_in_motion_with_no_applied_date()
    {
        var result = await Apps().CreateLeadAsync(Lead(), "test", Ct);

        Assert.True(result.Created);
        var summary = result.Application;
        Assert.Equal(ApplicationStatus.Lead, summary.Status);
        Assert.Null(summary.AppliedOn);
        Assert.Equal(Day, summary.StatusChangedOn);
        Assert.Equal("ui", summary.Source);
        Assert.Null(summary.JobId);
        Assert.Null(summary.DeadOn);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lead_gets_an_empty_posting_copy_when_no_text()
    {
        var summary = (await Apps().CreateLeadAsync(Lead(), "test", Ct)).Application;

        var detail = await Apps().GetAsync(summary.Id, Ct);
        Assert.NotNull(detail.Posting);
        Assert.Equal("", detail.Posting.DescriptionText);
        Assert.Equal(PostingCopySources.Manual, detail.Posting.Source);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lead_writes_contact_note()
    {
        var plain = (await Apps().CreateLeadAsync(Lead(), "test", Ct)).Application;
        var withDetails = (await Apps().CreateLeadAsync(Lead("Other Works", details: "Pat Doe, Example Staffing"), "test", Ct)).Application;

        var note = Assert.Single((await Apps().GetAsync(plain.Id, Ct)).NoteList);
        Assert.Equal(Day, note.On);
        Assert.Equal("Recruiter lead, contacted 2026-11-20", note.Text);
        var detailed = Assert.Single((await Apps().GetAsync(withDetails.Id, Ct)).NoteList);
        Assert.StartsWith("Recruiter lead, contacted 2026-11-20", detailed.Text, StringComparison.Ordinal);
        Assert.Equal("Recruiter lead, contacted 2026-11-20\nPat Doe, Example Staffing", detailed.Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Retried_lead_returns_created_false_and_no_second_note()
    {
        var first = await Apps().CreateLeadAsync(Lead(text: "Build things."), "test", Ct);
        var retry = await Apps().CreateLeadAsync(Lead(" invented labs ", "Build things."), "test", Ct);

        Assert.True(first.Created);
        Assert.False(retry.Created);
        Assert.Equal(first.Application.Id, retry.Application.Id);
        Assert.Equal(1, await ApplicationCountAsync());
        Assert.Single((await Apps().GetAsync(first.Application.Id, Ct)).NoteList);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Same_day_lead_with_other_recruiter_details_is_a_new_row()
    {
        var first = await Apps().CreateLeadAsync(Lead(details: "Pat Doe, Example Staffing"), "test", Ct);
        var same = await Apps().CreateLeadAsync(Lead(details: " Pat Doe, Example Staffing "), "test", Ct);
        var other = await Apps().CreateLeadAsync(Lead(details: "Sam Roe, Sample Talent"), "test", Ct);
        var none = await Apps().CreateLeadAsync(Lead(), "test", Ct);
        var noneAgain = await Apps().CreateLeadAsync(Lead(), "test", Ct);

        Assert.True(first.Created);
        Assert.False(same.Created);
        Assert.Equal(first.Application.Id, same.Application.Id);
        Assert.True(other.Created);
        Assert.True(none.Created);
        Assert.False(noneAgain.Created);
        Assert.Equal(none.Application.Id, noneAgain.Application.Id);
        Assert.Equal(3, await ApplicationCountAsync());
        Assert.Equal("Recruiter lead, contacted 2026-11-20\nSam Roe, Sample Talent", Assert.Single((await Apps().GetAsync(other.Application.Id, Ct)).NoteList).Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Carries_nothing_new_compares_posting_text_recruiter_details_and_variant()
    {
        var lead = (await Apps().CreateLeadAsync(Lead(text: "Build things.", details: "Pat Doe, Example Staffing"), "test", Ct)).Application.Id;
        Assert.True(await Apps().CarriesNothingNewAsync(lead, null, null, null, Ct));
        Assert.True(await Apps().CarriesNothingNewAsync(lead, "Build things.", " Pat Doe, Example Staffing ", "  ", Ct));
        Assert.False(await Apps().CarriesNothingNewAsync(lead, "Other text.", null, null, Ct));
        Assert.False(await Apps().CarriesNothingNewAsync(lead, null, "Sam Roe, Sample Talent", null, Ct));
        Assert.False(await Apps().CarriesNothingNewAsync(lead, null, null, "Backend", Ct));

        var bare = (await Apps().CreateLeadAsync(Lead("Other Works"), "test", Ct)).Application.Id;
        Assert.True(await Apps().CarriesNothingNewAsync(bare, "", " ", null, Ct));
        Assert.False(await Apps().CarriesNothingNewAsync(bare, "Text.", null, null, Ct));
        Assert.False(await Apps().CarriesNothingNewAsync(bare, null, "Pat Doe", null, Ct));

        var manual = await ManualAsync();
        Assert.True(await Apps().CarriesNothingNewAsync(manual, "Plain posting text.", null, "AI", Ct));
        Assert.False(await Apps().CarriesNothingNewAsync(manual, null, null, "Backend", Ct));
        Assert.False(await Apps().CarriesNothingNewAsync(manual, null, "Pat Doe", null, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Concurrent_identical_leads_leave_one_row()
    {
        var service = Apps();

        var both = await Task.WhenAll(service.CreateLeadAsync(Lead(), "test", Ct), service.CreateLeadAsync(Lead(), "test", Ct));

        Assert.Equal(1, both.Count(r => r.Created));
        Assert.Equal(1, both.Count(r => !r.Created));
        Assert.Equal(both[0].Application.Id, both[1].Application.Id);
        Assert.Equal(1, await ApplicationCountAsync());
        await using var db = Db.NewContext();
        Assert.Equal(1, await db.ApplicationNotes.CountAsync(Ct));
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("-")]
    [InlineData("...")]
    [InlineData(" , - ")]
    [InlineData("&")]
    [InlineData("!!!")]
    public async Task Company_that_normalizes_to_empty_is_refused(string company)
    {
        var lead = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().CreateLeadAsync(Lead(company), "test", Ct));
        var manual = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().CreateManualAsync(
            new ManualApplicationInput(company, "Platform Engineer", null, null, Day, "Text."), "test", Ct));

        Assert.Equal("Company must contain letters or digits.", lead.Message);
        Assert.Equal("Company must contain letters or digits.", manual.Message);
        Assert.Equal(0, await ApplicationCountAsync());
        Assert.Equal(0, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task CreateManual_reports_created()
    {
        var input = new ManualApplicationInput("Invented Labs", "Platform Engineer", null, null, Day, "Text.");

        var first = await Apps().CreateManualAsync(input, "test", Ct);
        var second = await Apps().CreateManualAsync(input, "test", Ct);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Application.Id, second.Application.Id);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Manual_application_keeps_pasted_text_as_copy()
    {
        var summary = (await Apps().CreateManualAsync(
            new ManualApplicationInput("Invented Labs", "Platform Engineer", "https://example.test/p", "AI", Day, "We build <b>platform</b> tools."), "test", Ct)).Application;

        Assert.Null(summary.JobId);
        Assert.False(summary.ManualNeeded);
        var detail = await Apps().GetAsync(summary.Id, Ct);
        Assert.Equal(PostingCopySources.Manual, detail.Posting!.Source);
        Assert.Contains("platform", detail.Posting.DescriptionText);
        Assert.Equal("Invented Labs", detail.Posting.Company);
        Assert.Equal("https://example.test/p", detail.Url);
        await using var db = Db.NewContext();
        var row = await db.Applications.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("ui", row.Source);
        Assert.NotEqual("", row.CompanyNorm);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stored_copy_html_is_sanitized_again_when_read()
    {
        var id = await ManualAsync();
        await using (var db = Db.NewContext())
        {
            var copy = await db.PostingCopies.SingleAsync(Ct);
            copy.DescriptionHtml = "<p style=\"color:red\">Kept text.</p><script>alert(1)</script><img src=x onerror=\"alert(2)\"><style>p{}</style>";
            await db.SaveChangesAsync(Ct);
        }

        var html = (await Apps().GetAsync(id, Ct)).Posting!.DescriptionHtml!;

        Assert.Contains("Kept text.", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("style", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stored_copy_html_over_the_rich_limit_shows_as_plain_text()
    {
        var id = await ManualAsync();
        await using (var db = Db.NewContext())
        {
            var copy = await db.PostingCopies.SingleAsync(Ct);
            copy.DescriptionHtml = "<p onclick=\"alert(1)\">" + new string('x', 310 * 1024) + "</p>";
            copy.DescriptionText = "Plain <fallback> text.";
            await db.SaveChangesAsync(Ct);
        }

        var html = (await Apps().GetAsync(id, Ct)).Posting!.DescriptionHtml!;

        Assert.Equal("<p>Plain &lt;fallback&gt; text.</p>", html);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Manual_double_submit_creates_one_application()
    {
        var input = new ManualApplicationInput("Invented Labs", "Platform Engineer", "https://example.test/p", "AI", Day, "Plain posting text.");
        var service = Apps();

        var both = await Task.WhenAll(service.CreateManualAsync(input, "test", Ct), service.CreateManualAsync(input, "test", Ct));

        Assert.Equal(both[0].Application.Id, both[1].Application.Id);
        Assert.Equal(1, await ApplicationCountAsync());
        Assert.Equal(1, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Manual_retry_after_a_lost_response_returns_the_same_application()
    {
        var first = await ManualAsync();

        // The phone never saw the answer and sends the same form again, with spacing and case that normalize the same.
        var retry = await Apps().CreateManualAsync(
            new ManualApplicationInput(" invented labs ", "Platform  Engineer", "https://example.test/p", "AI", Day, "Plain posting text."), "test", Ct);

        Assert.Equal(first, retry.Application.Id);
        Assert.Equal(1, await ApplicationCountAsync());
        Assert.Equal(1, await CopyCountAsync());

        // Another day, or other posting text, is another application.
        var otherDay = await ManualAsync(Day.AddDays(1));
        var otherText = await Apps().CreateManualAsync(
            new ManualApplicationInput("Invented Labs", "Platform Engineer", null, "AI", Day, "A different posting."), "test", Ct);
        Assert.NotEqual(first, otherDay);
        Assert.NotEqual(first, otherText.Application.Id);
        Assert.Equal(3, await ApplicationCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Manual_add_never_reuses_a_tracker_import_row()
    {
        await using (var db = Db.NewContext())
        {
            db.Applications.Add(new ApplicationRow
            {
                Company = "Invented Labs", CompanyNorm = JobRadar.Core.Text.Normalize.Company("Invented Labs"), Title = "Platform Engineer",
                TitleNorm = JobRadar.Core.Text.Normalize.Title("Platform Engineer"), Status = ApplicationStatus.Applied, AppliedOn = Day, Source = "tracker-import",
            });
            await db.SaveChangesAsync(Ct);
        }

        await ManualAsync();

        Assert.Equal(2, await ApplicationCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Status_change_writes_a_note_and_moves_section()
    {
        var id = await ManualAsync();
        var sections = await Apps().ListAsync(Ct);
        Assert.Single(sections.Pending);

        await Apps().SetStatusAsync(id, ApplicationStatus.Interviewing, Day.AddDays(3), "test", Ct);
        sections = await Apps().ListAsync(Ct);
        Assert.Empty(sections.Pending);
        var moving = Assert.Single(sections.InMotion);
        Assert.Equal(Day.AddDays(3), moving.StatusChangedOn);

        await Apps().SetStatusAsync(id, ApplicationStatus.Interviewing, Day.AddDays(4), "test", Ct);
        await Apps().SetStatusAsync(id, ApplicationStatus.NoResponse, Day.AddDays(30), "test", Ct);
        sections = await Apps().ListAsync(Ct);
        Assert.Empty(sections.InMotion);
        Assert.Single(sections.Concluded);

        var notes = (await Apps().GetAsync(id, Ct)).NoteList;
        Assert.Equal(["Status: interviewing to no_response", "Status: applied to interviewing"], notes.Select(n => n.Text));
        Assert.Equal(Day.AddDays(30), notes[0].On);
        Assert.DoesNotContain(notes, n => n.Text.Contains((char)0x2014));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Dead_date_is_applied_plus_setting()
    {
        var id = await ManualAsync(new DateOnly(2026, 11, 1));

        Assert.Equal(new DateOnly(2026, 11, 22), (await Apps().GetAsync(id, Ct)).Summary.DeadOn);
        Assert.Equal(new DateOnly(2026, 11, 11), (await Apps(10).GetAsync(id, Ct)).Summary.DeadOn);
        Assert.Equal(new DateOnly(2026, 11, 11), Assert.Single((await Apps(10).ListAsync(Ct)).Pending).DeadOn);
    }

    private async Task<long> RowAsync(ApplicationStatus status, DateOnly? appliedOn = null)
    {
        await using var db = Db.NewContext();
        var row = new ApplicationRow
        {
            Company = "Invented Labs", CompanyNorm = JobRadar.Core.Text.Normalize.Company("Invented Labs"), Title = "Platform Engineer",
            TitleNorm = JobRadar.Core.Text.Normalize.Title("Platform Engineer"), Status = status, AppliedOn = appliedOn,
            StatusChangedOn = Day, Source = "ui",
        };
        db.Applications.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lead_lists_under_in_motion()
    {
        var id = await RowAsync(ApplicationStatus.Lead);

        var sections = await Apps().ListAsync(Ct);

        Assert.Equal(id, Assert.Single(sections.InMotion).Id);
        Assert.Empty(sections.Pending);
        Assert.Empty(sections.Concluded);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lead_has_no_dead_date()
    {
        var id = await RowAsync(ApplicationStatus.Lead);

        Assert.Null((await Apps().GetAsync(id, Ct)).Summary.DeadOn);
        Assert.Null(Assert.Single((await Apps().ListAsync(Ct)).InMotion).DeadOn);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData(ApplicationStatus.Interviewing)]
    [InlineData(ApplicationStatus.Offer)]
    public async Task Interviewing_and_offer_have_no_dead_date(ApplicationStatus status)
    {
        var id = await RowAsync(status, Day);

        Assert.Null((await Apps().GetAsync(id, Ct)).Summary.DeadOn);
        Assert.Null(Assert.Single((await Apps().ListAsync(Ct)).InMotion).DeadOn);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData(ApplicationStatus.Lead, ApplicationStatus.Applied)]
    [InlineData(ApplicationStatus.Lead, ApplicationStatus.Interviewing)]
    [InlineData(ApplicationStatus.Lead, ApplicationStatus.Offer)]
    [InlineData(ApplicationStatus.Withdrawn, ApplicationStatus.Applied)]
    [InlineData(ApplicationStatus.Withdrawn, ApplicationStatus.Interviewing)]
    [InlineData(ApplicationStatus.Withdrawn, ApplicationStatus.Offer)]
    public async Task Applied_interviewing_offer_set_a_null_applied_date_from_any_status(ApplicationStatus previous, ApplicationStatus next)
    {
        var id = await RowAsync(previous);
        var on = Day.AddDays(5);

        await Apps().SetStatusAsync(id, next, on, "test", Ct);

        var s = (await Apps().GetAsync(id, Ct)).Summary;
        Assert.Equal(on, s.AppliedOn);
        Assert.Equal(on, s.StatusChangedOn);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lead_to_withdrawn_to_applied_ends_with_applied_date_and_dead_date()
    {
        var id = await RowAsync(ApplicationStatus.Lead);

        await Apps().SetStatusAsync(id, ApplicationStatus.Withdrawn, Day.AddDays(2), "test", Ct);
        Assert.Null((await Apps().GetAsync(id, Ct)).Summary.AppliedOn);
        await Apps().SetStatusAsync(id, ApplicationStatus.Applied, Day.AddDays(10), "test", Ct);

        var s = (await Apps().GetAsync(id, Ct)).Summary;
        Assert.Equal(Day.AddDays(10), s.AppliedOn);
        Assert.Equal(Day.AddDays(31), s.DeadOn);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Existing_applied_date_is_kept_on_later_moves()
    {
        var id = await ManualAsync();

        await Apps().SetStatusAsync(id, ApplicationStatus.Interviewing, Day.AddDays(3), "test", Ct);
        await Apps().SetStatusAsync(id, ApplicationStatus.Offer, Day.AddDays(9), "test", Ct);

        Assert.Equal(Day, (await Apps().GetAsync(id, Ct)).Summary.AppliedOn);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Back_to_lead_refused_for_a_row_linked_to_a_job()
    {
        var job = await AddKeptAsync(hash: "lead1");
        var id = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application.Id;

        await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().SetStatusAsync(id, ApplicationStatus.Lead, Day.AddDays(1), "test", Ct));

        var detail = await Apps().GetAsync(id, Ct);
        Assert.Equal(ApplicationStatus.Applied, detail.Summary.Status);
        Assert.Equal(Day, detail.Summary.StatusChangedOn);
        Assert.Empty(detail.NoteList);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Back_to_lead_allowed_without_a_job()
    {
        var id = await ManualAsync();

        await Apps().SetStatusAsync(id, ApplicationStatus.Lead, Day.AddDays(1), "test", Ct);

        var detail = await Apps().GetAsync(id, Ct);
        Assert.Equal(ApplicationStatus.Lead, detail.Summary.Status);
        Assert.Equal("Status: applied to lead", Assert.Single(detail.NoteList).Text);
        Assert.Null(detail.Summary.DeadOn);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task SetStatus_reports_from_to_and_changed()
    {
        var id = await ManualAsync();

        var first = await Apps().SetStatusAsync(id, ApplicationStatus.Interviewing, Day.AddDays(3), "test", Ct);
        var again = await Apps().SetStatusAsync(id, ApplicationStatus.Interviewing, Day.AddDays(4), "test", Ct);

        Assert.Equal(new StatusChange(ApplicationStatus.Applied, ApplicationStatus.Interviewing, true), first);
        Assert.Equal(new StatusChange(ApplicationStatus.Interviewing, ApplicationStatus.Interviewing, false), again);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Answers_keep_order_and_reorder()
    {
        var id = await ManualAsync();
        var a = await AnswerAsync(id, "Why us?", "Because.");
        var b = await AnswerAsync(id, "Salary?", "Open.");
        var c = await AnswerAsync(id, "Start date?", "Soon.");
        Assert.Equal(["Why us?", "Salary?", "Start date?"], (await Apps().GetAsync(id, Ct)).Answers.Select(x => x.Question));

        await Apps().ReorderAnswersAsync(id, [c.Id, a.Id, b.Id], "test", Ct);
        Assert.Equal([c.Id, a.Id, b.Id], (await Apps().GetAsync(id, Ct)).Answers.Select(x => x.Id));

        await Apps().UpdateAnswerPartsAsync(id, a.Id, "Why us?", "Better answer.", "test", Ct);
        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveAnswerAsync(id, c.Id, "test", Ct));
        var left = (await Apps().GetAsync(id, Ct)).Answers;
        Assert.Equal([a.Id, b.Id], left.Select(x => x.Id));
        Assert.Equal("Better answer.", left[0].Answer);
        await Assert.ThrowsAsync<ArgumentException>(() => Apps().ReorderAnswersAsync(id, [a.Id], "test", Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Children_are_reached_only_through_their_application()
    {
        var mine = await ManualAsync();
        var other = await ManualAsync(Day.AddDays(1));
        var answer = await AnswerAsync(mine, "Why us?", "Because.");
        var note = await NoteAsync(mine, Day, "kept");
        var file = (await Apps().AddFileOnceAsync(mine, ApplicationFileKinds.Resume, "resume.pdf", new MemoryStream(TestFiles.Pdf()), "test", Ct)).File!;

        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().UpdateAnswerPartsAsync(other, answer.Id, "Changed?", "Changed.", "test", Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().UpdateNotePartsAsync(other, note.Id, Day, "changed", "test", Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveAnswerAsync(other, answer.Id, "test", Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveNoteAsync(other, note.Id, "test", Ct));
        Assert.Null(await Apps().GetFileAsync(other, file.Id, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveFileAsync(other, file.Id, "test", Ct));

        var detail = await Apps().GetAsync(mine, Ct);
        Assert.Equal("Because.", Assert.Single(detail.Answers).Answer);
        Assert.Equal("kept", Assert.Single(detail.NoteList).Text);
        Assert.Single(detail.Files);
        Assert.NotNull(await Apps().GetFileAsync(mine, file.Id, Ct));

        var updated = await Apps().UpdateAnswerPartsAsync(mine, answer.Id, "Why us?", "Better.", "test", Ct);
        Assert.Equal(new ApplicationAnswer(answer.Id, answer.Position, "Why us?", "Better."), updated);
        var (edited, _) = await Apps().UpdateNotePartsAsync(mine, note.Id, Day.AddDays(1), "edited", "test", Ct);
        Assert.Equal(new ApplicationNote(note.Id, Day.AddDays(1), "edited"), edited);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Notes_newest_first()
    {
        var id = await ManualAsync();
        await NoteAsync(id, Day.AddDays(2), "second");
        var first = await NoteAsync(id, Day, "first");
        await NoteAsync(id, Day.AddDays(5), "third");

        Assert.Equal(["third", "second", "first"], (await Apps().GetAsync(id, Ct)).NoteList.Select(n => n.Text));

        await Apps().UpdateNotePartsAsync(id, first.Id, Day.AddDays(9), "first, edited", "test", Ct);
        Assert.Equal("first, edited", (await Apps().GetAsync(id, Ct)).NoteList[0].Text);
        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveNoteAsync(id, first.Id, "test", Ct));
        Assert.Equal(2, (await Apps().GetAsync(id, Ct)).NoteList.Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Reposted_on_shows_open_true_copy_first_seen_after_applied()
    {
        var job = await AddKeptAsync(hash: "rp1", firstSeen: At(11, 1));
        var id = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application.Id;
        Assert.Null((await Apps().GetAsync(id, Ct)).RepostedOn);

        await AddKeptAsync(hash: "rp1", firstSeen: At(11, 20));
        await AddKeptAsync(hash: "rp9", firstSeen: At(11, 22));
        await AddKeptAsync(hash: "rp1", firstSeen: At(11, 23), title: "Different Title");
        var closed = await AddKeptAsync(hash: "rp1", firstSeen: At(11, 24));
        await SetStatusAsync(closed, JobStatus.Closed);
        Assert.Null((await Apps().GetAsync(id, Ct)).RepostedOn);

        await AddKeptAsync(hash: "rp1", firstSeen: At(11, 28));
        await AddKeptAsync(hash: "rp1", firstSeen: At(11, 26));
        Assert.Equal(new DateOnly(2026, 11, 26), (await Apps().GetAsync(id, Ct)).RepostedOn);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Pdf_stored_with_sha256()
    {
        var id = await ManualAsync();
        var bytes = TestFiles.Pdf(50);

        var result = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Resume, "resume.pdf", new MemoryStream(bytes), "test", Ct);

        Assert.True(result.File is not null, result.Error);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), result.File!.Sha256);
        Assert.Equal(bytes.Length, result.File.SizeBytes);
        Assert.Equal("application/pdf", result.File.ContentType);
        var stored = await Apps().GetFileAsync(id, result.File.Id, Ct);
        Assert.Equal(bytes, stored!.Content);
        Assert.Single((await Apps().GetAsync(id, Ct)).Files);

        var docx = TestFiles.Docx();
        Assert.True((await Apps().AddFileOnceAsync(id, ApplicationFileKinds.CoverLetter, "cover.docx", new MemoryStream(docx), "test", Ct)).File is not null);

        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveFileAsync(id, result.File.Id, "test", Ct));
        Assert.Null(await Apps().GetFileAsync(id, result.File.Id, Ct));
        Assert.Equal(1, await FileCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task File_over_10_mb_rejected_no_row()
    {
        var id = await ManualAsync();
        var big = TestFiles.Pdf(FileRules.MaxBytes);

        var result = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Resume, "big.pdf", new MemoryStream(big), "test", Ct);

        Assert.Null(result.File);
        Assert.NotNull(result.Error);
        Assert.Equal(0, await FileCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Renamed_non_pdf_rejected()
    {
        var id = await ManualAsync();

        var result = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Other, "fake.pdf", new MemoryStream(TestFiles.Docx()), "test", Ct);

        Assert.Null(result.File);
        Assert.Equal(0, await FileCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Docx_without_word_document_rejected()
    {
        var id = await ManualAsync();

        var result = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Other, "odd.docx", new MemoryStream(TestFiles.Docx("other/x.xml")), "test", Ct);

        Assert.Null(result.File);
        Assert.Equal(0, await FileCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Application_summary_and_detail_never_touch_verdicts()
    {
        var job = await AddKeptAsync(hash: "vd1");
        var before = await VerdictChecksumAsync();

        var s = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application;
        await Apps().SetStatusAsync(s.Id, ApplicationStatus.Rejected, Day.AddDays(2), "test", Ct);

        Assert.Equal(before, await VerdictChecksumAsync());
    }

    /// <summary>A note, an answer and a file on the application, so a delete has children to remove.</summary>
    private async Task AddChildrenAsync(long id)
    {
        await NoteAsync(id, Day, "A note");
        await AnswerAsync(id, "Why us?", "Because.");
        Assert.NotNull((await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Resume, "resume.pdf", new MemoryStream(TestFiles.Pdf(50)), "test", Ct)).File);
    }

    private async Task<(int Notes, int Answers, int Files)> ChildCountsAsync(long id)
    {
        await using var db = Db.NewContext();
        return (await db.ApplicationNotes.CountAsync(n => n.ApplicationId == id, Ct), await db.ApplicationAnswers.CountAsync(a => a.ApplicationId == id, Ct),
            await db.ApplicationFiles.CountAsync(f => f.ApplicationId == id, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Undo_applied_on_an_interested_job_puts_it_back_on_the_shortlist_and_keeps_the_mark_copy()
    {
        var job = await AddKeptAsync(hash: "ua1");
        await Actions.MarkInterestedAsync(job, Ct);
        var app = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application;
        await AddChildrenAsync(app.Id);
        Assert.Empty(await Inbox.ShortlistAsync(Ct));

        Assert.Equal(RemoveOutcome.Removed, await Apps().DeleteApplicationAsync(app.Id, "test", Ct));

        Assert.Equal([job], (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        Assert.DoesNotContain(job, (await Inbox.ListAsync(All, 10, null, Ct)).Items.Select(i => i.JobId));
        Assert.Equal(0, await ApplicationCountAsync());
        Assert.Equal((0, 0, 0), await ChildCountsAsync(app.Id));
        await using var db = Db.NewContext();
        var mark = await db.JobActions.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(JobActionKinds.Interested, mark.Action);
        // The application used the interested copy, which the mark still holds.
        Assert.Equal(mark.PostingCopyId, Assert.Single(await db.PostingCopies.AsNoTracking().Select(c => (long?)c.Id).ToListAsync(Ct)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Undo_applied_on_an_unmarked_job_puts_it_back_in_the_inbox_and_hides_everything_it_owned()
    {
        var job = await AddKeptAsync(hash: "ua2");
        var other = await AddKeptAsync(hash: "ua3", title: "Other Role");
        var app = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application;
        var keep = (await Apps().ApplyToJobAsync(other, Applied, "test", Ct)).Application;
        await AddChildrenAsync(app.Id);
        await AddChildrenAsync(keep.Id);
        Assert.DoesNotContain(job, (await Inbox.ListAsync(All, 10, null, Ct)).Items.Select(i => i.JobId));
        Assert.Equal(2, await CopyCountAsync());

        Assert.Equal(RemoveOutcome.Removed, await Apps().DeleteApplicationAsync(app.Id, "test", Ct));

        Assert.Contains(job, (await Inbox.ListAsync(All, 10, null, Ct)).Items.Select(i => i.JobId));
        Assert.DoesNotContain(other, (await Inbox.ListAsync(All, 10, null, Ct)).Items.Select(i => i.JobId));
        Assert.Equal((0, 0, 0), await ChildCountsAsync(app.Id));
        // The removed application keeps its posting copy, so a restore brings it back whole.
        Assert.Equal(2, await CopyCountAsync());
        // The other application and everything under it are untouched.
        Assert.Equal((1, 1, 1), await ChildCountsAsync(keep.Id));
        var left = await Apps().GetAsync(keep.Id, Ct);
        Assert.NotNull(left.Posting);
        Assert.Single(left.Files);
        await using var db = Db.NewContext();
        Assert.Empty(await db.JobActions.ToListAsync(Ct));

        // A second delete finds it already removed.
        Assert.Equal(RemoveOutcome.AlreadyRemoved, await Apps().DeleteApplicationAsync(app.Id, "test", Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Delete_of_a_manual_application_hides_it_and_keeps_its_pasted_copy()
    {
        var id = await ManualAsync();
        await AddChildrenAsync(id);

        Assert.Equal(RemoveOutcome.Removed, await Apps().DeleteApplicationAsync(id, "test", Ct));

        Assert.Equal(0, await ApplicationCountAsync());
        Assert.Equal(1, await CopyCountAsync());
        Assert.Equal(0, await FileCountAsync());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().GetAsync(id, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Deleting_an_application_hides_its_rounds_contacts_links_and_prep_document()
    {
        var id = await ManualAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = Db.NewContext())
        {
            var contact = new ApplicationContactRow { ApplicationId = id, Name = "Dana Example", Relationship = ContactRelationships.Recruiter, CreatedAt = now, UpdatedAt = now };
            var round = new InterviewRoundRow
            {
                ApplicationId = id, On = new DateOnly(2026, 12, 20), Kind = RoundKinds.Technical, Status = RoundStatuses.Scheduled, CreatedAt = now, UpdatedAt = now,
            };
            db.ApplicationContacts.Add(contact);
            db.InterviewRounds.Add(round);
            await db.SaveChangesAsync(Ct);
            db.InterviewRoundContacts.Add(new InterviewRoundContactRow { RoundId = round.Id, ContactId = contact.Id });
            db.PrepDocuments.Add(new PrepDocumentRow { ApplicationId = id, Text = "# Prep", UpdatedAt = now });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(RemoveOutcome.Removed, await Apps().DeleteApplicationAsync(id, "test", Ct));

        await using var check = Db.NewContext();
        Assert.False(await check.ApplicationContacts.AnyAsync(Ct));
        Assert.False(await check.InterviewRounds.AnyAsync(Ct));
        Assert.False(await check.InterviewRoundContacts.AnyAsync(Ct));
        Assert.False(await check.PrepDocuments.AnyAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Summary_carries_where_the_application_came_from()
    {
        var job = await AddKeptAsync(hash: "src1");
        var applied = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application;
        var manual = await ManualAsync();
        await ExecAsync($"UPDATE Applications SET Source = {"tracker-import"} WHERE Id = {manual}");

        Assert.Equal("ui", applied.Source);
        Assert.Equal("ui", (await Apps().GetAsync(applied.Id, Ct)).Summary.Source);
        Assert.Equal("tracker-import", (await Apps().GetAsync(manual, Ct)).Summary.Source);
        Assert.Contains((await Apps().ListAsync(Ct)).Pending, s => s.Id == manual && s.Source == "tracker-import");
    }

    // ---- find, open at company, field-only updates, note once ----

    private async Task<long> SeedAsync(
        string company, string title, ApplicationStatus status, DateOnly statusOn, DateOnly? appliedOn = null, string source = "ui", long? copyId = null)
    {
        await using var db = Db.NewContext();
        var row = new ApplicationRow
        {
            Company = company, CompanyNorm = JobRadar.Core.Text.Normalize.Company(company), Title = title,
            TitleNorm = JobRadar.Core.Text.Normalize.Title(title), Status = status, AppliedOn = appliedOn, StatusChangedOn = statusOn,
            Source = source, PostingCopyId = copyId,
        };
        db.Applications.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Find_matches_company_or_title_normalized()
    {
        var cafe = await SeedAsync("Café Corp, Inc.", "Platform Engineer", ApplicationStatus.Applied, Day, Day);
        var other = await SeedAsync("Invented Labs", "Data Analyst", ApplicationStatus.Applied, Day, Day);

        Assert.Equal([cafe], (await Apps().FindAsync("cafe corp", 20, Ct)).Items.Select(a => a.Id));
        Assert.Equal([cafe], (await Apps().FindAsync("CAFE", 20, Ct)).Items.Select(a => a.Id));
        Assert.Equal([other], (await Apps().FindAsync("  data   ANALYST ", 20, Ct)).Items.Select(a => a.Id));
        Assert.Equal(0, (await Apps().FindAsync("Nothing Here", 20, Ct)).Total);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Find_orders_newest_status_first_and_reports_total_beyond_max()
    {
        var oldest = await SeedAsync("Invented Labs", "Engineer A", ApplicationStatus.Applied, Day.AddDays(-5), Day.AddDays(-5));
        var newest = await SeedAsync("Invented Labs", "Engineer B", ApplicationStatus.Interviewing, Day.AddDays(2), Day.AddDays(-9));
        var tieLow = await SeedAsync("Invented Labs", "Engineer C", ApplicationStatus.Rejected, Day, Day.AddDays(-1));
        var tieHigh = await SeedAsync("Invented Labs", "Engineer D", ApplicationStatus.Lead, Day);

        var all = await Apps().FindAsync("invented", 20, Ct);
        var two = await Apps().FindAsync("invented", 2, Ct);

        Assert.Equal([newest, tieHigh, tieLow, oldest], all.Items.Select(a => a.Id));
        Assert.Equal(4, all.Total);
        Assert.Equal([newest, tieHigh], two.Items.Select(a => a.Id));
        Assert.Equal(4, two.Total);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("-")]
    [InlineData("...")]
    [InlineData("   ")]
    public async Task Find_refuses_text_with_no_letters_or_digits(string text)
    {
        await SeedAsync("Invented Labs", "Platform Engineer", ApplicationStatus.Applied, Day, Day);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Apps().FindAsync(text, 20, Ct));

        Assert.Equal("Search text must contain letters or digits.", ex.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Open_at_company_returns_lead_applied_interviewing_offer_only()
    {
        var open = new List<long>();
        foreach (var status in Enum.GetValues<ApplicationStatus>())
        {
            var id = await SeedAsync("Invented Labs", $"Role {status}", status, Day, Day);
            if (status is ApplicationStatus.Lead or ApplicationStatus.Applied or ApplicationStatus.Interviewing or ApplicationStatus.Offer) open.Add(id);
        }
        await SeedAsync("Other Works", "Role", ApplicationStatus.Applied, Day, Day);
        var job = await AddKeptAsync(hash: "oc1", company: "Invented Labs");
        open.Add((await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application.Id);

        var found = await Apps().OpenAtCompanyAsync("Invented Labs", Ct);

        Assert.Equal(open.Order(), found.Select(a => a.Id).Order());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Open_at_company_matches_normalized_company()
    {
        var id = await SeedAsync("Acme, Inc.", "Platform Engineer", ApplicationStatus.Lead, Day);
        await SeedAsync("Acme Rockets", "Platform Engineer", ApplicationStatus.Lead, Day);

        Assert.Equal([id], (await Apps().OpenAtCompanyAsync("acme", Ct)).Select(a => a.Id));
        Assert.Equal([id], (await Apps().OpenAtCompanyAsync(" ACME inc ", Ct)).Select(a => a.Id));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Open_at_company_matches_accent_folded_company()
    {
        var id = await SeedAsync("Café Corp, Inc.", "Platform Engineer", ApplicationStatus.Lead, Day);
        await SeedAsync("Cafe Corporate Services", "Platform Engineer", ApplicationStatus.Lead, Day);

        Assert.Equal([id], (await Apps().OpenAtCompanyAsync("Cafe Corp", Ct)).Select(a => a.Id));
        Assert.Equal([id], (await Apps().FindAsync("Cafe Corp", 20, Ct)).Items.Where(a => a.Id == id).Select(a => a.Id));
    }

    [Theory]
    [InlineData("Café Corp, Inc.", "cafe corp", true)]
    [InlineData("CAFÉ CORP", "Cafe Corp LLC", true)]
    [InlineData("Acme, Inc.", "acme", true)]
    [InlineData("Acme", "Acme Labs", false)]
    [InlineData("-", "...", false)]
    [InlineData("", "", false)]
    public void SameCompany_folds_accents_and_punctuation(string a, string b, bool same)
    {
        Assert.Equal(same, ApplicationService.SameCompany(a, b));
        Assert.Equal(same, ApplicationService.SameCompany(b, a));
    }

    private static FieldUpdate Fields(string? where = null, string? comp = null, string? next = null, string? variant = null, params string[] clear) =>
        new(where, comp, next, variant, clear);

    [Fact, Trait("Category", "Integration")]
    public async Task UpdateFields_changes_only_given_fields()
    {
        var id = await ManualAsync();
        await Apps().UpdateFieldsAsync(id, Fields("Waiting on a call", "Band to be discussed", "Phone screen", "Platform"), "test", Ct);

        await Apps().UpdateFieldsAsync(id, Fields(comp: "120k to 140k"), "test", Ct);

        var s = (await Apps().GetAsync(id, Ct)).Summary;
        Assert.Equal("Waiting on a call", s.WhereItStands);
        Assert.Equal("120k to 140k", s.Comp);
        Assert.Equal("Phone screen", s.NextStep);
        Assert.Equal("Platform", s.ResumeVariant);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task UpdateFields_blank_leaves_and_clear_empties()
    {
        var id = await ManualAsync();
        await Apps().UpdateFieldsAsync(id, Fields("Waiting on a call", "Band to be discussed", "Phone screen", "Platform"), "test", Ct);

        await Apps().UpdateFieldsAsync(id, Fields(where: "  ", comp: "", next: null, variant: null, "nextStep", "resumeVariant"), "test", Ct);

        var s = (await Apps().GetAsync(id, Ct)).Summary;
        Assert.Equal("Waiting on a call", s.WhereItStands);
        Assert.Equal("Band to be discussed", s.Comp);
        Assert.Null(s.NextStep);
        Assert.Null(s.ResumeVariant);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task UpdateFields_returns_before_and_after()
    {
        var id = await ManualAsync();

        var changed = await Apps().UpdateFieldsAsync(id, Fields(where: "Recruiter screen booked", next: "Call on Monday"), "test", Ct);

        Assert.Equal(id, changed.Before.Id);
        Assert.Null(changed.Before.WhereItStands);
        Assert.Null(changed.Before.NextStep);
        Assert.Equal("AI", changed.Before.ResumeVariant);
        Assert.Equal("Recruiter screen booked", changed.After.WhereItStands);
        Assert.Equal("Call on Monday", changed.After.NextStep);
        Assert.Equal("AI", changed.After.ResumeVariant);
        Assert.Equal(changed.After, (await Apps().GetAsync(id, Ct)).Summary);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task UpdateFields_unknown_clear_name_is_refused()
    {
        var id = await ManualAsync();
        await Apps().UpdateFieldsAsync(id, Fields("Waiting", variant: "Platform"), "test", Ct);

        await Assert.ThrowsAsync<ArgumentException>(() => Apps().UpdateFieldsAsync(id, Fields(comp: "100k", clear: "salary"), "test", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Apps().UpdateFieldsAsync(id, Fields(clear: "WhereItStands"), "test", Ct));

        var s = (await Apps().GetAsync(id, Ct)).Summary;
        Assert.Equal("Waiting", s.WhereItStands);
        Assert.Null(s.Comp);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task AddNoteOnce_same_text_and_date_returns_existing()
    {
        var id = await ManualAsync();

        var first = await Apps().AddNoteOnceAsync(id, Day, "Sent a thank-you", "test", Ct);
        var again = await Apps().AddNoteOnceAsync(id, Day, " Sent a thank-you ", "test", Ct);

        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Equal(first.Note, again.Note);
        Assert.Single((await Apps().GetAsync(id, Ct)).NoteList);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task AddNoteOnce_same_text_other_date_adds()
    {
        var id = await ManualAsync();

        var first = await Apps().AddNoteOnceAsync(id, Day, "Sent a thank-you", "test", Ct);
        var other = await Apps().AddNoteOnceAsync(id, Day.AddDays(1), "Sent a thank-you", "test", Ct);
        var otherCase = await Apps().AddNoteOnceAsync(id, Day, "sent a thank-you", "test", Ct);

        Assert.True(first.Created);
        Assert.True(other.Created);
        Assert.True(otherCase.Created);
        Assert.Equal(3, (await Apps().GetAsync(id, Ct)).NoteList.Count);
    }

    // ---- corrections ----

    private DateOnly Today => DateOnly.FromDateTime(Clock.GetLocalNow().DateTime);

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_company_and_title_renormalizes_and_updates_the_owned_copy()
    {
        var id = (await Apps().CreateLeadAsync(Lead("Undisclosed (Example Staffing)"), "test", Ct)).Application.Id;

        var changed = await Apps().CorrectAsync(id, new Correction("Café Works, LLC", "Senior Platform Engineer", null), "test", Ct);

        Assert.Equal("Undisclosed (Example Staffing)", changed.Before.Company);
        Assert.Equal("Café Works, LLC", changed.After.Company);
        Assert.Equal("Senior Platform Engineer", changed.After.Title);
        await using var db = Db.NewContext();
        var row = await db.Applications.AsNoTracking().SingleAsync(a => a.Id == id, Ct);
        var copy = await db.PostingCopies.AsNoTracking().SingleAsync(c => c.Id == row.PostingCopyId, Ct);
        Assert.Equal("Café Works, LLC", row.Company);
        Assert.Equal("café works", row.CompanyNorm);
        Assert.Equal("Senior Platform Engineer", row.Title);
        Assert.Equal("senior platform engineer", row.TitleNorm);
        Assert.Equal(row.Company, copy.Company);
        Assert.Equal(row.CompanyNorm, copy.CompanyNorm);
        Assert.Equal(row.Title, copy.Title);
        Assert.Equal(row.TitleNorm, copy.TitleNorm);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_writes_a_note()
    {
        var id = await ManualAsync();

        await Apps().CorrectAsync(id, new Correction("Example Works", "Staff Engineer", Day.AddDays(-1)), "test", Ct);
        await Apps().CorrectAsync(id, new Correction("Example Works", "Staff Engineer", Day.AddDays(-1)), "test", Ct);
        await Apps().CorrectAsync(id, new Correction(null, "Principal Engineer", null), "test", Ct);

        var notes = (await Apps().GetAsync(id, Ct)).NoteList;
        Assert.Equal(2, notes.Count);
        Assert.All(notes, n => Assert.Equal(Today, n.On));
        Assert.Equal("Corrected title: Staff Engineer to Principal Engineer", notes[0].Text);
        Assert.Equal(
            "Corrected company: Invented Labs to Example Works\nCorrected title: Platform Engineer to Staff Engineer\nCorrected applied date: 2026-11-20 to 2026-11-19",
            notes[1].Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_refused_on_a_row_linked_to_a_job()
    {
        var job = await AddKeptAsync(hash: "cr1");
        var id = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application.Id;
        var before = (await Apps().GetAsync(id, Ct)).Summary;

        await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().CorrectAsync(id, new Correction("Example Works", null, null), "test", Ct));
        await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().CorrectAsync(id, new Correction(null, "Staff Engineer", null), "test", Ct));

        Assert.Equal(before, (await Apps().GetAsync(id, Ct)).Summary);
        Assert.Empty((await Apps().GetAsync(id, Ct)).NoteList);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_applied_date_allowed_on_a_row_linked_to_a_job()
    {
        var job = await AddKeptAsync(hash: "cr2");
        var id = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application.Id;

        var changed = await Apps().CorrectAsync(id, new Correction(null, null, Day.AddDays(-1)), "test", Ct);

        Assert.Equal(job, changed.After.JobId);
        Assert.Equal(Day.AddDays(-1), changed.After.AppliedOn);
        Assert.Equal(Day.AddDays(-1), changed.After.StatusChangedOn);
        var note = Assert.Single((await Apps().GetAsync(id, Ct)).NoteList);
        Assert.Equal(Today, note.On);
        Assert.Equal("Corrected applied date: 2026-11-20 to 2026-11-19", note.Text);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("-")]
    [InlineData("...")]
    public async Task Correct_company_normalizing_to_empty_refused(string company)
    {
        var id = await ManualAsync();

        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().CorrectAsync(id, new Correction(company, "Staff Engineer", null), "test", Ct));

        Assert.Equal("Company must contain letters or digits.", ex.Message);
        var s = (await Apps().GetAsync(id, Ct)).Summary;
        Assert.Equal("Invented Labs", s.Company);
        Assert.Equal("Platform Engineer", s.Title);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_applied_date_moves_unchanged_status_date()
    {
        var id = await ManualAsync();

        var changed = await Apps().CorrectAsync(id, new Correction(null, null, Day.AddDays(-2)), "test", Ct);

        Assert.Equal(Day, changed.Before.AppliedOn);
        Assert.Equal(Day.AddDays(-2), changed.After.AppliedOn);
        Assert.Equal(Day.AddDays(-2), changed.After.StatusChangedOn);
        Assert.Equal(Day.AddDays(-2 + 21), changed.After.DeadOn);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_applied_date_keeps_a_later_status_date()
    {
        var id = await ManualAsync();
        await Apps().SetStatusAsync(id, ApplicationStatus.Interviewing, Day.AddDays(3), "test", Ct);

        var changed = await Apps().CorrectAsync(id, new Correction(null, null, Day.AddDays(-2)), "test", Ct);

        Assert.Equal(Day.AddDays(-2), changed.After.AppliedOn);
        Assert.Equal(Day.AddDays(3), changed.After.StatusChangedOn);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_applied_date_refused_when_none_set()
    {
        var id = (await Apps().CreateLeadAsync(Lead(), "test", Ct)).Application.Id;

        await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().CorrectAsync(id, new Correction(null, null, Day), "test", Ct));

        var s = (await Apps().GetAsync(id, Ct)).Summary;
        Assert.Null(s.AppliedOn);
        Assert.Equal(Day, s.StatusChangedOn);
    }

    // ---- posting text ----

    [Fact, Trait("Category", "Integration")]
    public async Task SetPostingText_creates_a_copy_for_a_row_with_none()
    {
        var id = await SeedAsync("Invented Labs", "Platform Engineer", ApplicationStatus.Applied, Day, Day, "tracker-import");
        Assert.True((await Apps().GetAsync(id, Ct)).Summary.ManualNeeded);

        await Apps().SetPostingTextAsync(id, "<p>Build things.</p><script>x()</script>", "test", Ct);

        var detail = await Apps().GetAsync(id, Ct);
        Assert.False(detail.Summary.ManualNeeded);
        Assert.NotNull(detail.Posting);
        Assert.Equal(PostingCopySources.Manual, detail.Posting.Source);
        Assert.Equal("Build things.", detail.Posting.DescriptionText);
        Assert.DoesNotContain("script", detail.Posting.DescriptionHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Invented Labs", detail.Posting.Company);
        await using var db = Db.NewContext();
        var copy = await db.PostingCopies.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(JobRadar.Core.Text.Normalize.Company("Invented Labs"), copy.CompanyNorm);
        Assert.Equal(JobRadar.Core.Text.Normalize.Title("Platform Engineer"), copy.TitleNorm);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task SetPostingText_fills_an_empty_owned_copy()
    {
        var lead = (await Apps().CreateLeadAsync(Lead(), "test", Ct)).Application;
        var copyId = (await Apps().GetAsync(lead.Id, Ct)).Posting!.Id;

        await Apps().SetPostingTextAsync(lead.Id, "Build things.", "test", Ct);

        var detail = await Apps().GetAsync(lead.Id, Ct);
        Assert.Equal(copyId, detail.Posting!.Id);
        Assert.Equal("Build things.", detail.Posting.DescriptionText);
        Assert.False(detail.Summary.ManualNeeded);
        Assert.Equal(1, await CopyCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task SetPostingText_refused_for_an_empty_job_copy()
    {
        var job = await AddJobAsync();
        var id = (await Apps().ApplyToJobAsync(job, Applied, "test", Ct)).Application.Id;

        await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().SetPostingTextAsync(id, "Build things.", "test", Ct));

        Assert.Equal("", (await Apps().GetAsync(id, Ct)).Posting!.DescriptionText);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task SetPostingText_refused_when_text_present()
    {
        var id = await ManualAsync();

        await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().SetPostingTextAsync(id, "Other text.", "test", Ct));

        Assert.Equal("Plain posting text.", (await Apps().GetAsync(id, Ct)).Posting!.DescriptionText);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Apply_to_job_reports_created_then_returns_the_same_application_ignoring_new_values()
    {
        var job = await AddKeptAsync(hash: "ap9");

        var first = await Apps().ApplyToJobAsync(job, Applied, "test", Ct);
        var second = await Apps().ApplyToJobAsync(job, new AppliedInput("AI", Day.AddDays(3)), "test", Ct);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Application.Id, second.Application.Id);
        Assert.Equal(Day, second.Application.AppliedOn);
        Assert.Equal("Backend", second.Application.ResumeVariant);
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Job_company_of_an_unknown_job_is_not_found()
    {
        var job = await AddKeptAsync(title: "Platform Engineer", company: "Invented Labs");

        var found = await Apps().JobCompanyAsync(job, Ct);

        Assert.Equal(new JobCompany(job, "Invented Labs", "Platform Engineer"), found);
        var ex = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().JobCompanyAsync(job + 999, Ct));
        Assert.Equal($"Job {job + 999} does not exist.", ex.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Add_file_once_returns_the_existing_file_for_the_same_content()
    {
        var id = await ManualAsync();
        var bytes = TestFiles.Pdf(50);

        var first = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Resume, "resume.pdf", new MemoryStream(bytes), "test", Ct);
        var again = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Other, "copy.pdf", new MemoryStream(bytes), "test", Ct);

        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Null(again.Error);
        Assert.Equal(first.File!.Id, again.File!.Id);
        Assert.Equal(ApplicationFileKinds.Resume, again.File.Kind);
        Assert.Equal("resume.pdf", again.File.FileName);
        Assert.Equal(1, await FileCountAsync());
        Assert.Single(await Apps().FilesAsync(id, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Add_file_once_refuses_like_the_web_add()
    {
        var id = await ManualAsync();

        var result = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Other, "fake.pdf", new MemoryStream(TestFiles.Docx()), "test", Ct);

        Assert.Null(result.File);
        Assert.False(result.Created);
        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.Equal(0, await FileCountAsync());
    }

    private async Task<List<ChangeLogRow>> ChangeLogAsync(string tool)
    {
        await using var db = Db.NewContext();
        return await db.ChangeLog.AsNoTracking().Where(r => r.Tool == tool).OrderBy(r => r.Id).ToListAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Not_submitted_is_concluded()
    {
        var id = await ManualAsync();

        await Apps().SetStatusAsync(id, ApplicationStatus.NotSubmitted, Day.AddDays(1), "test", Ct);

        var lists = await Apps().ListAsync(Ct);
        var row = Assert.Single(lists.Concluded);
        Assert.Equal(id, row.Id);
        Assert.Equal(ApplicationStatus.NotSubmitted, row.Status);
        Assert.Empty(lists.InMotion);
        Assert.Empty(lists.Pending);
        Assert.Equal("Status: applied to not_submitted", (await Apps().GetAsync(id, Ct)).NoteList[0].Text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_can_clear_the_applied_date_of_a_lead_only()
    {
        var id = (await Apps().CreateLeadAsync(Lead(), "test", Ct)).Application.Id;
        await Apps().SetStatusAsync(id, ApplicationStatus.Applied, Day.AddDays(1), "test", Ct);

        var both = await Assert.ThrowsAsync<ArgumentException>(() =>
            Apps().CorrectAsync(id, new Correction(null, null, Day, ClearAppliedOn: true), "test", Ct));
        Assert.Equal("Give applied_on or clear_applied_on, not both.", both.Message);
        var notLead = await Assert.ThrowsAsync<TrackerRuleException>(() =>
            Apps().CorrectAsync(id, new Correction(null, null, null, ClearAppliedOn: true), "test", Ct));
        Assert.Equal("Only a lead has no applied date; set the status to lead first.", notLead.Message);
        Assert.Equal(Day.AddDays(1), (await Apps().GetAsync(id, Ct)).Summary.AppliedOn);

        await Apps().SetStatusAsync(id, ApplicationStatus.Lead, Day.AddDays(2), "test", Ct);
        var notesBefore = (await Apps().GetAsync(id, Ct)).NoteList.Count;

        var cleared = await Apps().CorrectAsync(id, new Correction(null, null, null, ClearAppliedOn: true), "correct_application", Ct);

        Assert.Equal(Day.AddDays(1), cleared.Before.AppliedOn);
        Assert.Null(cleared.After.AppliedOn);
        Assert.Equal(Day.AddDays(2), cleared.After.StatusChangedOn);
        var detail = await Apps().GetAsync(id, Ct);
        Assert.Null(detail.Summary.AppliedOn);
        Assert.Equal(notesBefore + 1, detail.NoteList.Count);
        Assert.Contains(detail.NoteList, n => n.Text == "Corrected applied date: 2026-11-21 to none" && n.On == Today);
        var log = Assert.Single(await ChangeLogAsync("correct_application"));
        // correct_application refuses applied_on on a row with none, so the undo goes through set_status.
        Assert.Equal("set_status applied (on the previous applied_on), then set_status lead (on the previous status_changed_on)", log.UndoWith);

        var again = await Apps().CorrectAsync(id, new Correction(null, null, null, ClearAppliedOn: true), "correct_application", Ct);

        Assert.Null(again.After.AppliedOn);
        Assert.Equal(notesBefore + 1, (await Apps().GetAsync(id, Ct)).NoteList.Count);
        Assert.Single(await ChangeLogAsync("correct_application"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Update_note_parts_changes_only_what_is_given_and_logs_once()
    {
        var id = await ManualAsync();
        var other = await ManualAsync(Day.AddDays(1));
        var note = (await Apps().AddNoteOnceAsync(id, Day, "Original text", "test", Ct)).Note;

        var none = await Assert.ThrowsAsync<ArgumentException>(() => Apps().UpdateNotePartsAsync(id, note.Id, null, null, "test", Ct));
        Assert.Equal("Give on or text.", none.Message);
        var blank = await Assert.ThrowsAsync<ArgumentException>(() => Apps().UpdateNotePartsAsync(id, note.Id, null, "  ", "test", Ct));
        Assert.Equal("Note is required.", blank.Message);
        var elsewhere = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().UpdateNotePartsAsync(other, note.Id, Day, null, "test", Ct));
        Assert.Equal($"Note {note.Id} does not exist on application {other}.", elsewhere.Message);

        var dated = await Apps().UpdateNotePartsAsync(id, note.Id, Day.AddDays(2), null, "update_note", Ct);

        Assert.True(dated.Changed);
        Assert.Equal(new ApplicationNote(note.Id, Day.AddDays(2), "Original text"), dated.Note);
        var log = Assert.Single(await ChangeLogAsync("update_note"));
        Assert.Equal(id, log.ApplicationId);
        Assert.Equal("update_note", log.UndoWith);
        var previous = System.Text.Json.JsonDocument.Parse(log.PreviousJson!).RootElement;
        Assert.Equal("2026-11-20", previous.GetProperty("on").GetString());
        Assert.Equal("Original text", previous.GetProperty("text").GetString());

        var same = await Apps().UpdateNotePartsAsync(id, note.Id, Day.AddDays(2), " Original text ", "update_note", Ct);

        Assert.False(same.Changed);
        Assert.Single(await ChangeLogAsync("update_note"));

        var texted = await Apps().UpdateNotePartsAsync(id, note.Id, null, "New text", "update_note", Ct);

        Assert.True(texted.Changed);
        Assert.Equal(new ApplicationNote(note.Id, Day.AddDays(2), "New text"), texted.Note);
        Assert.Equal(2, (await ChangeLogAsync("update_note")).Count);

        await Apps().RemoveNoteAsync(id, note.Id, "test", Ct);
        var removed = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().UpdateNotePartsAsync(id, note.Id, null, "Again", "update_note", Ct));
        Assert.Equal($"Note {note.Id} does not exist on application {id}.", removed.Message);
        Assert.Equal(2, (await ChangeLogAsync("update_note")).Count);
    }
}
