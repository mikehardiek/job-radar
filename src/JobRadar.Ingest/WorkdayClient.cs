using System.Net;
using System.Net.Http.Headers;
using JobRadar.Core.Workday;

namespace JobRadar.Ingest;

/// <summary>How one detail request ended.</summary>
public enum WorkdayFetchKind
{
    Ok,
    /// <summary>404 or 410: the posting is not there (gone after a second one).</summary>
    NotFound,
    /// <summary>429: the host asks us to stop.</summary>
    RateLimited,
    /// <summary>403, 5xx, a timeout or a network error: three in a row stop the host.</summary>
    Blocked,
    /// <summary>Any other status, or a 200 without a readable <c>jobPostingInfo</c>.</summary>
    Other,
}

/// <param name="HttpStatus">Null after a timeout or network error.</param>
/// <param name="Detail">Set only when <see cref="Kind"/> is <see cref="WorkdayFetchKind.Ok"/>.</param>
public sealed record WorkdayFetch(WorkdayFetchKind Kind, int? HttpStatus, WorkdayDetail? Detail);

/// <summary>
/// One GET of a Workday CXS job endpoint with <c>Accept: application/json</c>, the configured user agent and a
/// per-request timeout. Never throws for HTTP, timeout or network failures; only the caller's cancellation escapes.
/// </summary>
public sealed class WorkdayClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _userAgent;

    public WorkdayClient(HttpMessageHandler handler, WorkdayLookupOptions options)
    {
        _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)) };
        _userAgent = options.UserAgent;
    }

    public async Task<WorkdayFetch> FetchAsync(WorkdayJobRef job, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, job.ApiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                return new WorkdayFetch(WorkdayFetchKind.NotFound, status, null);
            if (status == 429) return new WorkdayFetch(WorkdayFetchKind.RateLimited, status, null);
            if (response.StatusCode == HttpStatusCode.Forbidden || status >= 500)
                return new WorkdayFetch(WorkdayFetchKind.Blocked, status, null);
            if (!response.IsSuccessStatusCode) return new WorkdayFetch(WorkdayFetchKind.Other, status, null);

            var detail = WorkdayDetailParser.Parse(await response.Content.ReadAsStringAsync(ct));
            return detail is null
                ? new WorkdayFetch(WorkdayFetchKind.Other, status, null)
                : new WorkdayFetch(WorkdayFetchKind.Ok, status, detail);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WorkdayFetch(WorkdayFetchKind.Blocked, null, null); // the request timed out
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            return new WorkdayFetch(WorkdayFetchKind.Blocked, null, null);
        }
    }

    public void Dispose() => _http.Dispose();
}
