using System.Security.Cryptography;
using System.Text;
using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

/// <summary>Versions and model name that identify a screening result for reuse.</summary>
public static class ScreeningKey
{
    public const string RolePromptVersion = "role-v2";
    public const string RoleVerifyPromptVersion = "role-verify-v1";
    public const string DefaultModel = "claude-haiku-5-5";
    /// <summary>
    /// 2: salary items gain <c>bound</c>, period gains <c>week</c>, and <c>compensation_extras</c> lists bonus, commission and
    /// equity. Request B shares the prompt text but is not bumped: nothing it answers changed, so its stored answers stand.
    /// </summary>
    public const string ScreenAPromptVersion = "screen-a-v2";

    /// <summary>The second-check prompt version of each prune rule. A prompt or schema edit bumps its entry (salary 2: bound and week).</summary>
    public static IReadOnlyDictionary<string, string> RuleVerifyVersions { get; } = PruneRules.Checked.ToDictionary(r => r, r => r switch
    {
        PruneRules.Cloud => "verify-cloud-v4",
        PruneRules.Salary => "verify-salary-v2",
        PruneRules.EnterprisePlatform => "verify-enterprise_platform-v2",
        _ => $"verify-{r}-v1",
    });

    public static string RuleVerifyPromptVersion(string rule) =>
        RuleVerifyVersions.TryGetValue(rule, out var v) ? v : throw new ArgumentException($"unknown prune rule '{rule}'", nameof(rule));

    /// <summary>The stack names sent with request B: sorted (ordinal, ignoring case) and joined with ", ", or "(none)".</summary>
    public static string StackListText(StackSettings s) =>
        s.Items.Count == 0
            ? "(none)"
            : string.Join(", ", s.Items.Select(i => i.Name).Order(StringComparer.OrdinalIgnoreCase).ThenBy(n => n, StringComparer.Ordinal));

    /// <summary>
    /// <c>screen-b-v1-</c> plus the first 8 lower-case hex characters of the SHA-256 of <see cref="StackListText"/>, so
    /// a name change re-reads request B and an alias change does not.
    /// </summary>
    public static string ScreenBPromptVersion(StackSettings s) =>
        "screen-b-v1-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(StackListText(s))))[..8];
}

/// <summary>Model settings threaded into the prefilter.</summary>
public sealed record ScreeningInputs(string Model, int MaxAttempts)
{
    public static ScreeningInputs Default { get; } = new(ScreeningKey.DefaultModel, 2);
}
