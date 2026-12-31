using System.Text;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Ingest;

/// <summary>A tenant_status row; <see cref="Tenant"/> is already normalized with <see cref="TenantDeriver.NormalizeStatusSlug"/>.</summary>
public sealed record TenantStatusRow(string Ats, string Tenant, string Name, string Status);

/// <summary>
/// Derives the board (tenant) key of a posting from its URL, URL-decoded and lowercased.
/// The tenant is an attribute, not identity: Workable has none, and a Greenhouse custom domain is resolved
/// through the company name only when that name maps to exactly one Greenhouse board.
/// </summary>
public static class TenantDeriver
{
    /// <summary>Prefix of the SQL key for a Greenhouse custom-domain row, resolved through the name map in C#.</summary>
    public const string NameKeyPrefix = "name:";

    // The same patterns are used verbatim by DuckDB (RE2) in SqlTenantKeyExpression, so keep them RE2-compatible.
    private const string GreenhousePattern = @"^https?://(?:job-boards|boards)(?:\.eu)?\.greenhouse\.io/(?:embed/job_app\?for=)?([^/?#&]+)";
    private const string AshbyPattern = @"^https?://jobs\.ashbyhq\.com/([^/?#]+)/";
    private const string LeverPattern = @"^https?://jobs(?:\.eu)?\.lever\.co/([^/?#]+)/";
    private const string WorkdayPattern = @"^https?://([^/]+\.myworkdayjobs\.com)/(?:[a-z]{2}-[A-Za-z]{2}/)?([^/?#]+)/";
    private const string SmartRecruitersPattern = @"^https?://jobs\.smartrecruiters\.com/([^/?#]+)/";
    private const string RipplingPattern = @"^https?://ats\.rippling\.com/([^/?#]+)/jobs/";

    // tenant_status gives Workday as a full board URL, usually without a trailing slash.
    private const string WorkdayStatusPattern = @"^https?://([^/]+\.myworkdayjobs\.com)/(?:[a-z]{2}-[A-Za-z]{2}/)?([^/?#]+)";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Dictionary<string, Regex> SingleGroup = new(StringComparer.Ordinal)
    {
        ["greenhouse"] = Compile(GreenhousePattern),
        ["ashby"] = Compile(AshbyPattern),
        ["lever"] = Compile(LeverPattern),
        ["smartrecruiters"] = Compile(SmartRecruitersPattern),
        ["rippling"] = Compile(RipplingPattern),
    };

    private static readonly Regex Workday = Compile(WorkdayPattern);
    private static readonly Regex WorkdayStatus = Compile(WorkdayStatusPattern);

    private static Regex Compile(string p) => new(p, RegexOptions.CultureInvariant, RegexTimeout);

    public static string? Derive(string atsType, string? url, string? company, IReadOnlyDictionary<string, string> greenhouseNameToSlug)
    {
        url ??= "";
        if (atsType == "workday")
        {
            var m = Workday.Match(url);
            return m.Success ? Clean(m.Groups[1].Value + "/" + m.Groups[2].Value) : null;
        }

        if (!SingleGroup.TryGetValue(atsType, out var regex)) return null; // workable and unknown sources

        var match = regex.Match(url);
        // A Greenhouse embed URL without a leading for= would otherwise give the bogus tenant "embed".
        if (match.Success && !(atsType == "greenhouse" && match.Groups[1].Value.Equals("embed", StringComparison.OrdinalIgnoreCase)))
            return Clean(match.Groups[1].Value);

        if (atsType == "greenhouse")
            return ResolveName(NameKey(company), greenhouseNameToSlug);
        return null;
    }

    /// <summary>Normalizes a tenant_status slug to the key <see cref="Derive"/> produces.</summary>
    public static string NormalizeStatusSlug(string ats, string? slug)
    {
        slug ??= "";
        if (ats == "workday")
        {
            var m = WorkdayStatus.Match(slug.Trim());
            if (m.Success) return Clean(m.Groups[1].Value + "/" + m.Groups[2].Value);
        }
        return Clean(slug.Trim());
    }

