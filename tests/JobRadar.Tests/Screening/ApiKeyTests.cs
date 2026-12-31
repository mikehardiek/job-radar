using JobRadar.Screening;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests.Screening;

public sealed class ApiKeyTests
{
    private static IConfiguration Config(string? key) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = key }).Build();

    // Fake environment reader: tests never touch the real environment.
    private static Func<string, EnvironmentVariableTarget, string?> Env(string? process, string? user) => (name, target) =>
        name != "ANTHROPIC_API_KEY" ? null : target switch
        {
            EnvironmentVariableTarget.Process => process,
            EnvironmentVariableTarget.User => user,
            _ => null,
        };

    [Fact]
    public void Api_key_prefers_configuration() =>
        Assert.Equal("from-config", ApiKey.Resolve(Config("from-config"), Env("from-process", "from-user")));

    [Fact]
    public void Api_key_falls_back_in_order()
    {
        Assert.Equal("from-process", ApiKey.Resolve(Config(null), Env("from-process", "from-user")));
        Assert.Equal("from-process", ApiKey.Resolve(Config("  "), Env("from-process", "from-user")));
        Assert.Equal("from-user", ApiKey.Resolve(Config(null), Env(null, "from-user")));
        Assert.Equal("from-user", ApiKey.Resolve(Config(null), Env("", "from-user")));
    }

    [Fact]
    public void Api_key_null_when_none() =>
        Assert.Null(ApiKey.Resolve(Config(null), Env(null, " ")));
}
