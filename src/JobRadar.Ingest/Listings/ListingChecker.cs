namespace JobRadar.Ingest.Listings;

/// <summary>What a listing check needs to know about a job.</summary>
public sealed record ListingJob(long JobId, string AtsType, string AtsId, string Url, string? Tenant);

/// <summary>
/// Where a checker sends its request for one job. <see cref="Host"/> is the host the request goes to; the check is polite
/// per host (one request at a time, a delay between two, stopped after repeated errors).
/// </summary>
public abstract record ListingTarget(string Host);

/// <summary>A target that is one GET of <see cref="Url"/>.</summary>
public sealed record ApiTarget(string Host, string Url) : ListingTarget(Host);

/// <summary>What a check found. Only <see cref="Listed"/> and <see cref="NotListed"/> are stored.</summary>
public enum ListingState
{
    /// <summary>The source lists the posting.</summary>
    Listed,
    /// <summary>The source answered clearly and does not list the posting: it was taken down.</summary>
    NotListed,
    /// <summary>An error, timeout, unexpected status or unreadable body: nothing is stored and the job stays visible.</summary>
    Unknown,
}

/// <param name="Kind">How the request that decided it ended (for the per-host error stop).</param>
/// <param name="HttpStatus">That response's status; null after a timeout or network error.</param>
/// <param name="Cached">True when the answer came from a response already fetched in this run (no new request was sent).</param>
/// <param name="Html">The posting as the source formats it (HTML, unsanitized), when a listed answer carried it; else null.</param>
public sealed record ListingProbe(ListingState State, ListingHttpKind Kind, int? HttpStatus, bool Cached = false, string? Html = null)
{
    public static ListingProbe Unknown(ListingResponse r) => new(ListingState.Unknown, r.Kind, r.HttpStatus, r.Cached);
}

/// <summary>
/// Checks whether one source (keyed by <c>Jobs.AtsType</c>) still lists a job. One implementation per source; the
/// table, selection, CLI, run step and UI know nothing about sources.
/// </summary>
public interface IListingChecker
{
    /// <summary>The <c>Jobs.AtsType</c> this checker handles.</summary>
    string AtsType { get; }

    /// <summary>Where to check the job, or null when its stored URL and ids do not say (the job is not checkable).</summary>
    ListingTarget? TargetOf(ListingJob job);

    /// <summary>Checks the target. Never throws for HTTP, timeout, network or parse failures (they are Unknown).</summary>
    Task<ListingProbe> CheckAsync(ListingTarget target, ListingHttp http, CancellationToken ct);
}

/// <summary>The checkers that ship: Workday, Greenhouse, Lever, Ashby and Rippling.</summary>
public static class ListingCheckers
{
    public static IReadOnlyList<IListingChecker> All() =>
        [new WorkdayListingChecker(), new GreenhouseListingChecker(), new LeverListingChecker(), new AshbyListingChecker(),
            new RipplingListingChecker()];
}

/// <summary>Shared by the checkers whose answer is the status of one GET: 200 listed, 404 or 410 taken down.</summary>
public abstract class StatusListingChecker : IListingChecker
{
    public abstract string AtsType { get; }

    public abstract ListingTarget? TargetOf(ListingJob job);

    public async Task<ListingProbe> CheckAsync(ListingTarget target, ListingHttp http, CancellationToken ct)
    {
        var r = await http.GetAsync(((ApiTarget)target).Url, ct);
        return r.Kind switch
        {
            ListingHttpKind.Ok => new ListingProbe(ListingState.Listed, r.Kind, r.HttpStatus),
            ListingHttpKind.NotFound => new ListingProbe(ListingState.NotListed, r.Kind, r.HttpStatus),
            _ => ListingProbe.Unknown(r),
        };
    }
}
