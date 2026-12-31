using System.Text.Json;

namespace JobRadar.Core.Workday;

/// <summary>A Workday CXS search answer: the stated total and the <c>externalPath</c> of every posting returned.</summary>
public sealed record WorkdaySearch(int Total, IReadOnlyList<string> ExternalPaths);

/// <summary>Reads <see cref="WorkdaySearch"/> from the CXS <c>/jobs</c> search JSON.</summary>
public static class WorkdaySearchParser
{
    /// <summary>
    /// Null when the text is not a JSON object with a whole-number <c>total</c> and a <c>jobPostings</c> array (the array may
    /// be missing only when the total is 0).
    /// </summary>
    public static WorkdaySearch? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("total", out var total) || total.ValueKind != JsonValueKind.Number || !total.TryGetInt32(out var n) || n < 0)
                return null;
            var hasPostings = root.TryGetProperty("jobPostings", out var postings) && postings.ValueKind == JsonValueKind.Array;
            if (!hasPostings) return n == 0 ? new WorkdaySearch(0, []) : null;

            var paths = new List<string>();
            foreach (var p in postings.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("externalPath", out var path)
                    && path.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(path.GetString()))
                    paths.Add(path.GetString()!);
            }
            return new WorkdaySearch(n, paths);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
