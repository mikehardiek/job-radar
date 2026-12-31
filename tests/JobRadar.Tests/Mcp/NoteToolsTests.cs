using JobRadar.App.Applications;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary><c>update_note</c> and <c>remove_note</c> over this class's own fixture database; the clock reads Thursday 2026-12-10.</summary>
[Trait("Category", "Integration")]
public sealed class NoteToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private static readonly DateOnly Today = new(2026, 12, 10);
    private const string TodayText = "2026-12-10 (Thursday)";
    private const string Company = "Invented Labs";

    private readonly TimeProvider _time = new McpClock(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApplicationService Apps => new(db.ConnectionString, _time, new ApplicationOptions());

    private NoteTools Tools(string? connection = "use-fixture")
        => new(Apps, new DatabaseGate(connection == "use-fixture" ? db.ConnectionString : connection, _time), _time, NullLogger<NoteTools>.Instance);

    private RemovedTools Removed()
        => new(Apps, new DatabaseGate(db.ConnectionString, _time), _time, NullLogger<RemovedTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<long> ManualAsync(string company = Company)
        => (await Apps.CreateManualAsync(new ManualApplicationInput(company, "Platform Engineer", null, null, Today.AddDays(-3), "Posting words."), "test", Ct)).Application.Id;

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);

        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.UpdateNote(1, Company, 1, text: "x", ct: Ct)));
        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.RemoveNote(1, Company, 1, Ct)));
    }

    [Fact]
    public async Task Update_then_remove_then_restore_a_note()
    {
        var app = await ManualAsync();
        var note = (await Apps.AddNoteOnceAsync(app, Today.AddDays(-2), "Called the recruiter.", "test", Ct)).Note;

        var updated = await Tools().UpdateNote(app, Company, note.Id, on: "2026-12-09", text: "Called Dana Example.", ct: Ct);

        Assert.Equal(TodayText, updated.Today);
        Assert.Equal(app, updated.Application.Id);
        Assert.True(updated.Changed);
        Assert.Equal(note.Id, updated.Note.Id);
        Assert.Equal(new DateOnly(2026, 12, 9), updated.Note.On);
        Assert.Equal("Called Dana Example.", updated.Note.Text);

        var same = await Tools().UpdateNote(app, Company, note.Id, text: "Called Dana Example.", ct: Ct);
        Assert.False(same.Changed);

        var removed = await Tools().RemoveNote(app, Company, note.Id, Ct);
        Assert.True(removed.Removed);
        Assert.Null(removed.Message);
        Assert.Empty((await Apps.GetAsync(app, Ct)).NoteList);

        var back = await Removed().RestoreRemoved("note", note.Id, app, Company, Ct);
        Assert.True(back.Restored);
        Assert.Equal("Called Dana Example.", Assert.Single((await Apps.GetAsync(app, Ct)).NoteList).Text);

        Assert.Equal($"Application {app} is at {Company}, not \"Other Corp\". Call find_applications to get the right id.",
            await RefusedAsync(() => Tools().UpdateNote(app, "Other Corp", note.Id, text: "x", ct: Ct)));
        Assert.Equal($"Application {app} is at {Company}, not \"Other Corp\". Call find_applications to get the right id.",
            await RefusedAsync(() => Tools().RemoveNote(app, "Other Corp", note.Id, Ct)));
    }

    [Fact]
    public async Task Update_with_neither_part_is_refused()
    {
        var app = await ManualAsync();
        var note = (await Apps.AddNoteOnceAsync(app, Today, "Called.", "test", Ct)).Note;

        Assert.Equal("Nothing to change: give on or text.", await RefusedAsync(() => Tools().UpdateNote(app, Company, note.Id, ct: Ct)));
        Assert.Contains("cannot be after today", await RefusedAsync(() => Tools().UpdateNote(app, Company, note.Id, on: "2999-01-01", ct: Ct)));
    }
}

/// <summary>A clock for the tool tests, six hours behind UTC, so local times differ from stored ones.</summary>
internal sealed class McpClock(DateTimeOffset now) : TimeProvider
{
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Invented-06", TimeSpan.FromHours(-6), "Invented", "Invented");

    public override DateTimeOffset GetUtcNow() => now;

    public override TimeZoneInfo LocalTimeZone => Zone;
}
