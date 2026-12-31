using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using JobRadar.Worker;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests;

public class CliTests
{
    [Fact]
    public void No_args_prints_usage_and_returns_1()
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        Assert.Equal(1, TestCli.Run([], o, e));
        Assert.Contains("Usage", o.ToString() + e.ToString());
    }

    [Fact]
    public void Connection_option_overrides_config()
        => Assert.Equal("Server=x", Cli.BuildConfiguration(["--connection", "Server=x"], useFallbacks: false)["ConnectionStrings:JobRadar"]);

    [Fact]
    public void Connection_equals_form_is_honoured()
        => Assert.Equal("Server=y", Cli.BuildConfiguration(["--connection=Server=y"], useFallbacks: false)["ConnectionStrings:JobRadar"]);

    [Fact]
    public void Connection_without_value_is_a_usage_error()
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        Assert.Equal(1, TestCli.Run(["--connection"], o, e));
        Assert.NotEmpty(e.ToString());
    }

    [Fact]
    public void Unexpected_exception_in_command_returns_2()
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = TestCli.Run(["boom"], o, e, root =>
        {
            var boom = new System.CommandLine.Command("boom");
            boom.SetAction(new Func<System.CommandLine.ParseResult, int>(_ => throw new InvalidOperationException("kaboom")));
            root.Subcommands.Add(boom);
        });
        Assert.Equal(2, code);
        Assert.Contains("kaboom", e.ToString());
    }

    [Fact]
    public void Unexpected_failure_also_prints_the_base_exception_message()
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = TestCli.Run(["boom"], o, e, root =>
        {
            var boom = new System.CommandLine.Command("boom");
            boom.SetAction(new Func<System.CommandLine.ParseResult, int>(_ =>
                throw new InvalidOperationException("outer wrapper", new IOException("root cause detail"))));
            root.Subcommands.Add(boom);
        });
        Assert.Equal(2, code);
        Assert.Contains("outer wrapper", e.ToString());
        Assert.Contains("root cause detail", e.ToString());
    }

    [Fact]
    public void Unexpected_failure_does_not_repeat_an_identical_message()
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        TestCli.Run(["boom"], o, e, root =>
        {
            var boom = new System.CommandLine.Command("boom");
            boom.SetAction(new Func<System.CommandLine.ParseResult, int>(_ => throw new InvalidOperationException("only once")));
            root.Subcommands.Add(boom);
        });
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(e.ToString(), "only once"));
    }

    [Fact]
    public void Without_connection_under_the_test_seam_a_command_exits_1()
    {
        var (code, _, err) = TestCli.Run("db", "migrate");
        Assert.Equal(1, code);
        Assert.Contains("No connection string configured", err);
    }

    [Fact]
    public void Seam_configuration_reads_only_the_connection_option()
    {
        var config = Cli.BuildConfiguration([], useFallbacks: false);
        Assert.Null(config[Cli.ConnectionKey]);
        Assert.Empty(config.AsEnumerable());
    }

    [Fact]
    public void Tests_never_call_the_cli_with_configuration_fallbacks()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(TestSourceDir(), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                || Path.GetFileName(file) == "TestCli.cs")
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (Regex.IsMatch(text, @"(?<![A-Za-z])Cli\.Run\(") || Regex.IsMatch(text, @"BuildConfiguration\(\[[^\]]*\]\)"))
            {
                offenders.Add(Path.GetFileName(file));
            }
        }

        Assert.True(offenders.Count == 0, "Use TestCli.Run / useFallbacks: false in: " + string.Join(", ", offenders));
    }

    private static string TestSourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
