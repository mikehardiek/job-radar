using JobRadar.App.Applications;
using JobRadar.Data.Entities;
using JobRadar.Data.Export;
using JobRadar.Tests.App;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Data;

/// <summary>DeletedAt stamps and the query filters that hide removed rows (and everything under a removed application).</summary>
public sealed class SoftDeleteTests : AppWorldBase, IClassFixture<SqlFixture>
{
    public SoftDeleteTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps => new(Db.ConnectionString, Clock, new ApplicationOptions { DeadAfterDays = 21 });

    private sealed record Seeded(long App, long Note, long Answer, long Contact, long File, long Round);

    private static ApplicationRow NewApp(string company = "Invented Labs") => new()
    {
        Company = company, CompanyNorm = company.ToLowerInvariant(), Title = "Platform Engineer", TitleNorm = "platform engineer",
        Status = ApplicationStatus.Applied, Source = "ui",
    };

    private async Task<Seeded> SeedAsync()
    {
        await using var db = Db.NewContext();
        var app = NewApp();
        db.Applications.Add(app);
        await db.SaveChangesAsync(Ct);

        var note = new ApplicationNoteRow { ApplicationId = app.Id, On = new DateOnly(2026, 12, 1), Text = "A note.", CreatedAt = Now, UpdatedAt = Now };
        var answer = new ApplicationAnswerRow { ApplicationId = app.Id, Position = 1, Question = "Why us?", Answer = "Because.", CreatedAt = Now, UpdatedAt = Now };
        var contact = new ApplicationContactRow { ApplicationId = app.Id, Name = "Dana Example", Relationship = ContactRelationships.Recruiter, CreatedAt = Now, UpdatedAt = Now };
        var file = new ApplicationFileRow
        {
            ApplicationId = app.Id, Kind = ApplicationFileKinds.Resume, FileName = "resume.pdf", ContentType = "application/pdf", SizeBytes = 3,
            Sha256 = new string('a', 64), Content = [1, 2, 3], UploadedAt = Now,
        };
        var round = new InterviewRoundRow { ApplicationId = app.Id, On = new DateOnly(2026, 12, 20), Kind = RoundKinds.Technical, CreatedAt = Now, UpdatedAt = Now };
        db.AddRange(note, answer, contact, file, round);
        db.PrepDocuments.Add(new PrepDocumentRow { ApplicationId = app.Id, Text = "# Plan", UpdatedAt = Now });
        await db.SaveChangesAsync(Ct);
        db.InterviewRoundContacts.Add(new InterviewRoundContactRow { RoundId = round.Id, ContactId = contact.Id });
        await db.SaveChangesAsync(Ct);
        return new Seeded(app.Id, note.Id, answer.Id, contact.Id, file.Id, round.Id);
    }

    private async Task StampAsync(string table, long id) =>
        await ExecRawAsync($"UPDATE [{table}] SET DeletedAt = SYSUTCDATETIME() WHERE Id = {id}");

    private async Task ExecRawAsync(string sql)
    {
        await using var db = Db.NewContext();
        await db.Database.ExecuteSqlRawAsync(sql, Ct);
    }

    private async Task<int[]> CountsAsync(bool unfiltered)
    {
        await using var db = Db.NewContext();
        IQueryable<T> Q<T>(IQueryable<T> q) where T : class => unfiltered ? q.IgnoreQueryFilters() : q;
        return
        [
            await Q(db.Applications).CountAsync(Ct),
            await Q(db.ApplicationNotes).CountAsync(Ct),
            await Q(db.ApplicationAnswers).CountAsync(Ct),
            await Q(db.ApplicationContacts).CountAsync(Ct),
            await Q(db.ApplicationFiles).CountAsync(Ct),
            await Q(db.InterviewRounds).CountAsync(Ct),
            await Q(db.InterviewRoundContacts).CountAsync(Ct),
            await Q(db.PrepDocuments).CountAsync(Ct),
        ];
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Removed_application_hides_it_and_everything_under_it()
    {
        var s = await SeedAsync();

        await StampAsync("Applications", s.App);

        Assert.Equal(new[] { 0, 0, 0, 0, 0, 0, 0, 0 }, await CountsAsync(unfiltered: false));
        Assert.Equal(new[] { 1, 1, 1, 1, 1, 1, 1, 1 }, await CountsAsync(unfiltered: true));
        await using var db = Db.NewContext();
        Assert.Null((await db.ApplicationNotes.IgnoreQueryFilters().SingleAsync(Ct)).DeletedAt);
        Assert.Null((await db.ApplicationAnswers.IgnoreQueryFilters().SingleAsync(Ct)).DeletedAt);
        Assert.Null((await db.ApplicationContacts.IgnoreQueryFilters().SingleAsync(Ct)).DeletedAt);
        Assert.Null((await db.ApplicationFiles.IgnoreQueryFilters().SingleAsync(Ct)).DeletedAt);
        Assert.NotNull((await db.Applications.IgnoreQueryFilters().SingleAsync(Ct)).DeletedAt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Removed_child_is_hidden_alone()
    {
        var s = await SeedAsync();

        await StampAsync("ApplicationNotes", s.Note);

        await using var db = Db.NewContext();
        Assert.Equal(0, await db.ApplicationNotes.CountAsync(Ct));
        Assert.Equal(1, await db.ApplicationAnswers.CountAsync(Ct));
        Assert.Equal(1, await db.Applications.CountAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Removed_contact_hides_its_round_links_only()
    {
        var s = await SeedAsync();

        await StampAsync("ApplicationContacts", s.Contact);

        await using var db = Db.NewContext();
        Assert.Equal(0, await db.InterviewRoundContacts.CountAsync(Ct));
        Assert.Equal(1, await db.InterviewRoundContacts.IgnoreQueryFilters().CountAsync(Ct));
        Assert.Equal(s.Round, (await db.InterviewRounds.SingleAsync(Ct)).Id);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Get_file_and_get_answer_do_not_return_removed_rows()
    {
        var s = await SeedAsync();
        Assert.NotNull(await Apps.GetFileAsync(s.App, s.File, Ct));
        Assert.NotNull(await Apps.GetAnswerAsync(s.App, s.Answer, Ct));

        await StampAsync("ApplicationFiles", s.File);
        await StampAsync("ApplicationAnswers", s.Answer);
        Assert.Null(await Apps.GetFileAsync(s.App, s.File, Ct));
        Assert.Null(await Apps.GetAnswerAsync(s.App, s.Answer, Ct));

        await ExecRawAsync($"UPDATE ApplicationFiles SET DeletedAt = NULL WHERE Id = {s.File}; UPDATE ApplicationAnswers SET DeletedAt = NULL WHERE Id = {s.Answer}");
        await StampAsync("Applications", s.App);
        Assert.Null(await Apps.GetFileAsync(s.App, s.File, Ct));
        Assert.Null(await Apps.GetAnswerAsync(s.App, s.Answer, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Export_leaves_out_removed_applications()
    {
        long kept, removed;
        await using (var db = Db.NewContext())
        {
            var a = NewApp("Invented Labs");
            var b = NewApp("Northwind Lattice");
            db.Applications.AddRange(a, b);
            await db.SaveChangesAsync(Ct);
            (kept, removed) = (a.Id, b.Id);
        }

        await StampAsync("Applications", removed);

        await using var read = Db.NewContext();
        using var ms = new MemoryStream();
        await ApplicationExporter.ExportAsync(read, ms, Ct);
        var json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("Invented Labs", json);
        Assert.DoesNotContain("Northwind Lattice", json);
        Assert.True(kept > 0);
    }
}
