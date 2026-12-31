using System.Text.RegularExpressions;

namespace JobRadar.Ingest.Listings;

/// <summary>
/// Lever: GET <c>https://api.lever.co/v0/postings/{company}/{id}</c> (<c>api.eu.lever.co</c> for <c>jobs.eu.lever.co</c>);
/// 200 listed, 404 taken down. The company and posting id come from the job URL.
/// </summary>
public sealed partial class LeverListingChecker : StatusListingChecker
{
    [GeneratedRegex(@"^https?://jobs(?<eu>\.eu)?\.lever\.co/(?<company>[^/?#]+)/(?<id>[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})(?:[/?#]|$)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PostingUrl();

    public override string AtsType => "lever";

    public override ListingTarget? TargetOf(ListingJob job)
    {
        var m = PostingUrl().Match(job.Url.Trim());
        if (!m.Success) return null;
        var host = m.Groups["eu"].Success ? "api.eu.lever.co" : "api.lever.co";
        return new ApiTarget(host, $"https://{host}/v0/postings/{m.Groups["company"].Value}/{m.Groups["id"].Value}");
    }
}
