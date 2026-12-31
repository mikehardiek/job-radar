using System.Net;
using System.Net.Http.Json;
using JobRadar.Api.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace JobRadar.Tests.Api;

[Trait("Category", "Integration")]
public sealed class SecurityTests(ApiFactory api) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private const string Csp = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await api.ResetUserAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Post_without_preflight_header_400()
    {
        using var bare = api.NewClient(preflight: false);

        // The login itself needs the header.
        var login = await bare.PostAsJsonAsync("/api/auth/login", new { userName = ApiFactory.UserName, password = ApiFactory.Password }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.False(login.Headers.Contains("Set-Cookie"));

        // A signed-in session without the header (or with another value) is refused too: the cookie alone is not enough.
        await api.SignInAsync(bare);
        foreach (var (path, value) in new[] { ("/api/auth/logout", (string?)null), ("/graphql", null), ("/graphql", "0"), ("/api/auth/logout", "yes"), ("/api/auth/me", null) })
        {
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch })
            {
                using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(new { query = "{ __typename }" }) };
                if (value is not null)
                {
                    request.Headers.Add("X-JobRadar", value);
                }

                var response = await bare.SendAsync(request, Ct);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            }
        }

        // The session survived: logout was refused above.
        Assert.Equal(HttpStatusCode.OK, (await bare.GetAsync("/api/auth/me", Ct)).StatusCode);
    }

    [Fact]
    public async Task Get_graphql_refused()
    {
        using var anonymous = api.NewClient();
        using var signedIn = api.NewClient();
        await api.SignInAsync(signedIn);

        foreach (var client in new[] { anonymous, signedIn })
        {
            var response = await client.GetAsync("/graphql?query=%7B__typename%7D", Ct);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
            Assert.DoesNotContain("spa shell", await response.Content.ReadAsStringAsync(Ct));
        }

        // A GraphQL POST needs a session; signed in it answers.
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/graphql", new { query = "{ __typename }" }, Ct)).StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await signedIn.PostAsJsonAsync("/graphql", new { query = "{ __typename }" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Security_headers_present()
    {
        using var client = api.NewClient();

        foreach (var response in new[]
                 {
                     await client.GetAsync("/", Ct),
                     await client.GetAsync("/applications/12", Ct),
                     await client.GetAsync("/api/auth/me", Ct),
                     await api.PostLoginAsync(client, password: "not-the-passphrase-at-all"),
                 })
        {
            Assert.Equal(Csp, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        }
    }

    [Fact]
    public async Task Spa_fallback_serves_index_for_non_api_paths_without_a_session()
    {
        using var client = api.NewClient();

        foreach (var path in new[] { "/", "/login", "/jobs/42", "/applications/new" })
        {
            var response = await client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("spa shell", await response.Content.ReadAsStringAsync(Ct));
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/missing.js", Ct)).StatusCode);
    }

    [Fact]
    public async Task Index_html_is_never_reused_from_cache_but_hashed_assets_keep_their_caching()
    {
        // A publish deletes the old hashed assets, so a cached index.html would point at files that are gone.
        using var client = api.NewClient();
        foreach (var path in new[] { "/", "/index.html", "/login", "/jobs/42" })
        {
            var response = await client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("spa shell", await response.Content.ReadAsStringAsync(Ct));
            Assert.True(response.Headers.CacheControl?.NoCache == true, $"{path}: Cache-Control is '{response.Headers.CacheControl}'");
        }

        var assets = Path.Combine(api.WebRoot, "assets");
        Directory.CreateDirectory(assets);
        await File.WriteAllTextAsync(Path.Combine(assets, "index-3f9a1c2b.js"), "console.log(1);", Ct);
        var asset = await client.GetAsync("/assets/index-3f9a1c2b.js", Ct);
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.False(asset.Headers.CacheControl?.NoCache == true);
        Assert.Null(asset.Headers.CacheControl);
    }

    [Fact]
    public async Task Cookie_is_secure_httponly_samesite_strict()
    {
        // The shipped default: Web:InsecureCookiesForLocalDev is false.
        Assert.False(api.Services.GetRequiredService<IConfiguration>().GetValue<bool>("Web:InsecureCookiesForLocalDev"));
        using var client = api.NewClient();

        var login = await api.PostLoginAsync(client);

        var cookies = login.Headers.GetValues("Set-Cookie").ToList();
        Assert.Contains(cookies, c => c.StartsWith("jr.auth=", StringComparison.Ordinal));
        foreach (var cookie in cookies)
        {
            var parts = cookie.Split(';').Select(p => p.Trim().ToLowerInvariant()).ToList();
            Assert.Contains("secure", parts);
            Assert.Contains("httponly", parts);
            Assert.Contains("samesite=strict", parts);
        }
    }

    [Fact]
    public async Task Cookie_keys_persist_encrypted_with_dpapi()
    {
        using var client = api.NewClient();
        await api.SignInAsync(client);

        var keys = Directory.GetFiles(api.KeysPath, "key-*.xml");
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            var xml = await File.ReadAllTextAsync(key, Ct);
            Assert.Contains("DpapiXmlDecryptor", xml);
            Assert.DoesNotContain("<masterKey", xml);
        }
    }

    [Fact]
    public void Identity_rules_are_shared()
    {
        var o = api.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;

        Assert.Equal(5, o.Lockout.MaxFailedAccessAttempts);
        Assert.Equal(TimeSpan.FromMinutes(15), o.Lockout.DefaultLockoutTimeSpan);
        Assert.True(o.Lockout.AllowedForNewUsers);
        Assert.Equal(JobRadar.App.Auth.UserSetup.MinimumPasswordLength, o.Password.RequiredLength);
    }

    [Fact]
    public void Binds_only_loopback()
    {
        Assert.Equal("http://127.0.0.1:5080/", LoopbackBinding.Resolve(Config(null)).ToString());
        Assert.Equal("http://127.0.0.1:5080/", LoopbackBinding.Resolve(Config("http://127.0.0.1:5080")).ToString());
        Assert.Equal(5099, LoopbackBinding.Resolve(Config("http://[::1]:5099")).Port);
        Assert.Equal("localhost", LoopbackBinding.Resolve(Config("http://localhost:5080")).Host);
        foreach (var bad in new[] { "http://0.0.0.0:5080", "http://*:5080", "http://+:5080", "http://192.168.1.20:5080", "http://[::]:5080", "http://example.test:5080", "not a url" })
        {
            Assert.Throws<InvalidOperationException>(() => LoopbackBinding.Resolve(Config(bad)));
        }

        // Startup itself fails on a non-loopback setting.
        using var wide = api.WithWebHostBuilder(b => b.UseSetting("Web:Url", "http://0.0.0.0:5080"));
        var ex = Assert.ThrowsAny<Exception>(() => wide.CreateClient());
        Assert.Contains("loopback", ex.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact, Trait("Category", "Integration")]
    public void Api_refuses_to_start_on_a_database_behind_its_build()
    {
        // An update published without `db migrate`: the database stops one migration short of this build.
        var behind = JobRadar.Tests.Data.SqlFixture.NewDatabaseConnectionString();
        try
        {
            using (var db = new JobRadar.Data.JobRadarDbContext(
                new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<JobRadar.Data.JobRadarDbContext>().UseSqlServer(behind).Options))
            {
                var all = db.Database.GetMigrations().ToList();
                db.GetInfrastructure().GetRequiredService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().Migrate(all[^2]);
            }

            using var stale = api.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:JobRadar", behind));
            var ex = Assert.ThrowsAny<Exception>(() => stale.CreateClient());
            Assert.Contains("db migrate", ex.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            JobRadar.Tests.Data.SqlFixture.Drop(behind);
        }
    }

    [Fact]
    public void Prefer_hosting_urls_refused()
    {
        // With preferHostingUrls, Kestrel would drop the loopback Listen and bind --urls / ASPNETCORE_URLS instead.
        using var preferring = api.WithWebHostBuilder(b => b
            .UseSetting(WebHostDefaults.PreferHostingUrlsKey, "true")
            .UseSetting(WebHostDefaults.ServerUrlsKey, "http://0.0.0.0:5080"));
        var ex = Assert.ThrowsAny<Exception>(() => preferring.CreateClient());
        Assert.Contains("preferHostingUrls", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Bound_addresses_must_all_be_loopback()
    {
        LoopbackBinding.EnsureAllLoopback(["http://127.0.0.1:5080"]);
        LoopbackBinding.EnsureAllLoopback(["http://[::1]:5080", "http://localhost:5080", "http://127.0.0.1:5080"]);
        foreach (var bad in new[] { "http://0.0.0.0:5080", "http://[::]:5080", "http://*:5080", "http://+:5080", "http://192.168.1.20:5080", "http://example.test:5080", "garbage" })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => LoopbackBinding.EnsureAllLoopback(["http://127.0.0.1:5080", bad]));
            Assert.Contains("loopback", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Throws<InvalidOperationException>(() => LoopbackBinding.EnsureAllLoopback([]));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("localhost;*")]
    [InlineData("")]
    public void Any_host_allowed_is_refused_at_startup(string allowed)
    {
        using var open = api.WithWebHostBuilder(b => b.UseSetting("AllowedHosts", allowed));
        var ex = Assert.ThrowsAny<Exception>(() => open.CreateClient());
        Assert.Contains("AllowedHosts", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_host_header_400()
    {
        // The shipped default; the tailnet name is added at install.
        Assert.Equal("localhost;127.0.0.1;[::1]", api.Services.GetRequiredService<IConfiguration>()["AllowedHosts"]);
        using var client = api.NewClient();

        foreach (var host in new[] { "attacker.example", "localhost.attacker.example", "10.0.0.5" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { userName = ApiFactory.UserName, password = ApiFactory.Password }),
            };
            request.Headers.Host = host;
            var response = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));

            using var page = new HttpRequestMessage(HttpMethod.Get, "/");
            page.Headers.Host = host;
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(page, Ct)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/", Ct)).StatusCode);
    }

    private static IConfiguration Config(string? url)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Web:Url"] = url }).Build();
}
