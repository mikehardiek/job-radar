using System.Text.RegularExpressions;

namespace JobRadar.Core.Workday;

/// <summary>A Workday posting: its host, tenant, career site and job path (still URL-encoded).</summary>
public sealed record WorkdayJobRef(string Host, string Tenant, string Site, string Path)
{
    /// <summary>The CXS detail endpoint that returns the posting as JSON.</summary>
    public string ApiUrl => $"https://{Host}/wday/cxs/{Tenant}/{Site}/job/{Path}";

    /// <summary>The CXS search endpoint of the career site (POST a JSON search; it answers where the detail GET often gives 403).</summary>
    public string SearchUrl => $"https://{Host}/wday/cxs/{Tenant}/{Site}/jobs";

    /// <summary>The posting's <c>externalPath</c> as the search returns it: <c>/job/{Path}</c>.</summary>
    public string ExternalPath => "/job/" + Path;

    /// <summary>
    /// The requisition id: the part of the path's last segment after its last underscore (<c>Engineer_R-106705</c> gives
    /// <c>R-106705</c>). Null when the last segment has no underscore or nothing after it.
    /// </summary>
    public string? RequisitionId
    {
        get
        {
            var last = Path[(Path.LastIndexOf('/') + 1)..];
            var cut = last.LastIndexOf('_');
            if (cut < 0 || cut == last.Length - 1) return null;
            var id = Uri.UnescapeDataString(last[(cut + 1)..]).Trim();
            return id.Length == 0 ? null : id;
        }
    }
}

/// <summary>Parses a public Workday posting URL: <c>https://{tenant}.wd{n}.myworkdayjobs.com/[{locale}/]{site}/job/{path}</c>.</summary>
public static class WorkdayUrl
{
    // The optional locale segment is the one TenantDeriver uses.
    private static readonly Regex Posting = new(
        @"^https?://(?<host>(?<tenant>[A-Za-z0-9-]+)\.wd\d+\.myworkdayjobs\.com)/(?:[a-z]{2}-[A-Za-z]{2}/)?(?<site>[^/?#]+)/job/(?<path>[^?#]+)$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool TryParse(string url, out WorkdayJobRef job)
    {
        job = null!;
        if (string.IsNullOrWhiteSpace(url)) return false;

        var s = url.Trim();
        var cut = s.IndexOfAny(['?', '#']);
        if (cut >= 0) s = s[..cut];
        s = s.TrimEnd('/');
        if (s.EndsWith("/apply", StringComparison.OrdinalIgnoreCase)) s = s[..^"/apply".Length].TrimEnd('/');

        Match m;
        try
        {
            m = Posting.Match(s);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        if (!m.Success) return false;

        job = new WorkdayJobRef(
            m.Groups["host"].Value.ToLowerInvariant(),
            m.Groups["tenant"].Value.ToLowerInvariant(),
            m.Groups["site"].Value,
            m.Groups["path"].Value);
        return true;
    }
}
