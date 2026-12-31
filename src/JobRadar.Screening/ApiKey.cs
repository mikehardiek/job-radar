using Microsoft.Extensions.Configuration;

namespace JobRadar.Screening;

/// <summary>Finds the Anthropic API key. The key is never printed, logged or stored by this code.</summary>
public static class ApiKey
{
    public const string ConfigurationKey = "Anthropic:ApiKey";
    public const string EnvironmentName = "ANTHROPIC_API_KEY";

    /// <summary>
    /// Configuration <c>Anthropic:ApiKey</c>, then the process environment, then the user environment; blank counts as
    /// absent. Returns null when none is set. Production passes <see cref="Environment.GetEnvironmentVariable(string, EnvironmentVariableTarget)"/>.
    /// </summary>
    public static string? Resolve(IConfiguration config, Func<string, EnvironmentVariableTarget, string?> env)
    {
        foreach (var candidate in Candidates(config, env))
        {
            if (!string.IsNullOrWhiteSpace(candidate)) return candidate.Trim();
        }
        return null;
    }

    private static IEnumerable<string?> Candidates(IConfiguration config, Func<string, EnvironmentVariableTarget, string?> env)
    {
        yield return config[ConfigurationKey];
        yield return env(EnvironmentName, EnvironmentVariableTarget.Process);
        yield return env(EnvironmentName, EnvironmentVariableTarget.User);
    }
}
