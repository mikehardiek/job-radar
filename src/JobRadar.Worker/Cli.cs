using System.CommandLine;
using JobRadar.App.Applications;
using JobRadar.App.Auth;
using JobRadar.App.Changes;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Data.Auth;
using JobRadar.Data.Backup;
using JobRadar.Data.Files;
using JobRadar.Data.Entities;
using JobRadar.Data.Export;
using JobRadar.Data.Import;
using JobRadar.Data.Maintenance;
using JobRadar.Ingest;
using JobRadar.Ingest.Listings;
using JobRadar.Screening;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Worker;

public static class Cli
{
    public const string ConnectionKey = "ConnectionStrings:JobRadar";
    private const string ConnectionOption = "--connection";

    /// <summary>
    /// Where a command finds its connection string when --connection is not given.
    /// The shipped CLI reads appsettings.json, user secrets and JOBRADAR_ environment variables;
    /// tests pass <see cref="NoFallback"/> so a forgotten --connection can never reach a real database.
    /// </summary>
    /// <param name="Configuration">The configuration other settings (the <c>Ingest</c>, <c>WorkdayLookup</c> and <c>Screening</c> sections) are read from.</param>
    /// <param name="WorkdayHandler">The HTTP handler of the Workday lookup: a real one when shipped, one that refuses every
    /// request in tests, so no test reaches a real Workday host.</param>
    /// <param name="ScreeningModel">The model of the AI role check, or null when there is none. It is called with the
    /// configuration and <paramref name="Environment"/>: shipped, the Anthropic adapter when an API key resolves through them
    /// (see <see cref="ApiKey.Resolve"/>); in tests, null unless the test supplies a fake.</param>
    /// <param name="Environment">The environment reader the API key is resolved with: the process and user environment when
    /// shipped, one that returns null in tests, so no test sees the real environment.</param>
    private sealed record Settings(
        Func<string?> FallbackConnection,
        Func<IConfiguration> Configuration,
        Func<HttpMessageHandler> WorkdayHandler,
        Func<IConfiguration, Func<string, EnvironmentVariableTarget, string?>, IScreeningModel?> ScreeningModel,
        Func<string, EnvironmentVariableTarget, string?> Environment,
        TextReader? Stdin = null);

    private static readonly Func<string, EnvironmentVariableTarget, string?> RealEnvironment = System.Environment.GetEnvironmentVariable;
    private static readonly Func<string, EnvironmentVariableTarget, string?> NoEnvironment = (_, _) => null;
    private static readonly Func<IConfiguration, Func<string, EnvironmentVariableTarget, string?>, IScreeningModel?> NoModel = (_, _) => null;

