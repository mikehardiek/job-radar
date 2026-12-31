using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobRadar.Ingest.Listings;

/// <summary>
/// Ashby: GET <c>https://api.ashbyhq.com/posting-api/job-board/{board}</c>, the board's current postings, once per board
/// per run (<see cref="ListingHttp.GetCachedAsync"/>). Listed when a posting's <c>id</c> is the job's id; taken down when
/// the board reads and has no such posting. The board and id come from the job URL.
/// </summary>
public sealed partial class AshbyListingChecker : IListingChecker
{
    private const string ApiHost = "api.ashbyhq.com";

    private sealed record Target(string BoardUrl, Guid Id) : ListingTarget(ApiHost);

    [GeneratedRegex(@"^https?://jobs\.ashbyhq\.com/(?<board>[^/?#]+)/(?<id>[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})(?:[/?#]|$)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PostingUrl();

    public string AtsType => "ashby";

    public ListingTarget? TargetOf(ListingJob job)
    {
        var m = PostingUrl().Match(job.Url.Trim());
        return m.Success ? new Target($"https://{ApiHost}/posting-api/job-board/{m.Groups["board"].Value}", Guid.Parse(m.Groups["id"].Value)) : null;
    }

    public async Task<ListingProbe> CheckAsync(ListingTarget target, ListingHttp http, CancellationToken ct)
    {
        var t = (Target)target;
        var r = await http.GetCachedAsync(t.BoardUrl, ct);
        if (r.Kind != ListingHttpKind.Ok) return ListingProbe.Unknown(r);
        if (Ids(r.Body) is not { } ids) return new ListingProbe(ListingState.Unknown, ListingHttpKind.Other, r.HttpStatus, r.Cached);
        return new ListingProbe(ids.Contains(t.Id) ? ListingState.Listed : ListingState.NotListed, r.Kind, r.HttpStatus, r.Cached);
    }

    /// <summary>The ids of the board's postings, or null when the body is not an object with a <c>jobs</c> array.</summary>
    private static HashSet<Guid>? Ids(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("jobs", out var jobs)
                || jobs.ValueKind != JsonValueKind.Array)
                return null;
            var ids = new HashSet<Guid>();
            foreach (var j in jobs.EnumerateArray())
            {
                if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    && Guid.TryParse(id.GetString(), out var g))
                    ids.Add(g);
            }
            return ids;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
