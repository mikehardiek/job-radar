using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using JobRadar.Data;
using JobRadar.Data.Entities;

namespace JobRadar.App.Changes;

/// <summary>Adds change-log rows; the caller saves them in the same transaction as the change they record.</summary>
public static class ChangeLogs
{
    /// <summary>The longest summary the column holds.</summary>
    public const int MaxSummary = 500;

    // Stored and read as data, never rendered as HTML, so prose stays readable: no \u escapes for accents, apostrophes or angle brackets.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Adds (does not save) one row. <paramref name="previous"/> is stored whole as JSON; null when the write overwrote nothing.
    /// The summary holds ids, kinds, statuses and dates only, and is cut to <see cref="MaxSummary"/> characters.
    /// </summary>
    public static ChangeLogRow Add(
        JobRadarDbContext db, DateTimeOffset at, string tool, long? applicationId, long? jobId, string summary, string? undoWith,
        IReadOnlyDictionary<string, object?>? previous)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        var text = summary ?? "";
        var row = new ChangeLogRow
        {
            At = at, Tool = tool, ApplicationId = applicationId, JobId = jobId, Summary = text.Length <= MaxSummary ? text : text[..MaxSummary],
            UndoWith = undoWith, PreviousJson = previous is null ? null : WithRealPairs(JsonSerializer.Serialize(previous, Json)),
        };
        db.ChangeLog.Add(row);
        return row;
    }

    /// <summary>
    /// The JSON with every escaped surrogate pair (<c>\ud83d\ude00</c>, which every System.Text.Json encoder writes for a
    /// character outside the Basic Multilingual Plane, such as an emoji) written as the character itself, as JSON allows, so the
    /// stored text reads as the user wrote it and <c>get_change</c> chunks it without splitting a pair. Other escapes are kept.
    /// </summary>
    internal static string WithRealPairs(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (!json.Contains("\\u", StringComparison.OrdinalIgnoreCase)) return json;
        var sb = new StringBuilder(json.Length);
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (c != '\\' || i + 1 >= json.Length)
            {
                sb.Append(c);
                continue;
            }

            // Outside strings JSON has no backslash, and inside one a backslash always starts an escape: copy it whole.
            if (json[i + 1] == 'u' && i + 12 <= json.Length
                && TryHex(json.AsSpan(i + 2, 4), out var high) && char.IsHighSurrogate(high)
                && json[i + 6] == '\\' && json[i + 7] == 'u'
                && TryHex(json.AsSpan(i + 8, 4), out var low) && char.IsLowSurrogate(low))
            {
                sb.Append(high).Append(low);
                i += 11;
                continue;
            }

            var length = json[i + 1] == 'u' ? Math.Min(6, json.Length - i) : 2;
            sb.Append(json, i, length);
            i += length - 1;
        }

        return sb.ToString();

        static bool TryHex(ReadOnlySpan<char> hex, out char value)
        {
            var ok = ushort.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var n);
            value = (char)n;
            return ok;
        }
    }
}
