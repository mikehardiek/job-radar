using System.ComponentModel;
using JobRadar.App.Applications;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace JobRadar.Mcp;

/// <summary>
/// <c>mark_applied</c>: records that a radar job was applied to. Every call checks the database gate, then runs its body
/// through <see cref="ToolErrors"/>; the job's company is checked first, like the write tools check an application's.
/// </summary>
[McpServerToolType]
public sealed class ApplyTools(ApplicationService apps, DatabaseGate gate, TimeProvider time, ILogger<ApplyTools> log)
{
    private const string AlreadyMarked =
        "This job was already marked applied; nothing changed. Use update_details or correct_application to change it.";

    private const string OpenExist =
        "Open applications at this company already exist, so nothing was marked. Show them to the user: if one of them is this job, "
        + "do not call again; if this is a different role, call again with confirm_new true.";

    [McpServerTool(Name = "mark_applied", Title = "Mark applied", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Records that a job from the radar was applied to: a tracker application is created from it with a copy of the "
        + "posting, and the job leaves the shortlist. Takes the job_id and its company, as get_job or list_shortlist show them; "
        + "refused when the company is not the job's. A job already marked applied is returned unchanged (created false). When "
        + "other open applications exist at the company and confirm_new is not true, nothing is marked and they are returned in "
        + "existing: show them to the user, and call again with confirm_new true only for a different role. applied_on is "
        + "yyyy-MM-dd in the user's local time, today by default, and not in the future. Refused when the job's application was "
        + "removed: restore that one with restore_removed. A job marked by mistake is undone with delete_application. Call get_job "
        + "or list_shortlist first for the id.")]
    public Task<AddResult> MarkApplied(
        [Description("The job id, from get_job, list_shortlist or list_inbox.")] long job_id,
        [Description("The job's company, as get_job returned it. Refused when it is not the company of the id.")] string company,
        [Description("The date applied, yyyy-MM-dd in the user's local time. Default today.")] string? applied_on = null,
        [Description("The resume variant sent, if any, for example Backend.")] string? resume_variant = null,
        [Description("True only after the user confirmed this is a different role than the open applications at the company.")] bool confirm_new = false,
        CancellationToken ct = default)
        => RunAsync(async today =>
        {
            var on = Dates.Resolve(applied_on, today, "applied_on");
            var job = await apps.JobCompanyAsync(job_id, ct).ConfigureAwait(false);
            if (!ApplicationService.SameCompany(company, job.Company))
            {
                throw new TrackerRuleException(
                    $"Job {job_id} is at {job.Company}, not \"{company}\". Call get_job or list_shortlist to get the right id.");
            }

            // Before the open rows: a job whose application was removed gets that one restored, never a second one.
            if (await apps.RemovedApplicationForJobAsync(job_id, ct).ConfigureAwait(false) is { } removed)
            {
                throw new TrackerRuleException(ApplicationService.RemovedApplicationMessage(job_id, removed));
            }

            var label = TrackerTools.Label(today);
            if (await apps.ApplicationForJobAsync(job_id, ct).ConfigureAwait(false) is { } existing)
            {
                return new AddResult(label, false, ApplicationView.Of(existing), null, AlreadyMarked, job_id);
            }

            if (!confirm_new)
            {
                var open = await apps.OpenAtCompanyAsync(job.Company, ct).ConfigureAwait(false);
                if (open.Count > 0)
                {
                    return new AddResult(label, false, null, ApplicationView.WithJobIds(open), OpenExist, job_id);
                }
            }

            var made = await apps.ApplyToJobAsync(job_id, new AppliedInput(resume_variant, on), "mark_applied", ct).ConfigureAwait(false);
            return new AddResult(
                label, made.Created, ApplicationView.Of(made.Application), null, made.Created ? null : AlreadyMarked, job_id);
        }, ct);

    private Task<T> RunAsync<T>(Func<DateOnly, Task<T>> body, CancellationToken ct)
        => ToolErrors.RunAsync(async () =>
        {
            await gate.EnsureReadyAsync(ct).ConfigureAwait(false);
            return await body(DateOnly.FromDateTime(time.GetLocalNow().DateTime)).ConfigureAwait(false);
        }, log);
}
