using JobRadar.App.Applications;
using JobRadar.Mcp;
using Microsoft.Extensions.DependencyInjection;
using McpProgram = JobRadar.Mcp.Program;

namespace JobRadar.Tests.Mcp;

public sealed class ProgramTests : IDisposable
{
    private readonly string _appDir = Path.Combine(Path.GetTempPath(), $"jr-mcp-program-{Guid.NewGuid():N}");

    private string ExeDir => Path.Combine(_appDir, "mcp");

    public ProgramTests() => Directory.CreateDirectory(ExeDir);

    public void Dispose() => Directory.Delete(_appDir, recursive: true);

    [Fact]
    public void Host_honours_no_user_config_and_connection()
    {
        using var host = McpProgram.Build(["--no-user-config", "--connection", "Server=arg;Database=ArgDb"], ExeDir);

        var settings = host.Services.GetRequiredService<McpSettings>();
        Assert.Equal("argument", settings.ConnectionSource);
        Assert.Equal("Server=arg;Database=ArgDb", settings.ConnectionString);
        Assert.Same(TimeProvider.System, host.Services.GetRequiredService<TimeProvider>());
        Assert.NotNull(host.Services.GetRequiredService<DatabaseGate>());
        Assert.NotNull(host.Services.GetRequiredService<ApplicationService>());
    }

    [Fact]
    public void Host_starts_without_a_connection_string()
    {
        using var host = McpProgram.Build(["--no-user-config"], ExeDir);

        Assert.Equal("none", host.Services.GetRequiredService<McpSettings>().ConnectionSource);
        Assert.NotNull(host.Services.GetRequiredService<ApplicationService>());
    }

    [Fact]
    public void Bad_file_folders_never_stop_the_host()
    {
        using var host = McpProgram.Build(
            ["--no-user-config", "--file-folders", "${user_config.file_folders}", "relative", "C:\\", Path.Combine(_appDir, "missing"), ExeDir],
            ExeDir);

        Assert.Equal([Path.GetFullPath(ExeDir)], host.Services.GetRequiredService<FileFolders>().Usable);
    }

    [Theory]
    [InlineData("Server=(localdb)\\Box;Database=Jobs;Password=hunter2", "data source (localdb)\\Box, database Jobs")]
    [InlineData(null, "data source (none), database (none)")]
    public void Start_line_names_server_and_database_never_the_string(string? connection, string expected)
    {
        var line = McpProgram.DescribeTarget(connection);

        Assert.Equal(expected, line);
        Assert.DoesNotContain("hunter2", line, StringComparison.Ordinal);
    }
}
