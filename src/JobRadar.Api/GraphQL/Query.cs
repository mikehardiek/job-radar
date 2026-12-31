using HotChocolate;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using JobRadar.Api.GraphQL.Types;
using JobRadar.Api.Runs;
using JobRadar.App.Applications;
using JobRadar.App.Inbox;

namespace JobRadar.Api.GraphQL;

/// <summary>Reads: the inbox (a Relay connection), a job, the shortlist, the applications tracker and run state.</summary>
public sealed class Query
{
    [GraphQLDescription("Kept jobs best first, without marked, applied or excluded ones (and their true copies). At most 100 per page.")]
    [UsePaging(typeof(InboxItem), MaxPageSize = GraphQLSetup.MaxPageSize, DefaultPageSize = GraphQLSetup.DefaultPageSize,
        IncludeTotalCount = false, AllowBackwardPagination = false)]
    public async Task<Connection<InboxItem>> GetInbox(
        InboxFilterInput? filter, int? first, string? after, [Service] InboxService inbox, CancellationToken ct)
    {
        var page = await inbox.ListAsync(InboxFilterInput.ToFilter(filter), first ?? GraphQLSetup.DefaultPageSize, after, ct);
        var edges = page.Items.Select((item, i) => (IEdge<InboxItem>)new Edge<InboxItem>(item, page.Cursors[i])).ToList();
        var info = new ConnectionPageInfo(page.HasMore, after is not null, edges.Count > 0 ? edges[0].Cursor : null, edges.Count > 0 ? edges[^1].Cursor : null);
        return new Connection<InboxItem>(edges, info, edges.Count);
    }

    [GraphQLDescription("How many jobs the inbox holds under the filter (all pages).")]
    public Task<int> GetInboxCount(InboxFilterInput? filter, [Service] InboxService inbox, CancellationToken ct) =>
        inbox.CountAsync(InboxFilterInput.ToFilter(filter), ct);

    [GraphQLDescription("A job with its sanitized posting, score reasons and facts; null when there is no such job.")]
    public Task<JobDetail?> GetJob(long id, [Service] InboxService inbox, CancellationToken ct) => inbox.DetailAsync(id, ct);

    [GraphQLDescription("The interested jobs best first (by score, as the inbox ranks), ties by newest mark, one entry per true copy.")]
    public Task<IReadOnlyList<InboxItem>> GetShortlist([Service] InboxService inbox, CancellationToken ct) => inbox.ShortlistAsync(ct);

    [GraphQLDescription("The tracker in its three sections.")]
    public Task<ApplicationSections> GetApplications([Service] ApplicationService applications, CancellationToken ct) => applications.ListAsync(ct);

    [GraphQLDescription("One application with its posting copy, files, answers, notes, contacts, rounds and prep document; null when there is no such application.")]
    public async Task<ApplicationDetail?> GetApplication(long id, [Service] ApplicationService applications, CancellationToken ct)
    {
        try
        {
            return await applications.GetAsync(id, ct);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    [GraphQLDescription("Scheduled rounds of open applications dated today through today plus days (1 to 60), and overdue ones; overdue first, then soonest.")]
    public Task<IReadOnlyList<UpcomingRound>> GetUpcomingRounds([Service] ApplicationService applications, CancellationToken ct, int days = 7) =>
        applications.UpcomingAsync(days, ct);

    [GraphQLDescription("The latest run of any outcome, and the latest that succeeded.")]
    public Task<LastRuns> GetLastRun([Service] RunStatusReader runs, CancellationToken ct) => runs.LastAsync(ct);

    [GraphQLDescription("The last successful backup export (time and folder name); null when none was recorded.")]
    public Task<BackupInfo?> GetLastBackup([Service] RunStatusReader runs, CancellationToken ct) => runs.LastBackupAsync(ct);
}
