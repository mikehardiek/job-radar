using System.Text.RegularExpressions;
using JobRadar.Core.Profiles;
using JobRadar.Core.Text;

namespace JobRadar.Core.Titles;

public enum TitleOutcome { Keep, Remove, Borderline }

public readonly record struct TitleVerdict(TitleOutcome Outcome, string? Category, string? Reason);

/// <summary>Prefilter step 0: decides from the title (and company) alone.</summary>
public sealed class TitleRules
{
    /// <summary>Default per-pattern regex timeout.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex NonTokenChars = new(@"[^\p{L}\p{N}#.+]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Options every profile pattern is compiled with (also used by the profile loader).</summary>
    public const RegexOptions PatternOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private sealed record CompiledRule(string Category, Regex Pattern, IReadOnlyList<string[]> Rescues);

    private readonly List<CompiledRule> _removals;
    private readonly List<Regex> _keeps;
    private readonly HashSet<string> _hardware;

    public TitleRules(TitleRuleSet rules, IEnumerable<string> hardwareCompanies, TimeSpan? timeout = null)
    {
        var regexTimeout = timeout ?? DefaultTimeout;
        _removals = rules.Removals
            .Select(r => new CompiledRule(
                r.Category,
                new Regex(r.Pattern, PatternOptions, regexTimeout),
                r.RescueTokens.Select(Tokenize).Where(t => t.Length > 0).ToList()))
            .ToList();
        _keeps = rules.KeepPatterns
            .Select(p => new Regex(p, PatternOptions, regexTimeout))
            .ToList();
        _hardware = hardwareCompanies
            .Select(Normalize.Company)
            .Where(c => c.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }

    public TitleVerdict Evaluate(string title, string company)
    {
        if (_hardware.Contains(Normalize.Company(company)))
        {
            return new TitleVerdict(TitleOutcome.Remove, "hardware company", "title: hardware company");
        }

        var text = Whitespace.Replace(title ?? "", " ").Trim();
        foreach (var keep in _keeps)
        {
            text = Blank(keep, text);
        }

        string? firstMatch = null;
        foreach (var rule in _removals)
        {
            if (!rule.Pattern.IsMatch(text))
            {
                continue;
            }

            firstMatch ??= rule.Category;

            var outside = Tokenize(Blank(rule.Pattern, text));
            var rescued = rule.Rescues.Any(r => ContainsRun(outside, r));
            if (!rescued)
            {
                return new TitleVerdict(TitleOutcome.Remove, rule.Category, $"title: {rule.Category}");
            }
        }

        return firstMatch is null
            ? new TitleVerdict(TitleOutcome.Keep, null, null)
            : new TitleVerdict(TitleOutcome.Borderline, firstMatch, $"title borderline: {firstMatch}");
    }

    private static string Blank(Regex pattern, string text)
        => pattern.Replace(text, m => new string(' ', m.Length));

    private static string[] Tokenize(string text)
        => NonTokenChars.Split(text.ToLowerInvariant())
            .Select(t => t.TrimEnd('.').TrimStart('+'))
            .Where(t => t.Length > 0)
            .ToArray();

    private static bool ContainsRun(string[] tokens, string[] run)
    {
        for (var i = 0; i + run.Length <= tokens.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < run.Length; j++)
            {
                if (tokens[i + j] != run[j]) { ok = false; break; }
            }
            if (ok) return true;
        }
        return false;
    }
}
