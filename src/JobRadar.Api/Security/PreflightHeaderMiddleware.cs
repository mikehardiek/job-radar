namespace JobRadar.Api.Security;

/// <summary>
/// Forged-request guard. A cross-site form or image cannot add a custom header, and a cross-site script that adds one
/// triggers a CORS preflight this host never approves, so every non-GET request to <c>/api</c> and <c>/graphql</c> must
/// carry <c>X-JobRadar: 1</c> (400 otherwise). GraphQL is POST only: a GET to <c>/graphql</c> is refused with 405, so a
/// query never travels in a URL.
/// </summary>
public sealed class PreflightHeaderMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-JobRadar";
    public const string HeaderValue = "1";

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!ApiPaths.IsApi(request.Path))
        {
            return next(context);
        }

        var safe = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        if (safe && request.Path.StartsWithSegments(ApiPaths.GraphQl))
        {
            context.Response.Headers.Allow = HttpMethods.Post;
            return ApiPaths.WriteErrorAsync(context, StatusCodes.Status405MethodNotAllowed, "GraphQL accepts POST only.");
        }

        if (!safe && !(request.Headers.TryGetValue(HeaderName, out var values) && values.Count == 1 && values[0] == HeaderValue))
        {
            return ApiPaths.WriteErrorAsync(context, StatusCodes.Status400BadRequest, $"Missing {HeaderName} header.");
        }

        return next(context);
    }
}
