using System.ComponentModel;
using JobRadar.App.Applications;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace JobRadar.Mcp;

/// <summary>
/// Linking an application to a radar job and unlinking it. Every call checks the database gate, then runs its body through
/// <see cref="ToolErrors"/>; both take the application id and its current company (<see cref="ApplicationGuard"/>).
/// </summary>
[McpServerToolType]
public sealed class LinkTools(ApplicationService apps, DatabaseGate gate, TimeProvider time, ILogger<LinkTools> log)
{
    private const string FindFirst =
        " Call find_applications first; when more than one row could be the one meant, ask the user which.";
    private const string IdHelp = "The application id, from find_applications or list_applications.";
    private const string CompanyHelp =
        "The row's current company, as find_applications returned it. Refused when it is not the company of the id.";

    [McpServerTool(Name = "link_job", Title = "Link job", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Links an application made outside the radar to the radar job it was for, so the job counts as applied and "
        + "leaves the inbox and shortlist. The job must be at the application's company and have no application of its own; "
        + "refused for a lead and for an application already linked to another job (unlink_job first). An application with no "
        + "posting text gets the job's. Company and title stay as they are. Linking the job it already has changes nothing "
        + "(changed false). unlink_job undoes it. Call get_job or list_inbox for the job id." + FindFirst)]
    public Task<LinkResult> LinkJob(
        [Description(IdHelp)] long id,
        [Description(CompanyHelp)] string company,
        [Description("The radar job id, from get_job, list_inbox or list_shortlist.")] long job_id,
        CancellationToken ct = default)
        => RunAsync(async today =>
        {
            await ApplicationGuard.CheckAsync(apps, id, company, ct).ConfigureAwait(false);
            var outcome = await apps.LinkJobAsync(id, job_id, "link_job", ct).ConfigureAwait(false);
            var message = outcome.Changed ? null : $"Job {job_id} is already linked to application {id}; nothing changed.";
            return new LinkResult(TrackerTools.Label(today), ApplicationView.Of(outcome.Application), outcome.JobId, outcome.Changed, message);
        }, ct);

    [McpServerTool(Name = "unlink_job", Title = "Unlink job", Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Takes the radar job off an application, for example one linked to the wrong job. The application keeps its "
        + "copy of the posting, and the job counts as not applied again. job_id in the result "
        + "is the job it had. An application with no job changes nothing (changed false). link_job undoes it." + FindFirst)]
    public Task<LinkResult> UnlinkJob(
        [Description(IdHelp)] long id,
        [Description(CompanyHelp)] string company,
        CancellationToken ct = default)
        => RunAsync(async today =>
        {
            await ApplicationGuard.CheckAsync(apps, id, company, ct).ConfigureAwait(false);
            var outcome = await apps.UnlinkJobAsync(id, "unlink_job", ct).ConfigureAwait(false);
            var message = outcome.Changed ? null : $"Application {id} is not linked to a job; nothing changed.";
            return new LinkResult(TrackerTools.Label(today), ApplicationView.Of(outcome.Application), outcome.JobId, outcome.Changed, message);
        }, ct);

    private Task<T> RunAsync<T>(Func<DateOnly, Task<T>> body, CancellationToken ct)
        => ToolErrors.RunAsync(async () =>
        {
            await gate.EnsureReadyAsync(ct).ConfigureAwait(false);
            return await body(DateOnly.FromDateTime(time.GetLocalNow().DateTime)).ConfigureAwait(false);
        }, log);
}
