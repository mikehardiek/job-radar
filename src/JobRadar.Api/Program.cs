using System.Net;
using JobRadar.Api.Auth;
using JobRadar.Api.Files;
using JobRadar.Api.GraphQL;
using JobRadar.Api.Runs;
using JobRadar.Api.Security;
using JobRadar.App.Actions;
using JobRadar.App.Applications;
using JobRadar.App.Auth;
using JobRadar.App.Inbox;
using JobRadar.Core.Screening;
using JobRadar.Data;
using JobRadar.Data.Auth;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api;

/// <summary>
/// The web host: listens on loopback only (phone access is <c>tailscale serve</c> in front of it), signs the one user in
/// with a password, and serves the front end from <c>wwwroot</c>. Every <c>/api</c> and
/// <c>/graphql</c> endpoint needs the session cookie and answers 401 JSON without it, never a redirect.
/// </summary>
public partial class Program
{
    public const string ConnectionKey = "ConnectionStrings:JobRadar";
    public const string AuthCookieName = "jr.auth";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    public static void Main(string[] args)
    {
        // Settings and wwwroot come from the app folder, whatever the working directory (a scheduled task starts elsewhere);
        // a later --contentRoot still wins.
        var app = Build([$"--contentRoot={AppContext.BaseDirectory}", .. args]);
        app.Start();
        try
        {
            // Belt and braces: whatever produced the bindings, refuse to keep serving on anything but loopback.
            LoopbackBinding.EnsureAllLoopback(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? []);
        }
        catch
        {
            app.StopAsync().GetAwaiter().GetResult();
            throw;
        }

        app.WaitForShutdown();
    }

    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (!builder.Environment.IsEnvironment("Testing"))
        {
            // The same sources as the CLI: user secrets (shared id) and JOBRADAR_ variables. Tests never read them.
            AddUserSources(builder.Configuration, args);
        }

        // Settings are read from the final configuration (inside callbacks), so test and command-line overrides apply.
        builder.WebHost.ConfigureKestrel((context, kestrel) => LoopbackBinding.Listen(kestrel, LoopbackBinding.Resolve(context.Configuration)));
        AddServices(builder.Services);

