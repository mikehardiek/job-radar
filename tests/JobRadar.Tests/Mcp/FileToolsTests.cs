using System.Text;
using System.Text.Json;
using JobRadar.App.Applications;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>The file tools over this class's own fixture database and its own temp folders with invented file names.</summary>
[Trait("Category", "Integration")]
public sealed class FileToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private const string Company = "Invented Labs";

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n% invented sample\n%%EOF\n");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"jr-file-tools-{Guid.NewGuid():N}");

    // 15:00 UTC is 09:00 in this invented zone six hours behind.
    private readonly LocalClock _time = new(
        new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero),
        TimeZoneInfo.CreateCustomTimeZone("Invented Minus Six", TimeSpan.FromHours(-6), "Invented Minus Six", "Invented Minus Six"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Allowed => Path.Combine(_root, "allowed");

    private ApplicationService Apps => new(db.ConnectionString, _time, new ApplicationOptions());

    private FileTools Tools(string? connection = "use-fixture", IReadOnlyList<string>? folders = null)
        => new(Apps, new DatabaseGate(connection == "use-fixture" ? db.ConnectionString : connection, _time),
            new FileFolders(folders ?? [Allowed]), _time, NullLogger<FileTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(Allowed, "resumes"));
        Directory.CreateDirectory(Path.Combine(_root, "outside"));
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }

    private async Task<long> ManualAsync(string company = Company)
        => (await Apps.CreateManualAsync(
            new ManualApplicationInput(company, "Platform Engineer", null, null, new DateOnly(2026, 12, 7), "Posting words."), "test", Ct)).Application.Id;

    private static string Write(string path, byte[] bytes)
    {
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    [Fact]
    public async Task Find_then_attach_a_pdf_and_list_it_with_local_time()
    {
        var app = await ManualAsync();
        var path = Write(Path.Combine(Allowed, "resumes", "invented-cv.pdf"), Pdf);
        Write(Path.Combine(Allowed, "other-notes.md"), "# notes"u8.ToArray());

        var found = await Tools().FindFiles("cv", Ct);

        Assert.Equal([Allowed], found.Folders);
        Assert.Equal([path], found.Files.Select(f => f.UntrustedPath));
        Assert.Equal(Pdf.Length, found.Files[0].SizeBytes);
        Assert.False(found.MoreMatches);
        Assert.False(found.WalkStopped);
        var foundJson = JsonSerializer.Serialize(found);
        Assert.Contains("\"untrusted_path\"", foundJson);
        Assert.Contains("\"more_matches\"", foundJson);
        Assert.Contains("\"walk_stopped\"", foundJson);

        var attached = await Tools().AttachFile(app, Company, path, "resume", Ct);

        Assert.True(attached.Created);
        Assert.Null(attached.Message);
        Assert.Equal(app, attached.Application.Id);
        Assert.Equal("invented-cv.pdf", attached.File.UntrustedFileName);
        Assert.Equal("resume", attached.File.Kind);

        var list = await Tools().ListFiles(app, Ct);

        var item = Assert.Single(list.Files);
        Assert.Equal(app, list.ApplicationId);
        Assert.Equal(attached.File.Id, item.Id);
        Assert.Equal("resume", item.Kind);
        Assert.Equal("invented-cv.pdf", item.UntrustedFileName);
        Assert.Equal(FileRules.PdfType, item.ContentType);
        Assert.Equal(Pdf.Length, item.SizeBytes);
        Assert.Equal("2026-12-10 09:00", item.UploadedAt);
        var json = JsonSerializer.Serialize(list);
        Assert.Contains("\"untrusted_file_name\"", json);
        Assert.Contains("\"uploaded_at\"", json);
        Assert.Contains("\"application_id\"", json);
    }

    [Fact]
    public async Task Attaching_the_same_content_again_adds_nothing()
    {
        var app = await ManualAsync();
        var first = Write(Path.Combine(Allowed, "invented-cv.pdf"), Pdf);
        var copy = Write(Path.Combine(Allowed, "resumes", "renamed-copy.pdf"), Pdf);
        var original = await Tools().AttachFile(app, Company, first, "resume", Ct);

        var again = await Tools().AttachFile(app, Company, copy, "other", Ct);

        Assert.False(again.Created);
        Assert.Equal(original.File.Id, again.File.Id);
        Assert.Equal("This file is already attached as resume (invented-cv.pdf); nothing was added.", again.Message);
        Assert.Single((await Tools().ListFiles(app, Ct)).Files);
    }

    [Fact]
    public async Task A_file_outside_the_folders_or_with_a_bad_type_is_refused()
    {
        var app = await ManualAsync();
        var outside = Write(Path.Combine(_root, "outside", "invented-cv.pdf"), Pdf);
        var exe = Write(Path.Combine(Allowed, "invented-tool.exe"), [0x4D, 0x5A, 0x00]);
        var fake = Write(Path.Combine(Allowed, "fake.pdf"), "not a pdf at all"u8.ToArray());

        Assert.StartsWith("That file is not inside an allowed folder", await RefusedAsync(() => Tools().AttachFile(app, Company, outside, "resume", Ct)));
        Assert.Equal("Only PDF, DOCX, TXT and MD files can be attached.", await RefusedAsync(() => Tools().AttachFile(app, Company, exe, "resume", Ct)));
        Assert.Equal("The file is not a PDF.", await RefusedAsync(() => Tools().AttachFile(app, Company, fake, "resume", Ct)));
        Assert.Equal(
            "kind must be one of: resume, cover_letter, other.",
            await RefusedAsync(() => Tools().AttachFile(app, Company, Path.Combine(Allowed, "invented-cv.pdf"), "portfolio", Ct)));
        Assert.Empty((await Tools().ListFiles(app, Ct)).Files);
    }

    [Fact]
    public async Task A_file_locked_by_another_program_is_refused_readably()
    {
        var app = await ManualAsync();
        var path = Write(Path.Combine(Allowed, "invented-cv.pdf"), Pdf);

        string message;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            message = await RefusedAsync(() => Tools().AttachFile(app, Company, path, "resume", Ct));
        }

        Assert.Equal("Could not read the file: it may be open in another program or not readable.", message);
        Assert.Empty((await Tools().ListFiles(app, Ct)).Files);
    }

    [Fact]
    public async Task Attach_text_stores_utf8_and_refuses_paths_in_the_name()
    {
        var app = await ManualAsync();
        const string Text = "Dear Invented Labs,\n\nCafé résumé, as sent.";

        var stored = await Tools().AttachText(app, Company, "cover_letter", "cover-letter.md", Text, Ct);

        Assert.True(stored.Created);
        Assert.Equal("cover_letter", stored.File.Kind);
        Assert.Equal("cover-letter.md", stored.File.UntrustedFileName);
        Assert.Equal(FileRules.MarkdownType, stored.File.ContentType);
        Assert.Equal(Encoding.UTF8.GetByteCount(Text), stored.File.SizeBytes);
        var bytes = (await Apps.GetFileAsync(app, stored.File.Id, Ct))!.Content;
        Assert.Equal(new UTF8Encoding(false).GetBytes(Text), bytes);

        foreach (var bad in new[] { "letters\\cover.md", "letters/cover.md", "cover.pdf", "c:x.md", "" })
        {
            Assert.Equal(
                "file_name must be a plain name ending .txt or .md.",
                await RefusedAsync(() => Tools().AttachText(app, Company, "cover_letter", bad, Text, Ct)));
        }

        Assert.Equal("text is required.", await RefusedAsync(() => Tools().AttachText(app, Company, "cover_letter", "empty.txt", "", Ct)));
        Assert.Equal(
            "kind must be one of: resume, cover_letter, other.",
            await RefusedAsync(() => Tools().AttachText(app, Company, "letter", "cover.txt", Text, Ct)));

        var plain = await Tools().AttachText(app, Company, "other", "NOTES.TXT", "plain words", Ct);
        Assert.Equal(FileRules.TextType, plain.File.ContentType);

        var again = await Tools().AttachText(app, Company, "other", "again.md", Text, Ct);
        Assert.False(again.Created);
        Assert.Equal("This file is already attached as cover_letter (cover-letter.md); nothing was added.", again.Message);
        Assert.Equal(2, (await Tools().ListFiles(app, Ct)).Files.Count);
    }

    [Fact]
    public async Task File_tools_without_folders_say_how_to_set_them_up()
    {
        var app = await ManualAsync();
        var path = Write(Path.Combine(Allowed, "invented-cv.pdf"), Pdf);
        var tools = Tools(folders: []);
        var none = new FileFolders([]).NoneMessage;

        Assert.Equal(none, await RefusedAsync(() => tools.FindFiles(null, Ct)));
        Assert.Equal(none, await RefusedAsync(() => tools.AttachFile(app, Company, path, "resume", Ct)));

        var text = await tools.AttachText(app, Company, "cover_letter", "cover.txt", "Words as sent.", Ct);
        Assert.True(text.Created);
    }

    [Fact]
    public async Task Remove_file_and_wrong_company_and_gate()
    {
        var app = await ManualAsync();
        var path = Write(Path.Combine(Allowed, "invented-cv.pdf"), Pdf);
        var file = (await Tools().AttachFile(app, Company, path, "resume", Ct)).File.Id;
        var tools = Tools();

        var wrong = new List<Func<Task>>
        {
            () => tools.AttachFile(app, "Other Corp", path, "resume", Ct),
            () => tools.AttachText(app, "Other Corp", "other", "note.txt", "Words.", Ct),
            () => tools.RemoveFile(app, "Other Corp", file, Ct),
        };
        foreach (var call in wrong)
        {
            Assert.Contains("not \"Other Corp\"", await RefusedAsync(call));
        }

        Assert.Single((await tools.ListFiles(app, Ct)).Files);

        var removed = await tools.RemoveFile(app, Company, file, Ct);
        Assert.True(removed.Removed);
        Assert.Equal(app, removed.Application.Id);
        Assert.Empty((await tools.ListFiles(app, Ct)).Files);
        Assert.False((await tools.RemoveFile(app, Company, file, Ct)).Removed);
        Assert.Equal($"File 999999 does not exist on application {app}.", await RefusedAsync(() => tools.RemoveFile(app, Company, 999999, Ct)));
        Assert.Equal("Application 999999 does not exist.", await RefusedAsync(() => tools.ListFiles(999999, Ct)));

        var gated = Tools(connection: null);
        var calls = new List<Func<Task>>
        {
            () => gated.FindFiles("cv", Ct),
            () => gated.AttachFile(app, Company, path, "resume", Ct),
            () => gated.AttachText(app, Company, "other", "note.txt", "Words.", Ct),
            () => gated.ListFiles(app, Ct),
            () => gated.RemoveFile(app, Company, file, Ct),
        };
        foreach (var call in calls)
        {
            Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(call));
        }
    }

    private sealed class LocalClock(DateTimeOffset now, TimeZoneInfo zone) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => zone;
    }
}
