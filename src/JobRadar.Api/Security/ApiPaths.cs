namespace JobRadar.Api.Security;

/// <summary>The paths that are API (JSON, cookie-authenticated) rather than the static front end.</summary>
public static class ApiPaths
{
    public static readonly PathString Api = "/api";
    public static readonly PathString GraphQl = "/graphql";

    public static bool IsApi(PathString path) => path.StartsWithSegments(Api) || path.StartsWithSegments(GraphQl);

    /// <summary>Writes a small JSON error, so the front end never receives an HTML page or a redirect from the API.</summary>
    public static Task WriteErrorAsync(HttpContext context, int status, string error)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error });
    }
}
