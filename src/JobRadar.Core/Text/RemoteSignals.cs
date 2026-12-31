using System.Security.Cryptography;
using System.Text;

namespace JobRadar.Core.Text;

/// <summary>Signals derived from a description when it is stored (multi-word phrases only).</summary>
public static class RemoteSignals
{
    /// <summary>Whether the text contains any phrase, case-insensitively, as whole words (whitespace is flexible).</summary>
    public static bool DescriptionHasRemotePhrase(string? text, IReadOnlyList<string> phrases)
    {
        if (string.IsNullOrEmpty(text) || phrases.Count == 0) return false;
        var haystack = DescriptionHash.Normalize(text);
        foreach (var raw in phrases)
        {
            var phrase = DescriptionHash.Normalize(raw);
            if (phrase.Length == 0) continue;
            var from = 0;
            while (from <= haystack.Length - phrase.Length)
            {
                var at = haystack.IndexOf(phrase, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0) break;
                var end = at + phrase.Length;
                var startOk = at == 0 || !char.IsLetterOrDigit(haystack[at - 1]);
                var endOk = end == haystack.Length || !char.IsLetterOrDigit(haystack[end]);
                if (startOk && endOk) return true;
                from = at + 1;
            }
        }
        return false;
    }

    /// <summary>Order-insensitive SHA-256 (lowercase hex) of the normalized, lowercased phrase list.</summary>
    public static string LexiconHash(IReadOnlyList<string> phrases)
    {
        var canonical = phrases.Select(p => DescriptionHash.Normalize(p).ToLowerInvariant())
            .Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', canonical))));
    }
}