        var app = builder.Build();
        Validate(app.Configuration);
        EnsureSchemaCurrent(app);
        UsePipeline(app);
        return app;
    }

    /// <summary>
    /// Refuses to start when the database is reachable but behind this build (an update published without <c>db migrate</c>):
    /// otherwise pages touching new columns fail one by one. The reason goes to the log first (Event Viewer for the installed
    /// task). A database that cannot be reached yet (SQL Server still starting at logon) only logs a warning: the app starts and
    /// each request reports the failure, rather than the task dying for good.
    /// </summary>
    private static void EnsureSchemaCurrent(WebApplication app)
    {
        var connection = app.Configuration[ConnectionKey]!;
        List<string> pending;
        try
        {
            using var data = new JobRadarDbContext(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connection).Options);
            using var scope = app.Services.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
            pending = [.. data.Database.GetPendingMigrations(), .. auth.Database.GetPendingMigrations()];
        }
        catch (SqlException e)
        {
            app.Logger.LogWarning(e, "Could not check the database schema at startup; continuing.");
            return;
        }

        if (pending.Count > 0)
        {
            var message = $"The database is behind this build ({pending.Count} pending migration(s), first {pending[0]}). " +
                          "Stop the JobRadar Web task, run 'jobradar db migrate' with the published worker, then start the task again.";
            app.Logger.LogCritical("{Message}", message);
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>
    /// Adds user secrets (shared with the CLI) and JOBRADAR_ variables, then the command line again so it still wins:
    /// a connection string given on the command line (a scratch or restored database) is never replaced by the saved one.
    /// </summary>
    public static void AddUserSources(IConfigurationBuilder configuration, string[] args, bool userSecrets = true)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (userSecrets)
        {
            configuration.AddUserSecrets(typeof(Program).Assembly, optional: true);
        }

        configuration.AddEnvironmentVariables("JOBRADAR_").AddCommandLine(args);
    }

    /// <summary>Fails startup on a non-loopback address, extra Kestrel endpoints or a missing connection string.</summary>
    private static void Validate(IConfiguration configuration)
    {
        LoopbackBinding.Resolve(configuration);
        if (configuration.GetValue<bool>(WebHostDefaults.PreferHostingUrlsKey))
        {
            // Kestrel would then drop the loopback Listen in favour of --urls / ASPNETCORE_URLS.
            throw new InvalidOperationException("preferHostingUrls is not supported: the host listens only on the loopback Web:Url.");
        }
        if (configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
        {
            throw new InvalidOperationException("Kestrel:Endpoints is not supported; set Web:Url to a loopback address instead.");
        }

        // Host names this answers to (localhost and the tailnet name); refusing others stops DNS rebinding from a browser page.
        var hosts = (configuration["AllowedHosts"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hosts.Length == 0 || hosts.Any(h => h.Contains('*', StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("AllowedHosts must list the host names (localhost;127.0.0.1;[::1] plus the tailnet name), without wildcards.");
        }

        if (string.IsNullOrWhiteSpace(configuration[ConnectionKey]))
        {
            throw new InvalidOperationException($"No connection string: set {ConnectionKey} (user secrets or JOBRADAR_ConnectionStrings__JobRadar).");
        }
    }

    private static string Connection(IServiceProvider sp) => sp.GetRequiredService<IConfiguration>()[ConnectionKey]!;

    private static void AddServices(IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);

        // Identity over the auth context, with the rules the CLI uses.
        services.AddDbContext<AuthDbContext>((sp, o) => AuthDbContext.Configure(o, Connection(sp)));
        services.AddAuthentication(o =>
            {
                o.DefaultScheme = IdentityConstants.ApplicationScheme;
                o.DefaultSignInScheme = IdentityConstants.ExternalScheme;
            })
            .AddIdentityCookies();
        services.AddIdentityCore<IdentityUser>(UserSetup.ConfigureIdentity)
            .AddEntityFrameworkStores<AuthDbContext>()
            .AddSignInManager()
            .AddDefaultTokenProviders();

        string[] cookieSchemes =
        [
            IdentityConstants.ApplicationScheme, IdentityConstants.ExternalScheme,
        ];
        foreach (var scheme in cookieSchemes)
        {
            services.AddOptions<CookieAuthenticationOptions>(scheme).Configure<IConfiguration>((o, configuration) =>
            {
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.SecurePolicy = configuration.GetValue<bool>("Web:InsecureCookiesForLocalDev")
                    ? CookieSecurePolicy.SameAsRequest
                    : CookieSecurePolicy.Always;
                // The API never redirects to a login page: the front end handles 401 itself.
                o.Events.OnRedirectToLogin = c => ApiPaths.WriteErrorAsync(c.HttpContext, StatusCodes.Status401Unauthorized, "Sign-in required.");
                o.Events.OnRedirectToAccessDenied = c => ApiPaths.WriteErrorAsync(c.HttpContext, StatusCodes.Status403Forbidden, "Not allowed.");
            });
        }

        services.Configure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, o =>
        {
            o.Cookie.Name = AuthCookieName;
            o.ExpireTimeSpan = SessionLifetime;
            o.SlidingExpiration = false;
        });

        // The cookie's security stamp is checked against the database on every request (one user, one small lookup), so
        // `user set-password` ends existing sessions at once instead of within the default 30 minutes.
        services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);

        // Default deny: an endpoint without its own rule needs a signed-in user.
        services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        // Cookie keys persist (so the 30-day session survives restarts), encrypted with DPAPI for the current user.
        services.AddDataProtection().SetApplicationName("JobRadar");
        services.AddOptions<KeyManagementOptions>().Configure<IConfiguration, ILoggerFactory>((o, configuration, logs) =>
        {
            var path = configuration["Web:KeysPath"];
            if (string.IsNullOrWhiteSpace(path))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "job-radar", "keys");
            }

            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("The web host protects its cookie keys with DPAPI and runs on Windows only.");
            }

            o.XmlRepository = new FileSystemXmlRepository(Directory.CreateDirectory(path), logs);
            o.XmlEncryptor = new DpapiXmlEncryptor(protectToLocalMachine: false, logs);
        });

        // tailscale serve proxies from loopback: trust its forwarded client address and scheme, nobody else's.
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
            o.KnownProxies.Add(IPAddress.Loopback);
            o.KnownProxies.Add(IPAddress.IPv6Loopback);
            o.ForwardLimit = 1;
        });

        // Application services, served by GraphQL and the file endpoints.
        services.AddSingleton(sp => new InboxService(Connection(sp), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IConfiguration>()["Screening:Model"] is { Length: > 0 } model ? model : ScreeningKey.DefaultModel));
        services.AddSingleton(sp => new ActionService(Connection(sp), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new ApplicationService(Connection(sp), sp.GetRequiredService<TimeProvider>(), new ApplicationOptions
        {
            DeadAfterDays = sp.GetRequiredService<IConfiguration>().GetValue("Applications:DeadAfterDays", new ApplicationOptions().DeadAfterDays),
        }));

        services.AddSingleton(sp => new RunStatusReader(Connection(sp)));

        GraphQLSetup.Add(services);
    }

    private static void NoCacheForIndex(StaticFileResponseContext context)
    {
        if (string.Equals(context.File.Name, "index.html", StringComparison.OrdinalIgnoreCase))
        {
            context.Context.Response.Headers.CacheControl = "no-cache";
        }
    }

    private static void UsePipeline(WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseSecurityHeaders();
        app.UseMiddleware<PreflightHeaderMiddleware>();
        // index.html (also as the SPA fallback) is revalidated on every load: a publish deletes the old hashed assets, so a
        // cached copy would point at files that are gone. Hashed assets keep the default caching.
        var staticFiles = new StaticFileOptions { OnPrepareResponse = NoCacheForIndex };
        app.UseStaticFiles(staticFiles);
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapAuthEndpoints();

        // GraphQL over HTTP POST only (the preflight middleware above has already refused GET and requests without the header).
        app.MapGraphQLHttp(GraphQLSetup.Path).RequireAuthorization();

        // Files under /api: the default-deny policy and the preflight check apply.
        app.MapFileEndpoints();

        // Unknown API paths: 401 without a session (fallback policy), JSON 404 with one. Never the front end's HTML.
        app.MapFallback("/api/{**path}", () => Results.Json(new { error = "Not found." }, statusCode: StatusCodes.Status404NotFound));
        app.MapFallback("/graphql/{**path}", () => Results.Json(new { error = "Not found." }, statusCode: StatusCodes.Status404NotFound));

        // The front end: any other path without a file extension gets index.html (public; the app shows the login).
        app.MapFallbackToFile("{*path:nonfile}", "index.html", staticFiles).AllowAnonymous();
        app.MapFallback("{*path:file}", () => Results.NotFound()).AllowAnonymous();
    }
}
