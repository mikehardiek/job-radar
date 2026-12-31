using JobRadar.App.Applications;

namespace JobRadar.Mcp;

/// <summary>
/// The guard every write that names an application passes first: the caller also names the row's current company, and the
/// write is refused when it is not that company (<see cref="ApplicationService.SameCompany"/>), so a mistyped or invented id
/// cannot change another application.
/// </summary>
internal static class ApplicationGuard
{
    /// <summary>
    /// The row's summary, when <paramref name="company"/> is its company; otherwise a refusal naming the row's real company. A
    /// removed row is refused with <see cref="RemovedMessage"/>, so the caller learns to restore it rather than that it does not
    /// exist. Reads the summary alone, so no round text or prep document is loaded or rendered on the way to a write.
    /// </summary>
    public static async Task<ApplicationSummary> CheckAsync(ApplicationService apps, long id, string? company, CancellationToken ct)
    {
        var any = await apps.SummaryAnyAsync(id, ct).ConfigureAwait(false);
        Check(id, company, any.Summary.Company);
        if (any.RemovedAt is not null) throw new TrackerRuleException(RemovedMessage(id));
        return any.Summary;
    }

    /// <summary>
    /// As <see cref="CheckAsync"/>, for an application that may be removed (delete and restore): the summary whether or not it is
    /// removed, with when it was.
    /// </summary>
    public static async Task<RemovableSummary> CheckAnyAsync(ApplicationService apps, long id, string? company, CancellationToken ct)
    {
        var any = await apps.SummaryAnyAsync(id, ct).ConfigureAwait(false);
        Check(id, company, any.Summary.Company);
        return any;
    }

    /// <summary>The refusal of a write on a removed application, worded as <see cref="ApplicationService.RemovedApplicationMessage"/>.</summary>
    public static string RemovedMessage(long id) =>
        $"Application {id} was removed. Restore it with restore_removed (kind application, item_id {id}), then change it; nothing was changed.";

    private static void Check(long id, string? company, string actual)
    {
        if (!ApplicationService.SameCompany(company, actual))
        {
            throw new TrackerRuleException($"Application {id} is at {actual}, not \"{company}\". Call find_applications to get the right id.");
        }
    }
}