    private static readonly Settings Shipped = new(
        () => BuildConfiguration([], useFallbacks: true)[ConnectionKey],
        () => BuildConfiguration([], useFallbacks: true),
        () => new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        },
        AnthropicModel,
        RealEnvironment);
    private static readonly Settings NoFallback = new(
        () => null, () => new ConfigurationBuilder().Build(), () => new NoNetworkHandler(), NoModel, NoEnvironment);

    /// <summary>
    /// No fallbacks; <paramref name="values"/> (such as <c>Ingest:SourceFolder</c>) are the only settings besides --connection.
    /// The environment reader returns null and the screening model is <paramref name="model"/> (none by default).
    /// </summary>
    private static Settings TestSettings(
        IReadOnlyDictionary<string, string?> values, Func<IConfiguration, Func<string, EnvironmentVariableTarget, string?>, IScreeningModel?>? model = null)
        => new(() => null, () => new ConfigurationBuilder().AddInMemoryCollection(values).Build(), () => new NoNetworkHandler(),
            model ?? NoModel, NoEnvironment);

    /// <summary>
    /// The shipped model factory: the Anthropic adapter for the configured <c>Screening:Model</c>, or null when no API key
    /// resolves from the configuration and <paramref name="environment"/>.
    /// </summary>
    private static AnthropicScreeningModel? AnthropicModel(IConfiguration configuration, Func<string, EnvironmentVariableTarget, string?> environment)
    {
        if (ApiKey.Resolve(configuration, environment) is not { } key) return null;
        var options = ScreeningOptions.Bind(configuration);
        return new AnthropicScreeningModel(key, options.Model, TimeSpan.FromSeconds(options.RequestTimeoutSeconds));
    }

    /// <summary>Refuses every request (the Workday handler outside the shipped CLI).</summary>
    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("HTTP is not available in this configuration.");
    }

    /// <summary>
    /// <c>screen role</c>, <c>screen facts</c> and <c>screen rules</c> exit with this when the screening stopped on repeated API errors or a
    /// request kind stopped on errors or rejections, though the command itself succeeded.
    /// </summary>
    internal const int ExitScreeningStopped = 3;

    /// <summary>Exit codes: 0 success (including no new snapshot and already processed), 1 usage or validation error, 2 unexpected failure, 3 run refused by the guard or a stale snapshot (for <c>screen role</c>, <c>screen facts</c> and <c>screen rules</c>: the screening stopped on API errors or rejections).</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
        => Run(args, output, error, configure: null, useConfigurationFallbacks: true);

    /// <summary>
    /// Test seam. <paramref name="configure"/> registers extra commands without shipping them.
    /// <paramref name="useConfigurationFallbacks"/> false disables appsettings.json, user secrets and
    /// environment variables, so only --connection supplies a connection string, and <paramref name="settings"/>
    /// (when given) supplies the other settings, such as <c>Ingest:SourceFolder</c>.
    /// </summary>
    internal static int Run(string[] args, TextWriter output, TextWriter error, Action<RootCommand>? configure, bool useConfigurationFallbacks,
        IReadOnlyDictionary<string, string?>? settings = null)
        => Run(args, output, error, configure, useConfigurationFallbacks ? Shipped : settings is null ? NoFallback : TestSettings(settings));

    /// <summary>Test seam for the user commands: no fallbacks, and <paramref name="stdin"/> is the console input they read the password from.</summary>
    internal static int Run(string[] args, TextWriter output, TextWriter error, TextReader stdin)
        => Run(args, output, error, configure: null, NoFallback with { Stdin = stdin });

    /// <summary>
    /// Test seam for the AI role check: no configuration fallbacks, <paramref name="settings"/> as the only settings besides
    /// --connection, an environment reader that returns null, and <paramref name="model"/> as the screening model factory.
    /// </summary>
    internal static int Run(string[] args, TextWriter output, TextWriter error, IReadOnlyDictionary<string, string?> settings,
        Func<IConfiguration, Func<string, EnvironmentVariableTarget, string?>, IScreeningModel?> model)
        => Run(args, output, error, configure: null, TestSettings(settings, model));

    private static int Run(string[] args, TextWriter output, TextWriter error, Action<RootCommand>? configure, Settings settings)
    {
        try
        {
            var root = BuildRootCommand(settings);
            configure?.Invoke(root);
            var config = new InvocationConfiguration
            {
                Output = output,
                Error = error,
                EnableDefaultExceptionHandler = false,
            };

            if (args.Length == 0)
            {
                root.Parse(["--help"]).Invoke(config);
                return 1;
            }

            return root.Parse(args).Invoke(config);
        }
        catch (Exception ex)
        {
            error.WriteLine($"Unexpected failure: {ex.Message}");
            var cause = ex.GetBaseException().Message;
            if (cause != ex.Message)
            {
                error.WriteLine($"Cause: {cause}");
            }

            return 2;
        }
    }

    /// <summary>
    /// Sources in increasing precedence: appsettings.json, user secrets,
    /// JOBRADAR_ environment variables, then the --connection option.
    /// </summary>
    public static IConfiguration BuildConfiguration(string[] args)
        => BuildConfiguration(args, useFallbacks: true);

    /// <summary>With <paramref name="useFallbacks"/> false, only the --connection option is read.</summary>
    internal static IConfiguration BuildConfiguration(string[] args, bool useFallbacks)
    {
        var builder = new ConfigurationBuilder();
        if (useFallbacks)
        {
            builder
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddUserSecrets(typeof(Cli).Assembly, optional: true)
                .AddEnvironmentVariables("JOBRADAR_");
        }

        var connection = FindConnection(args);
        if (connection is not null)
        {
            builder.AddInMemoryCollection([new(ConnectionKey, connection)]);
        }

        return builder.Build();
    }

    private static string? FindConnection(string[] args)
    {
        var root = BuildRootCommand(NoFallback);
        var result = root.Parse(args);
        // Parse errors (a missing value, or no subcommand) are reported by Run as usage errors.
        return result.GetValue(ConnectionOptionDef);
    }

    private static readonly Option<string> ConnectionOptionDef = new(ConnectionOption)
    {
        Description = "Database connection string (overrides all other configuration sources)",
        Recursive = true,
    };

    private static RootCommand BuildRootCommand(Settings settings)
    {
        var root = new RootCommand("Job Radar: job search pipeline");
        root.Options.Add(ConnectionOptionDef);
        root.Subcommands.Add(BuildDbCommand(settings));
        root.Subcommands.Add(BuildProfileCommand(settings));
        root.Subcommands.Add(BuildImportCommand(settings));
        root.Subcommands.Add(BuildExportCommand(settings));
        root.Subcommands.Add(BuildBackupCommand(settings));
        root.Subcommands.Add(BuildGuardCommand(settings));
        root.Subcommands.Add(BuildRunCommand(settings));
        root.Subcommands.Add(BuildFactsCommand(settings));
        root.Subcommands.Add(BuildWorkdayCommand(settings));
        root.Subcommands.Add(BuildListingsCommand(settings));
        root.Subcommands.Add(BuildScreenCommand(settings));
        root.Subcommands.Add(BuildEvalCommand(settings));
        root.Subcommands.Add(BuildReportCommand(settings));
        root.Subcommands.Add(BuildAuditCommand(settings));
        root.Subcommands.Add(BuildUserCommand(settings));
        root.Subcommands.Add(BuildApplicationsCommand(settings));
        return root;
    }

    /// <summary>What a command gets once its database has been opened and checked.</summary>
    private sealed record DbScope(JobRadarDbContext Db, string Connection, IReadOnlyList<string> Applied, TextWriter Output, TextWriter Error);

    /// <summary>
    /// The one place that maps configuration and database-state mistakes to exit 1:
    /// no connection string, a malformed one, a database that cannot be opened, and (when
    /// <paramref name="requireMigrated"/>) a database that is missing or has no applied migrations, and (when
    /// <paramref name="requireLatest"/>, for commands that use the newest tables) one with pending migrations.
    /// Only this check is guarded; failures inside the command itself still surface as exit 2.
    /// </summary>
    private static async Task<int> WithDatabaseAsync(
        ParseResult pr, Settings settings, bool requireMigrated, Func<DbScope, Task<int>> action, CancellationToken ct,
        bool requireLatest = false)
    {
        var output = pr.InvocationConfiguration.Output;
        var error = pr.InvocationConfiguration.Error;
        var connection = pr.GetValue(ConnectionOptionDef) ?? settings.FallbackConnection();
        if (string.IsNullOrWhiteSpace(connection))
        {
            error.WriteLine($"No connection string configured ({ConnectionKey}).");
            return 1;
        }

        try
        {
            _ = new SqlConnectionStringBuilder(connection);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            error.WriteLine($"Invalid connection string: {ex.Message}");
            return 1;
        }

        await using var db = NewContext(connection);
        IReadOnlyList<string> applied;
        try
        {
            applied = [.. await db.Database.GetAppliedMigrationsAsync(ct)];
        }
        catch (Exception ex) when (FindSqlException(ex) is { } sql)
        {
            error.WriteLine($"Cannot open the database: {sql.Message}");
            error.WriteLine("Check the connection string. To create the database, run 'db migrate'.");
            return 1;
        }

        if (requireMigrated && applied.Count == 0)
        {
            error.WriteLine("The database does not exist or has no applied migrations. Run 'db migrate' first.");
            return 1;
        }

        if (requireLatest && db.Database.GetMigrations().Except(applied, StringComparer.Ordinal).ToList() is { Count: > 0 } pending)
        {
            error.WriteLine($"The database is missing migration(s) {string.Join(", ", pending)}. Run 'db migrate' first " +
                            "(take a backup before migrating; see docs/backup-restore.md).");
            return 1;
        }

        return await action(new DbScope(db, connection, applied, output, error));
    }

    private static SqlException? FindSqlException(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is SqlException sql)
            {
                return sql;
            }
        }

        return null;
    }

    private static Command BuildDbCommand(Settings settings)
    {
        var to = new Option<string?>("--to") { Description = "Target migration name (default: latest)" };
        var migrate = new Command("migrate", "Apply database migrations") { to };
        migrate.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: false, scope =>
        {
            var db = scope.Db;
            var known = db.Database.GetMigrations().ToList();
            var unknown = scope.Applied.Where(m => !known.Contains(m)).ToList();
            if (unknown.Count > 0)
            {
                scope.Error.WriteLine(
                    $"Warning: the database is ahead of this build. It has applied migrations this build does not know: " +
                    $"{string.Join(", ", unknown)}. Nothing was changed; use the newer build.");
                return Task.FromResult(1);
            }

            var target = pr.GetValue(to);
            if (string.IsNullOrWhiteSpace(target))
            {
                db.Database.Migrate();
                // The login store has its own context and history table in the same database.
                using var auth = AuthDbContext.Create(scope.Connection);
                auth.Database.Migrate();
            }
            else
            {
                var targetId = ValidateMigrationTarget(db, target.Trim(), scope.Error);
                if (targetId is null)
                {
                    return Task.FromResult(1);
                }

                db.GetService<IMigrator>().Migrate(targetId);
            }

            scope.Output.WriteLine("Database is up to date.");
            return Task.FromResult(0);
        }, ct));

        var db = new Command("db", "Database commands");
        db.Subcommands.Add(migrate);
        db.Subcommands.Add(BuildRenormalizeCommand(settings));
        return db;
    }

    private static Command BuildApplicationsCommand(Settings settings)
    {
        static string Local(DateTimeOffset at) =>
            TimeZoneInfo.ConvertTime(at, TimeProvider.System.LocalTimeZone).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        var appOption = new Option<long?>("--id") { Description = "Only this application" };
        var removed = new Command("removed", "List removed applications, or with --id an application's removed notes, answers, contacts and files") { appOption };
        removed.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            var apps = new ApplicationService(scope.Connection, TimeProvider.System, new ApplicationOptions());
            IReadOnlyList<RemovedItem> items;
            try
            {
                items = await apps.RemovedAsync(pr.GetValue(appOption), ct);
            }
            catch (KeyNotFoundException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }

            if (items.Count == 0) scope.Output.WriteLine("none");
            foreach (var i in items)
            {
                scope.Output.WriteLine($"{RemovedKinds.Of(i.Kind)} {i.ItemId} on application {i.ApplicationId}  removed {Local(i.RemovedAt)}  {i.Label}");
            }

            return 0;
        }, ct, requireLatest: true));

        var kind = new Option<string>("--kind") { Description = $"What to restore: {RemovedKinds.Names}", Required = true };
        var itemId = new Option<long>("--id") { Description = "The id of the removed row", Required = true };
        var restore = new Command("restore", "Bring a removed application, note, answer, contact or file back") { kind, itemId };
        restore.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            if (!RemovedKinds.TryParse(pr.GetValue(kind), out var parsed))
            {
                scope.Error.WriteLine($"kind must be one of: {RemovedKinds.Names}.");
                return 1;
            }

            var apps = new ApplicationService(scope.Connection, TimeProvider.System, new ApplicationOptions());
            var id = pr.GetValue(itemId);
            try
            {
                var outcome = await apps.RestoreAsync(parsed, id, null, "cli", ct);
                scope.Output.WriteLine(outcome.Restored
                    ? $"restored {RemovedKinds.Of(parsed)} {id} on application {outcome.ApplicationId}"
                    : $"{RemovedKinds.Of(parsed)} {id} is not removed; nothing changed.");
                return 0;
            }
            catch (Exception ex) when (ex is TrackerRuleException or KeyNotFoundException or ArgumentException)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
        }, ct, requireLatest: true));

        static string ChangeLine(ChangeEntry r) =>
            $"{r.Id}  {Local(r.At)}  {r.Tool}  app {(r.ApplicationId is { } a ? a.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-")}  {r.Summary}  (undo: {r.UndoWith ?? "none"})";

        var changesApp = new Option<long?>("--id") { Description = "Only this application" };
        var limit = new Option<int>("--limit") { Description = "How many rows, 1 to 200", DefaultValueFactory = _ => 50 };
        var show = new Option<long?>("--show") { Description = "Show one change with the whole values it overwrote" };
        var changes = new Command("changes", "List the newest change-log rows of the connector's writes, or with --show one change and what it overwrote")
        {
            changesApp, limit, show,
        };
        changes.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            if (pr.GetValue(show) is { } changeId)
            {
                var detail = await new ChangeLogService(scope.Connection).GetAsync(changeId, ct);
                if (detail is null)
                {
                    scope.Error.WriteLine($"Change {changeId} does not exist.");
                    return 1;
                }

                scope.Output.WriteLine(ChangeLine(detail.Entry));
                if (detail.Previous.Length == 0)
                {
                    scope.Output.WriteLine("previous: none");
                    return 0;
                }

                scope.Output.WriteLine("previous:");
                using var previous = System.Text.Json.JsonDocument.Parse(detail.Previous);
                scope.Output.WriteLine(System.Text.Json.JsonSerializer.Serialize(previous.RootElement, new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }));
                return 0;
            }

            IReadOnlyList<ChangeEntry> rows;
            try
            {
                rows = await new ChangeLogService(scope.Connection).ListAsync(pr.GetValue(changesApp), pr.GetValue(limit), ct);
            }
            catch (ArgumentException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }

            if (rows.Count == 0) scope.Output.WriteLine("none");
            foreach (var r in rows)
            {
                scope.Output.WriteLine(ChangeLine(r));
            }

            return 0;
        }, ct, requireLatest: true));

        var applications = new Command("applications", "Application tracker commands");
        applications.Subcommands.Add(removed);
        applications.Subcommands.Add(restore);
        applications.Subcommands.Add(changes);
        return applications;
    }

    private static Command BuildUserCommand(Settings settings)
    {
        var name = new Option<string>("--name") { Description = "User name", Required = true };
        var create = new Command("create", "Create the one user; the password is read from the console (twice) or from stdin, never from an argument") { name };
        create.SetAction((pr, ct) => WithUserStoreAsync(pr, settings, async (connection, output, error) =>
        {
            var password = ReadPassword(settings.Stdin, output, error);
            if (password is null)
            {
                return 1;
            }

            await UserSetup.CreateAsync(connection, pr.GetRequiredValue(name), password, ct);
            output.WriteLine("User created. Sign in with this name and password.");
            return 0;
        }));

        var passwordName = new Option<string>("--name") { Description = "User name", Required = true };
        var setPassword = new Command(
            "set-password", "Set a new password for the user and end its sessions; read like 'user create' (console twice, or stdin), never from an argument")
        {
            passwordName,
        };
        setPassword.SetAction((pr, ct) => WithUserStoreAsync(pr, settings, async (connection, output, error) =>
        {
            var password = ReadPassword(settings.Stdin, output, error);
            if (password is null)
            {
                return 1;
            }

            await UserSetup.SetPasswordAsync(connection, pr.GetRequiredValue(passwordName), password, ct);
            output.WriteLine("Password changed. Every device signed in before must sign in again.");
            return 0;
        }));

        var user = new Command("user", "Login user commands");
        user.Subcommands.Add(create);
        user.Subcommands.Add(setPassword);
        return user;
    }

    /// <summary>Resolves the connection like <see cref="WithDatabaseAsync"/> and maps refused user operations and a missing login store to exit 1.</summary>
    private static async Task<int> WithUserStoreAsync(
        ParseResult pr, Settings settings, Func<string, TextWriter, TextWriter, Task<int>> action)
    {
        var output = pr.InvocationConfiguration.Output;
        var error = pr.InvocationConfiguration.Error;
        var connection = pr.GetValue(ConnectionOptionDef) ?? settings.FallbackConnection();
        if (string.IsNullOrWhiteSpace(connection))
        {
            error.WriteLine($"No connection string configured ({ConnectionKey}).");
            return 1;
        }

        try
        {
            _ = new SqlConnectionStringBuilder(connection);
            return await action(connection, output, error);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            error.WriteLine($"Invalid connection string: {ex.Message}");
            return 1;
        }
        catch (UserSetupException ex)
        {
            error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex) when (FindSqlException(ex) is { } sql)
        {
            error.WriteLine($"Cannot use the login store: {sql.Message}");
            error.WriteLine("Check the connection string, and run 'db migrate' first.");
            return 1;
        }
    }

    /// <summary>
    /// Reads the password and its confirmation: without echo from the console when interactive, two lines when
    /// input is redirected. Returns null (after printing why) when they differ or are missing.
    /// </summary>
    private static string? ReadPassword(TextReader? stdin, TextWriter output, TextWriter error)
    {
        string? first, second;
        if (stdin is null && !Console.IsInputRedirected)
        {
            output.Write("Password: ");
            first = ReadHidden();
            output.Write("Confirm password: ");
            second = ReadHidden();
        }
        else
        {
            var input = stdin ?? Console.In;
            first = input.ReadLine();
            second = input.ReadLine();
        }

        if (string.IsNullOrEmpty(first) || second is null)
        {
            error.WriteLine("A password and its confirmation are required (two lines on stdin).");
            return null;
        }

        if (!string.Equals(first, second, StringComparison.Ordinal))
        {
            error.WriteLine("The password and the confirmation do not match.");
            return null;
        }

        return first;
    }

    private static string ReadHidden()
    {
        var text = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return text.ToString();
    }

    private static Command BuildRenormalizeCommand(Settings settings)
    {
        var dryRun = new Option<bool>("--dry-run") { Description = "Report what would change and any collisions; write nothing" };
        var renormalize = new Command(
            "renormalize",
            "Recompute stored CompanyNorm/TitleNorm after upgrading to a build that changes normalization (all-or-nothing)") { dryRun };
        renormalize.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            var isDryRun = pr.GetValue(dryRun);
            var result = await Renormalizer.RunAsync(scope.Db, isDryRun, ct);
            var counts = $"decisions {result.DecisionsChanged}, applications {result.ApplicationsChanged}, jobs {result.JobsChanged}, " +
                $"job actions {result.JobActionsChanged}, posting copies {result.PostingCopiesChanged}";
            scope.Output.WriteLine(isDryRun || result.Errors.Count > 0 ? $"would update: {counts}" : $"updated: {counts}");
            if (result.Errors.Count > 0)
            {
                foreach (var message in result.Errors)
                {
                    scope.Error.WriteLine(message);
                }

                scope.Error.WriteLine("Refused: nothing was written.");
                return 1;
            }

            return 0;
        }, ct, requireLatest: true));
        return renormalize;
    }

    /// <summary>
    /// Returns the migration id to migrate to, or null after printing why not: the name is unknown,
    /// or the target is earlier than the latest applied migration while a backed-up table has data
    /// (a downgrade drops columns and tables, so it is only allowed on an empty database).
    /// </summary>
    private static string? ValidateMigrationTarget(JobRadarDbContext db, string target, TextWriter error)
    {
        string targetId;
        if (target == Migration.InitialDatabase)
        {
            targetId = Migration.InitialDatabase;
        }
        else
        {
            var found = db.GetService<IMigrationsAssembly>().FindMigrationId(target);
            if (found is null)
            {
                var known = db.Database.GetMigrations().ToList();
                error.WriteLine($"Unknown migration '{target}'. Known migrations: {string.Join(", ", known)} (or 0 for none).");
                return null;
            }

            targetId = found;
        }

        var latest = db.Database.GetAppliedMigrations().LastOrDefault();
        var isDowngrade = latest is not null
            && (targetId == Migration.InitialDatabase || string.CompareOrdinal(targetId, latest) < 0);
        if (!isDowngrade)
        {
            return targetId;
        }

        var nonEmpty = BackupTables.NonEmptyAsync(db, CancellationToken.None).GetAwaiter().GetResult();
        if (nonEmpty.Count == 0)
        {
            return targetId;
        }

        error.WriteLine(
            $"Refusing to migrate down to '{target}': the database is at '{latest}' and these tables have data: " +
            $"{string.Join(", ", nonEmpty)}. A downgrade can drop data. To restore an older backup, use a NEW empty " +
            "database (see docs/backup-restore.md).");
        return null;
    }

    private static Command BuildProfileCommand(Settings settings)
    {
        var file = new Option<FileInfo>("--file") { Description = "Path to the profile JSON file", Required = true };
        var seed = new Command("seed", "Validate a profile file and store it as the single profile row") { file };
        seed.SetAction(async (pr, ct) =>
        {
            var error = pr.InvocationConfiguration.Error;
            var path = pr.GetRequiredValue(file);
            if (!path.Exists)
            {
                error.WriteLine($"File not found: {path.FullName}");
                return 1;
            }

            var json = await File.ReadAllTextAsync(path.FullName, ct);
            Profile seeded;
            try
            {
                seeded = ProfileLoader.Load(json);
            }
            catch (ProfileValidationException ex)
            {
                ReportErrors(ex.Errors, error);
                return 1;
            }

            return await WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
            {
                var row = await scope.Db.Profiles.FindAsync([1], ct);
                var screeningChanged = false;
                var stackChanged = false;
                if (row is null)
                {
                    scope.Db.Profiles.Add(new ProfileRow { Id = 1, Json = json, UpdatedAtUtc = DateTime.UtcNow });
                }
                else
                {
                    screeningChanged = ScreeningSectionsDiffer(row.Json, seeded);
                    stackChanged = StackNamesDiffer(row.Json, seeded);
                    row.Json = json;
                    row.UpdatedAtUtc = DateTime.UtcNow;
                }

                await scope.Db.SaveChangesAsync(ct);
                scope.Output.WriteLine("Profile saved.");
                if (screeningChanged) scope.Output.WriteLine(ScreenApplyHint);
                if (stackChanged) scope.Output.WriteLine(StackChangedHint);
                return 0;
            }, ct);
        });

        var profile = new Command("profile", "Profile commands");
        profile.Subcommands.Add(seed);
        return profile;
    }

    /// <summary>Printed by <c>profile seed</c> when the role remove list or the enforcing rules changed.</summary>
    internal const string ScreenApplyHint =
        "The roles, rules, prune or rank changed: run 'jobradar screen apply' to apply the stored role outcomes now.";

    /// <summary>
    /// True when <paramref name="seeded"/>'s <c>roles</c>, <c>rules</c>, <c>prune</c> or <c>rank</c> section means something different from the
    /// stored profile's (order and duplicates do not count), or when the stored profile no longer loads, so the hint is
    /// printed whenever it cannot tell.
    /// </summary>
    internal static bool ScreeningSectionsDiffer(string storedJson, Profile seeded)
    {
        Profile stored;
        try
        {
            stored = ProfileLoader.Load(storedJson);
        }
        catch (ProfileValidationException)
        {
            return true;
        }
        return !stored.Rules.Enabled.ToHashSet(StringComparer.Ordinal).SetEquals(seeded.Rules.Enabled)
               || !stored.Roles.RemoveFamilies.ToHashSet(StringComparer.Ordinal).SetEquals(seeded.Roles.RemoveFamilies)
               || PruneKey(stored.Prune) != PruneKey(seeded.Prune)
               || stored.Rank != seeded.Rank;
    }

    /// <summary>A canonical text of the prune section: order of rules, items and aliases does not count.</summary>
    private static string PruneKey(PruneSettings p)
    {
        static string Items(IReadOnlyList<StackItem> items) =>
            string.Join("|", items.Select(i => i.Name + "=" + string.Join(",", i.Aliases.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal));
        return string.Join(
            ";",
            string.Join(",", p.Rules.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)),
            Items(p.Languages.Required), Items(p.Languages.Primary), Items(p.Languages.FlagPrimary),
            Items(p.CloudsPruneWhenOnly), Items(p.Platforms), Items(p.CloudsKeepWhenNamed));
    }

    /// <summary>
    /// Printed by <c>profile seed</c> when the stack names (and so request B's prompt version) changed. A re-read B row is a
    /// new candidate, so its rule second checks are paid for again.
    /// </summary>
    internal const string StackChangedHint =
        "The stack names changed: request B will be read again for screened jobs. Rule second checks of candidates that change will be asked again.";

    /// <summary>
    /// True when the sorted stack names of <paramref name="seeded"/> differ from the stored profile's (aliases do not
    /// count), or when the stored profile no longer loads.
    /// </summary>
    internal static bool StackNamesDiffer(string storedJson, Profile seeded)
    {
        try
        {
            return ScreeningKey.StackListText(ProfileLoader.Load(storedJson).Stack) != ScreeningKey.StackListText(seeded.Stack);
        }
        catch (ProfileValidationException)
        {
            return true;
        }
    }

    private static Command BuildImportCommand(Settings settings)
    {
        var file = new Option<FileInfo>("--file") { Description = "Path to the decisions JSON file", Required = true };
        var decisions = new Command("decisions", "Import decisions (all-or-nothing; duplicates are skipped)") { file };
        decisions.SetAction(async (pr, ct) =>
        {
            var path = pr.GetRequiredValue(file);
            if (!path.Exists)
            {
                pr.InvocationConfiguration.Error.WriteLine($"File not found: {path.FullName}");
                return 1;
            }

            return await WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
            {
                if (await RefuseStaleDecisionNormsAsync(scope, ct))
                {
                    return 1;
                }

                await using var stream = path.OpenRead();
                var result = await DecisionImporter.ImportAsync(scope.Db, stream, ct);
                if (ReportErrors(result.Errors, scope.Error))
                {
                    return 1;
                }

                scope.Output.WriteLine($"added {result.Added}, skipped {result.Skipped}");
                return 0;
            }, ct);
        });

        var trackerFile = new Option<FileInfo>("--file") { Description = "Path to the tracker export JSON file", Required = true };
        var tracker = new Command("tracker", "Import the application tracker (one-time; all-or-nothing)") { trackerFile };
        tracker.SetAction(async (pr, ct) =>
        {
            var path = pr.GetRequiredValue(trackerFile);
            if (!path.Exists)
            {
                pr.InvocationConfiguration.Error.WriteLine($"File not found: {path.FullName}");
                return 1;
            }

            return await WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
            {
                if (await RefuseStaleDecisionNormsAsync(scope, ct))
                {
                    return 1;
                }

                await using var stream = path.OpenRead();
                var result = await TrackerImporter.ImportAsync(scope.Db, stream, ct);
                if (ReportErrors(result.Errors, scope.Error))
                {
                    return 1;
                }

                scope.Output.WriteLine($"added {result.Added}");
                return 0;
            }, ct);
        });

        var import = new Command("import", "Import commands");
        import.Subcommands.Add(decisions);
        import.Subcommands.Add(tracker);
        return import;
    }

    /// <summary>
    /// Imports compare new norms with stored ones, so stored decision norms written by an
    /// older <c>Normalize</c> would let duplicates in (and then block <c>db renormalize</c>). True, after
    /// printing why, when any stored decision norm differs from what the current build computes.
    /// </summary>
    private static async Task<bool> RefuseStaleDecisionNormsAsync(DbScope scope, CancellationToken ct)
    {
        var (decisions, _, _) = await Renormalizer.CountStaleAsync(scope.Db, ct, includeJobs: false);
        if (decisions == 0)
        {
            return false;
        }

        scope.Error.WriteLine(StaleNormsMessage);
        scope.Error.WriteLine($"Decisions rows with out-of-date names: {decisions}. Nothing was written.");
        return true;
    }

    private const string StaleNormsMessage = "Stored normalized names are out of date; run `db renormalize` first.";

    /// <summary>Writes each message on its own line; true when there was at least one.</summary>
    private static bool ReportErrors(IReadOnlyList<string> errors, TextWriter error)
    {
        foreach (var message in errors)
        {
            error.WriteLine(message);
        }

        return errors.Count > 0;
    }

    private static Command BuildExportCommand(Settings settings)
    {
        var to = new Option<FileInfo>("--to") { Description = "Path of the JSON file to write", Required = true };
        var applications = new Command("applications", "Export applications in the tracker format") { to };
        applications.SetAction((pr, ct) =>
        {
            var target = pr.GetRequiredValue(to);
            if (target.Directory is { Exists: false } folder)
            {
                pr.InvocationConfiguration.Error.WriteLine($"Folder not found: {folder.FullName}");
                return Task.FromResult(1);
            }

            return ExportApplicationsAsync(pr, settings, target, ct);
        });

        var export = new Command("export", "Export commands");
        export.Subcommands.Add(applications);
        return export;
    }

    private static Task<int> ExportApplicationsAsync(ParseResult pr, Settings settings, FileInfo path, CancellationToken ct)
        => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            // Write beside the target and move it into place only on success, so a failure part-way
            // never leaves the previous export truncated.
            var temp = Path.Combine(path.DirectoryName ?? ".", $".{path.Name}.{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    await ApplicationExporter.ExportAsync(scope.Db, stream, ct);
                }

                File.Move(temp, path.FullName, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }

            scope.Output.WriteLine($"exported to {path.FullName}");
            return 0;
        }, ct);

    private static Command BuildBackupCommand(Settings settings)
    {
        var toDir = new Option<DirectoryInfo>("--to") { Description = "Backup root folder", Required = true };
        var exportName = new Option<string>("--name") { Description = "Backup name (a subfolder of the root)", Required = true };
        var export = new Command("export", "Write a verified, deterministic backup of every table") { toDir, exportName };
        export.SetAction((pr, ct) => RunBackupAsync(pr, settings, requireMigrated: true, async (service, scope) =>
        {
            var root = pr.GetRequiredValue(toDir).FullName;
            var name = pr.GetRequiredValue(exportName);
            var manifest = await service.ExportAsync(new FolderFileStore(root), name, ct);
            scope.Output.WriteLine($"backup written ({manifest.Tables.Sum(t => t.Rows)} rows, schema {manifest.SchemaMigration})");
            // After the manifest: only a complete backup is recorded as the last one.
            await service.RecordSuccessAsync(DateTimeOffset.UtcNow, Path.Combine(root, name), ct);
        }, ct));

        var fromDir = new Option<DirectoryInfo>("--from") { Description = "Backup root folder", Required = true };
        var restoreName = new Option<string>("--name") { Description = "Backup name (a subfolder of the root)", Required = true };
        var restore = new Command("restore", "Restore a backup into an empty database at the same schema") { fromDir, restoreName };
        // Not requireMigrated: restore's own schema check explains how to prepare a new database for this backup.
        restore.SetAction((pr, ct) => RunBackupAsync(pr, settings, requireMigrated: false, async (service, scope) =>
        {
            var manifest = await service.RestoreAsync(new FolderFileStore(pr.GetRequiredValue(fromDir).FullName), pr.GetRequiredValue(restoreName), ct);
            scope.Output.WriteLine($"backup restored (schema {manifest.SchemaMigration}, written by version {manifest.AppVersion ?? "(not recorded)"})");

            // Restore stays byte-faithful, so a backup written before a Normalize change
            // brings back out-of-date norms. Say so; the restore itself has succeeded.
            await using var check = NewContext(scope.Connection);
            var (decisions, applications, jobs) = await Renormalizer.CountStaleAsync(check, ct);
            if (decisions + applications + jobs > 0)
            {
                scope.Output.WriteLine(
                    $"Notice: {decisions} decision, {applications} application and {jobs} job rows have normalized names from an older build; " +
                    "run `db renormalize` (see docs/backup-restore.md).");
            }
        }, ct));

        var backup = new Command("backup", "Backup commands");
        backup.Subcommands.Add(export);
        backup.Subcommands.Add(restore);
        return backup;
    }

    private static Task<int> RunBackupAsync(
        ParseResult pr, Settings settings, bool requireMigrated, Func<BackupService, DbScope, Task> action, CancellationToken ct)
        => WithDatabaseAsync(pr, settings, requireMigrated, async scope =>
        {
            try
            {
                await action(new BackupService(() => NewContext(scope.Connection)), scope);
                return 0;
            }
            catch (BackupException ex)
            {
                ReportErrors(ex.Errors, scope.Error);
                return 1;
            }
            catch (ArgumentException ex)
            {
                // FolderFileStore rejects a backup name that is not a plain relative path.
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
        }, ct);

    private static Command BuildGuardCommand(Settings settings)
    {
        var target = new Argument<string>("target") { Description = "A source (ATS type), 'schema', 'total' or 'us-eng'" };
        var accept = new Command("accept", "Accept the latest run's schema or row counts as the guard reference (reads the database only)") { target };
        accept.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            var name = pr.GetRequiredValue(target).Trim();
            var problem = await GuardService.AcceptAsync(scope.Db, name, DateTimeOffset.UtcNow, ct);
            if (problem is not null)
            {
                scope.Error.WriteLine(problem);
                return 1;
            }

            scope.Output.WriteLine($"accepted {name}");
            return 0;
        }, ct, requireLatest: true));

        var status = new Command("status", "Show the guard references and the last decision (reads the database only)");
        status.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            scope.Output.Write(await GuardService.StatusAsync(scope.Db, ct));
            return 0;
        }, ct, requireLatest: true));

        var guard = new Command("guard", "Snapshot guard commands");
        guard.Subcommands.Add(accept);
        guard.Subcommands.Add(status);
        return guard;
    }

    private static Command BuildFactsCommand(Settings settings)
    {
        var backfill = new Command("backfill", "Compute text facts for stored descriptions that have none or an older facts version (no fetch; changes no verdicts)");
        backfill.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            try
            {
                var result = await FactsBackfill.RunAsync(scope.Connection, TimeProvider.System, ct);
                scope.Output.WriteLine($"Facts updated: {result.Updated}");
                scope.Output.WriteLine($"Extraction failures: {result.Failures}");
                return 0;
            }
            catch (RunBusyException)
            {
                scope.Error.WriteLine(IngestRun.BusyMessage);
                return IngestRun.ExitUsage;
            }
        }, ct, requireLatest: true));
        var facts = new Command("facts", "Description facts commands");
        facts.Subcommands.Add(backfill);
        return facts;
    }

    private static Command BuildWorkdayCommand(Settings settings)
    {
        var max = new Option<int?>("--max") { Description = "Jobs to look up at most (default WorkdayLookup:MaxPerRun)" };
        var lookup = new Command("lookup",
            "Fetch Workday details for jobs whose location is only a count or empty, then re-run the prefilter on stored data (takes the run lock)")
        { max };
        lookup.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            IngestOptions ingestOptions;
            WorkdayLookupOptions options;
            ScreeningOptions screeningOptions;
            try
            {
                ingestOptions = BindIngestOptions(settings.Configuration());
                options = BindWorkdayOptions(settings.Configuration());
                screeningOptions = ScreeningOptions.Bind(settings.Configuration());
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
            var n = pr.GetValue(max) ?? options.MaxPerRun;
            if (n <= 0)
            {
                scope.Error.WriteLine("--max must be a whole number above 0.");
                return 1;
            }
            if (!options.Enabled)
            {
                scope.Error.WriteLine(IngestRun.LookupDisabledMessage);
                return 1;
            }

            using var handler = settings.WorkdayHandler();
            var service = new WorkdayLookupService(scope.Connection, handler, options, TimeProvider.System);
            // The lookup pass reads no snapshot: the source is never called.
            var ingest = new IngestRun(new FolderStapplySource(ingestOptions.SourceFolder ?? ""), ingestOptions, scope.Connection,
                new FolderFileStore(ingestOptions.ArchiveFolder), TimeProvider.System, service, screeningInputs: Inputs(screeningOptions),
                recheck: Recheck(scope.Connection, screeningOptions));
            var outcome = await ingest.LookupAndPrefilterAsync(n, ct);

            var line = $"workday lookup {outcome.State}" + (outcome.RunId is { } id ? $" (run {id})" : "") + (outcome.Message is { } m ? $": {m}" : "");
            (outcome.ExitCode == 0 ? scope.Output : scope.Error).WriteLine(line);
            return outcome.ExitCode;
        }, ct, requireLatest: true));

        var workday = new Command("workday", "Workday detail lookup commands");
        workday.Subcommands.Add(lookup);
        return workday;
    }

    private static Command BuildListingsCommand(Settings settings)
    {
        var max = new Option<int?>("--max") { Description = $"Jobs to check at most (default {ListingCheckService.DefaultMaxPerRun})" };
        var check = new Command("check",
            "Check whether the sources still list the inbox and shortlist jobs; the inbox hides the taken-down ones (takes the run lock)")
        { max };
        check.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            IngestOptions ingestOptions;
            WorkdayLookupOptions options;
            try
            {
                ingestOptions = BindIngestOptions(settings.Configuration());
                options = BindWorkdayOptions(settings.Configuration());
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
            var n = pr.GetValue(max) ?? ListingCheckService.DefaultMaxPerRun;
            if (n <= 0)
            {
                scope.Error.WriteLine("--max must be a whole number above 0.");
                return 1;
            }

            using var handler = settings.WorkdayHandler();
            var service = new ListingCheckService(scope.Connection, handler, options, TimeProvider.System, ListingCheckers.All());
            // The check reads no snapshot: the source is never called.
            var ingest = new IngestRun(new FolderStapplySource(ingestOptions.SourceFolder ?? ""), ingestOptions, scope.Connection,
                new FolderFileStore(ingestOptions.ArchiveFolder), TimeProvider.System, listings: service);
            var outcome = await ingest.CheckListingsAsync(n, ct);

            if (outcome.ExitCode == 0) scope.Output.WriteLine(outcome.Message);
            else scope.Error.WriteLine($"listings check {outcome.State}: {outcome.Message}");
            return outcome.ExitCode;
        }, ct, requireLatest: true));

        var listings = new Command("listings", "Still-listed checks of the inbox and shortlist jobs");
        listings.Subcommands.Add(check);
        return listings;
    }

    private static Command BuildEvalCommand(Settings settings)
    {
        var file = new Option<FileInfo>("--file") { Description = "JSON lines of labeled postings: id, title, company, location, description, expected (keep or remove)", Required = true };
        var maxUsd = new Option<string?>("--max-usd")
        {
            Description = "Spend cap in US dollars, digits with an optional decimal point such as 0.50 (default Screening:MaxRunUsd)",
        };
        var outFile = new Option<FileInfo?>("--out") { Description = "Write the report here instead of standard output" };
        var role = new Command("role",
            "Run labeled postings through the role check and second check, report false removals, write only the spend to the database (takes the run lock; needs an Anthropic API key; exit 4 on a false removal or an unchecked case)")
        { file, maxUsd, outFile };
        role.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            var configuration = settings.Configuration();
            ScreeningOptions options;
            try
            {
                options = ScreeningOptions.Bind(configuration);
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
            if (!ModelPricing.TryGet(options.Model, out _))
            {
                scope.Error.WriteLine(ModelPricing.UnpricedMessage(options.Model));
                return 1;
            }
            var usd = options.MaxRunUsd;
            if (pr.GetValue(maxUsd) is { } usdText && !ScreeningOptions.TryParseUsd(usdText, out usd))
            {
                scope.Error.WriteLine($"--max-usd must be a dollar amount of at least 0 with a decimal point, like 0.50 (got '{usdText}').");
                return 1;
            }
            var path = pr.GetRequiredValue(file);
            if (!path.Exists)
            {
                scope.Error.WriteLine($"File not found: {path.FullName}");
                return 1;
            }
            List<RoleEvalCase> cases;
            try
            {
                cases = RoleEval.ReadCases(await File.ReadAllLinesAsync(path.FullName, ct));
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine($"{path.Name}: {ex.Message}");
                return 1;
            }
            // Checked before any model call, so a bad path never throws away a paid report.
            if (pr.GetValue(outFile) is { } outTarget && OutPathProblem(outTarget) is { } outProblem)
            {
                scope.Error.WriteLine($"--out {outTarget.FullName}: {outProblem}");
                return 1;
            }
            if (settings.ScreeningModel(configuration, settings.Environment) is not { } model)
            {
                scope.Error.WriteLine(NoKeyMessage);
                return 1;
            }

            // The stored profile is only read, for its remove list.
            var row = await scope.Db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.Id == 1, ct);
            if (row is null)
            {
                scope.Error.WriteLine("No profile is stored; run 'profile seed' first.");
                return 1;
            }
            Profile profile;
            try
            {
                profile = ProfileLoader.Load(row.Json);
            }
            catch (ProfileValidationException ex)
            {
                ReportErrors(ex.Errors, scope.Error);
                return 1;
            }

            // Its calls leave no Screenings row: they are capped by the budget left and recorded in EvalSpend, under the run
            // lock, so two commands never see the same money left.
            await using var runLock = await RunLock.TryAcquireAsync(scope.Connection, ct);
            if (runLock is null)
            {
                scope.Error.WriteLine(IngestRun.BusyMessage);
                return 1;
            }
            var (capUsd, _) = await SpendBudget.CapAsync(scope.Connection, usd, options, TimeProvider.System.GetUtcNow(), ct);
            var spendCap = new SpendCap(capUsd);
            RoleEvalReport report;
            try
            {
                report = await RoleEval.RunAsync(cases, model, profile.Roles, options, spendCap, ct);
            }
            finally
            {
                await SpendBudget.RecordEvalAsync(scope.Connection, RoleEvalSpendCommand, spendCap.Spent, TimeProvider.System.GetUtcNow(), CancellationToken.None);
            }
            var text = RoleEval.Render(report);
            if (pr.GetValue(outFile) is { } outPath)
            {
                try
                {
                    await File.WriteAllTextAsync(outPath.FullName, text, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The report was paid for: show it rather than lose it.
                    scope.Error.WriteLine($"--out {outPath.FullName}: {ex.Message}");
                    scope.Output.Write(text);
                    return 1;
                }
                scope.Output.WriteLine($"eval role: wrote {report.Rows.Count} rows to {outPath.FullName}");
            }
            else
            {
                scope.Output.Write(text);
            }
            return report.FalseRemovals == 0 && report.NotChecked == 0 ? 0 : 4;
        }, ct, requireLatest: true));

        var eval = new Command("eval", "Evaluation commands");
        eval.Subcommands.Add(role);
        eval.Subcommands.Add(BuildEvalScreenCommand(settings));
        return eval;
    }

    /// <summary>
    /// <c>eval screen</c>: labeled postings through the full screening, linked cases through the live service
    /// and the rest in memory, with one spend cap inside the budget; per-rule false-prune rates. Takes the run lock, except for
    /// a dry run without linked cases.
    /// Exit 4 on a false prune or an unchecked case.
    /// </summary>
    /// <summary>The <c>EvalSpend.Command</c> of <c>eval role</c>'s calls.</summary>
    private const string RoleEvalSpendCommand = "eval role";

    private static Command BuildEvalScreenCommand(Settings settings)
    {
        var file = new Option<FileInfo>("--file") { Description = "The labeled postings (JSON lines; keep it private)", Required = true };
        var maxUsd = new Option<string?>("--max-usd")
        {
            Description = "Spend cap in US dollars, digits with an optional decimal point such as 0.50 (default Screening:MaxRunUsd)",
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "Price the eval with no call and write nothing" };
        var cachePath = new Option<FileInfo?>("--cache") { Description = "The answer cache of in-memory calls (JSON lines; keep it private)" };
        var outFile = new Option<FileInfo?>("--out") { Description = "Write the report here instead of standard output" };
        var screen = new Command("screen",
            "Run labeled postings through the full screening and report false prunes per rule (needs an Anthropic API key unless --dry-run; exit 4 on a false prune or an unchecked case)")
        { file, maxUsd, dryRun, cachePath, outFile };
        screen.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            var configuration = settings.Configuration();
            ScreeningOptions options;
            try
            {
                options = ScreeningOptions.Bind(configuration);
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
            if (!ModelPricing.TryGet(options.Model, out _))
            {
                scope.Error.WriteLine(ModelPricing.UnpricedMessage(options.Model));
                return 1;
            }
            var usd = options.MaxRunUsd;
            if (pr.GetValue(maxUsd) is { } usdText && !ScreeningOptions.TryParseUsd(usdText, out usd))
            {
                scope.Error.WriteLine($"--max-usd must be a dollar amount of at least 0 with a decimal point, like 0.50 (got '{usdText}').");
                return 1;
            }
            var path = pr.GetRequiredValue(file);
            if (!path.Exists)
            {
                scope.Error.WriteLine($"File not found: {path.FullName}");
                return 1;
            }
            List<JobRadar.Screening.Eval.EvalCase> cases;
            JobRadar.Screening.Eval.EvalCache? cache = null;
            try
            {
                cases = JobRadar.Screening.Eval.EvalCase.Read(await File.ReadAllLinesAsync(path.FullName, ct));
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine($"{path.Name}: {ex.Message}");
                return 1;
            }
            if (pr.GetValue(cachePath) is { } cacheFile)
            {
                try
                {
                    cache = JobRadar.Screening.Eval.EvalCache.Load(cacheFile.FullName);
                }
                catch (FormatException ex)
                {
                    scope.Error.WriteLine($"--cache {cacheFile.FullName}: {ex.Message}");
                    return 1;
                }
            }
            var dry = pr.GetValue(dryRun);
            if (!dry && pr.GetValue(outFile) is { } outTarget && OutPathProblem(outTarget) is { } outProblem)
            {
                scope.Error.WriteLine($"--out {outTarget.FullName}: {outProblem}");
                return 1;
            }
            if (await StoredProfileAsync(scope, ct) is not { } profile) return 1;

            // Linked cases are screened through the live service and its stored rows, and every call is charged to the
            // budget: a run takes the run lock; a dry run needs it only for linked cases.
            var needsLock = !dry || cases.Any(c => c.JobId is not null);
            await using var runLock = needsLock ? await RunLock.TryAcquireAsync(scope.Connection, ct) : null;
            if (needsLock && runLock is null)
            {
                scope.Error.WriteLine(IngestRun.BusyMessage);
                return 1;
            }

            if (dry)
            {
                var e = await JobRadar.Screening.Eval.EvalRunner.PriceAsync(scope.Connection, cases, profile, options, cache, ct);
                scope.Output.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"eval screen (dry run): {e.Cases} cases, {e.Linked} linked ({e.Free} need no call), {e.Calls} calls expected, about ${e.Expected:F4}, at most ${e.AtMost:F4}"));
                return 0;
            }
            if (settings.ScreeningModel(configuration, settings.Environment) is not { } model)
            {
                scope.Error.WriteLine(NoKeyMessage);
                return 1;
            }

            var result = await JobRadar.Screening.Eval.EvalRunner.RunAsync(scope.Connection, cases, model, profile, options, usd, cache, TimeProvider.System, ct);
            var summary = JobRadar.Screening.Eval.EvalReport.Summarize(cases, result.Outcomes, result.SpentUsd);
            var text = JobRadar.Screening.Eval.EvalReport.Render(summary)
                       + string.Concat(result.Notes.Select(n => "note: " + n + "\n"));
            if (pr.GetValue(outFile) is { } outPath)
            {
                try
                {
                    await File.WriteAllTextAsync(outPath.FullName, text, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The report was paid for: show it rather than lose it.
                    scope.Error.WriteLine($"--out {outPath.FullName}: {ex.Message}");
                    scope.Output.Write(text);
                    return 1;
                }
                scope.Output.WriteLine($"eval screen: wrote {cases.Count} cases to {outPath.FullName}");
            }
            else
            {
                scope.Output.Write(text);
            }
            return summary.AnyRuleFalsePrunes == 0 && summary.NotChecked == 0 ? 0 : 4;
        }, ct, requireLatest: true));
        return screen;
    }

    /// <summary>
    /// <c>audit prefilter</c>: screens a small sample of prefilter-removed jobs and prints one rate line per audited
    /// reason. Takes the run lock; refuses an unpriced model; <c>--dry-run</c> prices the sample with no call and no row.
    /// </summary>
    private static Command BuildAuditCommand(Settings settings)
    {
        var sample = new Option<int?>("--sample") { Description = "Jobs to draw (default Audit:SampleSize)" };
        var maxUsd = new Option<string?>("--max-usd")
        {
            Description = "Spend cap in US dollars, digits with an optional decimal point such as 0.05 (default Audit:MaxUsd)",
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "Price the sample with no call and write nothing" };
        var prefilter = new Command("prefilter",
            "Screen a sample of jobs the prefilter removed and report per reason how often the AI disagrees (takes the run lock; needs an Anthropic API key unless --dry-run)")
        { sample, maxUsd, dryRun };
        prefilter.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            var configuration = settings.Configuration();
            ScreeningOptions options;
            AuditOptions audit;
            try
            {
                options = ScreeningOptions.Bind(configuration);
                audit = AuditOptions.Bind(configuration);
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
            if (!ModelPricing.TryGet(options.Model, out _))
            {
                scope.Error.WriteLine(ModelPricing.UnpricedMessage(options.Model));
                return 1;
            }
            var size = pr.GetValue(sample) ?? audit.SampleSize;
            if (size < 1)
            {
                scope.Error.WriteLine($"--sample must be at least 1 (got {size}).");
                return 1;
            }
            var usd = audit.MaxUsd;
            if (pr.GetValue(maxUsd) is { } usdText && !ScreeningOptions.TryParseUsd(usdText, out usd))
            {
                scope.Error.WriteLine($"--max-usd must be a dollar amount of at least 0 with a decimal point, like 0.05 (got '{usdText}').");
                return 1;
            }

            await using var runLock = await RunLock.TryAcquireAsync(scope.Connection, ct);
            if (runLock is null)
            {
                scope.Error.WriteLine(IngestRun.BusyMessage);
                return 1;
            }
            if (await StoredProfileAsync(scope, ct) is not { } profile) return 1;
            var inv = System.Globalization.CultureInfo.InvariantCulture;

            if (pr.GetValue(dryRun))
            {
                await using var conn = new SqlConnection(scope.Connection);
                await conn.OpenAsync(ct);
                var drawn = await PrefilterAudit.SampleAsync(conn, size, ct);
                var fields = await PrefilterAudit.FieldsAsync(conn, [.. drawn.Select(d => d.JobId)], ct);
                var cases = drawn.Where(d => fields.ContainsKey(d.JobId)).Select(d => new JobRadar.Screening.Eval.EvalCase(
                    d.JobId.ToString(inv), fields[d.JobId], JobRadar.Screening.Eval.EvalCase.Remove, null, null, d.JobId, "audit")).ToList();
                var e = await JobRadar.Screening.Eval.EvalRunner.PriceAsync(scope.Connection, cases, profile, options, null, ct);
                scope.Output.WriteLine(string.Create(inv,
                    $"audit prefilter (dry run): {drawn.Count} jobs drawn ({ByReason(drawn.GroupBy(d => d.RemovedBy).ToDictionary(g => g.Key, g => g.Count()))}), ")
                    + string.Create(inv, $"{e.Free} need no call, {e.Calls} calls expected, about ${e.Expected:F4}, at most ${e.AtMost:F4}"));
                return 0;
            }
            if (settings.ScreeningModel(configuration, settings.Environment) is not { } model)
            {
                scope.Error.WriteLine(NoKeyMessage);
                return 1;
            }

            var result = await PrefilterAudit.RunAsync(scope.Connection, model, options, profile, null, size, usd, TimeProvider.System, ct);
            scope.Output.WriteLine(string.Create(inv,
                $"audit prefilter: {result.Sampled} jobs drawn ({ByReason(result.ByReason)}), {result.Retried} retried, {result.NoDescription} without description, ${result.SpentUsd:F4}"));
            await using (var conn = new SqlConnection(scope.Connection))
            {
                await conn.OpenAsync(ct);
                foreach (var rate in await PrefilterAudit.RatesAsync(conn, profile, Inputs(options), await RankStep.SnapshotNowAsync(conn, null, ct), ct))
                    scope.Output.WriteLine(rate.Line());
            }
            return 0;
        }, ct, requireLatest: true));

        var audit = new Command("audit", "Audit commands");
        audit.Subcommands.Add(prefilter);
        return audit;

        static string ByReason(IReadOnlyDictionary<string, int> counts) =>
            counts.Count == 0 ? "none" : string.Join(", ", PrefilterAudit.Reasons.Where(counts.ContainsKey)
                .Select(r => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{r} {counts[r]}")));
    }

    /// <summary>The <c>Report</c> settings: where <c>run</c> writes the report (null: it writes none) and the ranked rows shown.</summary>
    internal sealed record ReportSettings(string? Path, int Top)
    {
        public const string SectionName = "Report";
        public const int DefaultTop = 200;
    }

    /// <summary>Binds <see cref="ReportSettings"/> key by key: a blank key keeps its default; a bad <c>Top</c> throws <see cref="FormatException"/>.</summary>
    internal static ReportSettings BindReportSettings(IConfiguration configuration)
    {
        var section = configuration.GetSection(ReportSettings.SectionName);
        var path = string.IsNullOrWhiteSpace(section["Path"]) ? null : section["Path"]!.Trim();
        var top = ReportSettings.DefaultTop;
        if (!string.IsNullOrWhiteSpace(section["Top"]))
        {
            var text = section["Top"]!.Trim();
            if (!int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out top) || top < 1)
                throw new FormatException($"Invalid setting {ReportSettings.SectionName}:Top = '{text}': expected a whole number of at least 1.");
        }
        return new ReportSettings(path, top);
    }

    /// <summary>The stored profile, or null after writing why there is none (no row, or it does not load).</summary>
    private static async Task<Profile?> StoredProfileAsync(DbScope scope, CancellationToken ct)
    {
        var row = await scope.Db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.Id == 1, ct);
        if (row is null)
        {
            scope.Error.WriteLine("No profile is stored; run 'profile seed' first.");
            return null;
        }
        try
        {
            return ProfileLoader.Load(row.Json);
        }
        catch (ProfileValidationException ex)
        {
            ReportErrors(ex.Errors, scope.Error);
            return null;
        }
    }

    /// <summary>The markdown report of run <paramref name="runId"/> (the latest when null) and its run Id, or null when there is no run.</summary>
    private static async Task<(string Text, long RunId)?> RenderReportAsync(
        string connection, Profile profile, ScreeningOptions options, long? runId, int top, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connection);
        await conn.OpenAsync(ct);
        var audit = await PrefilterAudit.RatesAsync(conn, profile, Inputs(options), await RankStep.SnapshotNowAsync(conn, null, ct), ct);
        var model = await JobRadar.Ingest.Reporting.ReportReader.ReadAsync(conn, profile, Inputs(options),
            new JobRadar.Core.Reporting.ReportBudget(options.DailyBudgetUsd, options.MonthlyBudgetUsd), runId, top, ct, audit);
        return model is null ? null : (JobRadar.Core.Reporting.ReportMarkdown.Render(model), model.Run.Id);
    }

    /// <summary>The report as a step of <c>run</c>: writes the run's report to <paramref name="path"/>.</summary>
    private static ReportStep ReportRunStep(string connection, ScreeningOptions options, string path, int top)
        => async (runId, profile, ct) =>
        {
            var report = await RenderReportAsync(connection, profile, options, runId, top, ct)
                         ?? throw new InvalidOperationException($"run {runId} not found");
            await File.WriteAllTextAsync(path, report.Text, ct);
        };

    private static Command BuildReportCommand(Settings settings)
    {
        var to = new Option<FileInfo>("--to") { Description = "The markdown file to write", Required = true };
        var runId = new Option<long?>("--run") { Description = "The run to report on (default: the latest run)" };
        var top = new Option<int?>("--top") { Description = "Ranked rows to show (default Report:Top)" };
        var write = new Command("write", "Write the markdown report of a run: ranked jobs, AI removals with quotes, counts per stage (takes the run lock; no API call)")
        { to, runId, top };
        write.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            ScreeningOptions options;
            ReportSettings reportSettings;
            try
            {
                var configuration = settings.Configuration();
                options = ScreeningOptions.Bind(configuration);
                reportSettings = BindReportSettings(configuration);
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
            var rows = pr.GetValue(top) ?? reportSettings.Top;
            if (rows < 1)
            {
                scope.Error.WriteLine($"--top must be at least 1 (got {rows}).");
                return 1;
            }
            var target = pr.GetRequiredValue(to);
            if (OutPathProblem(target) is { } problem)
            {
                scope.Error.WriteLine($"--to {target.FullName}: {problem}");
                return 1;
            }

            await using var runLock = await RunLock.TryAcquireAsync(scope.Connection, ct);
            if (runLock is null)
            {
                scope.Error.WriteLine(IngestRun.BusyMessage);
                return 1;
            }
            if (await StoredProfileAsync(scope, ct) is not { } profile) return 1;
            var report = await RenderReportAsync(scope.Connection, profile, options, pr.GetValue(runId), rows, ct);
            if (report is not { } r)
            {
                scope.Error.WriteLine(pr.GetValue(runId) is { } id ? $"Run {id} not found." : "No run found; run 'jobradar run' first.");
                return 1;
            }
            await File.WriteAllTextAsync(target.FullName, r.Text, ct);
            scope.Output.WriteLine($"report write: wrote run {r.RunId} to {target.FullName}");
            return 0;
        }, ct, requireLatest: true));

        var report = new Command("report", "Report commands");
        report.Subcommands.Add(write);
        return report;
    }

    /// <summary>
    /// Why the report cannot be written to <paramref name="target"/> (its folder is missing, it is a folder, or it does not
    /// open for writing), or null when it can. A file this check creates is deleted again; an existing one is left as is.
    /// </summary>
    internal static string? OutPathProblem(FileInfo target)
    {
        if (target.Directory is not { Exists: true }) return "the folder does not exist";
        if (Directory.Exists(target.FullName)) return "it is a folder, not a file";
        var existed = File.Exists(target.FullName);
        try
        {
            using (new FileStream(target.FullName, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) { }
            if (!existed) File.Delete(target.FullName);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>Printed when the role check needs a model and no API key resolves. Never includes a key value.</summary>
    internal const string NoKeyMessage =
        $"No Anthropic API key found. Set it with user secrets ({ApiKey.ConfigurationKey}) or the {ApiKey.EnvironmentName} " +
        "environment variable (see docs/screening.md).";

    private static Command BuildScreenCommand(Settings settings)
    {
        var max = new Option<int?>("--max") { Description = "Jobs per pass at most" };
        var maxUsd = new Option<string?>("--max-usd")
        {
            Description = "Spend cap for this run in US dollars, digits with an optional decimal point such as 0.50 (default Screening:MaxRunUsd)",
        };
        var role = ModelScreenCommand(settings, "role", ScreeningPasses.Role, max, maxUsd,
            "Run the AI role check on jobs that need one, under the spend cap, then apply the stored outcomes (takes the run lock; needs an Anthropic API key; exit 3: stopped on API errors or rejections)");
        var facts = ModelScreenCommand(settings, "facts", ScreeningPasses.Facts, max, maxUsd,
            "Run the AI facts reads (requests A and B) on jobs whose role outcome allows them, under the spend cap, then apply the stored outcomes (takes the run lock; needs an Anthropic API key; exit 3: stopped on API errors or rejections)");
        var rule = new Option<string?>("--rule") { Description = "Only this active prune rule (a name from prune.rules)" };
        var rules = ModelScreenCommand(settings, "rules", ScreeningPasses.Rules, max, maxUsd,
            "Run the blind second checks of the prune rules on jobs with a pending rule, under the spend cap, then apply the stored outcomes (takes the run lock; needs an Anthropic API key; exit 3: stopped on API errors or rejections)",
            rule);

        var recheck = new Command("recheck",
            "Recompute the checks of stored fact answers and rule second checks from the current posting text and apply the outcomes, with no API call (takes the run lock)");
        recheck.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            IngestOptions ingestOptions;
            ScreeningOptions options;
            try
            {
                ingestOptions = BindIngestOptions(settings.Configuration());
                options = ScreeningOptions.Bind(settings.Configuration());
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }

            // No price check: a recheck makes no API call, so it builds no adapter and needs no priced model.
            int? rechecked = null;
            var failed = 0;
            ScreeningStep step = async (_, profile, token) =>
            {
                var n = await ScreeningService.RecheckAsync(scope.Connection, options, profile, token, f => failed = f);
                rechecked = n;
                return new SortedDictionary<string, object>(StringComparer.Ordinal) { ["rechecked"] = n, ["recheckFailed"] = failed };
            };
            var outcome = await ScreenRun(scope.Connection, ingestOptions, options).ScreenAndPrefilterAsync(step, ct);
            // Shown only when the recheck itself finished, so a failed step never prints a count beside its error.
            if (rechecked is { } done)
                scope.Output.WriteLine(failed > 0 ? $"screen recheck: {done} rechecked, {failed} left unread (checks failed)" : $"screen recheck: {done} rechecked");
            return ReportScreen("screen recheck", outcome, scope);
        }, ct, requireLatest: true));

        var apply = new Command("apply",
            "Apply the stored role outcomes under the current profile, without a new snapshot or any API call (takes the run lock)");
        apply.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            IngestOptions ingestOptions;
            ScreeningOptions options;
            try
            {
                ingestOptions = BindIngestOptions(settings.Configuration());
                options = ScreeningOptions.Bind(settings.Configuration());
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }

            var outcome = await ScreenRun(scope.Connection, ingestOptions, options).ScreenAndPrefilterAsync(null, ct);
            return ReportScreen("screen apply", outcome, scope);
        }, ct, requireLatest: true));

        var screen = new Command("screen", "AI screening commands (see docs/screening.md)");
        screen.Subcommands.Add(role);
        screen.Subcommands.Add(facts);
        screen.Subcommands.Add(rules);
        screen.Subcommands.Add(recheck);
        screen.Subcommands.Add(apply);
        return screen;
    }

    /// <summary>
    /// <c>screen role</c>, <c>screen facts</c> or <c>screen rules</c>: the same command over different passes. The price
    /// check comes before the model factory, so an unpriced model never builds an adapter. With
    /// <paramref name="rule"/>, the command takes <c>--rule</c>, which must name an active prune rule of the stored profile.
    /// </summary>
    private static Command ModelScreenCommand(
        Settings settings, string name, ScreeningPasses passes, Option<int?> max, Option<string?> maxUsd, string description,
        Option<string?>? rule = null)
    {
        var command = new Command(name, description) { max, maxUsd };
        if (rule is not null) command.Options.Add(rule);
        command.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            var configuration = settings.Configuration();
            IngestOptions ingestOptions;
            ScreeningOptions options;
            try
            {
                ingestOptions = BindIngestOptions(configuration);
                options = ScreeningOptions.Bind(configuration);
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }
            if (!ModelPricing.TryGet(options.Model, out _))
            {
                scope.Error.WriteLine(ModelPricing.UnpricedMessage(options.Model));
                return 1;
            }
            var n = pr.GetValue(max);
            if (n is <= 0)
            {
                scope.Error.WriteLine("--max must be a whole number above 0.");
                return 1;
            }
            // Parsed as text so the culture never changes the amount ("0,5" is refused, never read as 5).
            var usd = options.MaxRunUsd;
            if (pr.GetValue(maxUsd) is { } usdText && !ScreeningOptions.TryParseUsd(usdText, out usd))
            {
                scope.Error.WriteLine($"--max-usd must be a dollar amount of at least 0 with a decimal point, like 0.50 (got '{usdText}').");
                return 1;
            }
            var only = rule is null ? null : pr.GetValue(rule);
            if (only is not null && await RuleOptionProblemAsync(only, scope, ct) is { } ruleProblem)
            {
                scope.Error.WriteLine($"--rule {only}: {ruleProblem}");
                return 1;
            }
            if (settings.ScreeningModel(configuration, settings.Environment) is not { } model)
            {
                scope.Error.WriteLine(NoKeyMessage);
                return 1;
            }

            ScreeningResult? result = null;
            var step = ScreeningRunStep(scope.Connection, model, options, new ScreeningLimits(usd, n, passes, only), r => result = r);
            var outcome = await ScreenRun(scope.Connection, ingestOptions, options).ScreenAndPrefilterAsync(step, ct);
            // The spend is shown whenever the screening ran, also when it or the command then fails.
            if (result is { } r) WriteScreeningSummary($"screen {name}", r, scope.Output);
            var code = ReportScreen($"screen {name}", outcome, scope);
            // A run that stopped on API errors or rejections did not screen what it should have: scripts can tell.
            return code == 0 && result is { StoppedOnFailures: true } ? ExitScreeningStopped : code;
        }, ct, requireLatest: true));
        return command;
    }

    /// <summary>
    /// Why <c>--rule <paramref name="rule"/></c> cannot be used: not a prune rule, or not active in the stored profile; null
    /// when it can (or when no valid profile is stored, which the run itself reports).
    /// </summary>
    private static async Task<string?> RuleOptionProblemAsync(string rule, DbScope scope, CancellationToken ct)
    {
        if (!PruneRules.Checked.Contains(rule, StringComparer.Ordinal))
            return $"unknown rule; known: {string.Join(", ", PruneRules.Checked)}.";
        var row = await scope.Db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.Id == 1, ct);
        if (row is null) return null;
        try
        {
            return ScreeningService.RuleLimitProblem(rule, ProfileLoader.Load(row.Json));
        }
        catch (ProfileValidationException)
        {
            return null;
        }
    }

    /// <summary>An <see cref="IngestRun"/> for the screen commands: it reads no snapshot, so the source is never called.</summary>
    private static IngestRun ScreenRun(string connection, IngestOptions ingestOptions, ScreeningOptions options)
        => new(new FolderStapplySource(ingestOptions.SourceFolder ?? ""), ingestOptions, connection,
            new FolderFileStore(ingestOptions.ArchiveFolder), TimeProvider.System, screeningInputs: Inputs(options),
            recheck: Recheck(connection, options));

    /// <summary>
    /// The recheck before every prefilter pass: built for every <see cref="IngestRun"/>, whether or not screening is
    /// enabled, priced or has a key, as it makes no API call.
    /// </summary>
    private static RecheckStep Recheck(string connection, ScreeningOptions options)
        => (profile, ct) => ScreeningService.RecheckAsync(connection, options, profile, ct);

    /// <summary>Prints the outcome line (the role outcomes on success) and returns the exit code.</summary>
    private static int ReportScreen(string name, RunOutcome outcome, DbScope scope)
    {
        if (outcome.ScreeningError is { } screeningError)
        {
            // The pass after the failed step committed: show its outcomes, then the failure (exit 2).
            scope.Output.WriteLine($"{name}: {outcome.Message}");
            scope.Error.WriteLine($"screening failed: {screeningError}");
        }
        else if (outcome.ExitCode == 0)
        {
            scope.Output.WriteLine($"{name}: {outcome.Message}");
        }
        else
        {
            scope.Error.WriteLine($"{name} {outcome.State}" + (outcome.RunId is { } id ? $" (run {id})" : "") +
                                  (outcome.Message is { } m ? $": {m}" : ""));
        }
        return outcome.ExitCode;
    }

    /// <summary>
    /// The screening's summary line, then a line when it stopped on repeated API errors, a line for each request kind that
    /// stopped on its own repeated API errors, a line for each request kind that stopped on request rejections before its
    /// first answer, a line when a database write failed during the run, and a line when the recheck left fact
    /// rows unread because their checks threw.
    /// </summary>
    internal static void WriteScreeningSummary(string name, ScreeningResult r, TextWriter output)
    {
        output.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{name}: {r.RoleCalls} role checks, {r.VerifyCalls} second checks, {r.FactCalls} fact reads, {r.RuleCalls} rule checks, " +
            $"{r.Rechecked} rechecked, " +
            $"{r.FailedCalls} failed, " +
            $"{r.LeftForCap} left for the cap, {r.NoDescription} without description, ${r.SpentUsd:F4}"));
        if (r.CapLimit != SpendBudget.RunCap)
        {
            var which = r.CapLimit == SpendBudget.DailyBudget ? "daily" : "monthly";
            output.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"budget: ${r.CapUsd:F4} left of the {which} budget, so the cap was ${r.CapUsd:F4}"));
        }
        if (r.RecheckFailed > 0) output.WriteLine($"{r.RecheckFailed} fact rows left unread by the recheck (their checks failed)");
        // A refused key stops the run after one call; the run prints that as its screening error.
        if (r.StoppedOnErrors && r.KeyRefused is null) output.WriteLine("stopped after repeated API errors");
        foreach (var kind in r.ErrorStoppedKinds) output.WriteLine($"{kind} calls stopped after repeated API errors");
        foreach (var kind in r.RejectedKinds) output.WriteLine($"{kind} calls stopped after repeated request rejections");
        if (r.WriterFaulted) output.WriteLine("a database write failed during the run; the jobs after it are left for the next run");
    }

    /// <summary>The model and attempts every prefilter pass uses to pick the stored answers that count.</summary>
    private static ScreeningInputs Inputs(ScreeningOptions options) => new(options.Model, options.MaxAttempts);

    /// <summary>
    /// The screening as a run step: runs <see cref="ScreeningService"/> under <paramref name="limits"/>, hands the result
    /// to <paramref name="report"/>, and returns its counts for the run's CountsJson.
    /// </summary>
    private static ScreeningStep ScreeningRunStep(
        string connection, IScreeningModel model, ScreeningOptions options, ScreeningLimits limits, Action<ScreeningResult> report,
        AuditOptions? audit = null)
        => async (runId, profile, ct) =>
        {
            // The tally is reported also when the screening throws, so the money already spent is printed and recorded.
            ScreeningResult? finished = null;
            ScreeningStepException? keyError = null;
            try
            {
                var r = await new ScreeningService(connection, model, options, TimeProvider.System)
                    .RunAsync(profile, runId, limits, ct, x => finished = x);
                report(r);
                var counts = ScreeningCounts(r);
                // A refused key is a failure of the step, not a count: the run records and prints it as screeningError.
                if (r.KeyRefused is { } refused)
                    throw keyError = new ScreeningStepException(counts, new InvalidOperationException(KeyRefusedMessage(refused)));
                // The prefilter audit, after the main screening, under its own cap and the budget; it never fails the run.
                if (audit is { Enabled: true })
                {
                    try
                    {
                        var a = await PrefilterAudit.RunAsync(connection, model, options, profile, runId, audit.SampleSize, audit.MaxUsd, TimeProvider.System, ct);
                        counts[IngestRun.AuditCountsKey] = AuditCounts(a);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        counts[IngestRun.AuditCountsKey] = new SortedDictionary<string, object>(StringComparer.Ordinal) { ["error"] = ex.Message };
                    }
                }
                return counts;
            }
            catch (Exception ex) when (ex != keyError && finished is { } partial && !ct.IsCancellationRequested)
            {
                report(partial);
                throw new ScreeningStepException(ScreeningCounts(partial), ex);
            }
        };

    /// <summary>
    /// The screening error of a run whose key the API refused: the status, the API's own words and how to set a new key.
    /// The key itself is never part of it.
    /// </summary>
    internal static string KeyRefusedMessage(KeyRefusal refused)
    {
        var what = refused.HttpStatus == 401 ? "invalid, expired or revoked" : "not allowed to make this call";
        return $"the Anthropic API key was refused (HTTP {refused.HttpStatus}): {refused.Error}. The key is {what}, " +
               "so no job was screened. Set a working key with 'dotnet user-secrets set Anthropic:ApiKey <key> --project src/JobRadar.Worker' " +
               $"(it is read before the {ApiKey.EnvironmentName} variable).";
    }

    /// <summary>The <c>audit</c> entry of a run's CountsJson.</summary>
    private static SortedDictionary<string, object> AuditCounts(AuditRunResult a) => new(StringComparer.Ordinal)
    {
        ["sampled"] = a.Sampled,
        ["byReason"] = a.ByReason,
        ["spentUsd"] = a.SpentUsd,
        ["noDescription"] = a.NoDescription,
        ["retried"] = a.Retried,
    };

    /// <summary>The <c>screening</c> entry of a run's CountsJson.</summary>
    private static SortedDictionary<string, object> ScreeningCounts(ScreeningResult r) => new(StringComparer.Ordinal)
    {
        ["roleCalls"] = r.RoleCalls,
        ["verifyCalls"] = r.VerifyCalls,
        ["factCalls"] = r.FactCalls,
        ["ruleCalls"] = r.RuleCalls,
        ["rechecked"] = r.Rechecked,
        ["recheckFailed"] = r.RecheckFailed,
        ["failedCalls"] = r.FailedCalls,
        ["leftForCap"] = r.LeftForCap,
        ["noDescription"] = r.NoDescription,
        ["stoppedOnErrors"] = r.StoppedOnErrors,
        ["rejectedKinds"] = r.RejectedKinds,
        ["errorStoppedKinds"] = r.ErrorStoppedKinds,
        ["writerFaulted"] = r.WriterFaulted,
        ["spentUsd"] = r.SpentUsd,
        ["capUsd"] = r.CapUsd,
        ["capLimit"] = r.CapLimit,
    };

    private static Command BuildRunCommand(Settings settings)
    {
        var trigger = new Option<string>("--trigger")
        {
            Description = "What started the run: schedule (busy or already processed exits 0) or on_demand",
            DefaultValueFactory = _ => RunValues.TriggerOnDemand,
        };
        trigger.AcceptOnlyFromAmong(RunValues.TriggerSchedule, RunValues.TriggerOnDemand);
        var run = new Command("run", "Check for a new Stapply snapshot and ingest it (see docs/ingest.md; exit 3: refused by the guard or a stale snapshot)") { trigger };
        run.SetAction((pr, ct) => WithDatabaseAsync(pr, settings, requireMigrated: true, async scope =>
        {
            IngestOptions options;
            WorkdayLookupOptions workdayOptions;
            ScreeningOptions screeningOptions;
            ReportSettings reportSettings;
            AuditOptions auditOptions;
            var configuration = settings.Configuration();
            try
            {
                options = BindIngestOptions(configuration);
                workdayOptions = BindWorkdayOptions(configuration);
                screeningOptions = ScreeningOptions.Bind(configuration);
                reportSettings = BindReportSettings(configuration);
                auditOptions = AuditOptions.Bind(configuration);
            }
            catch (FormatException ex)
            {
                scope.Error.WriteLine(ex.Message);
                return 1;
            }

            // Screening runs only when enabled and a key resolves; without a key the run goes on unscreened.
            ScreeningStep? screening = null;
            ScreeningResult? screeningResult = null;
            if (screeningOptions.Enabled)
            {
                if (!ModelPricing.TryGet(screeningOptions.Model, out _))
                    scope.Output.WriteLine($"screening skipped: {ModelPricing.UnpricedMessage(screeningOptions.Model)}");
                else if (settings.ScreeningModel(configuration, settings.Environment) is { } model)
                    screening = ScreeningRunStep(scope.Connection, model, screeningOptions, new ScreeningLimits(screeningOptions.MaxRunUsd, null, ScreeningPasses.All), r => screeningResult = r, auditOptions);
                else
                    scope.Output.WriteLine($"screening skipped: {NoKeyMessage}");
            }

            using var workdayHandler = workdayOptions.Enabled ? settings.WorkdayHandler() : null;
            var lookup = workdayHandler is null ? null : new WorkdayLookupService(scope.Connection, workdayHandler, workdayOptions, TimeProvider.System);
            // The listing check uses the Workday lookup's politeness settings, but not its Enabled switch.
            using var listingHandler = settings.WorkdayHandler();
            var listings = new ListingCheckService(scope.Connection, listingHandler, workdayOptions, TimeProvider.System, ListingCheckers.All());
            using var http = string.IsNullOrWhiteSpace(options.SourceFolder)
                ? new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(1, options.HttpTimeoutSeconds)) }
                : null;
            IStapplySource source = http is null ? new FolderStapplySource(options.SourceFolder!) : new HttpStapplySource(http, options);
            var ingest = new IngestRun(source, options, scope.Connection, new FolderFileStore(options.ArchiveFolder), TimeProvider.System, lookup,
                screening, Inputs(screeningOptions), Recheck(scope.Connection, screeningOptions),
                reportSettings.Path is { } reportPath ? ReportRunStep(scope.Connection, screeningOptions, reportPath, reportSettings.Top) : null,
                listings);
            var outcome = await ingest.ExecuteAsync(new RunRequest(pr.GetValue(trigger) ?? RunValues.TriggerOnDemand), ct);

            var line = $"run {outcome.State}" + (outcome.RunId is { } id ? $" (run {id})" : "") + (outcome.Message is { } m ? $": {m}" : "");
            (outcome.ExitCode == 0 ? scope.Output : scope.Error).WriteLine(line);
            if (screeningResult is { } screened) WriteScreeningSummary("screening", screened, scope.Output);
            // The run's exit code never depends on the role check; the failure is reported and recorded as screeningError.
            if (outcome.ScreeningError is { } screeningError) scope.Error.WriteLine($"screening failed: {screeningError}");
            return outcome.ExitCode;
        }, ct, requireLatest: true));
        return run;
    }

    /// <summary>
    /// <see cref="IngestOptions"/> from the <c>Ingest</c> configuration section, key by key (no binder package): a key that
    /// is absent or blank keeps its default. A malformed number throws <see cref="FormatException"/>.
    /// </summary>
    internal static IngestOptions BindIngestOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection(IngestOptions.SectionName);
        var o = new IngestOptions();

        string? Text(string key) => string.IsNullOrWhiteSpace(section[key]) ? null : section[key]!.Trim();
        int Number(string key, int fallback)
        {
            var text = Text(key);
            if (text is null) return fallback;
            return int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)
                ? n
                : throw new FormatException($"Invalid setting {IngestOptions.SectionName}:{key} = '{text}': expected a whole number.");
        }

        o.ManifestUrl = Text(nameof(IngestOptions.ManifestUrl)) ?? o.ManifestUrl;
        o.StaleSnapshotHours = Number(nameof(IngestOptions.StaleSnapshotHours), o.StaleSnapshotHours);
        o.UnconfirmedCloseDays = Number(nameof(IngestOptions.UnconfirmedCloseDays), o.UnconfirmedCloseDays);
        o.ArchiveDays = Number(nameof(IngestOptions.ArchiveDays), o.ArchiveDays);
        o.DuckDbMemoryLimit = Text(nameof(IngestOptions.DuckDbMemoryLimit)) ?? o.DuckDbMemoryLimit;
        o.DuckDbThreads = Number(nameof(IngestOptions.DuckDbThreads), o.DuckDbThreads);
        o.DuckDbTempDirectory = Text(nameof(IngestOptions.DuckDbTempDirectory)) ?? o.DuckDbTempDirectory;
        o.HttpRetries = Number(nameof(IngestOptions.HttpRetries), o.HttpRetries);
        o.HttpTimeoutSeconds = Number(nameof(IngestOptions.HttpTimeoutSeconds), o.HttpTimeoutSeconds);
        o.SourceFolder = Text(nameof(IngestOptions.SourceFolder)) ?? o.SourceFolder;
        o.ArchiveFolder = Text(nameof(IngestOptions.ArchiveFolder)) ?? o.ArchiveFolder;
        return o;
    }

    /// <summary>
    /// <see cref="WorkdayLookupOptions"/> from the <c>WorkdayLookup</c> configuration section, key by key like
    /// <see cref="BindIngestOptions"/>: a key that is absent or blank keeps its default; a malformed value, or a number below
    /// its minimum (1 for counts and durations, 0 for the per-host delay and retry days), throws <see cref="FormatException"/>.
    /// </summary>
    internal static WorkdayLookupOptions BindWorkdayOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection(WorkdayLookupOptions.SectionName);
        var o = new WorkdayLookupOptions();

        string? Text(string key) => string.IsNullOrWhiteSpace(section[key]) ? null : section[key]!.Trim();
        int Number(string key, int fallback, int min)
        {
            var text = Text(key);
            if (text is null) return fallback;
            if (!int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n))
                throw new FormatException($"Invalid setting {WorkdayLookupOptions.SectionName}:{key} = '{text}': expected a whole number.");
            return n >= min
                ? n
                : throw new FormatException($"Invalid setting {WorkdayLookupOptions.SectionName}:{key} = '{text}': expected a whole number of at least {min}.");
        }
        bool Flag(string key, bool fallback)
        {
            var text = Text(key);
            if (text is null) return fallback;
            return bool.TryParse(text, out var b)
                ? b
                : throw new FormatException($"Invalid setting {WorkdayLookupOptions.SectionName}:{key} = '{text}': expected true or false.");
        }

        o.Enabled = Flag(nameof(WorkdayLookupOptions.Enabled), o.Enabled);
        o.MaxPerRun = Number(nameof(WorkdayLookupOptions.MaxPerRun), o.MaxPerRun, min: 1);
        o.MaxPerHost = Number(nameof(WorkdayLookupOptions.MaxPerHost), o.MaxPerHost, min: 1);
        o.PerHostDelayMs = Number(nameof(WorkdayLookupOptions.PerHostDelayMs), o.PerHostDelayMs, min: 0);
        o.MaxParallelHosts = Number(nameof(WorkdayLookupOptions.MaxParallelHosts), o.MaxParallelHosts, min: 1);
        o.TimeoutSeconds = Number(nameof(WorkdayLookupOptions.TimeoutSeconds), o.TimeoutSeconds, min: 1);
        o.TimeBudgetMinutes = Number(nameof(WorkdayLookupOptions.TimeBudgetMinutes), o.TimeBudgetMinutes, min: 1);
        o.RetryAfterDays = Number(nameof(WorkdayLookupOptions.RetryAfterDays), o.RetryAfterDays, min: 0);
        o.MaxAttempts = Number(nameof(WorkdayLookupOptions.MaxAttempts), o.MaxAttempts, min: 1);
        o.UserAgent = Text(nameof(WorkdayLookupOptions.UserAgent)) ?? o.UserAgent;
        return o;
    }

    private static JobRadarDbContext NewContext(string connection)
        => new(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connection).Options);
}