    /// <summary>Lowercased, trimmed name to slug, for names that belong to exactly one Greenhouse board.</summary>
    public static IReadOnlyDictionary<string, string> BuildGreenhouseNameMap(IEnumerable<TenantStatusRow> rows)
    {
        return rows
            .Where(r => r.Ats == "greenhouse" && r.Tenant.Length > 0)
            .Select(r => (Name: NameKey(r.Name), r.Tenant))
            .Where(r => r.Name.Length > 0)
            .GroupBy(r => r.Name, StringComparer.Ordinal)
            .Select(g => (g.Key, Slugs: g.Select(x => x.Tenant).Distinct(StringComparer.Ordinal).ToList()))
            .Where(g => g.Slugs.Count == 1)
            .ToDictionary(g => g.Key, g => g.Slugs[0], StringComparer.Ordinal);
    }

    /// <summary>
    /// A DuckDB expression over the slice columns <c>url</c> and <c>company</c> giving the same key as
    /// <see cref="Derive"/>, except that a Greenhouse custom-domain row gives <c>'name:' || lower(trim(company))</c>,
    /// which <see cref="ResolveSqlKey"/> maps through the name map. Null where <see cref="Derive"/> is always null.
    /// </summary>
    public static string SqlTenantKeyExpression(string ats)
    {
        if (ats == "workday")
        {
            var p = SqlString(WorkdayPattern);
            return $"CASE WHEN regexp_matches(url, {p}) THEN {SqlClean($"regexp_extract(url, {p}, 1) || '/' || regexp_extract(url, {p}, 2)")} END";
        }
        if (!SingleGroup.ContainsKey(ats)) return "CAST(NULL AS VARCHAR)";

        var pattern = SqlString(SingleGroup[ats].ToString());
        var fallback = ats == "greenhouse" ? $"'{NameKeyPrefix}' || lower(trim(company))" : "NULL";
        var embedGuard = ats == "greenhouse" ? $" AND lower(regexp_extract(url, {pattern}, 1)) <> 'embed'" : "";
        return $"CASE WHEN regexp_matches(url, {pattern}){embedGuard} THEN {SqlClean($"regexp_extract(url, {pattern}, 1)")} ELSE {fallback} END";
    }

    /// <summary>Maps a key from <see cref="SqlTenantKeyExpression"/> to the tenant <see cref="Derive"/> gives.</summary>
    public static string? ResolveSqlKey(string? key, IReadOnlyDictionary<string, string> greenhouseNameToSlug)
    {
        if (key is null) return null;
        return key.StartsWith(NameKeyPrefix, StringComparison.Ordinal)
            ? ResolveName(key[NameKeyPrefix.Length..], greenhouseNameToSlug)
            : key;
    }

    private static string? ResolveName(string name, IReadOnlyDictionary<string, string> map)
        => name.Length > 0 && map.TryGetValue(name, out var slug) ? slug : null;

    private static string NameKey(string? name) => (name ?? "").Trim(' ').ToLowerInvariant();

    // DuckDB: url_decode throws on escapes that decode to invalid UTF-8, so fall back to the raw text.
    private static string SqlClean(string expr) => $"lower(coalesce(try(url_decode({expr})), {expr}))";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Percent-decodes then lowercases, matching <see cref="SqlClean"/>: valid <c>%XX</c> escapes become bytes,
    /// other characters (including <c>+</c> and malformed escapes) stay literal, and when the bytes are not
    /// valid UTF-8 the whole value stays undecoded.
    /// </summary>
    private static string Clean(string s)
    {
        if (!s.Contains('%')) return s.ToLowerInvariant();
        var bytes = new List<byte>(s.Length);
        Span<byte> buffer = stackalloc byte[4];
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '%' && i + 2 < s.Length && IsHex(s[i + 1]) && IsHex(s[i + 2]))
            {
                bytes.Add((byte)Convert.ToInt32(s.Substring(i + 1, 2), 16));
                i += 2;
                continue;
            }
            var len = char.IsHighSurrogate(s[i]) && i + 1 < s.Length
                ? Encoding.UTF8.GetBytes(s.AsSpan(i++, 2), buffer)
                : Encoding.UTF8.GetBytes(s.AsSpan(i, 1), buffer);
            for (var k = 0; k < len; k++) bytes.Add(buffer[k]);
        }
        try
        {
            return StrictUtf8.GetString(bytes.ToArray()).ToLowerInvariant();
        }
        catch (DecoderFallbackException)
        {
            return s.ToLowerInvariant();
        }
    }

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);

    private static string SqlString(string s) => "'" + s.Replace("'", "''") + "'";
}
