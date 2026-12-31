using System.Text.Json;
using JobRadar.App.Applications;
using JobRadar.App.Changes;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>
/// <c>list_changes</c> and <c>get_change</c> over this class's own fixture database; the clock reads Thursday 2026-12-10 15:00 UTC,
/// 09:00 local.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ChangeToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private static readonly DateOnly Today = new(2026, 12, 10);
    private const string TodayText = "2026-12-10 (Thursday)";
    private const string Company = "Invented Labs";

    private readonly TimeProvider _time = new McpClock(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApplicationService Apps => new(db.ConnectionString, _time, new ApplicationOptions());

    private DatabaseGate Gate(string? connection = "use-fixture") => new(connection == "use-fixture" ? db.ConnectionString : connection, _time);

    private ChangeTools Tools(string? connection = "use-fixture")
        => new(new ChangeLogService(db.ConnectionString), Gate(connection), _time, NullLogger<ChangeTools>.Instance);

    private PrepTools Prep() => new(Apps, Gate(), _time, NullLogger<PrepTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<long> ManualAsync()
        => (await Apps.CreateManualAsync(new ManualApplicationInput(Company, "Platform Engineer", null, null, Today.AddDays(-3), "Posting words."), "test", Ct)).Application.Id;

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    /// <summary>Sets the prep document to <paramref name="text"/>, then replaces it, and returns the change that kept it.</summary>
    private async Task<long> ReplacedPrepAsync(long app, string text)
    {
        await Prep().SetPrepDocument(app, Company, text, Ct);
        await Prep().SetPrepDocument(app, Company, "# Replaced", Ct);
        return (await Tools().ListChanges(app, 1, Ct)).Changes[0].ChangeId;
    }

    /// <summary>Every chunk of the change's previous values, stepping the offset by 4,000.</summary>
    private async Task<List<ChangeTextResult>> ChunksAsync(long change)
    {
        var chunks = new List<ChangeTextResult>();
        for (var offset = 0; ; offset += 4000)
        {
            var chunk = await Tools().GetChange(change, offset, Ct);
            chunks.Add(chunk);
            if (offset + 4000 >= chunk.Length) return chunks;
        }
    }

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);

        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.ListChanges(null, 50, Ct)));
        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.GetChange(1, 0, Ct)));
    }

    [Fact]
    public async Task Writes_appear_newest_first_with_the_tool_name()
    {
        var app = await ManualAsync();
        var note = (await Apps.AddNoteOnceAsync(app, Today, "Called.", "test", Ct)).Note;
        var gate = Gate();
        await new TrackerTools(Apps, gate, _time, NullLogger<TrackerTools>.Instance).SetStatus(app, Company, "interviewing", ct: Ct);
        await new NoteTools(Apps, gate, _time, NullLogger<NoteTools>.Instance).RemoveNote(app, Company, note.Id, Ct);

        var listed = await Tools().ListChanges(null, 50, Ct);

        Assert.Equal(TodayText, listed.Today);
        Assert.Equal(["remove_note", "set_status"], listed.Changes.Take(2).Select(c => c.Tool));
        var first = listed.Changes[0];
        Assert.Equal(app, first.ApplicationId);
        Assert.Equal("2026-12-10 09:00", first.At);
        Assert.Equal("restore_removed", first.UndoWith);
        Assert.Equal(0, first.PreviousLength);
        Assert.Equal(["remove_note"], (await Tools().ListChanges(app, 1, Ct)).Changes.Select(c => c.Tool));
        Assert.Equal("limit must be between 1 and 200.", await RefusedAsync(() => Tools().ListChanges(null, 0, Ct)));
        Assert.Equal("limit must be between 1 and 200.", await RefusedAsync(() => Tools().ListChanges(null, 201, Ct)));

        var status = listed.Changes[1];
        var detail = await Tools().GetChange(status.ChangeId, 0, Ct);
        Assert.Equal(("set_status", app, status.Summary, status.UndoWith), (detail.Tool, detail.ApplicationId, detail.Summary, detail.UndoWith));
        Assert.Equal("2026-12-10 09:00", detail.At);
        Assert.Equal(status.PreviousLength, detail.Length);
        Assert.Equal("applied", JsonDocument.Parse(detail.UntrustedPrevious).RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Get_change_names_the_job_like_list_changes()
    {
        long change;
        await using (var context = db.NewContext())
        {
            var row = new JobRadar.Data.Entities.ChangeLogRow
            {
                At = _time.GetUtcNow(), Tool = "unlink_job", ApplicationId = 41, JobId = 4242, Summary = "Unlinked application 41 from job 4242",
                UndoWith = "link_job", PreviousJson = "{\"job_id\":4242}",
            };
            context.ChangeLog.Add(row);
            await context.SaveChangesAsync(Ct);
            change = row.Id;
        }

        var detail = await Tools().GetChange(change, 0, Ct);

        Assert.Equal(4242, detail.JobId);
        Assert.Equal(4242, Assert.Single((await Tools().ListChanges(41, 50, Ct)).Changes).JobId);
        Assert.Equal(4242, JsonDocument.Parse(JsonSerializer.Serialize(detail)).RootElement.GetProperty("job_id").GetInt64());
    }

    [Fact]
    public async Task Get_change_reads_a_long_previous_text_in_chunks()
    {
        var app = await ManualAsync();
        var text = string.Concat(Enumerable.Range(0, 9000).Select(i => (char)('a' + i % 26)));
        var change = await ReplacedPrepAsync(app, text);

        var chunks = await ChunksAsync(change);

        Assert.Equal([0, 4000, 8000], chunks.Select(c => c.Offset));
        Assert.All(chunks, c => Assert.Equal(chunks[0].Length, c.Length));
        var whole = string.Concat(chunks.Select(c => c.UntrustedPrevious));
        Assert.Equal(whole.Length, chunks[0].Length);
        Assert.Equal(text, JsonDocument.Parse(whole).RootElement.GetProperty("text").GetString());
        Assert.Equal(4000, chunks[0].UntrustedPrevious.Length);

        Assert.Equal($"offset must be between 0 and {whole.Length}.", await RefusedAsync(() => Tools().GetChange(change, -1, Ct)));
        Assert.Equal($"offset must be between 0 and {whole.Length}.", await RefusedAsync(() => Tools().GetChange(change, whole.Length + 1, Ct)));
        Assert.Equal("Change 999999 does not exist.", await RefusedAsync(() => Tools().GetChange(999999, 0, Ct)));
    }

    [Fact]
    public async Task Get_change_chunks_never_split_a_surrogate_pair()
    {
        // The previous values are stored as {"text":"..."}: pad so the emoji's high surrogate is the 4,000th character (index
        // 3,999) and its low surrogate the 4,001st, straddling the first chunk boundary.
        const string prefix = "{\"text\":\"";
        var text = new string('a', 3999 - prefix.Length) + "\U0001F600" + "b";
        var app = await ManualAsync();
        var change = await ReplacedPrepAsync(app, text);

        var first = await Tools().GetChange(change, 0, Ct);
        var second = await Tools().GetChange(change, 4000, Ct);

        Assert.StartsWith(prefix, first.UntrustedPrevious, StringComparison.Ordinal);
        Assert.Equal(3999, first.UntrustedPrevious.Length);
        Assert.EndsWith("a", first.UntrustedPrevious, StringComparison.Ordinal);
        Assert.StartsWith("\U0001F600", second.UntrustedPrevious, StringComparison.Ordinal);
        var whole = first.UntrustedPrevious + second.UntrustedPrevious;
        Assert.Equal(first.Length, whole.Length);
        Assert.Equal(text, JsonDocument.Parse(whole).RootElement.GetProperty("text").GetString());
        Assert.Equal(whole.Length, (await Tools().ListChanges(app, 1, Ct)).Changes[0].PreviousLength);
    }
}
