using JobRadar.App.Applications;
using JobRadar.Data.Entities;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

public sealed class InterviewRoundTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly DateOnly Today = new(2026, 12, 10);
    private static readonly DateOnly Earlier = new(2026, 11, 20);

    /// <summary>A clock whose local zone is UTC, reading 2026-12-10 16:00 local.</summary>
    private sealed class LocalClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static readonly TimeProvider RoundClock = new LocalClock(new DateTimeOffset(2026, 12, 10, 16, 0, 0, TimeSpan.Zero));

    public InterviewRoundTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps() => new(Db.ConnectionString, RoundClock, new ApplicationOptions());

    private async Task<long> ManualAsync(string company = "Invented Labs", string title = "Platform Engineer") =>
        (await Apps().CreateManualAsync(new ManualApplicationInput(company, title, "https://example.test/p", "AI", Earlier, "Plain posting text."), "test", Ct)).Application.Id;

    private static RoundInput Round(DateOnly on, TimeOnly? at = null, string kind = RoundKinds.Technical, string? status = null, IReadOnlyList<long>? with = null) =>
        new(on, at, kind, RoundFormats.Video, 60, status, "Coding with the platform team", "Review the system design.", null, null, null, null, null, with);

    private static RoundUpdate NoChange(IReadOnlyCollection<string>? clear = null) =>
        new(null, null, null, null, null, null, null, null, null, null, null, null, null, null, clear ?? []);

    /// <summary>Records compare lists by reference, so the contacts are compared on their own.</summary>
    private static void AssertSame(RoundDetail expected, RoundDetail actual)
    {
        Assert.Equal(expected with { Summary = expected.Summary with { With = [] } }, actual with { Summary = actual.Summary with { With = [] } });
        Assert.Equal(expected.Summary.With, actual.Summary.With);
    }

    private async Task<long> SeedRoundAsync(long app, DateOnly on, string status, TimeOnly? at = null)
    {
        await using var db = Db.NewContext();
        var round = new InterviewRoundRow { ApplicationId = app, On = on, At = at, Kind = RoundKinds.Technical, Status = status, CreatedAt = Now, UpdatedAt = Now };
        db.InterviewRounds.Add(round);
        await db.SaveChangesAsync(Ct);
        return round.Id;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Adding_a_round_to_an_applied_application_moves_it_to_interviewing_in_one_step()
    {
        var app = await ManualAsync();
        var lead = (await Apps().CreateLeadAsync(new LeadInput("Invented Robotics", "Staff Engineer", null, Earlier, null, null), "test", Ct)).Application.Id;

        var result = await Apps().AddRoundAsync(app, Round(Today.AddDays(2), new TimeOnly(10, 0)), "test", Ct);
        var fromLead = await Apps().AddRoundAsync(lead, Round(Today.AddDays(3)), "test", Ct);

        Assert.True(result.Created);
        Assert.Equal(new StatusChange(ApplicationStatus.Applied, ApplicationStatus.Interviewing, true), result.Status);
        Assert.Equal(new StatusChange(ApplicationStatus.Lead, ApplicationStatus.Interviewing, true), fromLead.Status);
        Assert.Equal(Today.AddDays(2), result.Round.Summary.On);
        Assert.Equal(RoundStatuses.Scheduled, result.Round.Summary.Status);

        var detail = await Apps().GetAsync(app, Ct);
        Assert.Equal(ApplicationStatus.Interviewing, detail.Summary.Status);
        Assert.Equal(Today, detail.Summary.StatusChangedOn);
        Assert.Equal(Earlier, detail.Summary.AppliedOn);
        var note = Assert.Single(detail.NoteList);
        Assert.Equal("Status: applied to interviewing", note.Text);
        Assert.Equal(Today, note.On);

        var leadDetail = await Apps().GetAsync(lead, Ct);
        Assert.Equal(ApplicationStatus.Interviewing, leadDetail.Summary.Status);
        Assert.Equal(Today, leadDetail.Summary.AppliedOn);
        Assert.Equal(2, leadDetail.NoteList.Count);
        Assert.Contains(leadDetail.NoteList, n => n.Text == "Status: lead to interviewing" && n.On == Today);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Adding_a_round_that_moves_the_status_logs_the_previous_status_values()
    {
        var app = await ManualAsync();
        var lead = (await Apps().CreateLeadAsync(new LeadInput("Invented Robotics", "Staff Engineer", null, Earlier, null, null), "test", Ct)).Application.Id;
        var appBefore = await Apps().GetAsync(app, Ct);
        var leadBefore = await Apps().GetAsync(lead, Ct);

        await Apps().AddRoundAsync(app, Round(Today.AddDays(2)), "add_round", Ct);
        await Apps().AddRoundAsync(lead, Round(Today.AddDays(3)), "add_round", Ct);

        List<ChangeLogRow> logs;
        await using (var db = Db.NewContext()) logs = await db.ChangeLog.AsNoTracking().Where(r => r.Tool == "add_round").OrderBy(r => r.Id).ToListAsync(Ct);
        Assert.Equal(2, logs.Count);

        var applied = System.Text.Json.JsonDocument.Parse(logs[0].PreviousJson!).RootElement;
        Assert.Equal(app, logs[0].ApplicationId);
        Assert.Equal("applied", applied.GetProperty("status").GetString());
        Assert.Equal(appBefore.Summary.StatusChangedOn?.ToString("yyyy-MM-dd"), applied.GetProperty("status_changed_on").GetString());
        Assert.Equal(Earlier.ToString("yyyy-MM-dd"), applied.GetProperty("applied_on").GetString());
        Assert.Contains("set_status", logs[0].UndoWith);
        Assert.Contains("update_round", logs[0].UndoWith);

        var fromLead = System.Text.Json.JsonDocument.Parse(logs[1].PreviousJson!).RootElement;
        Assert.Equal("lead", fromLead.GetProperty("status").GetString());
        Assert.Equal(leadBefore.Summary.StatusChangedOn?.ToString("yyyy-MM-dd"), fromLead.GetProperty("status_changed_on").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, fromLead.GetProperty("applied_on").ValueKind);
        Assert.Contains("set_status", logs[1].UndoWith);
        Assert.Contains("correct_application", logs[1].UndoWith);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Adding_a_round_that_keeps_the_status_logs_only_the_round()
    {
        var app = await ManualAsync();
        await Apps().SetStatusAsync(app, ApplicationStatus.Interviewing, Earlier, "test", Ct);

        await Apps().AddRoundAsync(app, Round(Today), "add_round", Ct);

        ChangeLogRow log;
        await using (var db = Db.NewContext()) log = await db.ChangeLog.AsNoTracking().SingleAsync(r => r.Tool == "add_round", Ct);
        Assert.Equal("update_round (status cancelled)", log.UndoWith);
        if (log.PreviousJson is not null) Assert.False(System.Text.Json.JsonDocument.Parse(log.PreviousJson).RootElement.TryGetProperty("status", out _));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Adding_a_round_to_an_interviewing_or_concluded_application_changes_no_status()
    {
        var interviewing = await ManualAsync();
        await Apps().SetStatusAsync(interviewing, ApplicationStatus.Interviewing, Earlier, "test", Ct);
        var rejected = await ManualAsync("Other Invented Labs");
        await Apps().SetStatusAsync(rejected, ApplicationStatus.Rejected, Earlier, "test", Ct);

        var a = await Apps().AddRoundAsync(interviewing, Round(Today), "test", Ct);
        var b = await Apps().AddRoundAsync(rejected, Round(Earlier, status: RoundStatuses.Done), "test", Ct);

        Assert.Null(a.Status);
        Assert.Null(b.Status);
        Assert.True(b.Created);
        Assert.Equal(ApplicationStatus.Rejected, (await Apps().GetAsync(rejected, Ct)).Summary.Status);
        Assert.Single((await Apps().GetAsync(rejected, Ct)).NoteList);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_repeated_add_round_returns_the_same_round()
    {
        var app = await ManualAsync();
        var input = Round(Today.AddDays(1), new TimeOnly(14, 30));

        var first = await Apps().AddRoundAsync(app, input, "test", Ct);
        var again = await Apps().AddRoundAsync(app, input, "test", Ct);

        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Null(again.Status);
        AssertSame(first.Round, again.Round);
        Assert.Single((await Apps().GetAsync(app, Ct)).NoteList);

        // A cancelled match does not count: the same date, time and kind is added again.
        await Apps().UpdateRoundAsync(app, first.Round.Summary.Id, NoChange() with { Status = RoundStatuses.Cancelled }, "test", Ct);
        var afterCancel = await Apps().AddRoundAsync(app, input, "test", Ct);
        Assert.True(afterCancel.Created);
        Assert.NotEqual(first.Round.Summary.Id, afterCancel.Round.Summary.Id);

        // A different time or kind is a different round.
        Assert.True((await Apps().AddRoundAsync(app, input with { At = new TimeOnly(15, 0) }, "test", Ct)).Created);
        Assert.True((await Apps().AddRoundAsync(app, input with { Kind = RoundKinds.Panel }, "test", Ct)).Created);

        await using var db = Db.NewContext();
        Assert.Equal(4, await db.InterviewRounds.CountAsync(r => r.ApplicationId == app, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_scheduled_round_cannot_be_added_in_the_past_but_a_done_one_can()
    {
        var app = await ManualAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddRoundAsync(app, Round(Today.AddDays(-1)), "test", Ct));
        Assert.Equal("A scheduled round cannot be dated before today (2026-12-10).", ex.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddRoundAsync(app, Round(Today.AddDays(-1), status: RoundStatuses.Scheduled), "test", Ct));
        Assert.Empty(await Apps().RoundsAsync(app, Ct));
        Assert.Equal(ApplicationStatus.Applied, (await Apps().GetAsync(app, Ct)).Summary.Status);

        var done = await Apps().AddRoundAsync(app, Round(Today.AddDays(-1), status: RoundStatuses.Done), "test", Ct);
        Assert.True(done.Created);
        Assert.Equal(RoundStatuses.Done, done.Round.Summary.Status);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task With_names_only_contacts_of_the_same_application()
    {
        var app = await ManualAsync();
        var other = await ManualAsync("Other Invented Labs");
        var (mine, _) = await Apps().AddContactAsync(app, new ContactInput("Dana Example", null, ContactRelationships.Interviewer, null, null, null), "test", Ct);
        var (theirs, _) = await Apps().AddContactAsync(other, new ContactInput("Sam Example", null, ContactRelationships.Recruiter, null, null, null), "test", Ct);

        var ex = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().AddRoundAsync(app, Round(Today, with: [mine.Id, theirs.Id]), "test", Ct));
        Assert.Equal($"Contact {theirs.Id} is not on application {app}.", ex.Message);
        Assert.Empty(await Apps().RoundsAsync(app, Ct));

        var added = await Apps().AddRoundAsync(app, Round(Today, with: [mine.Id, mine.Id]), "test", Ct);
        Assert.Equal([mine], added.Round.Summary.With);

        var update = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => Apps().UpdateRoundAsync(app, added.Round.Summary.Id, NoChange() with { With = [theirs.Id] }, "test", Ct));
        Assert.Equal($"Contact {theirs.Id} is not on application {app}.", update.Message);
        Assert.Equal([mine], (await Apps().GetRoundAsync(app, added.Round.Summary.Id, Ct)).Summary.With);

        var wrongApp = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().GetRoundAsync(other, added.Round.Summary.Id, Ct));
        Assert.Equal($"Round {added.Round.Summary.Id} is not on application {other}.", wrongApp.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Update_round_changes_given_fields_clears_named_ones_and_replaces_with()
    {
        var app = await ManualAsync();
        var (dana, _) = await Apps().AddContactAsync(app, new ContactInput("Dana Example", null, ContactRelationships.Interviewer, null, null, null), "test", Ct);
        var (sam, _) = await Apps().AddContactAsync(app, new ContactInput("Sam Example", null, ContactRelationships.HiringManager, null, null, null), "test", Ct);
        var round = (await Apps().AddRoundAsync(app, Round(Today.AddDays(1), new TimeOnly(9, 0), with: [dana.Id]), "test", Ct)).Round.Summary.Id;

        var done = await Apps().UpdateRoundAsync(app, round, NoChange(["at", "prep_notes"]) with
        {
            Status = RoundStatuses.Done, QuestionsAsked = "Design a rate limiter.", Outcome = RoundOutcomes.Waiting, With = [sam.Id, dana.Id],
        }, "test", Ct);

        Assert.Equal(RoundStatuses.Done, done.Summary.Status);
        Assert.Equal(RoundOutcomes.Waiting, done.Summary.Outcome);
        Assert.Equal("Design a rate limiter.", done.QuestionsAsked);
        Assert.Null(done.Summary.At);
        Assert.Null(done.PrepNotes);
        Assert.Equal(Today.AddDays(1), done.Summary.On);
        Assert.Equal(RoundKinds.Technical, done.Summary.Kind);
        Assert.Equal(RoundFormats.Video, done.Summary.Format);
        Assert.Equal(60, done.Summary.LengthMinutes);
        Assert.Equal("Coding with the platform team", done.Summary.Title);
        Assert.Equal([dana, sam], done.Summary.With);

        var cleared = await Apps().UpdateRoundAsync(app, round, NoChange(["format", "length_minutes", "title", "outcome"]) with { With = [] }, "test", Ct);
        Assert.Null(cleared.Summary.Format);
        Assert.Null(cleared.Summary.LengthMinutes);
        Assert.Null(cleared.Summary.Title);
        Assert.Null(cleared.Summary.Outcome);
        Assert.Empty(cleared.Summary.With);
        Assert.Equal("Design a rate limiter.", cleared.QuestionsAsked);
        AssertSame(cleared, await Apps().GetRoundAsync(app, round, Ct));

        var bad = await Assert.ThrowsAsync<ArgumentException>(() => Apps().UpdateRoundAsync(app, round, NoChange(["kind"]), "test", Ct));
        Assert.Equal("Cannot clear \"kind\"; clearable: at, format, length_minutes, title, prep_notes, questions_asked, went_well, weak_spots, read, outcome.", bad.Message);
        await using var db = Db.NewContext();
        Assert.Equal(0, await db.InterviewRoundContacts.CountAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Update_round_refuses_a_field_both_given_and_cleared()
    {
        var app = await ManualAsync();
        var round = (await Apps().AddRoundAsync(app, Round(Today.AddDays(1), new TimeOnly(9, 0)), "test", Ct)).Round;

        var title = await Assert.ThrowsAsync<ArgumentException>(
            () => Apps().UpdateRoundAsync(app, round.Summary.Id, NoChange(["title"]) with { Title = "System design" }, "test", Ct));
        var at = await Assert.ThrowsAsync<ArgumentException>(
            () => Apps().UpdateRoundAsync(app, round.Summary.Id, NoChange(["at"]) with { At = new TimeOnly(10, 0) }, "test", Ct));

        Assert.Equal("\"title\" is both given and cleared.", title.Message);
        Assert.Equal("\"at\" is both given and cleared.", at.Message);
        AssertSame(round, await Apps().GetRoundAsync(app, round.Summary.Id, Ct));
    }

    /// <summary>A clock six hours behind UTC reading 21:00 on 2026-12-10 local, when the UTC date is already 2026-12-11.</summary>
    private ApplicationService BehindUtcApps() =>
        new(Db.ConnectionString, new BehindUtcClock(new DateTimeOffset(2026, 12, 11, 3, 0, 0, TimeSpan.Zero)), new ApplicationOptions());

    private sealed class BehindUtcClock(DateTimeOffset now) : TimeProvider
    {
        private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("UTC-6 test", TimeSpan.FromHours(-6), "UTC-6 test", "UTC-6 test");
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => Zone;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Today_is_the_local_date_when_the_utc_date_is_already_tomorrow()
    {
        var app = await ManualAsync();
        var apps = BehindUtcApps();
        var yesterday = await SeedRoundAsync(app, Today.AddDays(-1), RoundStatuses.Scheduled);
        var lastDay = await SeedRoundAsync(app, Today.AddDays(7), RoundStatuses.Scheduled);
        await SeedRoundAsync(app, Today.AddDays(8), RoundStatuses.Scheduled);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => apps.AddRoundAsync(app, Round(Today.AddDays(-1)), "test", Ct));
        Assert.Equal("A scheduled round cannot be dated before today (2026-12-10).", ex.Message);
        var today = (await apps.AddRoundAsync(app, Round(Today), "test", Ct)).Round.Summary.Id;

        var upcoming = await apps.UpcomingAsync(7, Ct);
        Assert.Equal([yesterday, today, lastDay], upcoming.Select(u => u.Round.Id));
        Assert.Equal([true, false, false], upcoming.Select(u => u.Overdue));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Round_writes_store_utc_instants_and_date_the_status_note_by_the_local_day()
    {
        var app = await ManualAsync();
        var apps = BehindUtcApps();
        var instant = new DateTimeOffset(2026, 12, 11, 3, 0, 0, TimeSpan.Zero);

        var round = (await apps.AddRoundAsync(app, Round(Today), "test", Ct)).Round.Summary.Id;
        await apps.UpdateRoundAsync(app, round, NoChange() with { Title = "Coding" }, "test", Ct);

        await using var db = Db.NewContext();
        var row = await db.InterviewRounds.AsNoTracking().SingleAsync(r => r.Id == round, Ct);
        Assert.Equal(TimeSpan.Zero, row.CreatedAt.Offset);
        Assert.Equal(instant, row.CreatedAt);
        Assert.Equal(TimeSpan.Zero, row.UpdatedAt.Offset);
        var note = await db.ApplicationNotes.AsNoTracking().SingleAsync(n => n.ApplicationId == app, Ct);
        Assert.Equal(Today, note.On);
        Assert.Equal(TimeSpan.Zero, note.CreatedAt.Offset);
        Assert.Equal(TimeSpan.Zero, note.UpdatedAt.Offset);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Round_texts_are_kept_in_full()
    {
        var app = await ManualAsync();
        var questions = string.Concat(Enumerable.Range(0, 6000).Select(i => $"Q{i % 10}: why??;"));
        Assert.Equal(60_000, questions.Length);

        var added = await Apps().AddRoundAsync(app, Round(Today, status: RoundStatuses.Done) with { QuestionsAsked = questions }, "test", Ct);

        Assert.Equal(questions, (await Apps().GetRoundAsync(app, added.Round.Summary.Id, Ct)).QuestionsAsked);
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => Apps().AddRoundAsync(app, Round(Today.AddDays(1)) with { QuestionsAsked = new string('x', 200_001) }, "test", Ct));
        Assert.Equal("Questions asked is longer than 200000 characters.", ex.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Upcoming_lists_scheduled_rounds_of_open_applications_from_today_through_the_window_and_flags_overdue()
    {
        var applied = await ManualAsync();
        var interviewing = await ManualAsync("Invented Robotics", "Staff Engineer");
        await Apps().SetStatusAsync(interviewing, ApplicationStatus.Interviewing, Earlier, "test", Ct);
        var rejected = await ManualAsync("Other Invented Labs", "Data Engineer");
        await Apps().SetStatusAsync(rejected, ApplicationStatus.Rejected, Earlier, "test", Ct);

        var laterToday = await SeedRoundAsync(applied, Today, RoundStatuses.Scheduled, new TimeOnly(15, 0));
        var daySeven = await SeedRoundAsync(applied, Today.AddDays(7), RoundStatuses.Scheduled);
        await SeedRoundAsync(applied, Today.AddDays(8), RoundStatuses.Scheduled);
        var overdue = await SeedRoundAsync(interviewing, Today.AddDays(-1), RoundStatuses.Scheduled);
        await SeedRoundAsync(rejected, Today.AddDays(-1), RoundStatuses.Scheduled);
        await SeedRoundAsync(applied, Today, RoundStatuses.Done, new TimeOnly(9, 0));

        var upcoming = await Apps().UpcomingAsync(7, Ct);

        Assert.Equal([overdue, laterToday, daySeven], upcoming.Select(u => u.Round.Id));
        Assert.Equal([true, false, false], upcoming.Select(u => u.Overdue));
        Assert.Equal("Invented Robotics", upcoming[0].Company);
        Assert.Equal("Staff Engineer", upcoming[0].Title);
        Assert.Equal(interviewing, upcoming[0].Round.ApplicationId);
        Assert.Equal(new TimeOnly(15, 0), upcoming[1].Round.At);

        var bad = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Apps().UpcomingAsync(61, Ct));
        Assert.StartsWith("Days must be from 1 to 60.", bad.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Moving_a_scheduled_round_to_a_past_date_is_refused_but_an_old_round_can_be_rescheduled_in_place()
    {
        var app = await ManualAsync();
        var round = (await Apps().AddRoundAsync(app, Round(Today.AddDays(3)), "test", Ct)).Round.Summary.Id;
        var old = await SeedRoundAsync(app, Today.AddDays(-5), RoundStatuses.Done);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => Apps().UpdateRoundAsync(app, round, NoChange() with { On = Today.AddYears(-1).AddDays(8) }, "test", Ct));
        var toDone = await Apps().UpdateRoundAsync(app, round, NoChange() with { On = Today.AddDays(-1), Status = RoundStatuses.Done }, "test", Ct);
        var reopened = await Apps().UpdateRoundAsync(app, old, NoChange() with { Status = RoundStatuses.Scheduled }, "test", Ct);

        Assert.Equal("A scheduled round cannot be dated before today (2026-12-10).", ex.Message);
        Assert.Equal(Today.AddDays(-1), toDone.Summary.On);
        Assert.Equal(RoundStatuses.Scheduled, reopened.Summary.Status);
    }
}
