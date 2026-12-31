using System.Text.Json;
using JobRadar.App.Applications;
using JobRadar.Data.Entities;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>The round and contact tools over this class's own fixture database; the local clock reads Thursday 2026-12-10 15:00.</summary>
[Trait("Category", "Integration")]
public sealed class InterviewToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private static readonly DateOnly Today = new(2026, 12, 10);
    private const string TodayText = "2026-12-10 (Thursday)";
    private const string Company = "Invented Labs";

    private readonly LocalClock _time = new(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApplicationService Apps => new(db.ConnectionString, _time, new ApplicationOptions());

    private InterviewTools Tools(string? connection = "use-fixture")
        => new(Apps, new DatabaseGate(connection == "use-fixture" ? db.ConnectionString : connection, _time), _time, NullLogger<InterviewTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<long> ManualAsync(string company = Company, string title = "Platform Engineer")
        => (await Apps.CreateManualAsync(new ManualApplicationInput(company, title, null, "Backend", Today.AddDays(-3), "Posting words."), "test", Ct)).Application.Id;

    private async Task<long> ContactAsync(long app, string name = "Dana Example", string relationship = ContactRelationships.Recruiter)
        => (await Apps.AddContactAsync(app, new ContactInput(name, null, relationship, null, null, null), "test", Ct)).Contact.Id;

    private async Task<long> RoundAsync(long app, DateOnly? on = null, string kind = RoundKinds.Technical, string? prepNotes = null, IReadOnlyList<long>? with = null)
        => (await Apps.AddRoundAsync(app, new RoundInput(on ?? Today.AddDays(2), null, kind, null, null, null, null, prepNotes, null, null, null, null, null, with), "test", Ct))
            .Round.Summary.Id;

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    // ---- the gate ----

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);
        var calls = new List<Func<Task>>
        {
            () => tools.AddRound(1, Company, "2026-12-12", "technical", ct: Ct),
            () => tools.UpdateRound(1, Company, 1, title: "Coding", ct: Ct),
            () => tools.GetRound(1, 1, ct: Ct),
            () => tools.ListRounds(1, Ct),
            () => tools.ListUpcomingRounds(ct: Ct),
            () => tools.AddContact(1, Company, "Dana Example", "recruiter", ct: Ct),
            () => tools.UpdateContact(1, Company, 1, note: "Friendly.", ct: Ct),
            () => tools.RemoveContact(1, Company, 1, Ct),
        };

        foreach (var call in calls)
        {
            Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(call));
        }
    }

    // ---- rounds ----

    [Fact]
    public async Task Add_round_on_an_applied_application_returns_the_status_change()
    {
        var app = await ManualAsync();
        var dana = await ContactAsync(app);

        var result = await Tools().AddRound(
            app, Company, "2026-12-14", "technical", time: "14:30", format: "video", length_minutes: 90, title: "Coding with the platform team",
            prep_notes: "Review the system design.", with: [dana], ct: Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.True(result.Created);
        Assert.Null(result.Message);
        Assert.Equal(new StatusChangeView("applied", "interviewing"), result.StatusChange);
        Assert.Equal("interviewing", result.Application.Status);
        var round = result.Round;
        Assert.Equal(new DateOnly(2026, 12, 14), round.Date);
        Assert.Equal("14:30", round.Time);
        Assert.Equal("technical", round.Kind);
        Assert.Equal("video", round.Format);
        Assert.Equal(90, round.LengthMinutes);
        Assert.Equal("scheduled", round.Status);
        Assert.Equal("Coding with the platform team", round.UntrustedTitle);
        Assert.Equal([new PersonItem(dana, "Dana Example")], round.With);

        var json = JsonSerializer.Serialize(result);
        Assert.Contains("\"status_change\":{\"old_status\":\"applied\",\"new_status\":\"interviewing\"}", json, StringComparison.Ordinal);
        Assert.Contains("\"time\":\"14:30\"", json, StringComparison.Ordinal);
        Assert.Contains("\"untrusted_name\":\"Dana Example\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_round_again_returns_the_same_round_created_false()
    {
        var app = await ManualAsync();
        var first = await Tools().AddRound(app, Company, "2026-12-14", "Hiring Manager", time: "09:00", ct: Ct);

        var again = await Tools().AddRound(app, Company, "2026-12-14", "hiring_manager", time: "09:00", ct: Ct);

        Assert.Equal("hiring_manager", first.Round.Kind);
        Assert.False(again.Created);
        Assert.Equal(first.Round.Id, again.Round.Id);
        Assert.Null(again.StatusChange);
        Assert.Contains("update_round", again.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("status_change", JsonSerializer.Serialize(again), StringComparison.Ordinal);
        Assert.Single(await Apps.RoundsAsync(app, Ct));
    }

    [Fact]
    public async Task Add_round_refuses_bad_dates_times_and_values_with_the_rule()
    {
        var app = await ManualAsync();
        var tools = Tools();

        Assert.Contains("yyyy-MM-dd", await RefusedAsync(() => tools.AddRound(app, Company, "Dec 14", "technical", ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("HH:mm", await RefusedAsync(() => tools.AddRound(app, Company, "2026-12-14", "technical", time: "2 PM", ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("before today", await RefusedAsync(() => tools.AddRound(app, Company, "2026-12-09", "technical", ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("recruiter_screen, hiring_manager", await RefusedAsync(() => tools.AddRound(app, Company, "2026-12-14", "lunch", ct: Ct)), StringComparison.Ordinal);
        Assert.Empty(await Apps.RoundsAsync(app, Ct));

        var done = await tools.AddRound(app, Company, "2026-12-01", "recruiter_screen", status: "done", outcome: "moving_on", read: "Went fine.", ct: Ct);
        Assert.Equal("done", done.Round.Status);
        Assert.Equal("moving_on", done.Round.Outcome);
    }

    [Fact]
    public async Task Round_dates_are_bounded_to_a_year_back_and_180_days_ahead()
    {
        var app = await ManualAsync();
        var tools = Tools();

        Assert.Equal("Date 2027-12-17 is more than 180 days after today (2026-12-10); check the year.",
            await RefusedAsync(() => tools.AddRound(app, Company, "2027-12-17", "technical", ct: Ct)));
        Assert.Equal("Date 2025-12-01 is more than a year before today (2026-12-10).",
            await RefusedAsync(() => tools.AddRound(app, Company, "2025-12-01", "technical", status: "done", ct: Ct)));
        Assert.Equal("Date 2027-06-09 is more than 180 days after today (2026-12-10); check the year.",
            await RefusedAsync(() => tools.AddRound(app, Company, "2027-06-09", "technical", ct: Ct)));
        Assert.Empty(await Apps.RoundsAsync(app, Ct));

        var last = await tools.AddRound(app, Company, "2027-06-08", "technical", ct: Ct);
        Assert.Equal(new DateOnly(2027, 6, 8), last.Round.Date);
        var first = await tools.AddRound(app, Company, "2025-12-10", "panel", status: "done", ct: Ct);
        Assert.Equal(new DateOnly(2025, 12, 10), first.Round.Date);

        Assert.Equal("Date 2025-12-01 is more than a year before today (2026-12-10).",
            await RefusedAsync(() => tools.UpdateRound(app, Company, first.Round.Id, date: "2025-12-01", ct: Ct)));
        Assert.Equal("Date 2027-12-17 is more than 180 days after today (2026-12-10); check the year.",
            await RefusedAsync(() => tools.UpdateRound(app, Company, last.Round.Id, date: "2027-12-17", ct: Ct)));
        Assert.Equal(new DateOnly(2027, 6, 8), (await Apps.GetRoundAsync(app, last.Round.Id, Ct)).Summary.On);
    }

    [Fact]
    public async Task Update_round_changes_given_fields_clears_and_replaces_with()
    {
        var app = await ManualAsync();
        var dana = await ContactAsync(app);
        var sam = await ContactAsync(app, "Sam Sample", ContactRelationships.Interviewer);
        var added = await Tools().AddRound(app, Company, "2026-12-14", "technical", time: "14:30", format: "video", title: "Coding", with: [dana], ct: Ct);

        var result = await Tools().UpdateRound(
            app, Company, added.Round.Id, date: "2026-12-15", status: "done", went_well: "Clear answers.", with: [sam], clear: ["time", "format"], ct: Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.Equal(new DateOnly(2026, 12, 15), result.Round.Date);
        Assert.Null(result.Round.Time);
        Assert.Null(result.Round.Format);
        Assert.Equal("Coding", result.Round.UntrustedTitle);
        Assert.Equal("done", result.Round.Status);
        Assert.Equal([sam], result.Round.With.Select(p => p.Id));
        Assert.Equal("Clear answers.", (await Apps.GetRoundAsync(app, added.Round.Id, Ct)).WentWell);

        var cleared = await Tools().UpdateRound(app, Company, added.Round.Id, with: [], ct: Ct);
        Assert.Empty(cleared.Round.With);

        Assert.Contains("Nothing to update", await RefusedAsync(() => Tools().UpdateRound(app, Company, added.Round.Id, title: " ", ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("time, format, length_minutes", await RefusedAsync(() => Tools().UpdateRound(app, Company, added.Round.Id, clear: ["kind"], ct: Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_round_returns_every_text_in_chunks_with_full_lengths()
    {
        var app = await ManualAsync();
        var prep = string.Concat(Enumerable.Range(0, 20_000).Select(i => (char)('a' + i % 26)));
        var round = await RoundAsync(app, prepNotes: prep);
        await Apps.UpdateRoundAsync(app, round, new RoundUpdate(null, null, null, null, null, null, null, null, "What is a queue?", null, null, null, null, null, []), "test", Ct);

        var first = await Tools().GetRound(app, round, ct: Ct);
        Assert.Equal(TodayText, first.Today);
        Assert.Equal(round, first.Round.Id);
        Assert.Equal(0, first.TextOffset);
        Assert.Equal(20_000, first.PrepNotesLength);
        Assert.Equal(prep[..8000], first.UntrustedPrepNotes);
        Assert.Equal("What is a queue?", first.UntrustedQuestionsAsked);
        Assert.Equal(16, first.QuestionsAskedLength);
        Assert.Equal(0, first.WentWellLength);
        Assert.Null(first.UntrustedWentWell);

        var third = await Tools().GetRound(app, round, text_offset: 16_000, ct: Ct);
        Assert.Equal(prep[16_000..], third.UntrustedPrepNotes);
        Assert.Equal("", third.UntrustedQuestionsAsked);

        Assert.Contains("text_offset", await RefusedAsync(() => Tools().GetRound(app, round, text_offset: 20_001, ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("text_offset", await RefusedAsync(() => Tools().GetRound(app, round, text_offset: -1, ct: Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_rounds_and_upcoming()
    {
        var app = await ManualAsync();
        var other = await ManualAsync("Sample Works", "Data Engineer");
        var soon = await RoundAsync(app, Today.AddDays(1));
        var later = await RoundAsync(app, Today.AddDays(30), RoundKinds.Panel);
        var otherSoon = await RoundAsync(other, Today.AddDays(3));

        var rounds = await Tools().ListRounds(app, Ct);
        Assert.Equal(TodayText, rounds.Today);
        Assert.Equal(app, rounds.ApplicationId);
        Assert.Equal([soon, later], rounds.Rounds.Select(r => r.Id));

        var upcoming = await Tools().ListUpcomingRounds(ct: Ct);
        Assert.Equal(TodayText, upcoming.Today);
        Assert.Equal(new DateOnly(2026, 12, 17), upcoming.Through);
        Assert.Empty(upcoming.Overdue);
        Assert.Equal([soon, otherSoon], upcoming.Upcoming.Select(u => u.Round.Id));
        Assert.Equal("Sample Works", upcoming.Upcoming[1].Company);
        Assert.Equal("Data Engineer", upcoming.Upcoming[1].Title);
        Assert.Equal(other, upcoming.Upcoming[1].ApplicationId);

        var wide = await Tools().ListUpcomingRounds(days: 30, ct: Ct);
        Assert.Equal([soon, otherSoon, later], wide.Upcoming.Select(u => u.Round.Id));

        Assert.Contains("1 to 60", await RefusedAsync(() => Tools().ListUpcomingRounds(days: 0, ct: Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upcoming_lists_overdue_rounds_apart()
    {
        var app = await ManualAsync();
        var round = await RoundAsync(app, Today.AddDays(1));
        var later = new LocalClock(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
        var tools = new InterviewTools(new ApplicationService(db.ConnectionString, later, new ApplicationOptions()),
            new DatabaseGate(db.ConnectionString, later), later, NullLogger<InterviewTools>.Instance);

        var result = await tools.ListUpcomingRounds(ct: Ct);

        Assert.Equal([round], result.Overdue.Select(u => u.Round.Id));
        Assert.Empty(result.Upcoming);
    }

    // ---- contacts ----

    [Fact]
    public async Task Add_contact_and_again_returns_created_false()
    {
        var app = await ManualAsync();

        var first = await Tools().AddContact(app, Company, "Dana Example", "Recruiter", role: "Talent partner", email: "dana@example.test",
            linkedin_url: "https://www.linkedin.com/in/dana-example", note: "Prefers email.", ct: Ct);
        var again = await Tools().AddContact(app, Company, "dana example", "recruiter", ct: Ct);

        Assert.Equal(TodayText, first.Today);
        Assert.True(first.Created);
        Assert.Null(first.Message);
        Assert.Equal(Company, first.Application.Company);
        Assert.Equal("Dana Example", first.Contact.UntrustedName);
        Assert.Equal("recruiter", first.Contact.Relationship);
        Assert.Equal("Talent partner", first.Contact.UntrustedRole);
        Assert.Equal("dana@example.test", first.Contact.Email);
        Assert.Equal("https://www.linkedin.com/in/dana-example", first.Contact.LinkedInUrl);
        Assert.Equal("Prefers email.", first.Contact.UntrustedNote);
        Assert.False(again.Created);
        Assert.Equal(first.Contact.Id, again.Contact.Id);
        Assert.Contains("update_contact", again.Message, StringComparison.Ordinal);

        Assert.Contains("Email", await RefusedAsync(() => Tools().AddContact(app, Company, "Sam Sample", "interviewer", email: "not-an-email", ct: Ct)), StringComparison.Ordinal);
        Assert.Single(await Apps.ContactsAsync(app, Ct));
    }

    [Fact]
    public async Task Update_contact_changes_given_fields_and_clears()
    {
        var app = await ManualAsync();
        var dana = (await Tools().AddContact(app, Company, "Dana Example", "recruiter", role: "Talent partner", note: "Prefers email.", ct: Ct)).Contact.Id;

        var result = await Tools().UpdateContact(app, Company, dana, relationship: "hiring_manager", email: "dana@example.test", role: "", clear: ["note"], ct: Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.Equal("hiring_manager", result.Contact.Relationship);
        Assert.Equal("dana@example.test", result.Contact.Email);
        Assert.Equal("Talent partner", result.Contact.UntrustedRole);
        Assert.Null(result.Contact.UntrustedNote);

        Assert.Contains("Nothing to update", await RefusedAsync(() => Tools().UpdateContact(app, Company, dana, name: " ", ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("role, email, linkedin_url, note", await RefusedAsync(() => Tools().UpdateContact(app, Company, dana, clear: ["name"], ct: Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remove_contact_removes_and_refuses_one_not_on_the_application()
    {
        var app = await ManualAsync();
        var dana = await ContactAsync(app);
        var sam = await ContactAsync(app, "Sam Sample", ContactRelationships.Interviewer);
        await RoundAsync(app, with: [sam]);

        var result = await Tools().RemoveContact(app, Company, dana, Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.True(result.Removed);
        Assert.Equal(dana, result.ContactId);
        Assert.Equal([sam], (await Apps.ContactsAsync(app, Ct)).Select(c => c.Id));

        Assert.False((await Tools().RemoveContact(app, Company, dana, Ct)).Removed);
        Assert.Equal($"Contact 999999 is not on application {app}.", await RefusedAsync(() => Tools().RemoveContact(app, Company, 999999, Ct)));
        Assert.Contains("stay on the record", await RefusedAsync(() => Tools().RemoveContact(app, Company, sam, Ct)), StringComparison.Ordinal);
    }

    // ---- guarding ----

    [Fact]
    public async Task Writes_do_not_render_the_prep_document()
    {
        var app = await ManualAsync();
        // Markdig refuses input nested this deep (the page falls back to plain text); writes must not render it at all.
        var unrenderable = new string('>', 5000) + " x";
        await Apps.SetPrepAsync(app, unrenderable, "test", Ct);

        var contact = await Tools().AddContact(app, Company, "Dana Example", "recruiter", ct: Ct);
        var round = await Tools().AddRound(app, Company, "2026-12-14", "technical", with: [contact.Contact.Id], ct: Ct);
        var updated = await Tools().UpdateRound(app, Company, round.Round.Id, title: "Coding", ct: Ct);

        Assert.True(contact.Created);
        Assert.True(round.Created);
        Assert.Equal("interviewing", round.Application.Status);
        Assert.Equal("Coding", updated.Round.UntrustedTitle);
        Assert.Equal(unrenderable.Length, (await Apps.GetAsync(app, Ct)).PrepLength);
    }

    [Fact]
    public async Task Writes_refused_when_company_does_not_match_id()
    {
        var app = await ManualAsync();
        var dana = await ContactAsync(app);
        var round = await RoundAsync(app);
        var tools = Tools();
        var calls = new List<Func<Task>>
        {
            () => tools.AddRound(app, "Sample Works", "2026-12-20", "panel", ct: Ct),
            () => tools.UpdateRound(app, "Sample Works", round, title: "Changed", ct: Ct),
            () => tools.AddContact(app, "Sample Works", "Sam Sample", "interviewer", ct: Ct),
            () => tools.UpdateContact(app, "Sample Works", dana, note: "Changed", ct: Ct),
            () => tools.RemoveContact(app, "Sample Works", dana, Ct),
        };

        foreach (var call in calls)
        {
            var message = await RefusedAsync(call);
            Assert.Contains(Company, message, StringComparison.Ordinal);
            Assert.Contains("find_applications", message, StringComparison.Ordinal);
        }

        Assert.Single(await Apps.RoundsAsync(app, Ct));
        Assert.Null((await Apps.GetRoundAsync(app, round, Ct)).Summary.Title);
        var contacts = await Apps.ContactsAsync(app, Ct);
        Assert.Equal([dana], contacts.Select(c => c.Id));
        Assert.Null(contacts[0].Note);
    }

    [Fact]
    public async Task A_child_of_another_application_is_refused()
    {
        var app = await ManualAsync();
        var other = await ManualAsync("Sample Works", "Data Engineer");
        var theirContact = await ContactAsync(other);
        var theirRound = await RoundAsync(other);
        var tools = Tools();

        Assert.Equal($"Round {theirRound} is not on application {app}.",
            await RefusedAsync(() => tools.UpdateRound(app, Company, theirRound, title: "Changed", ct: Ct)));
        Assert.Equal($"Round {theirRound} is not on application {app}.", await RefusedAsync(() => tools.GetRound(app, theirRound, ct: Ct)));
        Assert.Equal($"Contact {theirContact} is not on application {app}.",
            await RefusedAsync(() => tools.UpdateContact(app, Company, theirContact, note: "Changed", ct: Ct)));
        Assert.Equal($"Contact {theirContact} is not on application {app}.", await RefusedAsync(() => tools.RemoveContact(app, Company, theirContact, Ct)));
        Assert.Equal($"Contact {theirContact} is not on application {app}.",
            await RefusedAsync(() => tools.AddRound(app, Company, "2026-12-20", "panel", with: [theirContact], ct: Ct)));

        Assert.Empty(await Apps.RoundsAsync(app, Ct));
        Assert.Single(await Apps.ContactsAsync(other, Ct));
    }

    private sealed class LocalClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
