using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace JobRadar.Api.Auth;

/// <summary>
/// Sign-in for the one user: the user name and password (with lockout) earn the 30-day session cookie. There is no second
/// factor; the site is reachable only from this PC and the owner's tailnet. Every failure answers the same 401 body, so a
/// wrong user name, a wrong password and a locked account cannot be told apart.
/// </summary>
public static class AuthEndpoints
{
    public const string FailedMessage = "Sign-in failed.";

    public sealed record LoginRequest(string? UserName, string? Password);

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");
        group.MapPost("/login", LoginAsync).AllowAnonymous();
        group.MapPost("/logout", LogoutAsync).RequireAuthorization();
        group.MapGet("/me", (ClaimsPrincipal user) => Results.Ok(new { userName = user.Identity?.Name })).RequireAuthorization();
    }

    private static IResult Failed() => Results.Json(new { error = FailedMessage }, statusCode: StatusCodes.Status401Unauthorized);

    private static async Task<IResult> LoginAsync(
        LoginRequest body, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users, ILoggerFactory logs)
    {
        if (string.IsNullOrWhiteSpace(body.UserName) || string.IsNullOrEmpty(body.Password))
        {
            return Failed();
        }

        var user = await users.FindByNameAsync(body.UserName.Trim());
        if (user is null)
        {
            return Failed();
        }

        // Checks the password and the lockout only, so a two-factor flag left on an older user never asks for a code.
        var result = await signIn.CheckPasswordSignInAsync(user, body.Password, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            await signIn.SignInAsync(user, isPersistent: true);
            return Results.Ok(new { ok = true });
        }

        if (result.IsLockedOut)
        {
            logs.CreateLogger(typeof(AuthEndpoints)).LogWarning("Sign-in refused: the user is locked out.");
        }

        return Failed();
    }

    /// <summary>
    /// Ends the session server-side too: a new security stamp makes every cookie issued before it invalid on its next request
    /// (the stamp is checked on every request), so a copied cookie, or one a late response sets again, cannot revive it. With one
    /// user this signs out every device. The local cookie is cleared in every case; when the stamp could not be changed the
    /// response is 500, so the app says the session may still be active.
    /// </summary>
    private static async Task<IResult> LogoutAsync(
        ClaimsPrincipal principal, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users, ILoggerFactory logs)
    {
        var logger = logs.CreateLogger("JobRadar.Api.Auth");
        var ended = false;
        try
        {
            var user = await users.GetUserAsync(principal);
            if (user is null)
            {
                logger.LogError("Sign-out could not end the session on the server: the signed-in user was not found.");
            }
            else if (await users.UpdateSecurityStampAsync(user) is { Succeeded: false } result)
            {
                logger.LogError("Sign-out could not end the session on the server. Identity error codes: {Codes}",
                    string.Join(",", result.Errors.Select(e => e.Code)));
            }
            else
            {
                ended = true;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Sign-out could not end the session on the server.");
        }
        finally
        {
            // Every path clears the local cookie, a cancelled request included.
            await signIn.SignOutAsync();
        }

        if (!ended)
        {
            return Results.Json(new { error = "Signed out here, but the session could not be ended on the server." }, statusCode: StatusCodes.Status500InternalServerError);
        }

        return Results.Ok(new { ok = true });
    }
}
