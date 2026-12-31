using System.Globalization;
using System.Text.Json;

namespace JobRadar.Core.Workday;

/// <summary>What a Workday detail page adds: every location, the remote type and the posting's start date.</summary>
public sealed record WorkdayDetail(IReadOnlyList<string> Locations, string? RemoteType, DateOnly? PostedOn);

/// <summary>Reads <see cref="WorkdayDetail"/> from the CXS job JSON (<c>jobPostingInfo</c>).</summary>
public static class WorkdayDetailParser
{
    /// <summary>Null when the text is not JSON or has no <c>jobPostingInfo</c> object.</summary>
    public static WorkdayDetail? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("jobPostingInfo", out var info)
                || info.ValueKind != JsonValueKind.Object)
                return null;

            var locations = new List<string>();
            void Add(JsonElement e)
            {
                if (e.ValueKind != JsonValueKind.String) return;
                var v = e.GetString()?.Trim();
                if (!string.IsNullOrEmpty(v) && !locations.Contains(v, StringComparer.Ordinal)) locations.Add(v);
            }

            if (info.TryGetProperty("location", out var location)) Add(location);
            if (info.TryGetProperty("additionalLocations", out var more) && more.ValueKind == JsonValueKind.Array)
                foreach (var e in more.EnumerateArray()) Add(e);

            string? remoteType = null;
            if (info.TryGetProperty("remoteType", out var rt) && rt.ValueKind == JsonValueKind.String)
                remoteType = string.IsNullOrWhiteSpace(rt.GetString()) ? null : rt.GetString()!.Trim();

            DateOnly? postedOn = null;
            if (info.TryGetProperty("startDate", out var sd) && sd.ValueKind == JsonValueKind.String
                && sd.GetString() is { Length: >= 10 } date
                && DateOnly.TryParseExact(date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                postedOn = d;

            return new WorkdayDetail(locations, remoteType, postedOn);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
