using System.Text.Json;
using JobRadar.App.Applications;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>The prep document tools over this class's own fixture database; the local clock reads Thursday 2026-12-10 15:00.</summary>
[Trait("Category", "Integration")]
public sealed class PrepToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private static readonly DateOnly Today = new(2026, 12, 10);
    private const string TodayText = "2026-12-10 (Thursday)";
    private const string Company = "Invented Labs";

    private readonly LocalClock _time = new(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApplicationService Apps => new(db.ConnectionString, _time, new ApplicationOptions());

    private PrepTools Tools(string? connection = "use-fixture")
        => new(Apps, new DatabaseGate(connection == "use-fixture" ? db.ConnectionString : connection, _time), _time, NullLogger<PrepTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<long> ManualAsync(string company = Company)
        => (await Apps.CreateManualAsync(new ManualApplicationInput(company, "Platform Engineer", null, "Backend", Today.AddDays(-3), "Posting words."), "test", Ct)).Application.Id;

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);
        var calls = new List<Func<Task>>
        {
            () => tools.GetPrepDocument(1, ct: Ct),
            () => tools.SetPrepDocument(1, Company, "# Prep", Ct),
            () => tools.AppendPrepDocument(1, Company, "More.", 0, Ct),
            () => tools.RestorePrepDocument(1, Company, 0, Ct),
        };

        foreach (var call in calls)
        {
            Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(call));
        }
    }

    [Fact]
    public async Task Get_an_empty_document()
    {
        var app = await ManualAsync();

        var result = await Tools().GetPrepDocument(app, ct: Ct);

        Assert.Equal(TodayText, result.Today);
        Assert.Equal(app, result.ApplicationId);
        Assert.Equal(0, result.Length);
        Assert.Equal("", result.UntrustedText);
        Assert.Null(result.UpdatedAt);
        Assert.False(result.HasPrevious);
    }

    [Fact]
    public async Task Set_then_get_in_chunks_with_local_updated_at()
    {
        var app = await ManualAsync();
        var text = string.Concat(Enumerable.Range(0, 10_000).Select(i => (char)('a' + i % 26)));

        var set = await Tools().SetPrepDocument(app, Company, text, Ct);
        Assert.Equal(TodayText, set.Today);
        Assert.True(set.Changed);
        Assert.Equal(10_000, set.Length);
        Assert.Equal(Company, set.Application.Company);

        var first = await Tools().GetPrepDocument(app, ct: Ct);
        Assert.Equal(10_000, first.Length);
        Assert.Equal(0, first.Offset);
        Assert.Equal(text[..4000], first.UntrustedText);
        Assert.Equal("2026-12-10 15:00", first.UpdatedAt);
        Assert.False(first.HasPrevious);

        var last = await Tools().GetPrepDocument(app, offset: 8000, ct: Ct);
        Assert.Equal(text[8000..], last.UntrustedText);

        Assert.Contains("offset", await RefusedAsync(() => Tools().GetPrepDocument(app, offset: 10_001, ct: Ct)), StringComparison.Ordinal);
        Assert.Contains("\"untrusted_text\"", JsonSerializer.Serialize(first), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chunks_stepped_by_4000_never_split_or_lose_a_surrogate_pair()
    {
        const string Emoji = "😀";
        var app = await ManualAsync();
        var text = new string('a', 3999) + Emoji + new string('b', 3999) + "c" + new string('d', 10);
        await Tools().SetPrepDocument(app, Company, text, Ct);

        var first = await Tools().GetPrepDocument(app, ct: Ct);
        var second = await Tools().GetPrepDocument(app, offset: 4000, ct: Ct);
        var third = await Tools().GetPrepDocument(app, offset: 8000, ct: Ct);

        Assert.Equal(new string('a', 3999), first.UntrustedText);
        Assert.Equal(Emoji + new string('b', 3999), second.UntrustedText);
        Assert.Equal("c" + new string('d', 10), third.UntrustedText);
        Assert.Equal(text, first.UntrustedText + second.UntrustedText + third.UntrustedText);
    }

    [Fact]
    public async Task Set_with_the_same_text_changes_nothing()
    {
        var app = await ManualAsync();
        await Tools().SetPrepDocument(app, Company, "# Prep", Ct);

        var again = await Tools().SetPrepDocument(app, Company, "# Prep", Ct);

        Assert.False(again.Changed);
        Assert.False(again.HasPrevious);
    }

    [Fact]
    public async Task Append_with_the_length_read_adds_the_text()
    {
        var app = await ManualAsync();
        await Tools().SetPrepDocument(app, Company, "# Prep\n", Ct);
        var read = await Tools().GetPrepDocument(app, ct: Ct);

        var appended = await Tools().AppendPrepDocument(app, Company, "- Ask about on-call.\n", read.Length, Ct);

        Assert.Equal(TodayText, appended.Today);
        Assert.True(appended.Changed);
        Assert.Equal("# Prep\n- Ask about on-call.\n".Length, appended.Length);
        Assert.True(appended.HasPrevious);
        Assert.Equal("# Prep\n- Ask about on-call.\n", (await Apps.GetPrepAsync(app, false, Ct)).Text);
    }

    [Fact]
    public async Task A_stale_expected_length_message_reaches_the_client()
    {
        var app = await ManualAsync();
        await Tools().SetPrepDocument(app, Company, "# Prep\n", Ct);

        var message = await RefusedAsync(() => Tools().AppendPrepDocument(app, Company, "More.", 3, Ct));

        Assert.Equal("The prep document is 7 characters, not 3. Read it again before adding to it.", message);
        Assert.Equal("# Prep\n", (await Apps.GetPrepAsync(app, false, Ct)).Text);
    }

    [Fact]
    public async Task Restore_swaps_with_the_previous_version_and_previous_can_be_read()
    {
        var app = await ManualAsync();
        await Tools().SetPrepDocument(app, Company, "First version.", Ct);
        await Tools().SetPrepDocument(app, Company, "Second version.", Ct);

        var previous = await Tools().GetPrepDocument(app, previous: true, ct: Ct);
        Assert.Equal("First version.", previous.UntrustedText);
        Assert.True(previous.Previous);

        var restored = await Tools().RestorePrepDocument(app, Company, "Second version.".Length, Ct);

        Assert.True(restored.Changed);
        Assert.Equal("First version.".Length, restored.Length);
        Assert.Equal("First version.", (await Tools().GetPrepDocument(app, ct: Ct)).UntrustedText);

        var none = await ManualAsync("Sample Works");
        Assert.Equal("There is no previous version to restore.", await RefusedAsync(() => Tools().RestorePrepDocument(none, "Sample Works", 0, Ct)));
    }

    [Fact]
    public async Task Writes_refused_when_company_does_not_match_id()
    {
        var app = await ManualAsync();
        await Tools().SetPrepDocument(app, Company, "First version.", Ct);
        await Tools().SetPrepDocument(app, Company, "Kept text.", Ct);
        var tools = Tools();
        var calls = new List<Func<Task>>
        {
            () => tools.SetPrepDocument(app, "Sample Works", "Other text.", Ct),
            () => tools.AppendPrepDocument(app, "Sample Works", "More.", 10, Ct),
            () => tools.RestorePrepDocument(app, "Sample Works", 10, Ct),
        };

        foreach (var call in calls)
        {
            var message = await RefusedAsync(call);
            Assert.Contains(Company, message, StringComparison.Ordinal);
            Assert.Contains("find_applications", message, StringComparison.Ordinal);
        }

        Assert.Equal("Kept text.", (await Apps.GetPrepAsync(app, false, Ct)).Text);
    }

    private sealed class LocalClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
