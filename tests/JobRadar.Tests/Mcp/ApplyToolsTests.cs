using JobRadar.App.Actions;
using JobRadar.App.Applications;
using JobRadar.App.Inbox;
using JobRadar.Mcp;
using JobRadar.Tests.App;
using JobRadar.Tests.Data;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

/// <summary><c>mark_applied</c> over the app world's fixture database.</summary>
[Trait("Category", "Integration")]
public sealed class ApplyToolsTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private const string Company = "Invented Labs";
    private const string Title = "Platform Engineer";

    public ApplyToolsTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps => new(Db.ConnectionString, Clock, new ApplicationOptions());

    private ActionService Actions => new(Db.ConnectionString, Clock);

    private ApplyTools Tools(string? connection = "use-fixture")
        => new(Apps, new DatabaseGate(connection == "use-fixture" ? Db.ConnectionString : connection, Clock), Clock,
            NullLogger<ApplyTools>.Instance);

    private static async Task<string> RefusedAsync(Func<Task> call) => (await Assert.ThrowsAsync<McpException>(call)).Message;

    [Fact]
    public async Task Every_call_checks_the_gate()
    {
        var tools = Tools(connection: null);

        Assert.Equal(DatabaseGate.NoConnection, await RefusedAsync(() => tools.MarkApplied(1, Company, ct: Ct)));
    }

    [Fact]
    public async Task Mark_applied_creates_once_and_takes_the_job_off_the_shortlist()
    {
        var job = await AddKeptAsync(title: Title, company: Company);
        await Actions.MarkInterestedAsync(job, Ct);
        var shortlist = new JobTools(new InboxService(Db.ConnectionString, Clock), new DatabaseGate(Db.ConnectionString, Clock), Clock,
            NullLogger<JobTools>.Instance);
        Assert.Contains(job, (await shortlist.ListShortlist(Ct)).Jobs.Select(j => j.JobId));

        var first = await Tools().MarkApplied(job, Company, ct: Ct);

        Assert.True(first.Created);
        Assert.NotNull(first.Application);
        Assert.Null(first.Message);
        Assert.DoesNotContain(job, (await shortlist.ListShortlist(Ct)).Jobs.Select(j => j.JobId));

        var second = await Tools().MarkApplied(job, Company, ct: Ct);

        Assert.False(second.Created);
        Assert.Equal(first.Application!.Id, second.Application!.Id);
        Assert.Equal("This job was already marked applied; nothing changed. Use update_details or correct_application to change it.", second.Message);
    }

    [Fact]
    public async Task Mark_applied_refuses_another_company()
    {
        var job = await AddKeptAsync(title: Title, company: Company);

        var message = await RefusedAsync(() => Tools().MarkApplied(job, "Other Corp", ct: Ct));

        Assert.Equal($"Job {job} is at {Company}, not \"Other Corp\". Call get_job or list_shortlist to get the right id.", message);
        Assert.Empty((await Apps.ListAsync(Ct)).InMotion);
    }

    [Fact]
    public async Task Second_same_title_job_at_the_company_is_shown_as_existing_not_returned()
    {
        var one = await AddKeptAsync(title: Title, company: Company, hash: "a1");
        var two = await AddKeptAsync(title: Title, company: Company, hash: "a2");
        var first = await Tools().MarkApplied(one, Company, ct: Ct);

        var held = await Tools().MarkApplied(two, Company, ct: Ct);

        Assert.False(held.Created);
        Assert.Null(held.Application);
        Assert.Equal([first.Application!.Id], held.Existing!.Select(a => a.Id));
        Assert.StartsWith("Open applications at this company already exist, so nothing was marked.", held.Message);
        Assert.Single((await Apps.OpenAtCompanyAsync(Company, Ct)));

        var forced = await Tools().MarkApplied(two, Company, confirm_new: true, ct: Ct);

        Assert.True(forced.Created);
        Assert.NotEqual(first.Application.Id, forced.Application!.Id);
    }

    [Fact]
    public async Task A_manual_row_for_the_same_role_is_shown_as_existing()
    {
        var job = await AddKeptAsync(title: Title, company: Company);
        var manual = await Apps.CreateManualAsync(
            new ManualApplicationInput(Company, Title, null, null, new DateOnly(2026, 12, 1), "Posting words."), "test", Ct);

        var held = await Tools().MarkApplied(job, Company, ct: Ct);

        Assert.False(held.Created);
        Assert.Null(held.Application);
        Assert.Equal([manual.Application.Id], held.Existing!.Select(a => a.Id));
    }

    [Fact]
    public async Task Resume_variant_and_a_future_date_are_handled()
    {
        var job = await AddKeptAsync(title: Title, company: Company);

        var future = await RefusedAsync(() => Tools().MarkApplied(job, Company, applied_on: "2999-01-01", ct: Ct));
        Assert.Contains("cannot be after today", future);

        var made = await Tools().MarkApplied(job, Company, resume_variant: "Backend", ct: Ct);
        Assert.True(made.Created);
        Assert.Equal("Backend", (await Apps.SummaryAsync(made.Application!.Id, Ct)).ResumeVariant);
    }

    [Fact]
    public async Task Mark_applied_on_a_job_with_a_removed_application_names_restore_first()
    {
        var job = await AddKeptAsync(title: Title, company: Company);
        var first = await Tools().MarkApplied(job, Company, ct: Ct);
        await Apps.DeleteApplicationAsync(first.Application!.Id, "test", Ct);
        await Apps.CreateManualAsync(new ManualApplicationInput(Company, "Data Engineer", null, null, new DateOnly(2026, 12, 1), "Posting words."), "test", Ct);

        var message = await RefusedAsync(() => Tools().MarkApplied(job, Company, ct: Ct));

        Assert.Equal(ApplicationService.RemovedApplicationMessage(job, first.Application.Id), message);
        Assert.Equal(message, await RefusedAsync(() => Tools().MarkApplied(job, Company, confirm_new: true, ct: Ct)));
        Assert.Single(await Apps.OpenAtCompanyAsync(Company, Ct));
    }

    [Fact]
    public async Task Mark_applied_result_carries_the_job_id_and_existing_rows_show_theirs()
    {
        var one = await AddKeptAsync(title: Title, company: Company, hash: "b1");
        var two = await AddKeptAsync(title: Title, company: Company, hash: "b2");

        var first = await Tools().MarkApplied(one, Company, ct: Ct);
        using var made = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(first));
        Assert.Equal(one, made.RootElement.GetProperty("job_id").GetInt64());

        var held = await Tools().MarkApplied(two, Company, ct: Ct);
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(held));
        Assert.Equal(two, json.RootElement.GetProperty("job_id").GetInt64());
        var row = Assert.Single(json.RootElement.GetProperty("existing").EnumerateArray());
        Assert.Equal(one, row.GetProperty("jobId").GetInt64());
    }
}
