using JobRadar.App.Applications;
using JobRadar.App.Changes;
using JobRadar.App.Inbox;
using JobRadar.App.Runs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration.UserSecrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Mcp;

/// <summary>
/// The Job Radar tracker MCP server, started over stdio by Claude Desktop and Claude Code. Stdout carries only the protocol;
/// logs go to stderr. Switches: <c>--connection &lt;value&gt;</c>, <c>--no-user-config</c> (see <see cref="McpSettings"/>) and, last,
/// <c>--file-folders &lt;folder&gt; ...</c> (see <see cref="FileFolders"/>).
/// </summary>
public static class Program
{
    public static async Task Main(string[] args)
    {
        using var host = Build(args, AppContext.BaseDirectory);
        var settings = host.Services.GetRequiredService<McpSettings>();
        var startLog = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("JobRadar.Mcp");
        startLog.LogInformation(
            "Connection string from {Source}; {Target}.", settings.ConnectionSource, DescribeTarget(settings.ConnectionString));
        var folders = host.Services.GetRequiredService<FileFolders>();
        var given = folders.Given;
        var usable = folders.Usable;
        startLog.LogInformation(
            "File folders: {Given} given ({GivenPaths}), {Usable} usable ({UsablePaths}).",
            given.Count, string.Join("; ", given), usable.Count, string.Join("; ", usable));
        await host.RunAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the host without running it. <see cref="Host.CreateEmptyApplicationBuilder"/>, not the default builder: that one
    /// reads appsettings.json from the working directory (<c>C:\WINDOWS\system32</c> under Claude Desktop) and every
    /// environment variable.
    /// </summary>
    public static IHost Build(string[] args, string exeDir)
    {
        ArgumentNullException.ThrowIfNull(args);
        var includeUserSources = !args.Contains(McpSettings.NoUserConfigSwitch, StringComparer.Ordinal);
        var settings = McpSettings.Build(args, exeDir, includeUserSources);

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            ApplicationName = "JobRadar.Mcp",
            ContentRootPath = settings.AppDir,
            EnvironmentName = Environments.Production,
        });

        builder.Logging
            .SetMinimumLevel(LogLevel.Information)
            .AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning)
            .AddFilter("Microsoft.Data.SqlClient", LogLevel.Warning)
            .AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace);

        builder.Services
            .AddMcpServer(options => options.ServerInstructions = ServerInstructions.Text)
            .WithStdioServerTransport()
            .WithToolsFromAssembly();

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(new FileFolders(McpSettings.FileFolderArgs(args)));
        builder.Services.AddSingleton(sp => new DatabaseGate(settings.ConnectionString, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new ApplicationService(
            settings.ConnectionString ?? "",
            sp.GetRequiredService<TimeProvider>(),
            new ApplicationOptions { DeadAfterDays = settings.DeadAfterDays }));
        builder.Services.AddSingleton(new ChangeLogService(settings.ConnectionString ?? ""));
        builder.Services.AddSingleton(sp => new InboxService(
            settings.ConnectionString ?? "", sp.GetRequiredService<TimeProvider>(), settings.ScreeningModel));

        // start_run: the worker beside this program's folder, its connection string read fresh at each start, and the Windows
        // starter (log file as stdout and stderr, so the worker never writes to this program's protocol stream) made at first use.
        var userSecretsPath = includeUserSources ? PathHelper.GetSecretsPathFromSecretsId(McpSettings.UserSecretsId) : null;
        builder.Services.AddSingleton(RunInstall.For(settings.AppDir));
        builder.Services.AddSingleton<IRunProcessStarter>(sp => new LazyRunProcessStarter(() => OperatingSystem.IsWindows()
            ? new WindowsRunProcessStarter(sp.GetRequiredService<ILogger<WindowsRunProcessStarter>>())
            : throw new PlatformNotSupportedException("start_run starts the worker with Windows process APIs.")));
        builder.Services.AddSingleton(sp => new RunStarter(
            settings.ConnectionString ?? "",
            sp.GetRequiredService<RunInstall>(),
            () => McpSettings.WorkerConnection(settings.AppDir, includeUserSources, userSecretsPath),
            sp.GetRequiredService<IRunProcessStarter>(),
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(new RunHistory(settings.ConnectionString ?? ""));

        return builder.Build();
    }

    /// <summary>The server and database a connection string names, for the log; never the string itself.</summary>
    internal static string DescribeTarget(string? connectionString)
    {
        string? server = null;
        string? database = null;
        if (McpSettings.IsGiven(connectionString))
        {
            try
            {
                var parsed = new SqlConnectionStringBuilder(connectionString);
                server = parsed.DataSource;
                database = parsed.InitialCatalog;
            }
            catch (Exception e) when (e is ArgumentException or FormatException or KeyNotFoundException)
            {
                return "the connection string could not be parsed";
            }
        }

        return $"data source {Named(server)}, database {Named(database)}";
    }

    private static string Named(string? value) => string.IsNullOrWhiteSpace(value) ? "(none)" : value;
}

/// <summary>Makes the real starter at the first start, so a host that never starts a run never needs one.</summary>
internal sealed class LazyRunProcessStarter(Func<IRunProcessStarter> create) : IRunProcessStarter
{
    private readonly Lazy<IRunProcessStarter> _starter = new(create);

    public IStartedProcess Start(RunStartRequest request) => _starter.Value.Start(request);
}
