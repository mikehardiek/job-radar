using JobRadar.App.Applications;
using JobRadar.Core.Screening;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.UserSecrets;

namespace JobRadar.Mcp;

/// <summary>
/// The settings the MCP program runs with. Built explicitly: the process starts in <c>C:\WINDOWS\system32</c>, so nothing is
/// read from the working directory, and only the connection string and <c>Applications:DeadAfterDays</c> are used.
/// </summary>
/// <param name="ConnectionString">The database connection string, or null when no source gives one.</param>
/// <param name="ConnectionSource">Which source gave it: <c>api-settings</c>, <c>user-secrets</c>, <c>environment</c>,
/// <c>argument</c> or <c>none</c>.</param>
/// <param name="DeadAfterDays">Days after the applied date at which an application with no outcome is dead.</param>
/// <param name="AppDir">The app folder: the parent of the exe's folder.</param>
public sealed record McpSettings(string? ConnectionString, string ConnectionSource, int DeadAfterDays, string AppDir)
{
    public const string ConnectionKey = "ConnectionStrings:JobRadar";
    public const string DeadAfterDaysKey = "Applications:DeadAfterDays";
    public const string ModelKey = "Screening:Model";

    /// <summary>The screening model whose answers the job tools show, as the web app reads it; the default when not set.</summary>
    public string ScreeningModel { get; init; } = ScreeningKey.DefaultModel;
    public const string UserSecretsId = "job-radar-worker";
    public const string ConnectionOption = "--connection";
    public const string NoUserConfigSwitch = "--no-user-config";
    public const string FileFoldersOption = "--file-folders";

    /// <summary>
    /// Every argument after <c>--file-folders</c>, as given (Claude Desktop expands the multi-folder setting into one
    /// argument per folder, placed last). Empty when the switch is absent. Never throws; <see cref="FileFolders"/> drops
    /// entries that are not usable.
    /// </summary>
    public static IReadOnlyList<string> FileFolderArgs(string[] args)
    {
        if (args is null)
        {
            return [];
        }

        var at = Array.IndexOf(args, FileFoldersOption);
        return at < 0 ? [] : args[(at + 1)..].Where(a => a is not null).ToList();
    }

    /// <summary>
    /// Reads, later sources winning: <c>&lt;AppDir&gt;\api\appsettings.json</c> (the API's kept settings), user secrets (id
    /// <c>job-radar-worker</c>), <c>JOBRADAR_</c> environment variables, then <c>--connection &lt;value&gt;</c>. With
    /// <paramref name="includeUserSources"/> false, user secrets and environment variables are skipped.
    /// </summary>
    public static McpSettings Build(string[] args, string exeDir, bool includeUserSources)
        => Build(args, exeDir, includeUserSources, includeUserSources ? PathHelper.GetSecretsPathFromSecretsId(UserSecretsId) : null);

    /// <summary>As the public overload, with user secrets read from <paramref name="userSecretsPath"/> (tests point it at nothing).</summary>
    internal static McpSettings Build(string[] args, string exeDir, bool includeUserSources, string? userSecretsPath)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(exeDir);

        var exeFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(exeDir));
        var appDir = Path.GetDirectoryName(exeFolder) ?? exeFolder;

        // One provider per source, in rising precedence; names[i] names configuration.Providers[i].
        var names = new List<string>();
        var builder = new ConfigurationBuilder();
        builder.AddJsonFile(Path.Combine(appDir, "api", "appsettings.json"), optional: true, reloadOnChange: false);
        names.Add("api-settings");
        if (includeUserSources)
        {
            if (userSecretsPath is not null)
            {
                builder.AddJsonFile(Path.GetFullPath(userSecretsPath), optional: true, reloadOnChange: false);
                names.Add("user-secrets");
            }

            builder.AddEnvironmentVariables("JOBRADAR_");
            names.Add("environment");
        }

        var argument = FindConnection(args);
        if (argument is not null)
        {
            builder.AddInMemoryCollection([new(ConnectionKey, argument)]);
            names.Add("argument");
        }

        var configuration = builder.Build();
        var providers = configuration.Providers.ToList();

        // The latest source with a real value wins; a blank or placeholder value falls through to the one before it.
        string? connection = null;
        var source = "none";
        for (var i = providers.Count - 1; i >= 0; i--)
        {
            if (providers[i].TryGet(ConnectionKey, out var value) && IsGiven(value))
            {
                connection = value;
                source = names[i];
                break;
            }
        }

        var deadAfterDays = configuration.GetValue(DeadAfterDaysKey, new ApplicationOptions().DeadAfterDays);
        return new McpSettings(connection, source, deadAfterDays, appDir)
        {
            ScreeningModel = configuration[ModelKey] is { Length: > 0 } model ? model : ScreeningKey.DefaultModel,
        };
    }

    /// <summary>
    /// The connection string the installed worker would use, read fresh at each call in the worker's own order (later wins):
    /// <c>&lt;appDir&gt;\worker\appsettings.json</c>, then user secrets at <paramref name="userSecretsPath"/>, then
    /// <c>JOBRADAR_</c> environment variables; the last two only with <paramref name="includeUserSources"/>. A blank or
    /// placeholder value falls through. Null when no source gives one.
    /// </summary>
    public static string? WorkerConnection(string appDir, bool includeUserSources, string? userSecretsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDir);
        var builder = new ConfigurationBuilder();
        builder.AddJsonFile(Path.Combine(Path.GetFullPath(appDir), "worker", "appsettings.json"), optional: true, reloadOnChange: false);
        if (includeUserSources)
        {
            if (userSecretsPath is not null)
            {
                builder.AddJsonFile(Path.GetFullPath(userSecretsPath), optional: true, reloadOnChange: false);
            }

            builder.AddEnvironmentVariables("JOBRADAR_");
        }

        var providers = builder.Build().Providers.ToList();
        for (var i = providers.Count - 1; i >= 0; i--)
        {
            if (providers[i].TryGet(ConnectionKey, out var value) && IsGiven(value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// False for null, whitespace, or text starting with <c>${</c>: Claude Desktop passes a blank optional setting as the
    /// literal placeholder (such as <c>${user_config.connection_string}</c>).
    /// </summary>
    public static bool IsGiven(string? value)
        => !string.IsNullOrWhiteSpace(value) && !value.TrimStart().StartsWith("${", StringComparison.Ordinal);

    /// <summary>
    /// The value of <c>--connection &lt;value&gt;</c> or <c>--connection=&lt;value&gt;</c>; the last one given wins. A next
    /// token that starts with <c>--</c> is another switch, never the value.
    /// </summary>
    private static string? FindConnection(string[] args)
    {
        string? found = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], ConnectionOption, StringComparison.Ordinal))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    found = args[++i];
                }
            }
            else if (args[i].StartsWith(ConnectionOption + "=", StringComparison.Ordinal))
            {
                found = args[i][(ConnectionOption.Length + 1)..];
            }
        }

        return found;
    }
}
