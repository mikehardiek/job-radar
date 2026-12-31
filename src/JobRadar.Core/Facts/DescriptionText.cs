using System.Net;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Facts;

/// <summary>Shared plain-text normalization of a job description (HTML or text).</summary>
internal static partial class DescriptionText
{
    private const RegexOptions Opts = RegexOptions.CultureInvariant;
    private const int TimeoutMs = 100;

    [GeneratedRegex(@"<br\s*/?>|</p\s*>|</li\s*>|</div\s*>", Opts | RegexOptions.IgnoreCase, TimeoutMs)]
    private static partial Regex BlockBreak { get; }
    [GeneratedRegex(@"<[^>]*>", Opts, TimeoutMs)]
    private static partial Regex Tag { get; }
    [GeneratedRegex(@"[\u2010-\u2015\u2212\uFE58\uFE63\uFF0D]", Opts, TimeoutMs)]
    private static partial Regex Dash { get; }
    [GeneratedRegex(@"[ \t\u00A0\f\v]+", Opts, TimeoutMs)]
    private static partial Regex Spaces { get; }

    /// <summary>
    /// Line breaks unified, block tags turned into line breaks, other tags removed, entities decoded, dashes made
    /// ASCII, and each line's runs of spaces collapsed and trimmed. May throw <see cref="RegexMatchTimeoutException"/>.
    /// </summary>
    public static string Normalize(string s)
    {
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        s = BlockBreak.Replace(s, "\n");
        s = Tag.Replace(s, " ");
        s = WebUtility.HtmlDecode(s);
        s = Dash.Replace(s, "-");
        var lines = s.Split('\n');
        for (int i = 0; i < lines.Length; i++) lines[i] = Spaces.Replace(lines[i], " ").Trim();
        return string.Join('\n', lines);
    }
}
