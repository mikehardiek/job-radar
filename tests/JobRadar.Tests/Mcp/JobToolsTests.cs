using JobRadar.App.Actions;
using JobRadar.App.Inbox;
using JobRadar.Mcp;
using JobRadar.Tests.App;
using JobRadar.Tests.Data;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary>The inbox, shortlist and job tools over the app world's fixture database.</summary>
[Trait("Category", "Integration")]
public sealed class JobToolsTests : AppWorldBase, IClassFixture<SqlFixture>
{
    public JobToolsTests(SqlFixture db) : base(db)
    {
    }

    private JobTools Tools(string? connection = "use-fixture")
        => new(new InboxService(Db.ConnectionString, Clock),
            new DatabaseGate(connection == "use-fixture" ? Db.ConnectionString : connection, Clock), Clock,
            NullLogger<JobTools>.Instance);

    private ActionService Actions => new(Db.ConnectionString, Clock);

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);

        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.ListInbox(ct: Ct)));
        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.ListShortlist(Ct)));
        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.GetJob(1, ct: Ct)));
    }

    [Fact]
    public async Task List_inbox_returns_kept_jobs_best_first_a_page_at_a_time()
    {
        var low = await AddKeptAsync(score: 40, title: "Backend Engineer", hash: "h1");
        var high = await AddKeptAsync(score: 90, title: "Senior .NET Engineer", hash: "h2");

        var first = await Tools().ListInbox(first: 1, ct: Ct);

        Assert.Equal(2, first.Total);
        Assert.Equal([high], first.Jobs.Select(j => j.JobId));
        Assert.Equal(90, first.Jobs[0].Score);
        Assert.Equal("Senior .NET Engineer", first.Jobs[0].Title);
        Assert.True(first.HasMore);
        Assert.NotNull(first.Next);

        var second = await Tools().ListInbox(first: 1, after: first.Next, ct: Ct);

        Assert.Equal([low], second.Jobs.Select(j => j.JobId));
        Assert.False(second.HasMore);
    }

    [Fact]
    public async Task List_inbox_refuses_a_page_size_out_of_range()
    {
        Assert.Contains("between 1 and 50", await RefusedAsync(() => Tools().ListInbox(first: 0, ct: Ct)));
        Assert.Contains("between 1 and 50", await RefusedAsync(() => Tools().ListInbox(first: 51, ct: Ct)));
    }

    [Fact]
    public async Task List_shortlist_returns_the_interested_jobs()
    {
        var kept = await AddKeptAsync(score: 70, hash: "h1");
        var liked = await AddKeptAsync(score: 60, title: "Platform Engineer", hash: "h2");
        await Actions.MarkInterestedAsync(liked, Ct);

        var list = await Tools().ListShortlist(Ct);

        Assert.Equal([liked], list.Jobs.Select(j => j.JobId));
        Assert.Equal("interested", list.Jobs[0].Action);
        Assert.DoesNotContain(kept, list.Jobs.Select(j => j.JobId));
    }

    [Fact]
    public async Task Get_job_returns_the_score_reasons_and_facts_without_the_description_by_default()
    {
        var job = await AddKeptAsync(
            score: 41, hash: "h1", reasonsJson: """["stack hits 2 (+24)","salary published"]""",
            text: "<p>About the team.</p><p>You will build services in C#.</p>");

        var got = await Tools().GetJob(job, ct: Ct);

        Assert.Equal(job, got.Job.JobId);
        Assert.Equal(41, got.Job.Score);
        Assert.Equal(["stack hits 2 (+24)", "salary published"], got.Reasons.Select(r => r.Text));
        Assert.Equal([24, (int?)null], got.Reasons.Select(r => r.Points));
        Assert.Equal("new", got.State);
        Assert.Equal("About the team.\n\nYou will build services in C#.".Length, got.DescriptionLength);
        Assert.Null(got.UntrustedDescriptionText);
        Assert.Null(got.DescriptionOffset);
    }

    [Fact]
    public async Task Get_job_returns_the_description_as_plain_text_from_an_offset()
    {
        var job = await AddKeptAsync(hash: "h1", text: "<p>About the team.</p><p>You will build services in C#.</p>");

        var whole = await Tools().GetJob(job, include_description: true, ct: Ct);
        var rest = await Tools().GetJob(job, include_description: true, description_offset: 17, ct: Ct);

        Assert.Equal("About the team.\n\nYou will build services in C#.", whole.UntrustedDescriptionText);
        Assert.Equal(0, whole.DescriptionOffset);
        Assert.Equal("You will build services in C#.", rest.UntrustedDescriptionText);
        Assert.Contains("between 0 and", await RefusedAsync(
            () => Tools().GetJob(job, include_description: true, description_offset: 9999, ct: Ct)));
    }

    [Fact]
    public async Task Get_job_says_a_shortlisted_job_is_interested()
    {
        var job = await AddKeptAsync(hash: "h1");
        await Actions.MarkInterestedAsync(job, Ct);

        Assert.Equal("interested", (await Tools().GetJob(job, ct: Ct)).State);
    }

    [Fact]
    public async Task Get_job_refuses_an_unknown_id()
    {
        Assert.Equal("No job 987654.", await RefusedAsync(() => Tools().GetJob(987654, ct: Ct)));
    }
}
