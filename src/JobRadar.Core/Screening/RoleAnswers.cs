using System.Text.Json;

namespace JobRadar.Core.Screening;

public sealed record RoleAnswer(string Family, string WritesCodeShare, string Confidence, string Quote)
{
    private static readonly string[] Shares = ["most", "some", "little", "unknown"];
    private static readonly string[] Confidences = ["high", "medium", "low"];

    public static bool TryParse(string json, out RoleAnswer? answer)
    {
        answer = null;
        if (!AnswerJson.TryObject(json, out var doc)) return false;
        using (doc)
        {
            var e = doc.RootElement;
            var family = AnswerJson.Str(e, "role_family");
            var share = AnswerJson.Str(e, "writes_code_share");
            var conf = AnswerJson.Str(e, "confidence");
            var quote = AnswerJson.Str(e, "quote");
            if (family is null || share is null || conf is null || quote is null) return false;
            if (!RoleFamilies.All.Contains(family) || !Shares.Contains(share) || !Confidences.Contains(conf)) return false;
            answer = new RoleAnswer(family, share, conf, quote);
            return true;
        }
    }
}

public sealed record RoleVerifierAnswer(string MostlyWritesCode, string Quote)
{
    private static readonly string[] Values = ["yes", "no", "unclear"];

    public static bool TryParse(string json, out RoleVerifierAnswer? answer)
    {
        answer = null;
        if (!AnswerJson.TryObject(json, out var doc)) return false;
        using (doc)
        {
            var e = doc.RootElement;
            var v = AnswerJson.Str(e, "mostly_writes_code");
            var quote = AnswerJson.Str(e, "quote");
            if (v is null || quote is null || !Values.Contains(v)) return false;
            answer = new RoleVerifierAnswer(v, quote);
            return true;
        }
    }
}

internal static class AnswerJson
{
    public static bool TryObject(string json, out JsonDocument doc)
    {
        doc = null!;
        try
        {
            var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind != JsonValueKind.Object) { d.Dispose(); return false; }
            doc = d;
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
