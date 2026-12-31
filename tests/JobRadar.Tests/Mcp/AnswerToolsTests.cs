using System.Text.Json;
using JobRadar.App.Applications;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>The application answer tools over this class's own fixture database.</summary>
[Trait("Category", "Integration")]
public sealed class AnswerToolsTests(SqlFixture db) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private const string Company = "Invented Labs";

    private readonly LocalClock _time = new(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApplicationService Apps => new(db.ConnectionString, _time, new ApplicationOptions());

    private AnswerTools Tools(string? connection = "use-fixture")
        => new(Apps, new DatabaseGate(connection == "use-fixture" ? db.ConnectionString : connection, _time), _time,
            NullLogger<AnswerTools>.Instance);

    public async ValueTask InitializeAsync()
    {
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<long> ManualAsync(string company = Company)
        => (await Apps.CreateManualAsync(
            new ManualApplicationInput(company, "Platform Engineer", null, null, new DateOnly(2026, 12, 7), "Posting words."), "test", Ct)).Application.Id;

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    private static AnswerInput[] Pairs(params (string Q, string A)[] pairs) => [.. pairs.Select(p => new AnswerInput(p.Q, p.A))];

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);
        var calls = new List<Func<Task>>
        {
            () => tools.AddAnswers(1, Company, Pairs(("Q", "A")), Ct),
            () => tools.ListAnswers(1, Ct),
            () => tools.GetAnswer(1, 1, ct: Ct),
            () => tools.UpdateAnswer(1, Company, 1, "Q", null, Ct),
            () => tools.RemoveAnswer(1, Company, 1, Ct),
            () => tools.ReorderAnswers(1, Company, [1], Ct),
        };

        foreach (var call in calls)
        {
            Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(call));
        }
    }

    [Fact]
    public async Task Answers_add_list_get_update_reorder_remove()
    {
        var app = await ManualAsync();

        var added = await Tools().AddAnswers(app, Company, Pairs(("Why us?", "Because."), ("Salary?", "Open.")), Ct);

        Assert.Equal(2, added.Added.Count);
        Assert.Empty(added.Skipped);
        Assert.Equal(app, added.Application.Id);
        Assert.Equal([0, 1], added.Added.Select(a => a.Position));

        var again = await Tools().AddAnswers(app, Company, Pairs(("Why us?", "Because.")), Ct);
        Assert.Empty(again.Added);
        Assert.Single(again.Skipped);

        var list = await Tools().ListAnswers(app, Ct);
        Assert.Equal(["Why us?", "Salary?"], list.Answers.Select(a => a.UntrustedQuestion));
        var json = JsonSerializer.Serialize(list);
        Assert.Contains("\"untrusted_question\"", json);
        Assert.Contains("\"untrusted_answer\"", json);
        Assert.Contains("\"answer_length\"", json);
        Assert.Contains("\"application_id\"", json);

        var first = list.Answers[0].Id;
        var second = list.Answers[1].Id;
        var got = await Tools().GetAnswer(app, first, ct: Ct);
        Assert.Equal("Because.", got.UntrustedAnswer);
        Assert.Equal(8, got.AnswerLength);
        Assert.Equal(0, got.Offset);

        var updated = await Tools().UpdateAnswer(app, Company, first, null, "Because reasons.", Ct);
        Assert.Equal("Why us?", updated.Answer.UntrustedQuestion);
        Assert.Equal("Because reasons.", updated.Answer.UntrustedAnswer);

        var reordered = await Tools().ReorderAnswers(app, Company, [second, first], Ct);
        Assert.Equal([second, first], reordered.Answers.Select(a => a.Id));

        var removed = await Tools().RemoveAnswer(app, Company, second, Ct);
        Assert.True(removed.Removed);
        Assert.Equal([first], (await Tools().ListAnswers(app, Ct)).Answers.Select(a => a.Id));
        Assert.False((await Tools().RemoveAnswer(app, Company, second, Ct)).Removed);
        Assert.Equal($"Answer 999999 does not exist on application {app}.", await RefusedAsync(() => Tools().RemoveAnswer(app, Company, 999999, Ct)));
        Assert.Equal($"Answer {second} does not exist on application {app}.", await RefusedAsync(() => Tools().GetAnswer(app, second, ct: Ct)));
    }

    [Fact]
    public async Task Long_answers_are_cut_in_the_list_and_read_whole_in_chunks()
    {
        var app = await ManualAsync();
        var text = string.Concat(Enumerable.Range(0, 9000).Select(i => (char)('a' + i % 26)));
        var added = await Tools().AddAnswers(app, Company, Pairs(("Essay?", text)), Ct);
        var id = added.Added[0].Id;

        var item = (await Tools().ListAnswers(app, Ct)).Answers.Single();

        Assert.Equal(2000, item.UntrustedAnswer.Length);
        Assert.True(item.Truncated);
        Assert.Equal(9000, item.AnswerLength);

        var a = await Tools().GetAnswer(app, id, 0, Ct);
        var b = await Tools().GetAnswer(app, id, 4000, Ct);
        var c = await Tools().GetAnswer(app, id, 8000, Ct);

        Assert.Equal(text, a.UntrustedAnswer + b.UntrustedAnswer + c.UntrustedAnswer);
        Assert.Equal(4000, a.UntrustedAnswer.Length);
        Assert.Equal(1000, c.UntrustedAnswer.Length);
        Assert.Equal("offset must be between 0 and 9000.", await RefusedAsync(() => Tools().GetAnswer(app, id, 9001, Ct)));
        Assert.False((await Tools().AddAnswers(app, Company, Pairs(("Short?", "Yes.")), Ct)).Added[0].Truncated);
    }

    [Fact]
    public async Task Answer_writes_refused_when_company_does_not_match_id()
    {
        var app = await ManualAsync();
        var id = (await Tools().AddAnswers(app, Company, Pairs(("Q?", "A.")), Ct)).Added[0].Id;
        var tools = Tools();

        var calls = new List<Func<Task>>
        {
            () => tools.AddAnswers(app, "Other Corp", Pairs(("Q2?", "A2.")), Ct),
            () => tools.UpdateAnswer(app, "Other Corp", id, "New?", null, Ct),
            () => tools.RemoveAnswer(app, "Other Corp", id, Ct),
            () => tools.ReorderAnswers(app, "Other Corp", [id], Ct),
        };

        foreach (var call in calls)
        {
            Assert.Contains("not \"Other Corp\"", await RefusedAsync(call));
        }

        var left = (await tools.ListAnswers(app, Ct)).Answers.Single();
        Assert.Equal("Q?", left.UntrustedQuestion);
        Assert.Equal("A.", left.UntrustedAnswer);
    }

    private sealed class LocalClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
