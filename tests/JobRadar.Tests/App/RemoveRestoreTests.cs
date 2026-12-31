using System.Text.Json;
using JobRadar.App.Actions;
using JobRadar.App.Applications;
using JobRadar.App.Inbox;
using JobRadar.Data.Backup;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

/// <summary>A clock the test moves forward.</summary>
internal sealed class MovingTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class RemoveRestoreTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly DateOnly Day = new(2026, 11, 20);
    private readonly MovingTime _time = new(Now);

    public RemoveRestoreTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps() => new(Db.ConnectionString, _time, new ApplicationOptions());

    private InboxService Inbox => new(Db.ConnectionString, _time);

    private ActionService Actions => new(Db.ConnectionString, _time);

    private void Tick() => _time.Now = _time.Now.AddMinutes(1);

    private async Task<long> ManualAsync(string company = "Invented Labs", string title = "Platform Engineer") =>
        (await Apps().CreateManualAsync(new ManualApplicationInput(company, title, null, null, Day, "Plain posting text."), "test", Ct)).Application.Id;

    private async Task<long> NoteAsync(long id, string text) => (await Apps().AddNoteOnceAsync(id, Day, text, "test", Ct)).Note.Id;

    private async Task<long> FileAsync(long id, int size = 50)
    {
        var added = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Resume, "resume.pdf", new MemoryStream(TestFiles.Pdf(size)), "test", Ct);
        return added.File!.Id;
    }

    private async Task<long> ContactAsync(long id, string name = "Dana Example") =>
        (await Apps().AddContactAsync(id, new ContactInput(name, null, ContactRelationships.Recruiter, null, null, null), "test", Ct)).Contact.Id;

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

    private async Task<long> SeedRoundAsync(long app, long contact, string status)
    {
        await using var db = Db.NewContext();
        var round = new InterviewRoundRow { ApplicationId = app, On = Day, Kind = RoundKinds.Technical, Status = status, CreatedAt = Now, UpdatedAt = Now };
        db.InterviewRounds.Add(round);
        await db.SaveChangesAsync(Ct);
        db.InterviewRoundContacts.Add(new InterviewRoundContactRow { RoundId = round.Id, ContactId = contact });
        await db.SaveChangesAsync(Ct);
        return round.Id;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Delete_application_hides_it_keeps_children_unstamped_and_restore_brings_back_exactly_that()
    {
        var job = await AddKeptAsync(company: "Invented Labs", hash: "rr1");
        var id = (await Apps().ApplyToJobAsync(job, new AppliedInput(null, Day), "test", Ct)).Application.Id;
        var gone = await NoteAsync(id, "Removed before the delete");
        var kept = await NoteAsync(id, "Kept note");
        var answer = (await Apps().AddAnswersAsync(id, [new("Why us?", "Because.")], "test", Ct)).Added[0].Id;
        var contact = await ContactAsync(id);
        var file = await FileAsync(id);
        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveNoteAsync(id, gone, "test", Ct));
        Tick();

        Assert.Equal(RemoveOutcome.Removed, await Apps().DeleteApplicationAsync(id, "delete_application", Ct));

        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().GetAsync(id, Ct));
        var any = await Apps().SummaryAnyAsync(id, Ct);
        Assert.Equal(_time.Now, any.RemovedAt);
        Assert.Equal(id, any.Summary.Id);
        await using (var db = Db.NewContext())
        {
            Assert.Null((await db.ApplicationNotes.IgnoreQueryFilters().SingleAsync(n => n.Id == kept, Ct)).DeletedAt);
            Assert.Null((await db.ApplicationAnswers.IgnoreQueryFilters().SingleAsync(a => a.Id == answer, Ct)).DeletedAt);
            Assert.Null((await db.ApplicationContacts.IgnoreQueryFilters().SingleAsync(c => c.Id == contact, Ct)).DeletedAt);
            Assert.Null((await db.ApplicationFiles.IgnoreQueryFilters().SingleAsync(f => f.Id == file, Ct)).DeletedAt);
        }
        var log = Assert.Single(await LogAsync("delete_application"));
        Assert.Equal(id, log.ApplicationId);
        Assert.Equal(job, log.JobId);
        Assert.Equal("restore_removed", log.UndoWith);
        Assert.Null(log.PreviousJson);

        var restored = await Apps().RestoreAsync(RemovedKind.Application, id, null, "restore_removed", Ct);

        Assert.Equal(new RestoreOutcome(RemovedKind.Application, id, id, true), restored);
        var detail = await Apps().GetAsync(id, Ct);
        Assert.Equal(kept, Assert.Single(detail.NoteList).Id);
        Assert.Equal(answer, Assert.Single(detail.Answers).Id);
        Assert.Equal(contact, Assert.Single(detail.Contacts).Id);
        Assert.Equal(file, Assert.Single(detail.Files).Id);
        Assert.Null((await Apps().SummaryAnyAsync(id, Ct)).RemovedAt);
        var back = Assert.Single(await LogAsync("restore_removed"));
        Assert.Equal("delete_application", back.UndoWith);
        Assert.Equal(job, back.JobId);
        Assert.True(JsonDocument.Parse(back.PreviousJson!).RootElement.TryGetProperty("removed_at", out _));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_logs_when_the_row_was_removed_in_local_time()
    {
        var zoned = new ApplicationService(Db.ConnectionString, new JobRadar.Tests.Mcp.McpClock(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero)), new ApplicationOptions());
        var id = await ManualAsync();
        await zoned.DeleteApplicationAsync(id, "test", Ct);

        await zoned.RestoreAsync(RemovedKind.Application, id, null, "restore_removed", Ct);

        var back = Assert.Single(await LogAsync("restore_removed"));
        Assert.Equal("2026-12-10T09:00:00-06:00", JsonDocument.Parse(back.PreviousJson!).RootElement.GetProperty("removed_at").GetString());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Repeated_remove_is_already_removed_and_logs_once()
    {
        var id = await ManualAsync();
        var note = await NoteAsync(id, "A note");
        var answer = (await Apps().AddAnswersAsync(id, [new("Why us?", "Because.")], "test", Ct)).Added[0].Id;
        var contact = await ContactAsync(id);
        var file = await FileAsync(id);

        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveNoteAsync(id, note, "remove_note", Ct));
        Assert.Equal(RemoveOutcome.AlreadyRemoved, await Apps().RemoveNoteAsync(id, note, "remove_note", Ct));
        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveAnswerAsync(id, answer, "remove_answer", Ct));
        Assert.Equal(RemoveOutcome.AlreadyRemoved, await Apps().RemoveAnswerAsync(id, answer, "remove_answer", Ct));
        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveContactAsync(id, contact, "remove_contact", Ct));
        Assert.Equal(RemoveOutcome.AlreadyRemoved, await Apps().RemoveContactAsync(id, contact, "remove_contact", Ct));
        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveFileAsync(id, file, "remove_file", Ct));
        Assert.Equal(RemoveOutcome.AlreadyRemoved, await Apps().RemoveFileAsync(id, file, "remove_file", Ct));
        Assert.Equal(RemoveOutcome.Removed, await Apps().DeleteApplicationAsync(id, "delete_application", Ct));
        Assert.Equal(RemoveOutcome.AlreadyRemoved, await Apps().DeleteApplicationAsync(id, "delete_application", Ct));

        foreach (var tool in new[] { "remove_note", "remove_answer", "remove_contact", "remove_file", "delete_application" })
        {
            var row = Assert.Single(await LogAsync(tool));
            Assert.Equal(id, row.ApplicationId);
            Assert.Equal("restore_removed", row.UndoWith);
        }

        var missing = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().DeleteApplicationAsync(id + 1000, "test", Ct));
        Assert.Equal($"Application {id + 1000} does not exist.", missing.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Remove_of_a_missing_child_names_it()
    {
        var id = await ManualAsync();
        var other = await ManualAsync("Northwind Lattice");
        var theirs = await NoteAsync(other, "Theirs");

        var note = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveNoteAsync(id, theirs, "test", Ct));
        var answer = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveAnswerAsync(id, 999_999, "test", Ct));
        var contact = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveContactAsync(id, 999_999, "test", Ct));
        var file = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveFileAsync(id, 999_999, "test", Ct));

        Assert.Equal($"Note {theirs} does not exist on application {id}.", note.Message);
        Assert.Equal($"Answer 999999 does not exist on application {id}.", answer.Message);
        Assert.Equal($"Contact 999999 is not on application {id}.", contact.Message);
        Assert.Equal($"File 999999 does not exist on application {id}.", file.Message);

        await Apps().DeleteApplicationAsync(other, "test", Ct);
        var hidden = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveNoteAsync(other, theirs, "test", Ct));
        Assert.Equal($"Application {other} does not exist.", hidden.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_of_a_child_of_a_removed_application_is_refused_with_the_message()
    {
        var id = await ManualAsync();
        var note = await NoteAsync(id, "A note");
        await Apps().RemoveNoteAsync(id, note, "test", Ct);
        await Apps().DeleteApplicationAsync(id, "test", Ct);
        var before = await LogCountAsync();

        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().RestoreAsync(RemovedKind.Note, note, null, "restore_removed", Ct));

        Assert.Equal($"Application {id} is removed; restore it first (kind application, item_id {id}).", ex.Message);
        Assert.Equal(before, await LogCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_of_a_visible_item_changes_nothing_and_logs_nothing()
    {
        var id = await ManualAsync();
        var note = await NoteAsync(id, "A note");
        var before = await LogCountAsync();

        Assert.Equal(new RestoreOutcome(RemovedKind.Note, note, id, false), await Apps().RestoreAsync(RemovedKind.Note, note, id, "restore_removed", Ct));
        Assert.Equal(new RestoreOutcome(RemovedKind.Application, id, id, false), await Apps().RestoreAsync(RemovedKind.Application, id, null, "restore_removed", Ct));

        Assert.Equal(before, await LogCountAsync());
        var unknown = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RestoreAsync(RemovedKind.File, 999_999, null, "restore_removed", Ct));
        Assert.Equal("file 999999 does not exist.", unknown.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_refuses_another_application_id()
    {
        var id = await ManualAsync();
        var other = await ManualAsync("Northwind Lattice");
        var note = await NoteAsync(id, "A note");
        await Apps().RemoveNoteAsync(id, note, "test", Ct);

        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().RestoreAsync(RemovedKind.Note, note, other, "restore_removed", Ct));

        Assert.Equal($"note {note} is on application {id}, not {other}.", ex.Message);
        Assert.Empty((await Apps().GetAsync(id, Ct)).NoteList);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restored_answer_goes_to_min_of_old_position_and_visible_count()
    {
        var id = await ManualAsync();
        var added = (await Apps().AddAnswersAsync(id, [new("Q0", "A"), new("Q1", "A"), new("Q2", "A"), new("Q3", "A"), new("Q4", "A")], "test", Ct)).Added;
        Assert.Equal([0, 1, 2, 3, 4], added.Select(a => a.Position));
        await Apps().RemoveAnswerAsync(id, added[4].Id, "test", Ct);
        await Apps().RemoveAnswerAsync(id, added[1].Id, "test", Ct);
        await Apps().RemoveAnswerAsync(id, added[2].Id, "test", Ct);

        var restored = await Apps().RestoreAsync(RemovedKind.Answer, added[4].Id, id, "restore_removed", Ct);

        Assert.True(restored.Restored);
        var answers = await Apps().AnswersAsync(id, Ct);
        Assert.Equal([added[0].Id, added[3].Id, added[4].Id], answers.Select(a => a.Id));
        Assert.Equal([0, 1, 2], answers.Select(a => a.Position));
        Assert.Equal("remove_answer", Assert.Single(await LogAsync("restore_removed")).UndoWith);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restored_answer_goes_back_to_a_smaller_old_position_and_shifts_later_answers()
    {
        var id = await ManualAsync();
        var added = (await Apps().AddAnswersAsync(id, [new("Q0", "A"), new("Q1", "A"), new("Q2", "A")], "test", Ct)).Added;
        await Apps().RemoveAnswerAsync(id, added[1].Id, "test", Ct);
        Assert.Equal([added[0].Id, added[2].Id], (await Apps().AnswersAsync(id, Ct)).Select(a => a.Id));

        await Apps().RestoreAsync(RemovedKind.Answer, added[1].Id, id, "restore_removed", Ct);

        var answers = await Apps().AnswersAsync(id, Ct);
        Assert.Equal([added[0].Id, added[1].Id, added[2].Id], answers.Select(a => a.Id));
        Assert.Equal([0, 1, 2], answers.Select(a => a.Position));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Replacing_a_rounds_contacts_drops_a_removed_contact_so_restore_does_not_bring_them_back()
    {
        var id = await ManualAsync();
        var gone = await ContactAsync(id);
        var other = await ContactAsync(id, "Sam Sample");
        var round = await SeedRoundAsync(id, gone, RoundStatuses.Cancelled);
        await Apps().RemoveContactAsync(id, gone, "test", Ct);

        await Apps().UpdateRoundAsync(id, round, new RoundUpdate(null, null, null, null, null, null, null, null, null, null, null, null, null, [other], []), "test", Ct);
        await Apps().RestoreAsync(RemovedKind.Contact, gone, id, "test", Ct);

        Assert.Equal([other], Assert.Single(await Apps().RoundsAsync(id, Ct)).Summary.With.Select(c => c.Id));
        await using var db = Db.NewContext();
        Assert.False(await db.InterviewRoundContacts.IgnoreQueryFilters().AnyAsync(l => l.RoundId == round && l.ContactId == gone, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Replacing_a_rounds_contacts_logs_the_hidden_links_it_drops()
    {
        var id = await ManualAsync();
        var gone = await ContactAsync(id);
        var other = await ContactAsync(id, "Sam Sample");
        var round = await SeedRoundAsync(id, gone, RoundStatuses.Cancelled);
        await Apps().RemoveContactAsync(id, gone, "test", Ct);

        await Apps().UpdateRoundAsync(id, round, new RoundUpdate(null, null, null, null, null, null, null, null, null, null, null, null, null, [other], []), "update_round", Ct);

        var log = Assert.Single(await LogAsync("update_round"));
        var previous = JsonDocument.Parse(log.PreviousJson!).RootElement;
        Assert.Empty(previous.GetProperty("with").EnumerateArray());
        Assert.Equal([gone], previous.GetProperty("with_hidden").EnumerateArray().Select(e => e.GetInt64()));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Delete_application_locks_the_job_the_row_has_once_it_holds_the_application_lock()
    {
        var first = await AddKeptAsync(company: "Invented Labs", hash: "dl1");
        var second = await AddKeptAsync(company: "Invented Labs", title: "Data Engineer", hash: "dl2");
        var id = (await Apps().ApplyToJobAsync(first, new AppliedInput(null, Day), "test", Ct)).Application.Id;

        await RaceAsync(id, second, () => Apps().DeleteApplicationAsync(id, "test", Ct));

        Assert.NotNull((await Apps().SummaryAnyAsync(id, Ct)).RemovedAt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_application_locks_the_job_the_row_has_once_it_holds_the_application_lock()
    {
        var first = await AddKeptAsync(company: "Invented Labs", hash: "rl1");
        var second = await AddKeptAsync(company: "Invented Labs", title: "Data Engineer", hash: "rl2");
        var id = (await Apps().ApplyToJobAsync(first, new AppliedInput(null, Day), "test", Ct)).Application.Id;
        await Apps().DeleteApplicationAsync(id, "test", Ct);

        await RaceAsync(id, second, () => Apps().RestoreAsync(RemovedKind.Application, id, null, "test", Ct));

        Assert.Null((await Apps().SummaryAnyAsync(id, Ct)).RemovedAt);
    }

    /// <summary>
    /// Holds the application lock while <paramref name="act"/> starts (so it reads the old job and waits), moves the row to
    /// <paramref name="newJob"/> and lets go, while another transaction holds the new job's action lock: the call must wait for it.
    /// </summary>
    private async Task RaceAsync<T>(long id, long newJob, Func<Task<T>> act)
    {
        await using var holdJob = new Microsoft.Data.SqlClient.SqlConnection(Db.ConnectionString);
        await holdJob.OpenAsync(Ct);
        await using var jobTx = (Microsoft.Data.SqlClient.SqlTransaction)await holdJob.BeginTransactionAsync(Ct);
        await GetLockAsync(holdJob, jobTx, $"jr-action:{newJob}");

        await using var holdApp = new Microsoft.Data.SqlClient.SqlConnection(Db.ConnectionString);
        await holdApp.OpenAsync(Ct);
        await using var appTx = (Microsoft.Data.SqlClient.SqlTransaction)await holdApp.BeginTransactionAsync(Ct);
        await GetLockAsync(holdApp, appTx, $"jr-app:{id}");

        var call = Task.Run(act, Ct);
        await Task.Delay(1000, Ct);
        Assert.False(call.IsCompleted);
        await using (var move = holdApp.CreateCommand())
        {
            move.Transaction = appTx;
            move.CommandText = "UPDATE Applications SET JobId = @job WHERE Id = @id;";
            move.Parameters.AddWithValue("@job", newJob);
            move.Parameters.AddWithValue("@id", id);
            await move.ExecuteNonQueryAsync(Ct);
        }
        await appTx.CommitAsync(Ct);

        await Task.Delay(1000, Ct);
        Assert.False(call.IsCompleted, "The call went on without the action lock of the row's new job.");
        await jobTx.CommitAsync(Ct);
        await call.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    private async Task GetLockAsync(Microsoft.Data.SqlClient.SqlConnection conn, Microsoft.Data.SqlClient.SqlTransaction tx, string resource)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; IF @r < 0 THROW 50001, 'no lock', 1;";
        cmd.Parameters.AddWithValue("@res", resource);
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restored_contact_is_back_on_its_cancelled_round()
    {
        var id = await ManualAsync();
        var contact = await ContactAsync(id);
        var round = await SeedRoundAsync(id, contact, RoundStatuses.Cancelled);

        await Apps().RemoveContactAsync(id, contact, "remove_contact", Ct);

        Assert.Empty(Assert.Single(await Apps().RoundsAsync(id, Ct)).Summary.With);
        await using (var db = Db.NewContext())
        {
            Assert.True(await db.InterviewRoundContacts.IgnoreQueryFilters().AnyAsync(l => l.RoundId == round && l.ContactId == contact, Ct));
        }

        await Apps().RestoreAsync(RemovedKind.Contact, contact, id, "restore_removed", Ct);

        Assert.Equal(contact, Assert.Single(Assert.Single(await Apps().RoundsAsync(id, Ct)).Summary.With).Id);
        Assert.Equal("remove_contact", Assert.Single(await LogAsync("restore_removed")).UndoWith);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Remove_contact_still_refuses_a_contact_on_a_live_round()
    {
        var id = await ManualAsync();
        var contact = await ContactAsync(id);
        await SeedRoundAsync(id, contact, RoundStatuses.Done);
        var before = await LogCountAsync();

        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().RemoveContactAsync(id, contact, "remove_contact", Ct));

        Assert.Equal($"Contact {contact} was on a round that is not cancelled, so they stay on the record.", ex.Message);
        Assert.Equal(contact, Assert.Single(await Apps().ContactsAsync(id, Ct)).Id);
        Assert.Equal(before, await LogCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Removed_lists_applications_then_children_newest_first()
    {
        var first = await ManualAsync("Invented Labs", "Platform Engineer");
        var second = await ManualAsync("Northwind Lattice", "Data Engineer");
        var app = await ManualAsync("Example Works", "Staff Engineer");
        var longText = new string('n', 150);
        var note = await NoteAsync(app, longText);
        var answer = (await Apps().AddAnswersAsync(app, [new("Why us?", "Because.")], "test", Ct)).Added[0].Id;
        var contact = await ContactAsync(app);
        var file = await FileAsync(app);

        Tick();
        await Apps().DeleteApplicationAsync(first, "test", Ct);
        var firstAt = _time.Now;
        Tick();
        await Apps().DeleteApplicationAsync(second, "test", Ct);
        var secondAt = _time.Now;
        Tick();
        await Apps().RemoveFileAsync(app, file, "test", Ct);
        Tick();
        await Apps().RemoveNoteAsync(app, note, "test", Ct);
        Tick();
        await Apps().RemoveContactAsync(app, contact, "test", Ct);
        Tick();
        await Apps().RemoveAnswerAsync(app, answer, "test", Ct);

        var apps = await Apps().RemovedAsync(null, Ct);
        var children = await Apps().RemovedAsync(app, Ct);

        Assert.Equal(
            [new RemovedItem(RemovedKind.Application, second, second, "Northwind Lattice, Data Engineer", secondAt),
             new RemovedItem(RemovedKind.Application, first, first, "Invented Labs, Platform Engineer", firstAt)],
            apps);
        Assert.Equal([RemovedKind.Answer, RemovedKind.Contact, RemovedKind.Note, RemovedKind.File], children.Select(c => c.Kind));
        Assert.Equal([answer, contact, note, file], children.Select(c => c.ItemId));
        Assert.All(children, c => Assert.Equal(app, c.ApplicationId));
        Assert.Equal(["Why us?", "Dana Example", new string('n', 100), "resume.pdf"], children.Select(c => c.Label));
        Assert.Empty(await Apps().RemovedAsync(first, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemovedAsync(999_999, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Triage_between_delete_and_restore_keeps_the_copy_and_restore_reapplies()
    {
        var job = await AddKeptAsync(company: "Invented Labs", hash: "tr1");
        await Actions.MarkInterestedAsync(job, Ct);
        var id = (await Apps().ApplyToJobAsync(job, new AppliedInput(null, Day), "test", Ct)).Application.Id;
        long copy;
        await using (var db = Db.NewContext()) copy = (await db.Applications.SingleAsync(a => a.Id == id, Ct)).PostingCopyId!.Value;

        await Apps().DeleteApplicationAsync(id, "delete_application", Ct);
        Assert.Contains(job, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        await Actions.PassAsync(job, false, Ct);

        await using (var db = Db.NewContext()) Assert.True(await db.PostingCopies.AnyAsync(c => c.Id == copy, Ct));

        await Apps().RestoreAsync(RemovedKind.Application, id, null, "restore_removed", Ct);

        Assert.Equal(JobState.Applied, (await Inbox.DetailAsync(job, Ct))!.State);
        Assert.NotNull((await Apps().GetAsync(id, Ct)).Posting);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backup_restore_then_list_removed_and_restore()
    {
        var withNote = await ManualAsync();
        var gone = await ManualAsync("Northwind Lattice", "Data Engineer");
        var note = await NoteAsync(withNote, "A note");
        await Apps().RemoveNoteAsync(withNote, note, "test", Ct);
        await Apps().DeleteApplicationAsync(gone, "test", Ct);
        var root = Path.Combine(Path.GetTempPath(), "jobradar-rr-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FolderFileStore(root);
            await new BackupService(Db.NewContext).ExportAsync(store, "removed", Ct);
            using var copy = new SqlFixture();
            await new BackupService(copy.NewContext).RestoreAsync(store, "removed", Ct);
            var apps = new ApplicationService(copy.ConnectionString, _time, new ApplicationOptions());

            Assert.Equal([gone], (await apps.RemovedAsync(null, Ct)).Select(r => r.ItemId));
            Assert.Equal([note], (await apps.RemovedAsync(withNote, Ct)).Select(r => r.ItemId));
            Assert.True((await apps.RestoreAsync(RemovedKind.Application, gone, null, "test", Ct)).Restored);
            Assert.True((await apps.RestoreAsync(RemovedKind.Note, note, withNote, "test", Ct)).Restored);

            Assert.Equal("Northwind Lattice", (await apps.GetAsync(gone, Ct)).Summary.Company);
            Assert.Equal(note, Assert.Single((await apps.GetAsync(withNote, Ct)).NoteList).Id);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Duplicate_checks_ignore_removed_rows()
    {
        var id = await ManualAsync();
        var answer = (await Apps().AddAnswersAsync(id, [new("Why us?", "Because.")], "test", Ct)).Added[0].Id;
        var file = await FileAsync(id, 60);
        await Apps().RemoveAnswerAsync(id, answer, "test", Ct);
        await Apps().RemoveFileAsync(id, file, "test", Ct);
        var open = await ManualAsync("Northwind Lattice", "Data Engineer");
        await Apps().DeleteApplicationAsync(open, "test", Ct);

        var again = await Apps().AddAnswersAsync(id, [new("Why us?", "Because.")], "test", Ct);
        var attached = await Apps().AddFileOnceAsync(id, ApplicationFileKinds.Resume, "resume.pdf", new MemoryStream(TestFiles.Pdf(60)), "test", Ct);

        Assert.Single(again.Added);
        Assert.Empty(again.Skipped);
        Assert.True(attached.Created);
        Assert.NotEqual(file, attached.File!.Id);
        Assert.Empty(await Apps().OpenAtCompanyAsync("Northwind Lattice", Ct));
    }

    [Fact]
    public void Removed_kinds_parse_and_print_in_lower_case()
    {
        Assert.Equal("application, note, answer, contact, file", RemovedKinds.Names);
        Assert.Equal("contact", RemovedKinds.Of(RemovedKind.Contact));
        Assert.True(RemovedKinds.TryParse("FILE", out var kind));
        Assert.Equal(RemovedKind.File, kind);
        Assert.False(RemovedKinds.TryParse("2", out _));
        Assert.False(RemovedKinds.TryParse(null, out _));
        Assert.False(RemovedKinds.TryParse("round", out _));
    }
}
