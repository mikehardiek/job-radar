using System.Text.Json;
using JobRadar.App.Applications;
using JobRadar.App.Changes;
using JobRadar.Data.Entities;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

public sealed class ChangeLogTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly DateOnly Day = new(2026, 11, 20);

    public ChangeLogTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps() => new(Db.ConnectionString, Clock, new ApplicationOptions());

    private ChangeLogService Log() => new(Db.ConnectionString);

    private async Task<long> LeadAsync(string company = "Invented Labs") =>
        (await Apps().CreateLeadAsync(new LeadInput(company, "Platform Engineer", null, Day, null, null), "test", Ct)).Application.Id;

    private async Task<long> ManualAsync(string company = "Invented Labs") =>
        (await Apps().CreateManualAsync(new ManualApplicationInput(company, "Platform Engineer", null, null, Day, "Plain posting text."), "test", Ct)).Application.Id;

    private async Task<List<ChangeLogRow>> RowsAsync(string? tool = null)
    {
        await using var db = Db.NewContext();
        return await db.ChangeLog.AsNoTracking().Where(r => tool == null || r.Tool == tool).OrderBy(r => r.Id).ToListAsync(Ct);
    }

    private static JsonElement Previous(ChangeLogRow row) => JsonDocument.Parse(row.PreviousJson!).RootElement;

    [Fact, Trait("Category", "Integration")]
    public async Task Set_status_logs_the_previous_status_and_dates()
    {
        var id = await LeadAsync();

        await Apps().SetStatusAsync(id, ApplicationStatus.Applied, Day.AddDays(1), "set_status", Ct);

        var row = Assert.Single(await RowsAsync("set_status"));
        Assert.Equal(id, row.ApplicationId);
        Assert.Contains("\"status\":\"lead\"", row.PreviousJson, StringComparison.Ordinal);
        Assert.Contains("\"applied_on\":null", row.PreviousJson, StringComparison.Ordinal);
        Assert.Equal("2026-11-20", Previous(row).GetProperty("status_changed_on").GetString());
        Assert.Equal("set_status, then correct_application", row.UndoWith);
        Assert.Equal(Now, row.At);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_write_that_changes_nothing_logs_nothing()
    {
        var id = await LeadAsync();
        await Apps().SetStatusAsync(id, ApplicationStatus.Applied, Day, "test", Ct);
        await Apps().UpdateFieldsAsync(id, new FieldUpdate("Phone screen next", "150k", null, null, []), "test", Ct);
        await Apps().SetPrepAsync(id, "# Prep", "test", Ct);
        var before = (await RowsAsync()).Count;

        await Apps().SetStatusAsync(id, ApplicationStatus.Applied, Day, "test", Ct);
        await Apps().UpdateFieldsAsync(id, new FieldUpdate("Phone screen next", "150k", null, null, []), "test", Ct);
        await Apps().SetPrepAsync(id, "# Prep", "test", Ct);

        Assert.Equal(before, (await RowsAsync()).Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_refused_write_logs_nothing()
    {
        var job = await AddKeptAsync(company: "Northwind Lattice");
        var id = (await Apps().ApplyToJobAsync(job, new AppliedInput(null, Day), "test", Ct)).Application.Id;
        var before = (await RowsAsync()).Count;

        await Assert.ThrowsAsync<TrackerRuleException>(() =>
            Apps().CorrectAsync(id, new Correction("Invented Labs", null, null), "correct_application", Ct));

        Assert.Equal(before, (await RowsAsync()).Count);
        Assert.Empty(await RowsAsync("correct_application"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_log_row_that_fails_to_save_undoes_the_whole_write()
    {
        var id = await LeadAsync();
        var before = (await RowsAsync()).Count;
        var notesBefore = (await Apps().GetAsync(id, Ct)).NoteList.Count;
        // Only rows from this test's tool fail, so other test classes sharing the database are not affected.
        await using (var db = Db.NewContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER TR_Test_Fail ON ChangeLog AFTER INSERT AS IF EXISTS (SELECT 1 FROM inserted WHERE Tool = 'atomicity_test') THROW 50099, 'boom', 1;", Ct);
        }
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() =>
                Apps().SetStatusAsync(id, ApplicationStatus.Applied, Day.AddDays(1), "atomicity_test", Ct));

            var after = await Apps().GetAsync(id, Ct);
            Assert.Equal(ApplicationStatus.Lead, after.Summary.Status);
            Assert.Null(after.Summary.AppliedOn);
            Assert.Equal(Day, after.Summary.StatusChangedOn);
            Assert.Equal(notesBefore, after.NoteList.Count);
            Assert.Equal(before, (await RowsAsync()).Count);
            Assert.Empty(await RowsAsync("atomicity_test"));
        }
        finally
        {
            await using var db = Db.NewContext();
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS TR_Test_Fail;", Ct);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Previous_values_are_stored_as_readable_json()
    {
        var id = await ManualAsync();
        // An emoji is stored as the character, not an escaped pair; a literal backslash-u in the text stays escaped.
        const string text = "café — it's <ok> and \"quoted\" \U0001F600 in C:\\ud83d\\ude00";
        var (contact, _) = await Apps().AddContactAsync(id, new ContactInput("Dana Example", null, ContactRelationships.Recruiter, null, null, text), "test", Ct);

        await Apps().UpdateContactAsync(id, contact.Id, new ContactUpdate(null, null, null, null, null, "Plain note", []), "update_contact", Ct);

        var row = Assert.Single(await RowsAsync("update_contact"));
        Assert.Contains("café", row.PreviousJson, StringComparison.Ordinal);
        Assert.Contains("it's <ok>", row.PreviousJson, StringComparison.Ordinal);
        Assert.Contains("—", row.PreviousJson, StringComparison.Ordinal);
        Assert.Contains("\U0001F600", row.PreviousJson, StringComparison.Ordinal);
        var detail = await Log().GetAsync(row.Id, Ct);
        Assert.Equal(text, JsonDocument.Parse(detail!.Previous).RootElement.GetProperty("note").GetString());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Every_prep_rewrite_keeps_its_whole_previous_text()
    {
        var id = await ManualAsync();
        var big = new string('x', 30_000);

        await Apps().SetPrepAsync(id, "A", "set_prep_document", Ct);
        await Apps().SetPrepAsync(id, "B", "set_prep_document", Ct);
        await Apps().SetPrepAsync(id, big, "set_prep_document", Ct);

        var rows = await RowsAsync("set_prep_document");
        Assert.Equal(["", "A", "B"], rows.Select(r => Previous(r).GetProperty("text").GetString()));
        Assert.All(rows, r => Assert.Equal("set_prep_document", r.UndoWith));

        await Apps().SetPrepAsync(id, "C", "set_prep_document", Ct);

        var fourth = (await RowsAsync("set_prep_document"))[^1];
        Assert.Equal(30_000, Previous(fourth).GetProperty("text").GetString()!.Length);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Correct_logs_the_application_and_copy_names()
    {
        var id = await ManualAsync();

        await Apps().CorrectAsync(id, new Correction("Northwind Lattice", "Staff Engineer", Day.AddDays(-1)), "correct_application", Ct);

        var row = Assert.Single(await RowsAsync("correct_application"));
        var p = Previous(row);
        Assert.Equal("Invented Labs", p.GetProperty("company").GetString());
        Assert.Equal("Platform Engineer", p.GetProperty("title").GetString());
        Assert.Equal("2026-11-20", p.GetProperty("applied_on").GetString());
        Assert.Equal("2026-11-20", p.GetProperty("status_changed_on").GetString());
        Assert.Equal("Invented Labs", p.GetProperty("posting_copy_company").GetString());
        Assert.Equal("Platform Engineer", p.GetProperty("posting_copy_title").GetString());
        Assert.Equal("correct_application", row.UndoWith);
        Assert.Equal(id, row.ApplicationId);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Added_answers_are_named_in_the_summary_with_remove_answer_as_undo()
    {
        var id = await ManualAsync();

        var added = await Apps().AddAnswersAsync(id, [new("Q1", "A1"), new("Q2", "A2")], "add_answers", Ct);

        var row = Assert.Single(await RowsAsync("add_answers"));
        Assert.Contains(added.Added[0].Id.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Summary, StringComparison.Ordinal);
        Assert.Contains(added.Added[1].Id.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Summary, StringComparison.Ordinal);
        Assert.Equal("remove_answer", row.UndoWith);
        Assert.Null(row.PreviousJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task List_is_newest_first_filtered_by_application_and_limited()
    {
        var a = await ManualAsync("Invented Labs");
        var b = await ManualAsync("Northwind Lattice");
        await Apps().SetStatusAsync(a, ApplicationStatus.Interviewing, Day, "set_status", Ct);
        await Apps().SetStatusAsync(b, ApplicationStatus.Rejected, Day, "set_status", Ct);

        var onlyA = await Log().ListAsync(a, 50, Ct);
        var one = await Log().ListAsync(null, 1, Ct);

        Assert.Equal(2, onlyA.Count);
        Assert.All(onlyA, e => Assert.Equal(a, e.ApplicationId));
        Assert.True(onlyA[0].Id > onlyA[1].Id);
        Assert.Equal("set_status", onlyA[0].Tool);
        var newest = Assert.Single(one);
        Assert.Equal(b, newest.ApplicationId);
        var zero = await Assert.ThrowsAsync<ArgumentException>(() => Log().ListAsync(null, 0, Ct));
        var over = await Assert.ThrowsAsync<ArgumentException>(() => Log().ListAsync(null, 201, Ct));
        Assert.Equal("limit must be between 1 and 200.", zero.Message);
        Assert.Equal("limit must be between 1 and 200.", over.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Get_returns_the_whole_previous_text()
    {
        var id = await ManualAsync();
        var big = string.Concat(Enumerable.Range(0, 3_000).Select(i => (i % 10).ToString(System.Globalization.CultureInfo.InvariantCulture) + "abcdefghi"));
        await Apps().SetPrepAsync(id, big, "set_prep_document", Ct);
        await Apps().SetPrepAsync(id, "short", "set_prep_document", Ct);
        var last = (await RowsAsync("set_prep_document"))[^1];

        var detail = await Log().GetAsync(last.Id, Ct);

        Assert.NotNull(detail);
        Assert.Equal(big, JsonDocument.Parse(detail.Previous).RootElement.GetProperty("text").GetString());
        Assert.Equal(detail.Previous.Length, detail.Entry.PreviousLength);
        Assert.Null(await Log().GetAsync(last.Id + 1000, Ct));
    }
}
