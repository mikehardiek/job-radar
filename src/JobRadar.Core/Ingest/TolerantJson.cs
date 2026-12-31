using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Ingest;

/// <summary>
/// JSON access that never throws. Stapply cuts <c>raw</c> at 5,000 characters, so a parse failure
/// is normal data, not an error.
/// </summary>
public static class TolerantJson
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>The parsed root (detached from its document), or null when the text is empty or not valid JSON.</summary>
    public static JsonElement? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A property of an object as text: a string value, or a number's raw text. Null otherwise.</summary>
    public static string? GetScalar(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } e || !e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    /// <summary>Recovers an integer field from text that may be truncated JSON (<c>"name": 123</c> or <c>"name": "123"</c>).</summary>
    public static string? ExtractIntegerField(string? text, string name)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try
        {
            var m = Regex.Match(text, "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"?(\\d+)\"?[,}\\s]",
                RegexOptions.CultureInvariant, RegexTimeout);
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Parses an ISO 8601 timestamp; null when empty or unparsable. A value without an offset is taken as UTC.</summary>
    public static DateTimeOffset? ParseTimestamp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var v) ? v : null;
    }
}
