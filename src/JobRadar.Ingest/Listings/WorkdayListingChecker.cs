using System.Text.Encodings.Web;
using System.Text.Json;
using JobRadar.Core.Workday;

namespace JobRadar.Ingest.Listings;

/// <summary>
/// Workday: POST the career site's CXS search (<see cref="WorkdayJobRef.SearchUrl"/>) with the requisition id as the
/// search text. Listed when a returned posting's <c>externalPath</c> is exactly the job's own path; taken down when the
/// answer is a readable 200 with no such posting and every match was returned (total no more than the postings returned).
/// A job whose path has no requisition id is not checkable.
/// </summary>
public sealed class WorkdayListingChecker : IListingChecker
{
    private const int Limit = 20;

    /// <summary>Pages read per search at most (100 postings): enough for a generic title on one company's site.</summary>
    private const int MaxPages = 5;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record Target(WorkdayJobRef Job, string RequisitionId) : ListingTarget(Job.Host);

    public string AtsType => "workday";

    public ListingTarget? TargetOf(ListingJob job)
        => WorkdayUrl.TryParse(job.Url, out var r) && r.RequisitionId is { } id ? new Target(r, id) : null;

    /// <summary>
    /// Searches in turn until one finds the job's own path: the requisition id, the id without a "-1" style suffix (some
    /// career sites' search does not match "JR1636-1" but does match "JR1636"), then the title words from the path. Taken
    /// down only when every search answered completely without it; an error, or a search with more matches than returned,
    /// makes the answer unknown.
    /// </summary>
    public async Task<ListingProbe> CheckAsync(ListingTarget target, ListingHttp http, CancellationToken ct)
    {
        var t = (Target)target;
        var own = Unescape(t.Job.ExternalPath);
        var complete = true;
        ListingResponse? last = null;
        foreach (var text in SearchTexts(t))
        {
            // Pages of up to MaxPages: a generic title ("Software Engineer") can match more than one page.
            int seen = 0, total = 0;
            for (var page = 0; page < MaxPages; page++)
            {
                var body = JsonSerializer.Serialize(new { appliedFacets = new { }, limit = Limit, offset = page * Limit, searchText = text }, Json);
                var r = await http.PostJsonAsync(t.Job.SearchUrl, body, ct);
                if (r.Kind != ListingHttpKind.Ok) return ListingProbe.Unknown(r);
                if (WorkdaySearchParser.Parse(r.Body) is not { } search) return new ListingProbe(ListingState.Unknown, ListingHttpKind.Other, r.HttpStatus);
                if (search.ExternalPaths.Any(p => string.Equals(Unescape(p), own, StringComparison.Ordinal)))
                    return new ListingProbe(ListingState.Listed, r.Kind, r.HttpStatus);
                last = r;
                seen += search.ExternalPaths.Count;
                total = Math.Max(total, search.Total);
                if (search.ExternalPaths.Count == 0 || (page + 1) * Limit >= total) break;
            }

            // Not every match was seen (more than MaxPages, or pages shorter than the total): this search says nothing.
            if (seen < total) complete = false;
        }

        return new ListingProbe(complete ? ListingState.NotListed : ListingState.Unknown, last!.Kind, last.HttpStatus);
    }

    private static IEnumerable<string> SearchTexts(Target t)
    {
        yield return t.RequisitionId;
        var bare = System.Text.RegularExpressions.Regex.Replace(t.RequisitionId, @"-\d+$", "");
        if (bare.Length > 0 && bare != t.RequisitionId) yield return bare;
        var title = TitleWords(t.Job.ExternalPath);
        if (title.Length > 0) yield return title;
    }

    /// <summary>The words of the path's last segment before the requisition id ("Senior-Cloud---Web-Software-Engineer_R1" gives "Senior Cloud Web Software Engineer").</summary>
    private static string TitleWords(string externalPath)
    {
        var segment = Unescape(externalPath[(externalPath.LastIndexOf('/') + 1)..]);
        var cut = segment.LastIndexOf('_');
        if (cut > 0) segment = segment[..cut];
        return string.Join(' ', segment.Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Unescape(string path)
    {
        try
        {
            return Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
            return path;
        }
    }
}
