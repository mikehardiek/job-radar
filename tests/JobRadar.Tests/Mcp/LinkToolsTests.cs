using JobRadar.App.Applications;
using JobRadar.Mcp;
using JobRadar.Tests.App;
using JobRadar.Tests.Data;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary><c>link_job</c> and <c>unlink_job</c> over the app world's fixture database.</summary>
[Trait("Category", "Integration")]
public sealed class LinkToolsTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private const string Company = "Invented Labs";
    private const string Title = "Platform Engineer";

    public LinkToolsTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps => new(Db.ConnectionString, Clock, new ApplicationOptions());

    private LinkTools Tools(string? connection = "use-fixture")
        => new(Apps, new DatabaseGate(connection == "use-fixture" ? Db.ConnectionString : connection, Clock), Clock,
            NullLogger<LinkTools>.Instance);

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    private async Task<long> ManualAsync(string company = Company)
        => (await Apps.CreateManualAsync(new ManualApplicationInput(company, Title, null, null, new DateOnly(2026, 12, 1), "Posting words."), "test", Ct))
            .Application.Id;

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);

        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.LinkJob(1, Company, 1, Ct)));
        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.UnlinkJob(1, Company, Ct)));
    }

    [Fact]
    public async Task Link_and_unlink_round_trip()
    {
        var job = await AddKeptAsync(title: Title, company: Company);
        var app = await ManualAsync();

        var linked = await Tools().LinkJob(app, Company, job, Ct);

        Assert.True(linked.Changed);
        Assert.Equal(job, linked.JobId);
        Assert.True(linked.Application.JobLinked);
        Assert.Null(linked.Message);

        var again = await Tools().LinkJob(app, Company, job, Ct);
        Assert.False(again.Changed);
        Assert.Equal($"Job {job} is already linked to application {app}; nothing changed.", again.Message);

        var unlinked = await Tools().UnlinkJob(app, Company, Ct);
        Assert.True(unlinked.Changed);
        Assert.Equal(job, unlinked.JobId);
        Assert.False(unlinked.Application.JobLinked);
        Assert.Null(unlinked.Message);

        var twice = await Tools().UnlinkJob(app, Company, Ct);
        Assert.False(twice.Changed);
        Assert.Null(twice.JobId);
        Assert.Equal($"Application {app} is not linked to a job; nothing changed.", twice.Message);

        var wrong = $"Application {app} is at {Company}, not \"Other Corp\". Call find_applications to get the right id.";
        Assert.Equal(wrong, await RefusedAsync(() => Tools().LinkJob(app, "Other Corp", job, Ct)));
        Assert.Equal(wrong, await RefusedAsync(() => Tools().UnlinkJob(app, "Other Corp", Ct)));
    }

    [Fact]
    public async Task Link_refuses_a_lead_and_another_company()
    {
        var job = await AddKeptAsync(title: Title, company: Company);
        var lead = (await Apps.CreateLeadAsync(new LeadInput(Company, Title, null, new DateOnly(2026, 12, 1), "Lead words.", null), "test", Ct)).Application.Id;

        Assert.Equal($"Application {lead} is a lead. Set its status first; a lead has no applied date.",
            await RefusedAsync(() => Tools().LinkJob(lead, Company, job, Ct)));

        var other = await ManualAsync("Northwind Lattice");
        Assert.Equal($"Job {job} is at {Company}, not Northwind Lattice; only a job at the application's company can be linked.",
            await RefusedAsync(() => Tools().LinkJob(other, "Northwind Lattice", job, Ct)));
        Assert.Null((await Apps.SummaryAsync(other, Ct)).JobId);
    }
}
