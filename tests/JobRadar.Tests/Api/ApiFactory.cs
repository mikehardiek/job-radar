using System.Net.Http.Json;
using JobRadar.App.Auth;
using JobRadar.Data.Auth;
using JobRadar.Tests.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Api;

/// <summary>
/// The API over a fresh LocalDB database (both contexts migrated) with one user created through <see cref="UserSetup"/>.
/// Data-protection keys and the web root live in a temp folder. Clients talk https to the test server, so the shipped cookie flags
/// (Secure included) apply unchanged.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<global::JobRadar.Api.Program>, IAsyncLifetime
{
    public const string UserName = "tester";

    // Synthetic; not a real credential.
    public const string Password = "synthetic-test-passphrase-1";

    public const string IndexHtml = "<!doctype html><title>spa</title><p>spa shell</p>";

    private readonly SqlFixture _sql = new();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "jobradar-api-" + Guid.NewGuid().ToString("N"));

    public string ConnectionString => _sql.ConnectionString;

    /// <summary>The database behind the API, for tests that seed jobs and runs.</summary>
    public SqlFixture Sql => _sql;

    public string KeysPath => Path.Combine(_temp, "keys");

    public string WebRoot => Path.Combine(_temp, "wwwroot");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(WebRoot);
        await File.WriteAllTextAsync(Path.Combine(WebRoot, "index.html"), IndexHtml);
        await using (var auth = AuthDbContext.Create(ConnectionString))
        {
            await auth.Database.MigrateAsync();
        }

        await UserSetup.CreateAsync(ConnectionString, UserName, Password, CancellationToken.None);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:JobRadar", ConnectionString);
        builder.UseSetting("Web:KeysPath", KeysPath);
        builder.UseSetting(WebHostDefaults.WebRootKey, WebRoot);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _sql.Dispose();
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A client with its own cookie jar that does not follow redirects, over https.</summary>
    public HttpClient NewClient(bool preflight = true)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        if (preflight)
        {
            client.DefaultRequestHeaders.Add("X-JobRadar", "1");
        }

        return client;
    }

    /// <summary>Clears lockout and failure counts so each test starts from a clean user.</summary>
    public async Task ResetUserAsync()
    {
        await using var auth = AuthDbContext.Create(ConnectionString);
        await auth.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.AccessFailedCount, 0).SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null));
    }

    public Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string userName = UserName, string password = Password)
        => PostWithPreflightAsync(client, "/api/auth/login", new { userName, password });

    /// <summary>Posts JSON with the preflight header even when the client does not send it by default.</summary>
    public static Task<HttpResponseMessage> PostWithPreflightAsync(HttpClient client, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (!client.DefaultRequestHeaders.Contains("X-JobRadar"))
        {
            request.Headers.Add("X-JobRadar", "1");
        }

        return client.SendAsync(request);
    }

    /// <summary>Signs the client in and returns the login response (it sets the session cookie).</summary>
    public async Task<HttpResponseMessage> SignInAsync(HttpClient client)
    {
        var login = await PostLoginAsync(client);
        login.EnsureSuccessStatusCode();
        return login;
    }
}
