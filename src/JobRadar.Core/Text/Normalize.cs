using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Text;

/// <summary>
/// Normalized names used for matching. Stored copies live in the CompanyNorm and TitleNorm columns:
/// after any change here, run <c>db renormalize</c> to recompute them.
/// </summary>
public static class Normalize
{
    private static readonly Regex Ampersand = new(@"\s*&\s*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> CompanySuffixes = new(StringComparer.Ordinal)
    {
        "inc", "incorporated", "llc", "lp", "ltd", "limited", "corporation", "corp", "co", "company", "gmbh", "plc",
    };

    // Two-token suffixes, checked before single tokens ("l p" is "L.P." with a space).
    private static readonly string[][] CompanySuffixPairs = [["l", "p"]];

    public static string Company(string? raw)
    {
        if (raw is null)
        {
            return "";
        }

        var text = Clean(raw.ToLowerInvariant());
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\'':
                case '.':
                    break;
                case ',':
                case '-':
                    sb.Append(' ');
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        text = Collapse(Ampersand.Replace(sb.ToString(), "&"));
        if (text.Length == 0)
        {
            return "";
        }

        var tokens = text.Split(' ').ToList();
        var stripped = true;
        while (stripped && tokens.Count > 0)
        {
            stripped = false;
            foreach (var pair in CompanySuffixPairs)
            {
                if (tokens.Count >= pair.Length && tokens.TakeLast(pair.Length).SequenceEqual(pair, StringComparer.Ordinal))
                {
                    tokens.RemoveRange(tokens.Count - pair.Length, pair.Length);
                    stripped = true;
                }
            }

            if (tokens.Count > 0 && CompanySuffixes.Contains(tokens[^1]))
            {
                tokens.RemoveAt(tokens.Count - 1);
                stripped = true;
            }
        }

        return tokens.Count == 0 ? text : string.Join(' ', tokens);
    }

    public static string Title(string? raw)
        => raw is null ? "" : Collapse(Clean(raw.ToLowerInvariant()));

    public static string Key(string? company, string? title)
        => $"{Company(company)}|{Title(title)}";

    /// <summary>Removes Unicode format characters (zero-width spaces, soft hyphens) and maps curly apostrophes to '.</summary>
    private static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\u2019' or '\u2018')
            {
                sb.Append('\'');
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string Collapse(string text)
        => Whitespace.Replace(text, " ").Trim();
}
