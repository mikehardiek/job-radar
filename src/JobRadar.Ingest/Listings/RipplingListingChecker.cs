using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobRadar.Ingest.Listings;

/// <summary>
/// Rippling: GET <c>https://api.rippling.com/platform/api/ats/v1/board/{board}/jobs/{uuid}</c>, the public job board's
/// posting; 200 listed, 404 or 410 taken down. The board and uuid come from an <c>ats.rippling.com/{board}/jobs/{uuid}</c>
/// URL, else from the stored tenant (the board) and a uuid ats id. A 200 also carries the posting as Rippling formats
/// it (<c>description.role</c> then <c>description.company</c>, HTML), returned on <see cref="ListingProbe.Html"/>: the
/// snapshot's text for Rippling has every line break removed. A 200 whose body is not a JSON object is unknown.
/// </summary>
public sealed partial class RipplingListingChecker : IListingChecker
{
    private const string ApiHost = "api.rippling.com";

    [GeneratedRegex(@"^https?://ats\.rippling\.com/(?<board>[^/?#]+)/jobs/(?<id>[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})(?:[/?#]|$)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PostingUrl();

    [GeneratedRegex(@"^https?://[^/]*rippling\.com/", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 100)]
    private static partial Regex AnyRippling();

    public string AtsType => "rippling";

    public ListingTarget? TargetOf(ListingJob job)
    {
        var url = job.Url.Trim();
        var m = PostingUrl().Match(url);
        if (m.Success) return Api(m.Groups["board"].Value, m.Groups["id"].Value);
        if (!AnyRippling().IsMatch(url) && !string.IsNullOrWhiteSpace(job.Tenant) && !job.Tenant.Contains(':')
            && !job.Tenant.Contains('/') && Guid.TryParse(job.AtsId, out _))
            return Api(job.Tenant, job.AtsId);
        return null;
    }

    private static ApiTarget Api(string board, string id) => new(ApiHost, $"https://{ApiHost}/platform/api/ats/v1/board/{board}/jobs/{id}");

    public async Task<ListingProbe> CheckAsync(ListingTarget target, ListingHttp http, CancellationToken ct)
    {
        var r = await http.GetAsync(((ApiTarget)target).Url, ct);
        return r.Kind switch
        {
            ListingHttpKind.Ok => Read(r),
            ListingHttpKind.NotFound => new ListingProbe(ListingState.NotListed, r.Kind, r.HttpStatus),
            _ => ListingProbe.Unknown(r),
        };
    }

    private static ListingProbe Read(ListingResponse r)
    {
        if (string.IsNullOrWhiteSpace(r.Body)) return new ListingProbe(ListingState.Unknown, ListingHttpKind.Other, r.HttpStatus);
        try
        {
            using var doc = JsonDocument.Parse(r.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new ListingProbe(ListingState.Unknown, ListingHttpKind.Other, r.HttpStatus);
            string? html = null;
            if (doc.RootElement.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.Object)
            {
                var parts = new[] { Part(d, "role"), Part(d, "company") }.Where(p => p is not null).ToList();
                html = parts.Count == 0 ? null : string.Concat(parts);
            }
            return new ListingProbe(ListingState.Listed, r.Kind, r.HttpStatus, Html: html);
        }
        catch (JsonException)
        {
            return new ListingProbe(ListingState.Unknown, ListingHttpKind.Other, r.HttpStatus);
        }
    }

    private static string? Part(JsonElement description, string name)
        => description.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString())
            ? p.GetString()
            : null;
}
