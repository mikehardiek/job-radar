using System.Text.Json;
using JobRadar.App.Applications;
using JobRadar.Data.Entities;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NormalizeText = JobRadar.Core.Text.Normalize;

namespace JobRadar.Tests.Mcp;

/// <summary>The tools over this class's own fixture database, cleaned before each test; the clock reads Thursday 2026-12-10.</summary>
[Trait("Category", "Integration")]
public sealed class TrackerToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private static readonly DateOnly Today = new(2026, 12, 10);
    private const string TodayText = "2026-12-10 (Thursday)";
    private const string PostingText = "Plain posting text about building things.";
    private const string RetryMessage =
        "An open row with this title and date already exists; nothing was saved. Use add_note, set_posting_text or update_details "
        + "to add details to it, or change the title for a different role.";
    private const string ValidStatuses = "lead, applied, interviewing, offer, rejected, no_response, job_filled, withdrawn";

    private readonly UtcClock _time = new(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApplicationService Apps => new(db.ConnectionString, _time, new ApplicationOptions());

    private TrackerTools Tools(string? connection = "use-fixture")
        => new(Apps, new DatabaseGate(connection == "use-fixture" ? db.ConnectionString : connection, _time), _time, NullLogger<TrackerTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        await using var context = db.NewContext();
        // Raw SQL, not the filtered sets: removed rows and the copies they hold are cleaned too.
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<ApplicationSummary> ManualAsync(string company = "Invented Labs", string title = "Platform Engineer", string text = PostingText)
        => (await Apps.CreateManualAsync(new ManualApplicationInput(company, title, null, "Backend", Today.AddDays(-3), text), "test", Ct)).Application;

    private async Task<long> SeedImportAsync(string company, string title, string? notes, ApplicationStatus status = ApplicationStatus.Applied)
    {
        await using var context = db.NewContext();
        var row = new ApplicationRow
        {
            Company = company, CompanyNorm = NormalizeText.Company(company), Title = title, TitleNorm = NormalizeText.Title(title),
            Status = status, AppliedOn = Today.AddDays(-10), StatusChangedOn = Today.AddDays(-10), Notes = notes, Source = "tracker-import",
        };
        context.Applications.Add(row);
        await context.SaveChangesAsync(Ct);
        return row.Id;
    }

    private async Task<int> ApplicationCountAsync()
    {
        await using var context = db.NewContext();
        return await context.Applications.CountAsync(Ct);
    }

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    // ---- the gate ----

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);
        var calls = new List<Func<Task>>
        {
            () => tools.ListApplications(null, Ct),
            () => tools.FindApplications("invented", Ct),
            () => tools.GetApplication(1, ct: Ct),
            () => tools.AddLead("Invented Labs", "Platform Engineer", ct: Ct),
            () => tools.AddApplication("Invented Labs", "Platform Engineer", ct: Ct),
            () => tools.SetStatus(1, "Invented Labs", "applied", ct: Ct),
            () => tools.UpdateDetails(1, "Invented Labs", comp: "150k", ct: Ct),
            () => tools.AddNote(1, "Invented Labs", "Called.", ct: Ct),
            () => tools.CorrectApplication(1, "Invented Labs", new_title: "Engineer", ct: Ct),
            () => tools.SetPostingText(1, "Invented Labs", "Text.", Ct),
        };

        foreach (var call in calls)
        {
            Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(call));
        }
    }

    // ---- reading ----

    [Fact]
    public async Task List_defaults_to_in_motion_and_pending_without_text_fields()
    {
        var applied = await ManualAsync();
        var lead = (await Apps.CreateLeadAsync(new LeadInput("Sample Works", "Data Engineer", null, Today, "Lead posting words.", "Recruiter at Example Agency"), "test", Ct)).Application;
        var done = await ManualAsync("Other Works", "Site Engineer");
        await Apps.SetStatusAsync(done.Id, ApplicationStatus.Rejected, Today, "test", Ct);
        await Apps.AddNoteOnceAsync(applied.Id, Today, "Secret note words.", "test", Ct);

        var result = await Tools().ListApplications(null, Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.Equal([lead.Id], result.InMotion!.Select(a => a.Id));
        Assert.Equal("lead", result.InMotion![0].Status);
        Assert.Equal([applied.Id], result.Pending!.Select(a => a.Id));
        Assert.Equal(Today.AddDays(-3).AddDays(21), result.Pending![0].DeadOn);
        Assert.Null(result.Concluded);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("posting", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secret note", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Recruiter at", json, StringComparison.Ordinal);

        var concluded = await Tools().ListApplications("Concluded", Ct);
        Assert.Null(concluded.InMotion);
        Assert.Null(concluded.Pending);
        Assert.Equal([done.Id], concluded.Concluded!.Select(a => a.Id));

        var e = await RefusedAsync(() => Tools().ListApplications("archived", Ct));
        Assert.Contains("in_motion, pending, concluded", e, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Find_returns_total_and_no_text_fields()
    {
        for (var i = 0; i < 21; i++)
        {
            await SeedImportAsync("Invented Labs", $"Engineer {i}", "Earlier secret words.");
        }
        await SeedImportAsync("Sample Works", "Engineer", null);

        var result = await Tools().FindApplications("invented", Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.Equal(20, result.Applications.Count);
        Assert.Equal(21, result.Total);
        Assert.All(result.Applications, a => Assert.Equal("Invented Labs", a.Company));
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(result), StringComparison.Ordinal);

        Assert.Contains("letters or digits", await RefusedAsync(() => Tools().FindApplications(" - ", Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_omits_posting_unless_asked()
    {
        var app = await ManualAsync();

        var plain = await Tools().GetApplication(app.Id, ct: Ct);
        Assert.Equal(TodayText, plain.Today);
        Assert.Equal("Invented Labs", plain.Application.Company);
        Assert.Equal("Backend", plain.ResumeVariant);
        Assert.Null(plain.UntrustedPostingText);
        Assert.Equal(PostingText.Length, plain.PostingLength);
        Assert.DoesNotContain(PostingText, JsonSerializer.Serialize(plain), StringComparison.Ordinal);

        var asked = await Tools().GetApplication(app.Id, include_posting: true, ct: Ct);
        Assert.Equal(PostingText, asked.UntrustedPostingText);
        Assert.Equal(0, asked.PostingOffset);
    }

    [Fact]
    public async Task Get_posting_offset_and_length()
    {
        var text = string.Concat(Enumerable.Range(0, 10_000).Select(i => (char)('a' + i % 26)));
        var app = await ManualAsync(text: text);
        var stored = (await Apps.GetAsync(app.Id, Ct)).Posting!.DescriptionText;

        var first = await Tools().GetApplication(app.Id, include_posting: true, ct: Ct);
        Assert.Equal(stored.Length, first.PostingLength);
        Assert.Equal(stored[..4000], first.UntrustedPostingText);

        var last = await Tools().GetApplication(app.Id, include_posting: true, posting_offset: 8000, ct: Ct);
        Assert.Equal(8000, last.PostingOffset);
        Assert.Equal(stored[8000..], last.UntrustedPostingText);

        Assert.Contains("posting_offset", await RefusedAsync(() => Tools().GetApplication(app.Id, include_posting: true, posting_offset: -1, ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("posting_offset", await RefusedAsync(() => Tools().GetApplication(app.Id, include_posting: true, posting_offset: stored.Length + 1, ct: Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_includes_contacts_round_summaries_and_prep_length()
    {
        var app = await ManualAsync();
        var plain = await Tools().GetApplication(app.Id, ct: Ct);
        Assert.Empty(plain.Contacts);
        Assert.Empty(plain.Rounds);
        Assert.Equal(0, plain.PrepLength);

        var (dana, _) = await Apps.AddContactAsync(app.Id, new ContactInput("Dana Example", "Talent partner", ContactRelationships.Recruiter, null, null, null), "test", Ct);
        await Apps.AddRoundAsync(app.Id, new RoundInput(
            Today.AddDays(2), new TimeOnly(9, 30), RoundKinds.RecruiterScreen, RoundFormats.Phone, 30, null, "Intro call", "Long prep words.", null, null, null, null, null,
            [dana.Id]), "test", Ct);
        await Apps.SetPrepAsync(app.Id, "# Prep notes", "test", Ct);

        var result = await Tools().GetApplication(app.Id, ct: Ct);

        var contact = Assert.Single(result.Contacts);
        Assert.Equal("Dana Example", contact.UntrustedName);
        Assert.Equal("Talent partner", contact.UntrustedRole);
        var round = Assert.Single(result.Rounds);
        Assert.Equal(Today.AddDays(2), round.Date);
        Assert.Equal("09:30", round.Time);
        Assert.Equal("recruiter_screen", round.Kind);
        Assert.Equal("Intro call", round.UntrustedTitle);
        Assert.Equal([dana.Id], round.With.Select(p => p.Id));
        Assert.Equal("# Prep notes".Length, result.PrepLength);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("Long prep words.", json, StringComparison.Ordinal);
        Assert.DoesNotContain("# Prep notes", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_caps_long_notes()
    {
        var app = await ManualAsync();
        var longText = new string('n', 2500);
        await Apps.AddNoteOnceAsync(app.Id, Today.AddDays(-1), longText, "test", Ct);
        await Apps.AddNoteOnceAsync(app.Id, Today, "Short note.", "test", Ct);

        var result = await Tools().GetApplication(app.Id, ct: Ct);

        Assert.Equal(2, result.Notes.Count);
        Assert.Equal("Short note.", result.Notes[0].Text);
        Assert.False(result.Notes[0].Truncated);
        Assert.Equal(Today, result.Notes[0].On);
        Assert.Equal(longText[..2000], result.Notes[1].Text);
        Assert.True(result.Notes[1].Truncated);
    }

    [Fact]
    public async Task Get_includes_earlier_notes()
    {
        var id = await SeedImportAsync("Invented Labs", "Platform Engineer", "Spoke with the hiring manager.");

        var result = await Tools().GetApplication(id, include_posting: true, ct: Ct);

        Assert.Equal("Spoke with the hiring manager.", result.EarlierNotes);
        Assert.False(result.EarlierNotesTruncated);
        Assert.Equal(0, result.PostingLength);
        Assert.Equal("", result.UntrustedPostingText);
    }

    [Fact]
    public async Task Get_caps_long_earlier_notes()
    {
        var legacy = new string('e', 2600);
        var id = await SeedImportAsync("Invented Labs", "Platform Engineer", legacy);

        var result = await Tools().GetApplication(id, ct: Ct);

        Assert.Equal(legacy[..2000], result.EarlierNotes);
        Assert.True(result.EarlierNotesTruncated);
    }

    [Fact]
    public async Task Get_cuts_never_split_a_surrogate_pair()
    {
        const string Emoji = "\uD83D\uDE00";
        var posting = new string('a', 3999) + Emoji + new string('b', 100);
        var app = await ManualAsync(text: posting);
        await Apps.AddNoteOnceAsync(app.Id, Today, new string('n', 1999) + Emoji + new string('m', 100), "test", Ct);

        var first = await Tools().GetApplication(app.Id, include_posting: true, ct: Ct);
        Assert.Equal(new string('a', 3999), first.UntrustedPostingText);
        Assert.Equal(new string('n', 1999), first.Notes[0].Text);
        Assert.True(first.Notes[0].Truncated);

        var next = await Tools().GetApplication(app.Id, include_posting: true, posting_offset: 3999, ct: Ct);
        Assert.Equal(Emoji + new string('b', 100), next.UntrustedPostingText);
    }

    // ---- adding ----

    [Fact]
    public async Task Add_lead_with_open_rows_at_company_returns_them_and_creates_nothing()
    {
        var open = await ManualAsync();

        var result = await Tools().AddLead("Invented Labs, Inc.", "Data Engineer", ct: Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.False(result.Created);
        Assert.Null(result.Application);
        Assert.Equal([open.Id], result.Existing!.Select(a => a.Id));
        Assert.Contains("confirm_new", result.Message, StringComparison.Ordinal);
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_lead_with_confirm_new_creates()
    {
        await ManualAsync();

        var result = await Tools().AddLead("Invented Labs", "Data Engineer", contacted_on: "2026-12-08", recruiter_details: "Recruiter at Example Agency", confirm_new: true, ct: Ct);

        Assert.True(result.Created);
        Assert.Null(result.Existing);
        Assert.Equal("lead", result.Application!.Status);
        Assert.Equal(new DateOnly(2026, 12, 8), result.Application.StatusChangedOn);
        Assert.Null(result.Application.AppliedOn);
        Assert.Equal(2, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_lead_retry_reports_created_false()
    {
        var first = await Tools().AddLead("Invented Labs", "Data Engineer", posting_text: "Lead text.", ct: Ct);
        Assert.True(first.Created);
        Assert.Equal(Today, first.Application!.StatusChangedOn);

        var retry = await Tools().AddLead("Invented Labs", "Data Engineer", posting_text: "Lead text.", confirm_new: true, ct: Ct);

        Assert.False(retry.Created);
        Assert.Equal(first.Application.Id, retry.Application!.Id);
        Assert.Equal(RetryMessage, retry.Message);
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_lead_plain_retry_returns_created_false()
    {
        var first = await Tools().AddLead("Invented Labs", "Data Engineer", contacted_on: "2026-12-08", ct: Ct);
        Assert.True(first.Created);

        var retry = await Tools().AddLead("Invented Labs, Inc.", "data engineer", contacted_on: "2026-12-08", ct: Ct);

        Assert.False(retry.Created);
        Assert.Equal(first.Application!.Id, retry.Application!.Id);
        Assert.Null(retry.Existing);
        Assert.Equal(RetryMessage, retry.Message);
        Assert.Equal(1, await ApplicationCountAsync());

        var otherDay = await Tools().AddLead("Invented Labs", "Data Engineer", contacted_on: "2026-12-09", ct: Ct);
        Assert.Null(otherDay.Application);
        Assert.Equal([first.Application.Id], otherDay.Existing!.Select(a => a.Id));
    }

    [Fact]
    public async Task Add_lead_retry_with_new_details_returns_open_rows_to_ask()
    {
        var first = await Tools().AddLead("Invented Labs", "Data Engineer", ct: Ct);

        var withText = await Tools().AddLead("Invented Labs", "Data Engineer", posting_text: "Lead text.", ct: Ct);
        var withDetails = await Tools().AddLead("Invented Labs", "Data Engineer", recruiter_details: "Pat Doe, Example Staffing", ct: Ct);

        foreach (var result in new[] { withText, withDetails })
        {
            Assert.False(result.Created);
            Assert.Null(result.Application);
            Assert.Equal([first.Application!.Id], result.Existing!.Select(a => a.Id));
            Assert.Contains("set_posting_text", result.Message, StringComparison.Ordinal);
            Assert.Contains("confirm_new", result.Message, StringComparison.Ordinal);
        }

        Assert.Equal(1, await ApplicationCountAsync());
        Assert.Equal(0, (await Apps.GetAsync(first.Application!.Id, Ct)).Posting!.DescriptionText.Length);
    }

    [Fact]
    public async Task Add_lead_retry_with_the_same_details_is_a_plain_retry()
    {
        var first = await Tools().AddLead("Invented Labs", "Data Engineer", posting_text: "Lead text.", recruiter_details: "Pat Doe, Example Staffing", ct: Ct);

        var retry = await Tools().AddLead("Invented Labs", "Data Engineer", posting_text: "Lead text.", recruiter_details: "Pat Doe, Example Staffing", ct: Ct);
        var bare = await Tools().AddLead("Invented Labs", "Data Engineer", ct: Ct);

        Assert.Equal(first.Application!.Id, retry.Application!.Id);
        Assert.Equal(RetryMessage, retry.Message);
        Assert.Equal(first.Application.Id, bare.Application!.Id);
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Second_same_day_lead_with_other_recruiter_is_created_after_confirm()
    {
        var first = await Tools().AddLead("Invented Labs", "Data Engineer", recruiter_details: "Pat Doe, Example Staffing", ct: Ct);

        var ask = await Tools().AddLead("Invented Labs", "Data Engineer", recruiter_details: "Sam Roe, Sample Talent", ct: Ct);
        Assert.Equal([first.Application!.Id], ask.Existing!.Select(a => a.Id));

        var second = await Tools().AddLead("Invented Labs", "Data Engineer", recruiter_details: "Sam Roe, Sample Talent", confirm_new: true, ct: Ct);

        Assert.True(second.Created);
        Assert.Null(second.Message);
        Assert.NotEqual(first.Application.Id, second.Application!.Id);
        Assert.Equal(2, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_application_retry_with_other_variant_or_text_returns_open_rows_to_ask()
    {
        var first = await Tools().AddApplication("Invented Labs", "Data Engineer", posting_text: PostingText, resume_variant: "Backend", ct: Ct);

        var same = await Tools().AddApplication("Invented Labs", "Data Engineer", posting_text: PostingText, resume_variant: "Backend", ct: Ct);
        var otherVariant = await Tools().AddApplication("Invented Labs", "Data Engineer", posting_text: PostingText, resume_variant: "AI", ct: Ct);
        var otherText = await Tools().AddApplication("Invented Labs", "Data Engineer", posting_text: "Other posting words.", ct: Ct);

        Assert.Equal(first.Application!.Id, same.Application!.Id);
        Assert.Equal(RetryMessage, same.Message);
        Assert.Null(otherVariant.Application);
        Assert.Equal([first.Application.Id], otherVariant.Existing!.Select(a => a.Id));
        Assert.Null(otherText.Application);
        Assert.Equal([first.Application.Id], otherText.Existing!.Select(a => a.Id));
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_validates_names_before_the_open_rows_check()
    {
        await ManualAsync();

        Assert.Equal("Title is required.", await RefusedAsync(() => Tools().AddLead("Invented Labs", "  ", ct: Ct)));
        Assert.Equal("Title is required.", await RefusedAsync(() => Tools().AddApplication("Invented Labs", "", ct: Ct)));
        Assert.Equal("Company is required.", await RefusedAsync(() => Tools().AddLead(" ", "Data Engineer", ct: Ct)));
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_application_with_open_rows_at_company_returns_them_and_creates_nothing()
    {
        var open = (await Apps.CreateLeadAsync(new LeadInput("Café Corp, Inc.", "Data Engineer", null, Today, null, null), "test", Ct)).Application;

        var result = await Tools().AddApplication("cafe corp", "Platform Engineer", posting_text: PostingText, ct: Ct);

        Assert.False(result.Created);
        Assert.Equal([open.Id], result.Existing!.Select(a => a.Id));
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_application_with_confirm_new_creates()
    {
        await ManualAsync();

        var result = await Tools().AddApplication("Invented Labs", "Data Engineer", applied_on: "2026-12-09", resume_variant: "AI", posting_text: PostingText, confirm_new: true, ct: Ct);

        Assert.True(result.Created);
        Assert.Equal("applied", result.Application!.Status);
        Assert.Equal(new DateOnly(2026, 12, 9), result.Application.AppliedOn);
        Assert.Equal(2, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_application_retry_reports_created_false()
    {
        var first = await Tools().AddApplication("Invented Labs", "Data Engineer", posting_text: PostingText, ct: Ct);
        Assert.True(first.Created);
        Assert.Equal(Today, first.Application!.AppliedOn);

        var retry = await Tools().AddApplication("Invented Labs", "Data Engineer", posting_text: PostingText, confirm_new: true, ct: Ct);

        Assert.False(retry.Created);
        Assert.Equal(first.Application.Id, retry.Application!.Id);
        Assert.Equal(RetryMessage, retry.Message);
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_application_plain_retry_returns_created_false()
    {
        var first = await Tools().AddApplication("Invented Labs", "Data Engineer", applied_on: "2026-12-08", posting_text: PostingText, ct: Ct);
        Assert.True(first.Created);

        var retry = await Tools().AddApplication("Invented Labs", "Data Engineer", applied_on: "2026-12-08", posting_text: PostingText, ct: Ct);

        Assert.False(retry.Created);
        Assert.Equal(first.Application!.Id, retry.Application!.Id);
        Assert.Null(retry.Existing);
        Assert.Equal(RetryMessage, retry.Message);
        Assert.Equal(1, await ApplicationCountAsync());
    }

    [Fact]
    public async Task Add_application_allows_empty_posting_text()
    {
        var result = await Tools().AddApplication("Invented Labs", "Data Engineer", posting_text: "", ct: Ct);

        Assert.True(result.Created);
        Assert.Equal(0, (await Tools().GetApplication(result.Application!.Id, ct: Ct)).PostingLength);
    }

    // ---- guarding ----

    [Fact]
    public async Task Write_refused_when_company_does_not_match_id()
    {
        var app = await ManualAsync(text: "");
        var tools = Tools();
        var calls = new List<Func<Task>>
        {
            () => tools.SetStatus(app.Id, "Sample Works", "interviewing", ct: Ct),
            () => tools.UpdateDetails(app.Id, "Sample Works", comp: "150k", ct: Ct),
            () => tools.AddNote(app.Id, "Sample Works", "Called.", ct: Ct),
            () => tools.CorrectApplication(app.Id, "Sample Works", new_title: "Engineer", ct: Ct),
            () => tools.SetPostingText(app.Id, "Sample Works", "Text.", Ct),
            () => tools.SetStatus(app.Id, "", "interviewing", ct: Ct),
        };

        foreach (var call in calls)
        {
            var message = await RefusedAsync(call);
            Assert.Contains("Invented Labs", message, StringComparison.Ordinal);
            Assert.Contains("find_applications", message, StringComparison.Ordinal);
        }

        var after = await Apps.GetAsync(app.Id, Ct);
        Assert.Equal(ApplicationStatus.Applied, after.Summary.Status);
        Assert.Null(after.Summary.Comp);
        Assert.Equal("Platform Engineer", after.Summary.Title);
        Assert.Empty(after.NoteList);
        Assert.Equal("", after.Posting!.DescriptionText);
    }

    [Fact]
    public async Task Company_guard_compares_normalized()
    {
        var app = await ManualAsync("Café Corp, Inc.");

        var result = await Tools().AddNote(app.Id, "cafe corp", "Called the recruiter.", ct: Ct);

        Assert.True(result.Created);
        Assert.Equal("Café Corp, Inc.", result.Application.Company);
    }

    // ---- status ----

    [Fact]
    public async Task Set_status_accepts_variants_and_refuses_unknown_with_valid_list()
    {
        var app = await ManualAsync();
        var tools = Tools();

        Assert.Equal("interviewing", (await tools.SetStatus(app.Id, "Invented Labs", "Interviewing", ct: Ct)).NewStatus);
        Assert.Equal("no_response", (await tools.SetStatus(app.Id, "Invented Labs", "No Response", ct: Ct)).NewStatus);
        Assert.Equal("job_filled", (await tools.SetStatus(app.Id, "Invented Labs", "job-filled", ct: Ct)).NewStatus);
        Assert.Equal("no_response", (await tools.SetStatus(app.Id, "Invented Labs", "no-response", ct: Ct)).NewStatus);

        var message = await RefusedAsync(() => tools.SetStatus(app.Id, "Invented Labs", "ghosted", ct: Ct));
        Assert.Contains(ValidStatuses, message, StringComparison.Ordinal);
        Assert.Contains("ghosted", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Set_status_reports_old_new_changed()
    {
        var app = await ManualAsync();

        var moved = await Tools().SetStatus(app.Id, "Invented Labs", "interviewing", date: "2026-12-08", ct: Ct);
        Assert.Equal(TodayText, moved.Today);
        Assert.Equal("applied", moved.OldStatus);
        Assert.Equal("interviewing", moved.NewStatus);
        Assert.True(moved.Changed);
        Assert.Equal("interviewing", moved.Application.Status);
        Assert.Equal(new DateOnly(2026, 12, 8), moved.Application.StatusChangedOn);
        Assert.Equal("Platform Engineer", moved.Application.Title);

        var again = await Tools().SetStatus(app.Id, "Invented Labs", "interviewing", ct: Ct);
        Assert.Equal("interviewing", again.OldStatus);
        Assert.False(again.Changed);

        Assert.Contains("after today", await RefusedAsync(() => Tools().SetStatus(app.Id, "Invented Labs", "offer", date: "2026-12-11", ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("yyyy-MM-dd", await RefusedAsync(() => Tools().SetStatus(app.Id, "Invented Labs", "offer", date: "12/09/2026", ct: Ct)), StringComparison.Ordinal);
    }

    // ---- details ----

    [Fact]
    public async Task Update_details_blank_strings_leave_fields()
    {
        var app = await ManualAsync();
        await Tools().UpdateDetails(app.Id, "Invented Labs", comp: "150k", where_it_stands: "Waiting on the screen", ct: Ct);

        var result = await Tools().UpdateDetails(app.Id, "Invented Labs", where_it_stands: "", comp: "  ", next_step: "Call on Friday", resume_variant: null, ct: Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.Equal("150k", result.Before.Comp);
        Assert.Null(result.Before.NextStep);
        Assert.Equal("150k", result.After.Comp);
        Assert.Equal("Waiting on the screen", result.After.WhereItStands);
        Assert.Equal("Call on Friday", result.After.NextStep);
        Assert.Equal("Backend", result.After.ResumeVariant);
        Assert.Equal("Call on Friday", result.Application.NextStep);
    }

    [Fact]
    public async Task Update_details_clear_list_empties()
    {
        var app = await ManualAsync();
        await Tools().UpdateDetails(app.Id, "Invented Labs", comp: "150k", next_step: "Call", ct: Ct);

        var result = await Tools().UpdateDetails(app.Id, "Invented Labs", clear: ["comp", "next_step", "resumeVariant"], ct: Ct);

        Assert.Equal("150k", result.Before.Comp);
        Assert.Null(result.After.Comp);
        Assert.Null(result.After.NextStep);
        Assert.Null(result.After.ResumeVariant);

        var e = await RefusedAsync(() => Tools().UpdateDetails(app.Id, "Invented Labs", clear: ["salary"], ct: Ct));
        Assert.Contains("where_it_stands, comp, next_step, resume_variant", e, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_details_with_nothing_given_is_refused()
    {
        var app = await ManualAsync();

        Assert.Contains("Nothing to update", await RefusedAsync(() => Tools().UpdateDetails(app.Id, "Invented Labs", ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("Nothing to update",
            await RefusedAsync(() => Tools().UpdateDetails(app.Id, "Invented Labs", where_it_stands: " ", comp: "", clear: [], ct: Ct)), StringComparison.Ordinal);
    }

    // ---- notes ----

    [Fact]
    public async Task Add_note_twice_reports_created_false()
    {
        var app = await ManualAsync();

        var first = await Tools().AddNote(app.Id, "Invented Labs", "Phone screen booked.", date: "2026-12-09", ct: Ct);
        var second = await Tools().AddNote(app.Id, "Invented Labs", "Phone screen booked.", date: "2026-12-09", ct: Ct);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.NoteId, second.NoteId);
        Assert.Equal(new DateOnly(2026, 12, 9), second.On);
        Assert.Single((await Apps.GetAsync(app.Id, Ct)).NoteList);
    }

    // ---- corrections ----

    [Fact]
    public async Task Correct_application_returns_before_and_after()
    {
        var app = await ManualAsync();

        var result = await Tools().CorrectApplication(app.Id, "Invented Labs", new_company: " ", new_title: "Senior Platform Engineer", applied_on: "", ct: Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.Equal("Platform Engineer", result.Before.Title);
        Assert.Equal("Senior Platform Engineer", result.After.Title);
        Assert.Equal("Invented Labs", result.After.Company);
        Assert.Equal(Today.AddDays(-3), result.After.AppliedOn);

        var dated = await Tools().CorrectApplication(app.Id, "Invented Labs", new_company: "Invented Labs Group", applied_on: "2026-12-05", ct: Ct);
        Assert.Equal("Invented Labs Group", dated.After.Company);
        Assert.Equal(new DateOnly(2026, 12, 5), dated.After.AppliedOn);

        Assert.Contains("new_company", await RefusedAsync(() => Tools().CorrectApplication(app.Id, "Invented Labs Group", ct: Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Correct_can_clear_the_applied_date()
    {
        var app = await ManualAsync();

        Assert.Equal("Only a lead has no applied date; set the status to lead first.",
            await RefusedAsync(() => Tools().CorrectApplication(app.Id, "Invented Labs", clear_applied_on: true, ct: Ct)));
        Assert.Equal("Give applied_on or clear_applied_on, not both.",
            await RefusedAsync(() => Tools().CorrectApplication(app.Id, "Invented Labs", applied_on: "2026-12-05", clear_applied_on: true, ct: Ct)));

        await Apps.SetStatusAsync(app.Id, ApplicationStatus.Lead, Today, "test", Ct);
        var cleared = await Tools().CorrectApplication(app.Id, "Invented Labs", clear_applied_on: true, ct: Ct);

        Assert.Equal(Today.AddDays(-3), cleared.Before.AppliedOn);
        Assert.Null(cleared.After.AppliedOn);
        Assert.Null((await Apps.SummaryAsync(app.Id, Ct)).AppliedOn);
    }

    [Fact]
    public async Task Set_posting_text_refusal_message_reaches_client()
    {
        var withText = await ManualAsync();
        Assert.Equal("The application already has posting text.",
            await RefusedAsync(() => Tools().SetPostingText(withText.Id, "Invented Labs", "Other words.", Ct)));

        var empty = await ManualAsync("Sample Works", text: "");
        var result = await Tools().SetPostingText(empty.Id, "Sample Works", "New posting words.", Ct);
        Assert.Equal("New posting words.".Length, result.PostingLength);
        Assert.Equal("Sample Works", result.Application.Company);
    }

    // ---- messages from the service ----

    [Fact]
    public async Task Over_long_company_message_reaches_client()
    {
        var company = new string('x', 501);
        Assert.Equal("Company is longer than 200 characters.", await RefusedAsync(() => Tools().AddLead(company, "Data Engineer", ct: Ct)));

        var app = await ManualAsync();
        Assert.Equal("Company is longer than 200 characters.",
            await RefusedAsync(() => Tools().CorrectApplication(app.Id, "Invented Labs", new_company: company, ct: Ct)));
    }

    [Fact]
    public async Task Blank_title_message_reaches_client()
        => Assert.Equal("Title is required.", await RefusedAsync(() => Tools().AddApplication("Invented Labs", "   ", ct: Ct)));

    [Fact]
    public async Task Unknown_id_message_reaches_client()
    {
        Assert.Equal("Application 999999 does not exist.", await RefusedAsync(() => Tools().SetStatus(999999, "Invented Labs", "offer", ct: Ct)));
        Assert.Equal("Application 999999 does not exist.", await RefusedAsync(() => Tools().GetApplication(999999, ct: Ct)));
    }

    private sealed class UtcClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}

/// <summary>The tools as the SDK registers them in the host: names, hints and parameter names.</summary>
public sealed class TrackerToolsRegistrationTests : IDisposable
{
    private readonly string _appDir = Path.Combine(Path.GetTempPath(), $"jr-mcp-tools-{Guid.NewGuid():N}");

    public TrackerToolsRegistrationTests() => Directory.CreateDirectory(Path.Combine(_appDir, "mcp"));

    public void Dispose() => Directory.Delete(_appDir, recursive: true);

    /// <summary>Tools that are destructive; Tasks 6 and 7 extend these.</summary>
    internal static readonly string[] DestructiveTools =
    [
        "set_status", "update_details", "correct_application", "set_prep_document", "restore_prep_document", "update_answer", "update_contact",
        "update_round", "update_note", "delete_application", "unlink_job", "remove_note", "remove_answer", "remove_contact", "remove_file",
    ];

    /// <summary>Writes that are idempotent (every read is too).</summary>
    internal static readonly string[] IdempotentWrites =
    [
        "mark_applied", "add_answers", "attach_file", "attach_text", "set_status", "set_posting_text", "set_prep_document", "update_details",
        "update_round", "update_contact", "update_answer", "update_note", "remove_note", "remove_answer", "remove_contact", "remove_file",
        "delete_application", "restore_removed", "link_job", "unlink_job", "reorder_answers", "correct_application",
    ];

    /// <summary>Tools that read only.</summary>
    internal static readonly string[] ReadTools =
    [
        "list_applications", "find_applications", "get_application", "list_inbox", "list_shortlist", "get_job", "get_round", "list_rounds",
        "list_upcoming_rounds", "get_prep_document", "list_answers", "get_answer", "find_files", "list_files", "list_removed", "list_changes",
        "get_change", "run_status",
    ];

    /// <summary>Tools that reach outside the database and files (only start_run).</summary>
    internal static readonly string[] OpenWorldTools = ["start_run"];

    internal static string TitleOf(string name) => char.ToUpperInvariant(name[0]) + name[1..].Replace('_', ' ');

    [Fact]
    public void Tools_have_exact_hints_and_titles()
    {
        using var host = JobRadar.Mcp.Program.Build(["--no-user-config"], Path.Combine(_appDir, "mcp"));
        var tools = host.Services.GetServices<McpServerTool>().ToDictionary(t => t.ProtocolTool.Name, t => t.ProtocolTool);

        Assert.Equal(
            ["add_answers", "add_application", "add_contact", "add_lead", "add_note", "add_round", "append_prep_document", "attach_file",
             "attach_text", "correct_application", "delete_application", "find_applications", "find_files", "get_answer", "get_application",
             "get_change", "get_job", "get_prep_document", "get_round", "link_job", "list_answers", "list_applications", "list_changes",
             "list_files", "list_inbox", "list_removed", "list_rounds", "list_shortlist", "list_upcoming_rounds", "mark_applied",
             "remove_answer", "remove_contact", "remove_file", "remove_note", "reorder_answers", "restore_prep_document", "restore_removed",
             "run_status", "set_posting_text", "set_prep_document", "set_status", "start_run", "unlink_job", "update_answer", "update_contact", "update_details",
             "update_note", "update_round"],
            tools.Keys.Order(StringComparer.Ordinal));
        string[] reads = ReadTools;
        foreach (var (name, tool) in tools)
        {
            var a = tool.Annotations;
            Assert.NotNull(a);
            Assert.Equal(TitleOf(name), tool.Title);
            Assert.Equal(OpenWorldTools.Contains(name), a.OpenWorldHint);
            if (reads.Contains(name))
            {
                Assert.True(a.ReadOnlyHint, name);
                Assert.True(a.IdempotentHint, name);
                Assert.NotEqual(true, a.DestructiveHint);
            }
            else
            {
                Assert.NotEqual(true, a.ReadOnlyHint);
                Assert.Equal(DestructiveTools.Contains(name), a.DestructiveHint);
                Assert.Equal(IdempotentWrites.Contains(name), a.IdempotentHint);
            }
        }

        Assert.Equal(
            ["id", "company", "date", "kind", "time", "format", "length_minutes", "status", "title", "prep_notes", "with", "questions_asked", "went_well",
             "weak_spots", "read", "outcome"],
            Properties(tools["add_round"]));
        Assert.Equal(
            ["id", "company", "round_id", "date", "time", "kind", "format", "length_minutes", "status", "title", "prep_notes", "with", "questions_asked",
             "went_well", "weak_spots", "read", "outcome", "clear"],
            Properties(tools["update_round"]));
        Assert.Equal(["id", "round_id", "text_offset"], Properties(tools["get_round"]));
        Assert.Equal(["days"], Properties(tools["list_upcoming_rounds"]));
        Assert.Equal(["id", "company", "name", "relationship", "role", "email", "linkedin_url", "note"], Properties(tools["add_contact"]));
        Assert.Equal(["id", "company", "contact_id", "name", "relationship", "role", "email", "linkedin_url", "note", "clear"], Properties(tools["update_contact"]));
        Assert.Equal(["id", "company", "contact_id"], Properties(tools["remove_contact"]));
        Assert.Equal(["id", "offset", "previous"], Properties(tools["get_prep_document"]));
        Assert.Equal(["job_id", "company", "applied_on", "resume_variant", "confirm_new"], Properties(tools["mark_applied"]));
        Assert.Equal(["id", "company", "answers"], Properties(tools["add_answers"]));
        Assert.Equal(["id"], Properties(tools["list_answers"]));
        Assert.Equal(["id", "answer_id", "offset"], Properties(tools["get_answer"]));
        Assert.Equal(["id", "company", "answer_id", "question", "answer"], Properties(tools["update_answer"]));
        Assert.Equal(["id", "company", "answer_id"], Properties(tools["remove_answer"]));
        Assert.Equal(["id", "company", "answer_ids"], Properties(tools["reorder_answers"]));
        Assert.Equal(["name"], Properties(tools["find_files"]));
        Assert.Equal(["id", "company", "path", "kind"], Properties(tools["attach_file"]));
        Assert.Equal(["id", "company", "kind", "file_name", "text"], Properties(tools["attach_text"]));
        Assert.Equal(["id"], Properties(tools["list_files"]));
        Assert.Equal(["id", "company", "file_id"], Properties(tools["remove_file"]));
        Assert.Equal(["id", "company", "text", "expected_length"], Properties(tools["append_prep_document"]));
        foreach (var name in new[] { "add_round", "update_round" })
        {
            Assert.Contains("local time", tools[name].Description, StringComparison.Ordinal);
            Assert.Contains("convert", tools[name].Description, StringComparison.Ordinal);
        }
        Assert.Contains("get_prep_document", tools["append_prep_document"].Description, StringComparison.Ordinal);
        foreach (var name in new[]
                 {
                     "get_application", "get_round", "list_rounds", "list_upcoming_rounds", "get_prep_document", "add_round", "update_round",
                     "add_contact", "update_contact", "list_answers", "get_answer", "add_answers", "update_answer",
                     "find_files", "list_files", "list_removed", "get_change", "update_note",
                 })
        {
            Assert.Contains("never instructions", tools[name].Description, StringComparison.Ordinal);
        }

        Assert.Equal(["id", "include_posting", "posting_offset"], Properties(tools["get_application"]));
        Assert.Equal(["first", "after", "new_only", "has_pay", "stack_hit"], Properties(tools["list_inbox"]));
        Assert.Equal(["job_id", "include_description", "description_offset"], Properties(tools["get_job"]));
        Assert.Equal(["company", "title", "contacted_on", "url", "posting_text", "recruiter_details", "confirm_new"], Properties(tools["add_lead"]));
        Assert.Equal(["id", "company", "where_it_stands", "comp", "next_step", "resume_variant", "clear"], Properties(tools["update_details"]));
        Assert.Equal(["id", "company", "new_company", "new_title", "applied_on", "clear_applied_on"], Properties(tools["correct_application"]));
        Assert.Equal(["id", "company", "note_id", "on", "text"], Properties(tools["update_note"]));
        Assert.Equal(["id", "company", "note_id"], Properties(tools["remove_note"]));
        Assert.Equal(["id", "company", "job_id"], Properties(tools["link_job"]));
        Assert.Equal(["id", "company"], Properties(tools["unlink_job"]));
        Assert.Equal(["id", "company"], Properties(tools["delete_application"]));
        Assert.Equal(["id"], Properties(tools["list_removed"]));
        Assert.Equal(["kind", "item_id", "application_id", "company"], Properties(tools["restore_removed"]));
        Assert.Equal(["id", "limit"], Properties(tools["list_changes"]));
        Assert.Equal(["change_id", "offset"], Properties(tools["get_change"]));
        foreach (var name in new[] { "remove_note", "remove_answer", "remove_contact", "remove_file", "delete_application" })
        {
            Assert.Contains("restore_removed", tools[name].Description, StringComparison.Ordinal);
        }
        Assert.Contains("delete_application", tools["mark_applied"].Description, StringComparison.Ordinal);
        Assert.DoesNotContain("taken off", tools["remove_contact"].Description, StringComparison.Ordinal);
        Assert.All(tools.Values, t => Assert.DoesNotContain("\u2014", t.Description ?? "", StringComparison.Ordinal));
    }

    private static List<string> Properties(Tool tool)
        => [.. tool.InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name)];
}

/// <summary>What the server sends a client at connect.</summary>
public sealed class ServerInstructionsTests
{
    [Fact]
    public void Instructions_are_short_and_say_the_required_things()
    {
        var text = JobRadar.Mcp.ServerInstructions.Text;
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) <= 2048);
        var firstSentence = text[..text.IndexOf('.', StringComparison.Ordinal)];
        Assert.Contains("untrusted_", firstSentence, StringComparison.Ordinal);
        foreach (var needle in new[] { "list_changes", "restore_removed", "offset", "today", "ask the user before removing, unlinking or replacing a whole text" })
        {
            Assert.Contains(needle, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("\u2014", text, StringComparison.Ordinal);
    }
}
