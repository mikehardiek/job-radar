using System.Net.Http.Headers;
using System.Reflection;
using JobRadar.Core.Ingest;

namespace JobRadar.Ingest;

public sealed class HttpStapplySource : IStapplySource
{
    private readonly HttpClient _http;
    private readonly IngestOptions _options;

    public HttpStapplySource(HttpClient http, IngestOptions options)
    {
        _http = http;
        _options = options;
        var version = typeof(HttpStapplySource).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "0.0.0";
        _http.DefaultRequestHeaders.UserAgent.Clear();
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("JobRadar", version));
    }

    public Task<string> GetManifestJsonAsync(CancellationToken ct) => WithRetry(async t =>
    {
        using var resp = await _http.GetAsync(_options.ManifestUrl, t);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(t);
    }, ct);

    public async Task<IReadOnlyDictionary<string, SliceHead>> HeadAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        var result = new Dictionary<string, SliceHead>(StringComparer.Ordinal);
        foreach (var url in urls.Distinct(StringComparer.Ordinal))
        {
            try
            {
                result[url] = await WithRetry(async t =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Head, url);
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, t);
                    resp.EnsureSuccessStatusCode();
                    return new SliceHead(resp.Headers.ETag?.Tag, resp.Content.Headers.ContentLength);
                }, ct);
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return result;
    }

    public string ParquetLocation(SliceInfo s) => s.ParquetUrl;

    private async Task<T> WithRetry<T>(Func<CancellationToken, Task<T>> op, CancellationToken ct)
    {
        var attempts = Math.Max(1, _options.HttpRetries);
        for (var i = 1; ; i++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(_options.HttpTimeoutSeconds));
            try { return await op(cts.Token); }
            catch (Exception ex) when (i < attempts && !ct.IsCancellationRequested
                && (ex is HttpRequestException { StatusCode: not System.Net.HttpStatusCode.NotFound } || ex is OperationCanceledException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * i), ct);
            }
        }
    }
}
