using System.Text.Json;
using JobRadar.Core.Screening;

namespace JobRadar.Screening.Eval;

/// <summary>
/// One labeled posting of the eval file. <see cref="Expected"/> is <c>keep</c> or <c>remove</c>; <see cref="Rule"/> the
/// rule that should remove a <c>remove</c> case (<c>role</c> or a prune rule; null for a keep case); <see cref="JobId"/> links
/// the case to a job in the database, whose stored text and fields then win over the line's.
/// </summary>
public sealed record EvalCase(string Id, PostingFields Fields, string Expected, string? Rule, string? Fact, long? JobId, string? Source)
{
    public const string Keep = "keep";
    public const string Remove = "remove";

    private static readonly string[] Properties = ["id", "title", "company", "description", "expected", "location", "rule", "fact", "jobId", "source", "ats"];

    private static readonly string[] AtsProperties =
        ["labels", "workdayLocations", "workdayRemoteType", "workplace", "salaryMin", "salaryMax", "salaryCurrency", "salaryPeriod", "salarySummary"];

    /// <summary>
    /// Reads UTF-8 JSON lines, one case per line, blank lines skipped. An unknown property, a wrong type, a duplicate id, an
    /// unknown rule or a bad <c>jobId</c> throws <see cref="FormatException"/> naming the line. The format is a superset of
    /// the <c>eval role</c> format.
    /// </summary>
    public static List<EvalCase> Read(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var cases = new List<EvalCase>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var line in lines)
        {
            n++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            EvalCase c;
            try
            {
                c = ReadOne(line);
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
            {
                throw new FormatException($"line {n}: {e.Message}");
            }
            if (!ids.Add(c.Id)) throw new FormatException($"line {n}: duplicate id '{c.Id}'");
            cases.Add(c);
        }
        return cases;
    }

    private static EvalCase ReadOne(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new FormatException("expected a JSON object");
        foreach (var p in root.EnumerateObject())
        {
            if (!Properties.Contains(p.Name, StringComparer.Ordinal)) throw new FormatException($"unknown property '{p.Name}'");
        }

        var expected = Required(root, "expected");
        if (expected is not (Keep or Remove)) throw new FormatException("'expected' must be \"keep\" or \"remove\"");
        var rule = Optional(root, "rule");
        if (rule is not null && !AiRules.All.Contains(rule, StringComparer.Ordinal))
            throw new FormatException($"unknown rule '{rule}'; known: {string.Join(", ", AiRules.All)}");
        long? jobId = null;
        if (root.TryGetProperty("jobId", out var j) && j.ValueKind != JsonValueKind.Null)
        {
            if (j.ValueKind != JsonValueKind.Number || !j.TryGetInt64(out var id) || id <= 0)
                throw new FormatException("'jobId' must be a positive whole number");
            jobId = id;
        }

        IReadOnlyList<string> labels = [], workdayLocations = [];
        string? remoteType = null, workplace = null, currency = null, period = null, summary = null;
        double? min = null, max = null;
        if (root.TryGetProperty("ats", out var ats) && ats.ValueKind != JsonValueKind.Null)
        {
            if (ats.ValueKind != JsonValueKind.Object) throw new FormatException("'ats' must be an object");
            foreach (var p in ats.EnumerateObject())
            {
                if (!AtsProperties.Contains(p.Name, StringComparer.Ordinal)) throw new FormatException($"unknown property 'ats.{p.Name}'");
            }
            labels = Strings(ats, "labels");
            workdayLocations = Strings(ats, "workdayLocations");
            remoteType = Optional(ats, "workdayRemoteType", "ats.");
            workplace = Optional(ats, "workplace", "ats.");
            min = Number(ats, "salaryMin");
            max = Number(ats, "salaryMax");
            currency = Optional(ats, "salaryCurrency", "ats.");
            period = Optional(ats, "salaryPeriod", "ats.");
            summary = Optional(ats, "salarySummary", "ats.");
        }

        var fields = new PostingFields(Required(root, "title"), Required(root, "company"), Optional(root, "location"), labels, workdayLocations,
            remoteType, workplace, min, max, currency, period, summary, Required(root, "description"));
        return new EvalCase(Required(root, "id"), fields, expected, expected == Remove ? rule : null, Optional(root, "fact"), jobId, Optional(root, "source"));
    }

    private static string Required(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s : throw new FormatException($"'{name}' must be a non-empty string");

    private static string? Optional(JsonElement e, string name, string prefix = "")
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : throw new FormatException($"'{prefix}{name}' must be a string");
    }

    private static double? Number(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : throw new FormatException($"'ats.{name}' must be a number");
    }

    private static IReadOnlyList<string> Strings(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return [];
        if (v.ValueKind != JsonValueKind.Array) throw new FormatException($"'ats.{name}' must be an array of strings");
        var list = new List<string>();
        foreach (var x in v.EnumerateArray())
        {
            list.Add(x.ValueKind == JsonValueKind.String ? x.GetString()! : throw new FormatException($"'ats.{name}' must be an array of strings"));
        }
        return list;
    }
}
