using JobRadar.App.Applications;

namespace JobRadar.Api.Files;

/// <summary>
/// Downloads of the files attached to an application. Files are attached and removed through Claude's connector, so the route
/// serves GET only (POST and DELETE give 405). A download is always an attachment (never rendered inline). A file is reached only
/// through its own application: under another one, or once it or its application was removed, it is 404. The endpoint inherits
/// the default-deny policy and the preflight header.
/// </summary>
public static class FileEndpoints
{
    public static IEndpointRouteBuilder MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/api/applications/{applicationId:long}/files").RequireAuthorization();
        files.MapGet("/{fileId:long}", DownloadAsync);

        // Upload and delete are gone. Without these the /api fallback would answer 404, as for a path that never existed.
        // The Allow header lists what the path still serves: nothing for the folder, GET for a file.
        files.MapPost("", (HttpContext context) => MethodNotAllowed(context, "")).DisableAntiforgery();
        files.MapDelete("/{fileId:long}", (HttpContext context) => MethodNotAllowed(context, "GET"));
        return app;
    }

    private static IResult MethodNotAllowed(HttpContext context, string allow)
    {
        context.Response.Headers.Allow = allow;
        return Results.Json(new { error = "Files are attached and removed through Claude's connector." }, statusCode: StatusCodes.Status405MethodNotAllowed);
    }

    private static async Task<IResult> DownloadAsync(long applicationId, long fileId, ApplicationService applications, CancellationToken ct)
    {
        var file = await applications.GetFileAsync(applicationId, fileId, ct);

        // Results.File with a download name sends Content-Disposition: attachment; nosniff comes from the security headers.
        return file is null ? NotFound() : Results.File(file.Content, file.ContentType, file.FileName);
    }

    private static IResult NotFound() => Results.Json(new { error = "Not found." }, statusCode: StatusCodes.Status404NotFound);
}
