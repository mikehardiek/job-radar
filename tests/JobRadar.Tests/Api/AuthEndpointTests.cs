using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using JobRadar.Data.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Tests.Api;

[Trait("Category", "Integration")]
public sealed class AuthEndpointTests(ApiFactory api) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await api.ResetUserAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task The_password_alone_signs_in_for_30_days()
    {
        using var client = api.NewClient();

        var login = await api.PostLoginAsync(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"), c => c.StartsWith("jr.auth=", StringComparison.Ordinal));
        var expires = DateTimeOffset.Parse(cookie.Split(';').Select(p => p.Trim())
            .Single(p => p.StartsWith("expires=", StringComparison.OrdinalIgnoreCase))["expires=".Length..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(expires, DateTimeOffset.UtcNow.AddDays(29), DateTimeOffset.UtcNow.AddDays(31));

        var me = await client.GetAsync("/api/auth/me", Ct);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal(ApiFactory.UserName, (await me.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("userName").GetString());

        var logout = await client.PostAsync("/api/auth/logout", null, Ct);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_user_left_with_two_factor_on_still_signs_in_with_the_password()
    {
        await using (var auth = AuthDbContext.Create(api.ConnectionString))
        {
            await auth.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.TwoFactorEnabled, true), Ct);
        }

        try
        {
            using var client = api.NewClient();
            Assert.Equal(HttpStatusCode.OK, (await api.PostLoginAsync(client)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me", Ct)).StatusCode);
        }
        finally
        {
            await using var auth = AuthDbContext.Create(api.ConnectionString);
            await auth.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.TwoFactorEnabled, false), Ct);
        }
    }

    [Fact]
    public async Task There_is_no_code_step()
    {
        using var client = api.NewClient();
        await api.SignInAsync(client);

        var totp = await ApiFactory.PostWithPreflightAsync(client, "/api/auth/totp", new { code = "123456" });

        Assert.Equal(HttpStatusCode.NotFound, totp.StatusCode);
    }

    /// <summary>A user manager whose security stamp update fails (a refused result) or throws (a store error).</summary>
    private sealed class FailingStampUserManager(
        IUserStore<IdentityUser> store, IOptions<IdentityOptions> options, IPasswordHasher<IdentityUser> hasher,
        IEnumerable<IUserValidator<IdentityUser>> userValidators, IEnumerable<IPasswordValidator<IdentityUser>> passwordValidators,
        ILookupNormalizer normalizer, IdentityErrorDescriber errors, IServiceProvider services, ILogger<UserManager<IdentityUser>> logger)
        : UserManager<IdentityUser>(store, options, hasher, userValidators, passwordValidators, normalizer, errors, services, logger)
    {
        public static bool Throw { get; set; }

        public override Task<IdentityResult> UpdateSecurityStampAsync(IdentityUser user)
            => Throw
                ? throw new InvalidOperationException("secret-store-detail")
                : Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "StampRefused", Description = "secret-description-text" }));
    }

    /// <summary>Keeps every formatted log message, to check what sign-out writes.</summary>
    private sealed class ListLogger : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Message, Exception? Exception)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Entries.Enqueue((formatter(state, exception), exception));
        }
        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sign_out_that_cannot_end_the_session_server_side_says_so_and_still_clears_the_cookie(bool storeThrows)
    {
        FailingStampUserManager.Throw = storeThrows;
        var logs = new ListLogger();
        using var failing = api.WithWebHostBuilder(b => b
            .ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs).AddScoped<UserManager<IdentityUser>, FailingStampUserManager>()));
        using var client = failing.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true,
        });
        client.DefaultRequestHeaders.Add("X-JobRadar", "1");
        await api.SignInAsync(client);

        var logout = await client.PostAsync("/api/auth/logout", null, Ct);

        // Not OK, so the app shows "signout=failed" (your session may still be active); the local cookie is cleared anyway.
        Assert.Equal(HttpStatusCode.InternalServerError, logout.StatusCode);
        Assert.Contains(logout.Headers.GetValues("Set-Cookie"), c => c.StartsWith("jr.auth=;", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me", Ct)).StatusCode);

        // Logged with a fixed message: the exception object, or only the Identity error codes, never their free text.
        var entry = Assert.Single(logs.Entries, e => e.Message.StartsWith("Sign-out could not end the session", StringComparison.Ordinal));
        Assert.DoesNotContain("secret-", entry.Message, StringComparison.Ordinal);
        if (storeThrows) Assert.IsType<InvalidOperationException>(entry.Exception);
        else Assert.Contains("StampRefused", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cookie_captured_before_sign_out_is_rejected_after_it()
    {
        using var client = api.NewClient();
        var login = await api.SignInAsync(client);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("jr.auth=", StringComparison.Ordinal)).Split(';')[0];

        // The same cookie replayed from elsewhere (a copy, or a late response that set it again).
        using var replay = api.Server.CreateClient();
        replay.BaseAddress = new Uri("https://localhost");
        Task<HttpResponseMessage> MeAsync()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
            request.Headers.Add("Cookie", cookie);
            return replay.SendAsync(request, Ct);
        }

        Assert.Equal(HttpStatusCode.OK, (await MeAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/auth/logout", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync()).StatusCode);
    }

    [Fact]
    public async Task A_session_from_before_set_password_is_rejected_on_its_next_request()
    {
        using var client = api.NewClient();
        await api.SignInAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me", Ct)).StatusCode);

        try
        {
            await JobRadar.App.Auth.UserSetup.SetPasswordAsync(api.ConnectionString, ApiFactory.UserName, "a-different-synthetic-passphrase", Ct);
            // No 30-minute grace: the very next request with the old cookie is refused.
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await GraphQLClient.PostAsync(client, "{ shortlist { jobId } }", ct: Ct)).StatusCode);
        }
        finally
        {
            await JobRadar.App.Auth.UserSetup.SetPasswordAsync(api.ConnectionString, ApiFactory.UserName, ApiFactory.Password, Ct);
        }
    }

    [Fact]
    public async Task Wrong_password_401()
    {
        using var client = api.NewClient();

        var wrongPassword = await api.PostLoginAsync(client, password: "not-the-passphrase-at-all");
        var wrongUser = await api.PostLoginAsync(client, userName: "nobody");

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongUser.StatusCode);
        // Same message whether the user or the password was wrong.
        Assert.Equal(await wrongPassword.Content.ReadAsStringAsync(Ct), await wrongUser.Content.ReadAsStringAsync(Ct));
        Assert.False(wrongPassword.Headers.Contains("Set-Cookie"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me", Ct)).StatusCode);
    }

    [Fact]
    public async Task Five_failures_lock_out()
    {
        using var client = api.NewClient();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await api.PostLoginAsync(client, password: "not-the-passphrase-at-all")).StatusCode);
        }

        var right = await api.PostLoginAsync(client);

        Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
        await using var auth = AuthDbContext.Create(api.ConnectionString);
        var user = await auth.Users.SingleAsync(Ct);
        Assert.NotNull(user.LockoutEnd);
        Assert.InRange(user.LockoutEnd!.Value, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
    }

    [Fact]
    public async Task Me_401_without_cookie_and_never_redirects()
    {
        using var client = api.NewClient();

        foreach (var response in new[]
                 {
                     await client.GetAsync("/api/auth/me", Ct),
                     await client.GetAsync("/api/not-a-route", Ct),
                     await client.PostAsync("/api/auth/logout", null, Ct),
                     await client.PostAsync("/graphql", JsonContent.Create(new { query = "{ __typename }" }), Ct),
                 })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        }
    }
}
