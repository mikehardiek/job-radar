using System.Data;
using System.Text.Encodings.Web;
using System.Text.Json;
using JobRadar.Core.Facts;
using JobRadar.Core.Pay;
using JobRadar.Core.Prefilter;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// Writes <c>JobPay</c> after a prefilter pass's MERGE and before the rank, in its transaction: one row per job with a
/// verdict, the pay <see cref="PayResolver"/> picks from the job's board fields, its description's pay ranges and request
/// A's verified salary items. Every job with a verdict is recomputed, open or closed: an open job as the prefilter saw it,
/// with the pass's AI outcome; a closed job from its stored fields, description facts and latest request A answer of the
/// current key (fields-current only). Rows of jobs without a verdict are deleted. Set-based: one bulk copy and
/// three statements; a row is written only when a column changes.
/// </summary>
public static class PayStep
{
    private const string Bin2 = JobRadarDbContext.BinaryCollation;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] Columns =
    [
        "Status", "UnreadableWhy", "YearMin", "YearMax", "Currency", "Shape", "Kind", "Source", "Choice", "ChoiceDetail",
        "StatedMin", "StatedMax", "StatedPeriod", "HasBonus", "HasEquity", "ExtrasJson", "Conflict",
    ];

    private static readonly HashSet<string> TextColumns = new(StringComparer.Ordinal)
    {
        "Status", "UnreadableWhy", "Currency", "Shape", "Kind", "Source", "Choice", "ChoiceDetail", "StatedPeriod", "ExtrasJson",
    };

    /// <summary>
    /// Resolves and writes the pay of <paramref name="openJobs"/> (the pass's open jobs, as the prefilter saw them) with the AI
    /// items of <paramref name="outcomes"/>, and of every closed job with a verdict; returns the rows written or deleted.
    /// </summary>
    public static async Task<int> ApplyAsync(
        SqlConnection conn, SqlTransaction tx, Profile profile, ScreeningInputs inputs, IReadOnlyList<PrefilterJob> openJobs,
        IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)> outcomes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(openJobs);
        ArgumentNullException.ThrowIfNull(outcomes);

        var table = new DataTable();
        table.Columns.Add("JobId", typeof(long));
        table.Columns.Add("Status", typeof(string));
        table.Columns.Add("UnreadableWhy", typeof(string));
        table.Columns.Add("YearMin", typeof(int));
        table.Columns.Add("YearMax", typeof(int));
        table.Columns.Add("Currency", typeof(string));
        table.Columns.Add("Shape", typeof(string));
        table.Columns.Add("Kind", typeof(string));
        table.Columns.Add("Source", typeof(string));
        table.Columns.Add("Choice", typeof(string));
        table.Columns.Add("ChoiceDetail", typeof(string));
        table.Columns.Add("StatedMin", typeof(decimal));
        table.Columns.Add("StatedMax", typeof(decimal));
        table.Columns.Add("StatedPeriod", typeof(string));
        table.Columns.Add("HasBonus", typeof(bool));
        table.Columns.Add("HasEquity", typeof(bool));
        table.Columns.Add("ExtrasJson", typeof(string));
        table.Columns.Add("Conflict", typeof(bool));

        var withVerdict = await VerdictJobIdsAsync(conn, tx, ct);
        foreach (var j in openJobs)
        {
            if (!withVerdict.Contains(j.JobId)) continue;
            var has = outcomes.TryGetValue(j.JobId, out var o);
            var fields = new SalaryFields(j.SalaryMin, j.SalaryMax, j.SalaryCurrency, j.SalaryPeriod, j.SalarySummary);
            AddRow(table, j.JobId, Resolve(fields, j.Facts, has ? o.Facts.AiPay : null, profile.Metro, has ? o.Facts.AiExtras : []));
        }
        foreach (var (jobId, fields, facts, ai) in await ClosedAsync(conn, tx, inputs, ct))
            AddRow(table, jobId, Resolve(fields, facts, ai?.Items, profile.Metro, ai?.Extras));

        // The CREATE batch goes without parameters (a parameterized batch would drop the temp table on return).
        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS #pay;
            CREATE TABLE #pay (
                JobId bigint NOT NULL PRIMARY KEY,
                Status varchar(12) COLLATE DATABASE_DEFAULT NOT NULL,
                UnreadableWhy varchar(20) COLLATE DATABASE_DEFAULT NULL,
                YearMin int NULL,
                YearMax int NULL,
                Currency char(3) COLLATE DATABASE_DEFAULT NULL,
                Shape varchar(8) COLLATE DATABASE_DEFAULT NULL,
                Kind varchar(4) COLLATE DATABASE_DEFAULT NULL,
                Source varchar(8) COLLATE DATABASE_DEFAULT NULL,
                Choice varchar(12) COLLATE DATABASE_DEFAULT NULL,
                ChoiceDetail nvarchar(200) COLLATE DATABASE_DEFAULT NULL,
                StatedMin decimal(14,2) NULL,
                StatedMax decimal(14,2) NULL,
                StatedPeriod varchar(10) COLLATE DATABASE_DEFAULT NULL,
                HasBonus bit NOT NULL,
                HasEquity bit NOT NULL,
                ExtrasJson nvarchar(max) COLLATE DATABASE_DEFAULT NULL,
                Conflict bit NOT NULL);
            """, ct);
        if (table.Rows.Count > 0)
        {
            using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#pay", BulkCopyTimeout = 0 };
            foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            await bulk.WriteToServerAsync(table, ct);
        }

        string Cols(string alias) => string.Join(", ", Columns.Select(c => TextColumns.Contains(c) ? $"{alias}.{c} COLLATE {Bin2}" : $"{alias}.{c}"));
        var set = string.Join(", ", Columns.Select(c => $"{c} = n.{c}"));
        var list = string.Join(", ", Columns);
        var written = await ExecAsync(conn, tx, $"""
            UPDATE p SET {set}
            FROM JobPay p
            JOIN #pay n ON n.JobId = p.JobId
            WHERE EXISTS (SELECT {Cols("p")} EXCEPT SELECT {Cols("n")});
            """, ct);
        written += await ExecAsync(conn, tx, $"""
            INSERT INTO JobPay (JobId, {list})
            SELECT n.JobId, {string.Join(", ", Columns.Select(c => $"n.{c}"))}
            FROM #pay n
            WHERE NOT EXISTS (SELECT 1 FROM JobPay p WITH (UPDLOCK, HOLDLOCK) WHERE p.JobId = n.JobId);
            """, ct);
        written += await ExecAsync(conn, tx, """
            DELETE p FROM JobPay p WHERE NOT EXISTS (SELECT 1 FROM Verdicts v WHERE v.JobId = p.JobId);
            DROP TABLE #pay;
            """, ct);
        return written;
    }

    /// <summary>The pay of one job from its board fields, its description facts and request A's verified items.</summary>
    public static ResolvedPay Resolve(SalaryFields fields, JobFacts? facts, IReadOnlyList<PayItem>? ai, MetroSettings metro,
        IReadOnlyList<PayExtra>? aiExtras = null)
        => PayResolver.Resolve(BoardPay.Items(fields), facts is null ? null : TextPay.Items(facts.Pay), ai, metro,
            Extras(fields, facts, aiExtras ?? []));

    /// <summary>
    /// The pay extras the board summary states, then those the description mentions beside its pay, then the AI's verified
    /// ones; each type once (the first wins, a later one fills a missing percent).
    /// </summary>
    public static IReadOnlyList<PayExtra> Extras(SalaryFields fields, JobFacts? facts, IReadOnlyList<PayExtra> aiExtras)
    {
        var text = facts is null ? [] : facts.Extras.Select(e => new PayExtra(e.Type, e.Percent, null, PayValues.SourceText, null));
        return Merge(BoardPay.Extras(fields).Concat(text).Concat(aiExtras));
    }

    private static List<PayExtra> Merge(IEnumerable<PayExtra> extras)
    {
        var list = new List<PayExtra>();
        foreach (var e in extras)
        {
            var i = list.FindIndex(x => x.Type == e.Type);
            if (i < 0) list.Add(e);
            else if (list[i].Percent is null && e.Percent is not null) list[i] = list[i] with { Percent = e.Percent };
        }
        return list;
    }

    private static void AddRow(DataTable table, long jobId, ResolvedPay p)
    {
        static object Db(object? v) => v ?? DBNull.Value;
        static object Int(double? v) => v is { } x ? (int)Math.Round(x, MidpointRounding.AwayFromZero) : DBNull.Value;
        static object Dec(double? v) => v is { } x ? Math.Round((decimal)x, 2, MidpointRounding.AwayFromZero) : DBNull.Value;
        var extras = p.Extras.Count == 0 ? null : JsonSerializer.Serialize(
            p.Extras.Select(e => new { type = e.Type, percent = e.Percent, amount = e.Amount, source = e.Source, quote = e.Quote }), Json);
        table.Rows.Add(jobId, p.Status, Db(p.UnreadableWhy), Int(p.YearMin), Int(p.YearMax), Db(CurrencyCode(p.Currency)), Db(p.Shape),
            Db(p.Kind), Db(p.Source), Db(p.Choice), Db(p.ChoiceDetail), Dec(p.StatedMin), Dec(p.StatedMax), Db(p.StatedPeriod is { Length: > 10 } sp ? sp[..10] : p.StatedPeriod),
            p.HasBonus, p.HasEquity, Db(extras), p.Conflict);
    }

    /// <summary>Three ASCII letters as given (upper case); anything else as <c>XXX</c> (no currency); null stays null.</summary>
    public static string? CurrencyCode(string? currency)
    {
        if (currency is null) return null;
        var c = currency.Trim().ToUpperInvariant();
        return c.Length == 3 && c.All(char.IsAsciiLetterUpper) ? c : "XXX";
    }

    private static async Task<HashSet<long>> VerdictJobIdsAsync(SqlConnection conn, SqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = "SELECT v.JobId FROM Verdicts v JOIN Jobs j ON j.Id = v.JobId WHERE j.Status = 'open';";
        var ids = new HashSet<long>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        return ids;
    }

    private static async Task<List<(long JobId, SalaryFields Fields, JobFacts? Facts, (IReadOnlyList<PayItem> Items, IReadOnlyList<PayExtra> Extras)? Ai)>> ClosedAsync(
        SqlConnection conn, SqlTransaction tx, ScreeningInputs inputs, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = $"""
            SELECT j.Id, {PostingFieldsReader.Columns},
                   CASE WHEN d.FetchFailed = 0 AND d.FactsVersion = @facts THEN d.FactsJson END,
                   fa.ResultJson, fa.ChecksJson, fa.FieldsHash
            FROM Verdicts v JOIN Jobs j ON j.Id = v.JobId
            LEFT JOIN JobDescriptions d ON d.JobId = j.Id
            {PostingFieldsReader.WorkdayJoin}
            OUTER APPLY (
                SELECT TOP (1) s.ResultJson, s.ChecksJson, s.FieldsHash FROM Screenings s
                WHERE s.JobId = j.Id AND s.Kind = @screenA AND s.[Rule] IS NULL AND s.State = @ok AND d.DescriptionHash IS NOT NULL
                  AND s.Model COLLATE {Bin2} = @model AND s.PromptVersion COLLATE {Bin2} = @aVersion
                  AND s.DescriptionHash COLLATE {Bin2} = d.DescriptionHash COLLATE {Bin2}
                ORDER BY s.Id DESC) fa
            WHERE j.Status <> 'open'
            ORDER BY j.Id;
            """;
        cmd.Parameters.Add("@facts", SqlDbType.Int).Value = JobFacts.CurrentVersion;
        cmd.Parameters.Add("@screenA", SqlDbType.VarChar, 20).Value = ScreeningKinds.ScreenA;
        cmd.Parameters.Add("@ok", SqlDbType.VarChar, 20).Value = ScreeningStates.Ok;
        cmd.Parameters.Add("@model", SqlDbType.VarChar, 50).Value = inputs.Model;
        cmd.Parameters.Add("@aVersion", SqlDbType.VarChar, 30).Value = ScreeningKey.ScreenAPromptVersion;
        var list = new List<(long, SalaryFields, JobFacts?, (IReadOnlyList<PayItem>, IReadOnlyList<PayExtra>)?)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            var f = PostingFieldsReader.Read(r, 1, "");
            var fields = new SalaryFields(f.SalaryMin, f.SalaryMax, f.SalaryCurrency, f.SalaryPeriod, f.SalarySummary);
            const int after = 1 + PostingFieldsReader.ColumnCount;
            list.Add((r.GetInt64(0), fields, JobFacts.FromJson(S(after)), ClosedAi(S(after + 1), S(after + 2), S(after + 3), f)));
        }
        return list;
    }

    // A closed job's request A salary items and extras: only a parsed answer with current checks whose pay is usable.
    private static (IReadOnlyList<PayItem> Items, IReadOnlyList<PayExtra> Extras)? ClosedAi(string? json, string? checksJson, string? fieldsHash, PostingFields fields)
    {
        if (json is null || !ScreenAAnswer.TryParse(json, out var a) || a is null) return null;
        if (CheckedFacts.FromJson(checksJson) is not { Version: FactChecks.Version } checks) return null;
        try
        {
            // The same gate as FactsOutcome.APayUsable: a legacy answer with no fields hash counts.
            if (fieldsHash is not null && !string.Equals(fieldsHash, PostingBlock.FieldsHash(fields), StringComparison.Ordinal)) return null;
            return (AiPay.Items(a, checks), AiPay.Extras(a, checks));
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static async Task<int> ExecAsync(SqlConnection conn, SqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
