using System.Text;
using JobRadar.App.Applications;
using JobRadar.Data.Entities;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>
/// <c>delete_application</c>, <c>list_removed</c>, <c>restore_removed</c> and the repeated removes, over this class's own fixture
/// database; the clock reads Thursday 2026-12-10 15:00 UTC, 09:00 local.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RemovedToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private static readonly DateOnly Today = new(2026, 12, 10);
    private const string TodayText = "2026-12-10 (Thursday)";
    private const string Company = "Invented Labs";

    private readonly TimeProvider _time = new McpClock(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApplicationService Apps => new(db.ConnectionString, _time, new ApplicationOptions());

    private DatabaseGate Gate(string? connection = "use-fixture") => new(connection == "use-fixture" ? db.ConnectionString : connection, _time);

    private RemovedTools Tools(string? connection = "use-fixture") => new(Apps, Gate(connection), _time, NullLogger<RemovedTools>.Instance);

    private TrackerTools Tracker() => new(Apps, Gate(), _time, NullLogger<TrackerTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<long> ManualAsync(string company = Company, string title = "Platform Engineer")
        => (await Apps.CreateManualAsync(new ManualApplicationInput(company, title, null, null, Today.AddDays(-3), "Posting words."), "test", Ct)).Application.Id;

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);
        var calls = new List<Func<Task>>
        {
            () => tools.DeleteApplication(1, Company, Ct),
            () => tools.ListRemoved(null, Ct),
            () => tools.RestoreRemoved("application", 1, 1, Company, Ct),
        };

        foreach (var call in calls)
        {
            Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(call));
        }
    }

    [Fact]
    public async Task Delete_hides_from_list_find_get_and_restore_brings_it_back()
    {
        var app = await ManualAsync();
        var kept = await ManualAsync("Northwind Lattice", "Data Engineer");

        var wrong = await RefusedAsync(() => Tools().DeleteApplication(app, "Other Corp", Ct));
        Assert.Equal($"Application {app} is at {Company}, not \"Other Corp\". Call find_applications to get the right id.", wrong);

        var deleted = await Tools().DeleteApplication(app, Company, Ct);

        Assert.Equal(TodayText, deleted.Today);
        Assert.True(deleted.Removed);
        Assert.Null(deleted.Message);
        Assert.Equal(app, deleted.Application.Id);
        Assert.Equal([kept], (await Tracker().ListApplications("pending", Ct)).Pending!.Select(a => a.Id));
        Assert.Empty((await Tracker().FindApplications("Invented", Ct)).Applications);
        Assert.Equal($"Application {app} does not exist.", await RefusedAsync(() => Tracker().GetApplication(app, ct: Ct)));

        var removed = await Tools().ListRemoved(null, Ct);
        Assert.Equal(TodayText, removed.Today);
        Assert.Null(removed.ApplicationId);
        Assert.Equal(1, removed.Total);
        var item = Assert.Single(removed.Items);
        Assert.Equal(("application", app, app, "Invented Labs, Platform Engineer", "2026-12-10 09:00"),
            (item.Kind, item.ItemId, item.ApplicationId, item.UntrustedLabel, item.RemovedAt));

        var back = await Tools().RestoreRemoved("application", app, app, Company, Ct);

        Assert.True(back.Restored);
        Assert.Null(back.Message);
        Assert.Equal(("application", app, app), (back.Kind, back.ItemId, back.Application.Id));
        Assert.Equal([app, kept], (await Tracker().ListApplications("pending", Ct)).Pending!.Select(a => a.Id).Order());
        Assert.Empty((await Tools().ListRemoved(null, Ct)).Items);
    }

    [Fact]
    public async Task List_removed_of_an_application_lists_its_children_newest_first()
    {
        var app = await ManualAsync();
        var note = (await Apps.AddNoteOnceAsync(app, Today, "Spoke with Dana Example.", "test", Ct)).Note;
        var (contact, _) = await Apps.AddContactAsync(app, new ContactInput("Dana Example", null, ContactRelationships.Recruiter, null, null, null), "test", Ct);
        await Apps.RemoveNoteAsync(app, note.Id, "test", Ct);
        await Apps.RemoveContactAsync(app, contact.Id, "test", Ct);

        var listed = await Tools().ListRemoved(app, Ct);

        Assert.Equal(app, listed.ApplicationId);
        Assert.Equal(2, listed.Total);
        Assert.Equal(["contact", "note"], listed.Items.Select(i => i.Kind).Order());
        Assert.All(listed.Items, i => Assert.Equal(app, i.ApplicationId));
    }

    [Fact]
    public async Task A_write_on_a_removed_application_says_it_was_removed_and_how_to_restore_it()
    {
        var app = await ManualAsync();
        var note = (await Apps.AddNoteOnceAsync(app, Today, "Called.", "test", Ct)).Note;
        await Apps.DeleteApplicationAsync(app, "test", Ct);
        var notes = new NoteTools(Apps, Gate(), _time, NullLogger<NoteTools>.Instance);

        var refused = await RefusedAsync(() => notes.RemoveNote(app, Company, note.Id, Ct));

        Assert.Equal(ApplicationGuard.RemovedMessage(app), refused);
        Assert.Equal(
            $"Application {app} was removed. Restore it with restore_removed (kind application, item_id {app}), then change it; nothing was changed.",
            refused);
        Assert.Equal("Application 999999999 does not exist.", await RefusedAsync(() => notes.RemoveNote(999_999_999, Company, note.Id, Ct)));
    }

    [Fact]
    public async Task Repeated_removes_say_already_removed()
    {
        var app = await ManualAsync();
        var note = (await Apps.AddNoteOnceAsync(app, Today, "Called.", "test", Ct)).Note;
        var answer = Assert.Single((await Apps.AddAnswersAsync(app, [new AnswerPair("Why us?", "The work.")], "test", Ct)).Added);
        var (contact, _) = await Apps.AddContactAsync(app, new ContactInput("Dana Example", null, ContactRelationships.Recruiter, null, null, null), "test", Ct);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("Resume words."));
        var file = (await Apps.AddFileOnceAsync(app, ApplicationFileKinds.Resume, "resume.txt", content, "test", Ct)).File!;

        var gate = Gate();
        var notes = new NoteTools(Apps, gate, _time, NullLogger<NoteTools>.Instance);
        var answers = new AnswerTools(Apps, gate, _time, NullLogger<AnswerTools>.Instance);
        var interviews = new InterviewTools(Apps, gate, _time, NullLogger<InterviewTools>.Instance);
        var files = new FileTools(Apps, gate, new FileFolders([]), _time, NullLogger<FileTools>.Instance);

        var calls = new (string Message, Func<Task<(bool Removed, string? Message)>> Call)[]
        {
            ($"Note {note.Id} was already removed; nothing changed. restore_removed brings it back.",
                async () => { var r = await notes.RemoveNote(app, Company, note.Id, Ct); return (r.Removed, r.Message); }),
            ($"Answer {answer.Id} was already removed; nothing changed. restore_removed brings it back.",
                async () => { var r = await answers.RemoveAnswer(app, Company, answer.Id, Ct); return (r.Removed, r.Message); }),
            ($"Contact {contact.Id} was already removed; nothing changed. restore_removed brings it back.",
                async () => { var r = await interviews.RemoveContact(app, Company, contact.Id, Ct); return (r.Removed, r.Message); }),
            ($"File {file.Id} was already removed; nothing changed. restore_removed brings it back.",
                async () => { var r = await files.RemoveFile(app, Company, file.Id, Ct); return (r.Removed, r.Message); }),
            ($"Application {app} was already removed; nothing changed. restore_removed brings it back.",
                async () => { var r = await Tools().DeleteApplication(app, Company, Ct); return (r.Removed, r.Message); }),
        };

        foreach (var (message, call) in calls)
        {
            Assert.Equal((true, (string?)null), await call());
            Assert.Equal((false, (string?)message), await call());
        }
    }

    [Fact]
    public async Task Restore_checks_kind_ids_and_company()
    {
        var app = await ManualAsync();
        var other = await ManualAsync("Northwind Lattice", "Data Engineer");
        var note = (await Apps.AddNoteOnceAsync(app, Today, "Called.", "test", Ct)).Note;

        Assert.Equal("kind must be one of: application, note, answer, contact, file.",
            await RefusedAsync(() => Tools().RestoreRemoved("round", note.Id, app, Company, Ct)));
        Assert.Equal("For kind application, item_id must equal application_id.",
            await RefusedAsync(() => Tools().RestoreRemoved("application", other, app, Company, Ct)));
        Assert.Equal($"Application {app} is at {Company}, not \"Other Corp\". Call find_applications to get the right id.",
            await RefusedAsync(() => Tools().RestoreRemoved("note", note.Id, app, "Other Corp", Ct)));

        var notRemoved = await Tools().RestoreRemoved("note", note.Id, app, Company, Ct);
        Assert.False(notRemoved.Restored);
        Assert.Equal($"note {note.Id} is not removed; nothing changed.", notRemoved.Message);

        await Tools().DeleteApplication(app, Company, Ct);
        Assert.Equal($"Application {app} is at {Company}, not \"Other Corp\". Call find_applications to get the right id.",
            await RefusedAsync(() => Tools().RestoreRemoved("application", app, app, "Other Corp", Ct)));
        await Apps.RestoreAsync(RemovedKind.Application, app, app, "test", Ct);

        await Apps.RemoveNoteAsync(app, note.Id, "test", Ct);
        Assert.Equal($"note {note.Id} is on application {app}, not {other}.",
            await RefusedAsync(() => Tools().RestoreRemoved("note", note.Id, other, "Northwind Lattice", Ct)));
        Assert.True((await Tools().RestoreRemoved(" Note ", note.Id, app, Company, Ct)).Restored);
    }
}
