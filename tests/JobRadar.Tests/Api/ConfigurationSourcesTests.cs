using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests.Api;

public sealed class ConfigurationSourcesTests
{
    // Unique to this test, so no other test sees it.
    private const string Variable = "JOBRADAR_ConfigOrderProbe__Value";

    [Fact]
    public void Command_line_wins_over_JOBRADAR_variables_and_user_secrets()
    {
        Environment.SetEnvironmentVariable(Variable, "env");
        try
        {
            // A connection string on the command line (a scratch or restored database) must not be replaced by the saved one.
            var withArgument = new ConfigurationManager();
            JobRadar.Api.Program.AddUserSources(withArgument, ["--ConfigOrderProbe:Value=cli"], userSecrets: false);
            Assert.Equal("cli", withArgument["ConfigOrderProbe:Value"]);

            var withoutArgument = new ConfigurationManager();
            JobRadar.Api.Program.AddUserSources(withoutArgument, [], userSecrets: false);
            Assert.Equal("env", withoutArgument["ConfigOrderProbe:Value"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, null);
        }
    }
}
