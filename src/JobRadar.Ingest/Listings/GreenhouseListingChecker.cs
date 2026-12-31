using System.Text.RegularExpressions;

namespace JobRadar.Ingest.Listings;

/// <summary>
/// Greenhouse: GET <c>https://boards-api.greenhouse.io/v1/boards/{board}/jobs/{id}</c>; 200 listed, 404 taken down. The
/// board and id come from a <c>job-boards</c>/<c>boards.greenhouse.io/{board}/jobs/{id}</c> or embed URL; for a custom
/// careers domain, from the stored tenant (the board) and a numeric ats id. EU boards are not checked (their API host is
/// not verified).
/// </summary>
public sealed partial class GreenhouseListingChecker : StatusListingChecker
{
    private const string ApiHost = "boards-api.greenhouse.io";

    [GeneratedRegex(@"^https?://(?:job-boards|boards)\.greenhouse\.io/(?<board>[^/?#&]+)/jobs/(?<id>\d+)(?:[/?#]|$)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex BoardUrl();

    [GeneratedRegex(@"^https?://(?:job-boards|boards)\.greenhouse\.io/embed/job_app\?(?:.*&)?for=(?<board>[^&#]+)&(?:.*&)?token=(?<id>\d+)(?:[&#]|$)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex EmbedUrl();

    [GeneratedRegex(@"^https?://[^/]*greenhouse\.io/", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 100)]
    private static partial Regex AnyGreenhouse();

    [GeneratedRegex(@"^\d+$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Digits();

    public override string AtsType => "greenhouse";

    public override ListingTarget? TargetOf(ListingJob job)
    {
        var url = job.Url.Trim();
        var m = BoardUrl().Match(url);
        if (!m.Success || m.Groups["board"].Value.Equals("embed", StringComparison.OrdinalIgnoreCase)) m = EmbedUrl().Match(url);
        if (m.Success) return Api(m.Groups["board"].Value, m.Groups["id"].Value);
        // A custom careers domain: the tenant is the board (resolved by name at ingest) when the ats id is the job id.
        if (!AnyGreenhouse().IsMatch(url) && !string.IsNullOrWhiteSpace(job.Tenant) && !job.Tenant.Contains(':')
            && !job.Tenant.Contains('/') && Digits().IsMatch(job.AtsId))
            return Api(job.Tenant, job.AtsId);
        return null;
    }

    private static ApiTarget Api(string board, string id) => new(ApiHost, $"https://{ApiHost}/v1/boards/{board}/jobs/{id}");
}
