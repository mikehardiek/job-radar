using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.App.Postings;
using JobRadar.Core.Ingest;
using JobRadar.Core.Locations;
using JobRadar.Core.Pay;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Data.Entities;
using JobRadar.Ingest.Listings;
using JobRadar.Ingest.Reporting;
using Microsoft.Data.SqlClient;

namespace JobRadar.App.Inbox;

/// <summary>
/// The inbox (kept jobs best first), the shortlist (interested jobs) and a job's detail. Read only: it never writes a
/// verdict or a score. Membership is one SQL query per page; keys are compared with the binary collation like the screening.
/// </summary>
public sealed class InboxService(string connectionString, TimeProvider time, string model = ScreeningKey.DefaultModel)
{
    private const string Bin = JobRadarDbContext.BinaryCollation;
    private const int MaxPage = 100;
    private const int MaxMarks = 500;

    private static readonly Regex Points = new(@"\(([+-]\d+)\)\s*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // The joins the inbox list and its count share (the filters read the pay, verdict and request A answer). Declared before
    // SelectBase, which reads it: static fields are set in order.
    private static readonly string FromBase = $"""
        FROM Jobs j
        LEFT JOIN Verdicts v ON v.JobId = j.Id
        LEFT JOIN JobPay jp ON jp.JobId = j.Id
        LEFT JOIN JobDescriptions d ON d.JobId = j.Id
        LEFT JOIN JobActions act ON act.JobId = j.Id
        LEFT JOIN ListingChecks lc ON lc.JobId = j.Id
        OUTER APPLY (
            SELECT TOP (1) s.ResultJson, s.ChecksJson FROM Screenings s
            WHERE s.JobId = j.Id AND s.Kind = @kindB AND s.[Rule] IS NULL AND s.State = @ok AND d.DescriptionHash IS NOT NULL
              AND s.Model COLLATE {Bin} = @model AND s.PromptVersion COLLATE {Bin} = @bver
              AND s.DescriptionHash COLLATE {Bin} = d.DescriptionHash COLLATE {Bin}
            ORDER BY s.Id DESC) sb
        OUTER APPLY (
            SELECT TOP (1) s.ResultJson, s.ChecksJson FROM Screenings s
            WHERE s.JobId = j.Id AND s.Kind = @kindA AND s.[Rule] IS NULL AND s.State = @ok AND d.DescriptionHash IS NOT NULL
              AND s.Model COLLATE {Bin} = @model AND s.PromptVersion COLLATE {Bin} = @aver
              AND s.DescriptionHash COLLATE {Bin} = d.DescriptionHash COLLATE {Bin}
            ORDER BY s.Id DESC) sa
        """;

    private const string DeclarePrev = """
        DECLARE @prev datetimeoffset = (
            SELECT StartedAt FROM Runs WHERE State = @succeeded AND SnapshotGeneratedAt IS NOT NULL
            ORDER BY StartedAt DESC, Id DESC OFFSET 1 ROWS FETCH NEXT 1 ROWS ONLY);

        """;

    // Jobs, their verdict, resolved pay, description hash, mark and the latest ok A and B answers of the current description hash.
    private static readonly string SelectBase = DeclarePrev + $"""
        SELECT j.Id, v.Score, j.Title, j.Company, j.Location, j.SalarySummary, j.PostedAt, j.FirstSeen, j.AgeUnknown, j.Status,
               j.SalaryMin, j.SalaryMax, v.ScoreReasonsJson, v.PrefilterFlagsJson, v.OverrideFlagsJson,
               CASE WHEN @prev IS NULL OR j.FirstSeen > @prev THEN 1 ELSE 0 END AS IsNew,
               sb.ResultJson AS BJson, sb.ChecksJson AS BChecks, sa.ResultJson AS AJson, act.Action, j.Url, j.ApplyUrl,
               COALESCE(j.PostedAt, j.FirstSeen) AS SortDate,
               CASE WHEN lc.Listed = 0 THEN lc.CheckedAt END AS TakenDownAt,
               jp.Status AS PayStatus, jp.UnreadableWhy, jp.YearMin, jp.YearMax, jp.Currency, jp.Shape, jp.Kind, jp.Source, jp.Choice,
               jp.ChoiceDetail, jp.StatedMin, jp.StatedMax, jp.StatedPeriod, jp.ExtrasJson, jp.Conflict, j.LocationLabelsJson, j.Workplace

        """ + FromBase;

    // An open job leaves the inbox once it, or a true copy of it, is marked or applied to, or its company is excluded,
    // and while its latest listing check found the posting taken down (a query-time filter: no prefilter pass needed).
    private static readonly string Membership = $"""
        {InboxMembership.Kept}
        AND {InboxMembership.NotTakenDown}
        """;

    private static string NotApplied(string company, string title, string hash, string jobId) =>
        InboxMembership.NotApplied(company, title, hash, jobId);

    /// <summary>How many jobs the inbox holds under <paramref name="filter"/> (every page, the same membership and filters as the list).</summary>
    public async Task<int> CountAsync(InboxFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var sql = new System.Text.StringBuilder(DeclarePrev).Append("SELECT COUNT(*)\n").Append(FromBase).Append("\nWHERE ").Append(Membership);
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        await AddKindsAsync(conn, cmd, ct);
        AppendFilters(sql, cmd, filter);
        sql.Append(';');
        cmd.CommandText = sql.ToString();
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static void AppendFilters(System.Text.StringBuilder sql, SqlCommand cmd, InboxFilter filter)
    {
        if (filter.NewOnly) sql.Append("\n AND (@prev IS NULL OR j.FirstSeen > @prev)");
        if (filter.HasPay) sql.Append("\n AND jp.YearMin IS NOT NULL");
        if (filter.StackHit) sql.Append("\n AND (v.ScoreReasonsJson LIKE '%\"stack hits %' OR v.ScoreReasonsJson LIKE '%\"stack: %')");
        if (!string.IsNullOrWhiteSpace(filter.EmployerType))
        {
            sql.Append($"\n AND CASE WHEN ISJSON(sa.ResultJson) = 1 THEN JSON_VALUE(sa.ResultJson, '$.employer_type.value') END COLLATE {Bin} = @employer");
            cmd.Parameters.Add("@employer", SqlDbType.NVarChar, 100).Value = filter.EmployerType;
        }
        var flags = filter.Flags ?? [];
        for (var i = 0; i < flags.Count; i++)
        {
            sql.Append(CultureInfo.InvariantCulture, $"""

                 AND (EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(v.PrefilterFlagsJson) = 1 THEN v.PrefilterFlagsJson ELSE '[]' END) f WHERE f.[value] COLLATE {Bin} = @f{i})
                      OR EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(v.OverrideFlagsJson) = 1 THEN v.OverrideFlagsJson ELSE '[]' END) f WHERE f.[value] COLLATE {Bin} = @f{i}))
                """);
            cmd.Parameters.Add($"@f{i}", SqlDbType.NVarChar, 400).Value = flags[i];
        }
    }

    public async Task<InboxPage> ListAsync(InboxFilter filter, int first, string? after, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var take = Math.Clamp(first, 1, MaxPage);
        var sql = new System.Text.StringBuilder(SelectBase).Append("\nWHERE ").Append(Membership);
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var profile = await AddKindsAsync(conn, cmd, ct);

        AppendFilters(sql, cmd, filter);
        if (after is not null)
        {
            var (score, ticks, id) = ParseCursor(after);
            sql.Append("\n AND (v.Score < @cs OR (v.Score = @cs AND (COALESCE(j.PostedAt, j.FirstSeen) < @cd OR (COALESCE(j.PostedAt, j.FirstSeen) = @cd AND j.Id > @ci))))");
            cmd.Parameters.Add("@cs", SqlDbType.Int).Value = score;
            cmd.Parameters.Add("@cd", SqlDbType.DateTimeOffset).Value = new DateTimeOffset(ticks, TimeSpan.Zero);
            cmd.Parameters.Add("@ci", SqlDbType.BigInt).Value = id;
        }
        sql.Append("\nORDER BY v.Score DESC, COALESCE(j.PostedAt, j.FirstSeen) DESC, j.Id");
        sql.Append("\nOFFSET 0 ROWS FETCH NEXT @take ROWS ONLY;");
        cmd.Parameters.Add("@take", SqlDbType.Int).Value = take + 1;
        cmd.CommandText = sql.ToString();

        var rows = await ReadRowsAsync(cmd, profile, ct);
        var more = rows.Count > take;
        var items = rows.Take(take).ToList();
        var cursor = more && items.Count > 0 ? Cursor(items[^1]) : null;
        return new InboxPage([.. items.Select(r => r.Item)], cursor, more) { Cursors = [.. items.Select(Cursor)] };
    }

    /// <summary>
    /// The interested jobs best first (by the shown job's score, as the inbox ranks), ties by newest mark, one entry per copy key.
    /// An entry points at an open copy of the posting when one exists; otherwise at the marked job, shown closed.
    /// </summary>
    public async Task<IReadOnlyList<InboxItem>> ShortlistAsync(CancellationToken ct)
    {
        var picks = new List<(long Show, bool Closed, string Key, DateTimeOffset At)>();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT a.JobId, op.Id, a.CompanyNorm, a.TitleNorm, a.DescriptionHash, a.At
                FROM JobActions a
                OUTER APPLY (
                    SELECT TOP (1) c.Id FROM Jobs c LEFT JOIN JobDescriptions cd ON cd.JobId = c.Id
                    WHERE c.Status = 'open'
                      AND (c.Id = a.JobId OR (a.DescriptionHash IS NOT NULL AND cd.DescriptionHash IS NOT NULL
                          AND c.CompanyNorm COLLATE {Bin} = a.CompanyNorm COLLATE {Bin}
                          AND c.TitleNorm COLLATE {Bin} = a.TitleNorm COLLATE {Bin}
                          AND cd.DescriptionHash COLLATE {Bin} = a.DescriptionHash COLLATE {Bin}))
                    ORDER BY CASE WHEN c.Id = a.JobId THEN 0 ELSE 1 END, c.Id) op
                WHERE a.Action = @interested AND {NotApplied("a.CompanyNorm", "a.TitleNorm", "a.DescriptionHash", "a.JobId")}
                ORDER BY a.At DESC, a.JobId DESC;
                """;
            cmd.Parameters.Add("@interested", SqlDbType.VarChar, 10).Value = JobActionKinds.Interested;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var mark = r.GetInt64(0);
                var key = r.IsDBNull(4) ? $"job:{mark}" : $"{r.GetString(2)}\u0001{r.GetString(3)}\u0001{r.GetString(4)}";
                if (!seen.Add(key)) continue;
                var open = r.IsDBNull(1) ? (long?)null : r.GetInt64(1);
                picks.Add((open ?? mark, open is null, key, r.GetFieldValue<DateTimeOffset>(5)));
            }
        }
        if (picks.Count == 0) return [];

        await using var load = conn.CreateCommand();
        var profile = await AddKindsAsync(conn, load, ct);
        load.CommandText = SelectBase + "\nWHERE j.Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@ids, ','));";
        load.Parameters.Add("@ids", SqlDbType.VarChar, -1).Value = string.Join(",", picks.Select(p => p.Show.ToString(CultureInfo.InvariantCulture)));
        var byId = (await ReadRowsAsync(load, profile, ct)).ToDictionary(r => r.Item.JobId);
        var list = new List<(InboxItem Item, DateTimeOffset At)>();
        foreach (var (show, closed, _, at) in picks)
        {
            if (!byId.TryGetValue(show, out var row)) continue;
            // The shown job may itself be the marked one (its action row says interested) or an unmarked copy.
            list.Add((row.Item with { Closed = closed || row.Item.Closed, Action = JobActionKinds.Interested }, at));
        }
        return [.. list.OrderByDescending(x => x.Item.Score).ThenByDescending(x => x.At).ThenByDescending(x => x.Item.JobId).Select(x => x.Item)];
    }

    public async Task<JobDetail?> DetailAsync(long jobId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var profile = await AddKindsAsync(conn, cmd, ct);
        cmd.CommandText = SelectBase + "\nWHERE j.Id = @id;";
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = jobId;
        var row = (await ReadRowsAsync(cmd, profile, ct)).SingleOrDefault();
        if (row is null) return null;

        var (description, formatted) = await DescriptionAsync(conn, jobId, ct);
        var text = PostingCopies.TextOf(description);
        var html = PostingCopies.SafeHtml(text, formatted, out var rich);
        if (rich && html.Length <= PostingCopies.MaxRichLength)
        {
            // The strongest stack items (the most points) are marked wherever they are named.
            var terms = profile?.Stack.StrongestTerms() ?? [];
            if (terms.Count > 0)
            {
                var marked = PostingHtml.HighlightTerms(html, terms);
                if (CountMarks(marked) <= MaxMarks) html = marked;
            }
        }

        var (state, applicationId) = await StateAsync(conn, jobId, ct);
        var reasons = ReadStrings(row.ReasonsJson).Select(t => new ScoreReason(t, PointsOf(t))).ToList();
        var facts = new List<FactLine>();
        if (row.EmployerType is { } employer) facts.Add(new FactLine("Employer", employer.Replace('_', ' ')));
        if (row.Item.StackHits.Count > 0) facts.Add(new FactLine("Stack", string.Join(", ", row.Item.StackHits)));
        facts.AddRange(PayFacts(row.Pay));
        if (row.Item.Location is { } location) facts.Add(new FactLine("Location", location));
        return new JobDetail(row.Item, html, reasons, facts, row.Url, row.ApplyUrl)
        {
            State = state, ApplicationId = applicationId, PayDetail = PayDetailOf(row.Pay),
        };
    }

    /// <summary>The job's stored description as plain text, paragraph breaks kept; "" when it has none or cannot be read.</summary>
    public async Task<string> DescriptionTextAsync(long jobId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var (description, _) = await DescriptionAsync(conn, jobId, ct);
        return PostingCopies.PlainText(PostingCopies.TextOf(description));
    }

    /// <summary>
    /// Where the job stands, with the same relations the lists use: applied when an application is on the job or on a posting
    /// copy with its key (a copy captured from a job counts only while its application is linked to that job, as in
    /// <see cref="InboxMembership.NotApplied"/>); else interested when an interested mark is on it or on a true copy (the shortlist
    /// shows it); else passed when a mark of any kind covers it; else new.
    /// </summary>
    private static async Task<(JobState State, long? ApplicationId)> StateAsync(SqlConnection conn, long jobId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT
              (SELECT TOP (1) ap.Id FROM Applications ap
               WHERE ap.DeletedAt IS NULL
                 AND (ap.JobId = j.Id
                  OR EXISTS (SELECT 1 FROM PostingCopies pc WHERE pc.Id = ap.PostingCopyId
                       AND pc.DescriptionHash IS NOT NULL AND d.DescriptionHash IS NOT NULL
                       AND (pc.Source <> '{PostingCopySources.Job}' OR ap.JobId = pc.JobId)
                       AND pc.CompanyNorm COLLATE {Bin} = j.CompanyNorm COLLATE {Bin}
                       AND pc.TitleNorm COLLATE {Bin} = j.TitleNorm COLLATE {Bin}
                       AND pc.DescriptionHash COLLATE {Bin} = d.DescriptionHash COLLATE {Bin}))
               ORDER BY CASE WHEN ap.JobId = j.Id THEN 0 ELSE 1 END, ap.Id DESC),
              (SELECT TOP (1) a.Action FROM JobActions a
               WHERE a.JobId = j.Id
                  OR (a.DescriptionHash IS NOT NULL AND d.DescriptionHash IS NOT NULL
                      AND a.CompanyNorm COLLATE {Bin} = j.CompanyNorm COLLATE {Bin}
                      AND a.TitleNorm COLLATE {Bin} = j.TitleNorm COLLATE {Bin}
                      AND a.DescriptionHash COLLATE {Bin} = d.DescriptionHash COLLATE {Bin})
               ORDER BY CASE WHEN a.Action = @interested THEN 0 ELSE 1 END)
            FROM Jobs j LEFT JOIN JobDescriptions d ON d.JobId = j.Id
            WHERE j.Id = @id;
            """;
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = jobId;
        cmd.Parameters.Add("@interested", SqlDbType.VarChar, 10).Value = JobActionKinds.Interested;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (JobState.New, null);
        if (!r.IsDBNull(0)) return (JobState.Applied, r.GetInt64(0));
        return r.IsDBNull(1) ? (JobState.New, null)
            : r.GetString(1) == JobActionKinds.Interested ? (JobState.Interested, null)
            : (JobState.Passed, null);
    }

    private static int CountMarks(string html)
    {
        var count = 0;
        for (var i = html.IndexOf("<mark", StringComparison.Ordinal); i >= 0; i = html.IndexOf("<mark", i + 1, StringComparison.Ordinal)) count++;
        return count;
    }

    private static int? PointsOf(string reason)
    {
        var m = Points.Match(reason);
        return m.Success ? int.Parse(m.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// The job's stored description, and the posting as its source formats it when one is kept for the current description
    /// hash (see <see cref="PostingCopies.FormattedHtmlAsync"/>).
    /// </summary>
    private static async Task<(JobDescriptionRow? Description, string? FormattedHtml)> DescriptionAsync(
        SqlConnection conn, long jobId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT d.Compressed, d.DescriptionHash, f.Html
            FROM JobDescriptions d
            LEFT JOIN PostingFormats f ON f.JobId = d.JobId AND f.DescriptionHash COLLATE {Bin} = d.DescriptionHash COLLATE {Bin}
            WHERE d.JobId = @id;
            """;
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = jobId;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (null, null);
        var description = new JobDescriptionRow
        {
            JobId = jobId, Compressed = r.IsDBNull(0) ? null : (byte[])r[0], DescriptionHash = r.IsDBNull(1) ? null : r.GetString(1),
        };
        return (description, r.IsDBNull(2) ? null : r.GetString(2));
    }

    /// <summary>
    /// Adds the parameters of <see cref="SelectBase"/>. The facts shown are those of the answers the rank used: the configured model
    /// and the current prompt versions (request B's version comes from the stored profile's stack settings; with no readable
    /// profile no B answer matches).
    /// </summary>
    private async Task<Profile?> AddKindsAsync(SqlConnection conn, SqlCommand cmd, CancellationToken ct)
    {
        string? bVersion = null;
        Profile? profile = null;
        await using (var p = conn.CreateCommand())
        {
            p.CommandText = "SELECT Json FROM Profiles WHERE Id = 1;";
            if (await p.ExecuteScalarAsync(ct) is string json)
            {
                try
                {
                    profile = ProfileLoader.Load(json);
                    bVersion = ScreeningKey.ScreenBPromptVersion(profile.Stack);
                }
                catch (ProfileValidationException)
                {
                    bVersion = null;
                }
            }
        }
        cmd.Parameters.Add("@succeeded", SqlDbType.VarChar, 20).Value = RunValues.StateSucceeded;
        cmd.Parameters.Add("@kindA", SqlDbType.VarChar, 20).Value = ScreeningKinds.ScreenA;
        cmd.Parameters.Add("@kindB", SqlDbType.VarChar, 20).Value = ScreeningKinds.ScreenB;
        cmd.Parameters.Add("@ok", SqlDbType.VarChar, 20).Value = ScreeningStates.Ok;
        cmd.Parameters.Add("@model", SqlDbType.VarChar, 50).Value = model;
        cmd.Parameters.Add("@aver", SqlDbType.VarChar, 30).Value = ScreeningKey.ScreenAPromptVersion;
        cmd.Parameters.Add("@bver", SqlDbType.VarChar, 30).Value = (object?)bVersion ?? DBNull.Value;
        cmd.CommandTimeout = 60;
        return profile;
    }

    private sealed record Row(
        InboxItem Item, DateTimeOffset SortDate, string? ReasonsJson, string? EmployerType, string? BJson, string? BChecks, string Url, string? ApplyUrl,
        ResolvedPay? Pay);

    private async Task<List<Row>> ReadRowsAsync(SqlCommand cmd, Profile? profile, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var rows = new List<Row>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            var posted = r.IsDBNull(6) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(6);
            var firstSeen = r.GetFieldValue<DateTimeOffset>(7);
            var ageUnknown = r.GetBoolean(8);
            var age = ageUnknown ? (int?)null : Math.Max(0, (int)(now - (posted ?? firstSeen)).TotalDays);
            // The job's resolved pay, as the last prefilter pass wrote it; when it cannot be shown, the board's own pay text,
            // so a board that gave pay text never shows a blank.
            var resolved = ReadPay(r, 24);
            var pay = PayText.Format(resolved) ?? S(5);
            var reasonsJson = S(12);
            var flags = ReadStrings(S(13)).Concat(ReadStrings(S(14))).Distinct(StringComparer.Ordinal).ToList();
            var bJson = S(16);
            var bChecks = S(17);
            var employer = EmployerOf(S(18));
            var location = profile is null ? S(4) : ShownLocation.For(S(4), ReadStrings(S(39)), WorkplaceOf(S(40)), profile);
            var item = new InboxItem(
                r.GetInt64(0), r.IsDBNull(1) ? 0 : r.GetInt32(1), r.GetString(2), r.GetString(3), location, pay, age, StackHitsOf(bJson, bChecks), flags,
                r.GetInt32(15) == 1, !string.Equals(r.GetString(9), JobStatus.Open, StringComparison.Ordinal), S(19));
            if (!r.IsDBNull(23)) item = item with { TakenDownAt = r.GetFieldValue<DateTimeOffset>(23) };
            rows.Add(new Row(item, r.GetFieldValue<DateTimeOffset>(22), reasonsJson, employer, bJson, bChecks, r.GetString(20), S(21), resolved));
        }
        return rows;
    }

    private static Workplace WorkplaceOf(string? value) => Enum.TryParse<Workplace>(value, ignoreCase: true, out var w) ? w : Workplace.Unknown;

    /// <summary>The <c>JobPay</c> columns from <paramref name="first"/> on as a resolved pay; null when the job has no row.</summary>
    private static ResolvedPay? ReadPay(SqlDataReader r, int first)
    {
        if (r.IsDBNull(first)) return null;
        string? S(int i) => r.IsDBNull(first + i) ? null : r.GetString(first + i);
        double? D(int i) => r.IsDBNull(first + i) ? null : Convert.ToDouble(r.GetValue(first + i), CultureInfo.InvariantCulture);
        return new ResolvedPay
        {
            Status = r.GetString(first), UnreadableWhy = S(1), YearMin = D(2), YearMax = D(3), Currency = S(4)?.Trim(), Shape = S(5),
            Kind = S(6), Source = S(7), Choice = S(8), ChoiceDetail = S(9), StatedMin = D(10), StatedMax = D(11), StatedPeriod = S(12),
            Extras = ReadExtras(S(13)), Conflict = r.GetBoolean(first + 14),
        };
    }

    private static IReadOnlyList<PayExtra> ReadExtras(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var list = new List<PayExtra>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                string? Str(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                double? Num(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
                if (Str("type") is { } type) list.Add(new PayExtra(type, Num("percent"), Num("amount"), Str("source") ?? "", Str("quote")));
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static readonly Dictionary<string, string> Per = new(StringComparer.Ordinal)
    {
        ["YEAR"] = "a year", ["HOUR"] = "an hour", ["WEEK"] = "a week", ["MONTH"] = "a month", ["DAY"] = "a day",
    };

    /// <summary>
    /// The pay lines of a job's facts: Pay (yearly), As stated (when not stated by the year), Pay basis, Bonus, Equity and the
    /// flags "sources differ" and "pay not in USD"; or one Pay line saying pay is given but cannot be read.
    /// </summary>
    internal static IEnumerable<FactLine> PayFacts(ResolvedPay? pay)
    {
        if (pay is null || pay.Status == PayValues.None) yield break;
        if (pay.Status == PayValues.Unreadable)
        {
            yield return new FactLine("Pay", $"given, cannot be read ({pay.UnreadableWhy ?? "unknown"})");
            yield break;
        }
        yield return new FactLine("Pay (yearly)", PayText.Format(pay with { Extras = [] }) ?? "");
        if (pay.StatedPeriod is { } period && period != "YEAR" && pay.StatedMin is { } lo && pay.StatedMax is { } hi)
        {
            var usd = pay.Currency == PayValues.Usd;
            string Amount(double v) => (usd ? "$" : pay.Currency is null or "" or PayText.UnknownCurrency ? "" : pay.Currency + " ") + v.ToString(v % 1 == 0 ? "#,0" : "#,0.00", CultureInfo.InvariantCulture);
            var amount = lo == hi ? Amount(lo) : $"{Amount(lo)}–{Amount(hi)}";
            yield return new FactLine("As stated", Per.TryGetValue(period, out var per) ? $"{amount} {per}" : $"{amount} ({period.ToLowerInvariant()})");
        }
        var source = pay.Source switch
        {
            PayValues.SourceBoard => "job board",
            PayValues.SourceText => "description",
            PayValues.SourceAi => "AI read",
            _ => pay.Source ?? "",
        };
        var choice = pay.Choice switch
        {
            PayValues.ChoiceBoard => null,
            PayValues.ChoiceOnly => "only range",
            PayValues.ChoiceCatchAll => "all other locations",
            _ => pay.ChoiceDetail,
        };
        yield return new FactLine("Pay basis", choice is null ? source : $"{source}, {choice}");
        if (pay.HasBonus)
        {
            var bonus = pay.Extras.Where(e => e.Type is PayExtra.AnnualBonus or PayExtra.SigningBonus)
                .Select(e => (e.Type == PayExtra.SigningBonus ? "sign-on" : "annual") + (e.Percent is { } p ? $" {p.ToString("0.#", CultureInfo.InvariantCulture)}%" : ""))
                .Distinct(StringComparer.Ordinal);
            yield return new FactLine("Bonus", string.Join(", ", bonus));
        }
        if (pay.HasEquity) yield return new FactLine("Equity", "yes");
        var flags = new List<string>();
        if (pay.Conflict) flags.Add("sources differ");
        if (string.IsNullOrWhiteSpace(pay.Currency) || pay.Currency == PayText.UnknownCurrency) flags.Add("currency unknown");
        else if (pay.Currency != PayValues.Usd) flags.Add("pay not in USD");
        if (flags.Count > 0) yield return new FactLine("Pay flags", string.Join(", ", flags));
    }

    /// <summary>The structured pay of the detail page; null when the job has no pay row.</summary>
    internal static PayDetail? PayDetailOf(ResolvedPay? p) => p is null ? null : new PayDetail(
        p.Status, p.UnreadableWhy, p.YearMin is { } a ? (int)Math.Round(a) : null, p.YearMax is { } b ? (int)Math.Round(b) : null, p.Currency,
        p.Shape, p.Kind, p.Source, p.Choice, p.ChoiceDetail, p.StatedMin, p.StatedMax, p.StatedPeriod, p.HasBonus, p.HasEquity,
        [.. p.Extras.Select(e => new PayExtraLine(e.Type, e.Percent, e.Amount, e.Source))], p.Conflict, PayText.Format(p));

    private static IReadOnlyList<string> StackHitsOf(string? bJson, string? bChecks)
    {
        if (bJson is null || !ScreenBAnswer.TryParse(bJson, out var b) || b is null) return [];
        var checks = CheckedFacts.FromJson(bChecks);
        var names = new List<string>();
        for (var i = 0; i < b.StackHits.Count; i++)
        {
            if (checks is not null && checks.QuoteOk.TryGetValue($"stack_hits[{i}]", out var ok) && ok && !names.Contains(b.StackHits[i].Item, StringComparer.Ordinal))
                names.Add(b.StackHits[i].Item);
        }
        return names;
    }

    private static string? EmployerOf(string? aJson)
    {
        if (string.IsNullOrWhiteSpace(aJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(aJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("employer_type", out var e)
                && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> ReadStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string?>>(json)?.OfType<string>().ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Cursor(Row last) =>
        string.Create(CultureInfo.InvariantCulture, $"{last.Item.Score}.{last.SortDate.UtcTicks}.{last.Item.JobId}");

    private static (int Score, long Ticks, long Id) ParseCursor(string cursor)
    {
        var parts = cursor.Split('.');
        if (parts.Length == 3 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
            && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)
            && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)
            && t >= 0 && t <= DateTime.MaxValue.Ticks)
            return (s, t, i);
        throw new ArgumentException("The paging cursor is not valid.", nameof(cursor));
    }
}
