using System.CommandLine;
using JobRadar.Screening;
using JobRadar.Worker;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests;

/// <summary>
/// The only way tests run the CLI: configuration fallbacks (appsettings.json, user secrets, environment)
/// are disabled, so a test that forgets --connection fails instead of reaching a real database.
/// <see cref="CliTests.Tests_never_call_the_cli_with_configuration_fallbacks"/> enforces this.
/// </summary>
internal static class TestCli
{
    public static (int Code, string Out, string Err) Run(params string[] args) => Run(settings: null, args);

    /// <summary>Runs with <paramref name="settings"/> (such as <c>Ingest:SourceFolder</c>) as the only configuration besides --connection.</summary>
    public static (int Code, string Out, string Err) Run(IReadOnlyDictionary<string, string?>? settings, params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = Cli.Run(args, o, e, configure: null, useConfigurationFallbacks: false, settings);
        return (code, o.ToString(), e.ToString());
    }

    /// <summary>
    /// Like <see cref="Run(IReadOnlyDictionary{string, string?}?, string[])"/>, with <paramref name="model"/> as the screening
    /// model factory. The CLI hands the factory its environment reader, which returns null in tests; the test returns a
    /// <c>FakeScreeningModel</c> or null.
    /// </summary>
    public static (int Code, string Out, string Err) Run(
        IReadOnlyDictionary<string, string?> settings,
        Func<IConfiguration, Func<string, EnvironmentVariableTarget, string?>, IScreeningModel?> model,
        params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = Cli.Run(args, o, e, settings, model);
        return (code, o.ToString(), e.ToString());
    }

    /// <summary>Runs with <paramref name="stdin"/> as the console input (the user commands read the password from it).</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error, TextReader stdin)
        => Cli.Run(args, output, error, stdin);

    public static int Run(string[] args, TextWriter output, TextWriter error, Action<RootCommand>? configure = null)
        => Cli.Run(args, output, error, configure, useConfigurationFallbacks: false);
}
