using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace JobRadar.Ingest.Listings;

/// <summary>How one listing request ended (the same classes as <see cref="WorkdayFetchKind"/>).</summary>
public enum ListingHttpKind
{
    /// <summary>200.</summary>
    Ok,
    /// <summary>404 or 410.</summary>
    NotFound,
    /// <summary>429: the host asks us to stop.</summary>
    RateLimited,
    /// <summary>403, 5xx, a timeout or a network error: three in a row stop the host.</summary>
    Blocked,
    /// <summary>Any other status.</summary>
    Other,
}

/// <param name="Body">The body of a 200; null otherwise.</param>
/// <param name="Cached">True when the response was fetched earlier in this run.</param>
public sealed record ListingResponse(ListingHttpKind Kind, int? HttpStatus, string? Body, bool Cached = false);

/// <summary>
/// The listing check's HTTP, with the Workday lookup's conventions: <c>Accept: application/json</c>, the configured user
/// agent and a per-request timeout (<see cref="WorkdayLookupOptions"/>). Never throws for HTTP, timeout or network
/// failures; only the caller's cancellation escapes. One instance lives for one check run, so <see cref="GetCachedAsync"/>
/// fetches a URL at most once per run.
/// </summary>
public sealed class ListingHttp : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _userAgent;
    private readonly ConcurrentDictionary<string, Lazy<Task<ListingResponse>>> _cache = new(StringComparer.Ordinal);

    public ListingHttp(HttpMessageHandler handler, WorkdayLookupOptions options)
    {
        _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)) };
        _userAgent = options.UserAgent;
    }

    public Task<ListingResponse> GetAsync(string url, CancellationToken ct) => SendAsync(HttpMethod.Get, url, null, ct);

    public Task<ListingResponse> PostJsonAsync(string url, string json, CancellationToken ct) => SendAsync(HttpMethod.Post, url, json, ct);

    /// <summary>A GET of <paramref name="url"/>, sent once per run; later calls get the same response marked cached.</summary>
    public async Task<ListingResponse> GetCachedAsync(string url, CancellationToken ct)
    {
        var first = false;
        var lazy = _cache.GetOrAdd(url, u => new Lazy<Task<ListingResponse>>(() =>
        {
            first = true;
            return GetAsync(u, ct);
        }));
        var response = await lazy.Value;
        return first ? response : response with { Cached = true };
    }

    private async Task<ListingResponse> SendAsync(HttpMethod method, string url, string? json, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        try
        {
            using var response = await _http.SendAsync(request, ct);
            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return new(ListingHttpKind.NotFound, status, null);
            if (status == 429) return new(ListingHttpKind.RateLimited, status, null);
            if (response.StatusCode == HttpStatusCode.Forbidden || status >= 500) return new(ListingHttpKind.Blocked, status, null);
            if (response.StatusCode != HttpStatusCode.OK) return new(ListingHttpKind.Other, status, null);
            return new(ListingHttpKind.Ok, status, await response.Content.ReadAsStringAsync(ct));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(ListingHttpKind.Blocked, null, null); // the request timed out
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            return new(ListingHttpKind.Blocked, null, null);
        }
    }

    public void Dispose() => _http.Dispose();
}
