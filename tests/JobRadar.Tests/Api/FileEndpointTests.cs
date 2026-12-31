using System.Net;
using System.Net.Http.Headers;
using JobRadar.App.Applications;
using JobRadar.Data.Entities;
using JobRadar.Tests.App;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Api;

/// <summary>
/// The file route is download only: files are attached and removed through Claude's connector, so the tests seed them through
/// the service and the web can only fetch them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class FileEndpointTests(ApiFactory api) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApplicationService Apps => new(api.ConnectionString, TimeProvider.System, new ApplicationOptions());

    public async ValueTask InitializeAsync()
    {
        await using var db = api.Sql.NewContext();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM ChangeLog; DELETE FROM Applications; DELETE FROM PostingCopies;", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<HttpClient> SignedInAsync()
    {
        var client = api.NewClient();
        await api.SignInAsync(client);
        return client;
    }

    private async Task<long> ApplicationAsync(string appliedOn = "2026-11-21") =>
        (await Apps.CreateManualAsync(
            new ManualApplicationInput("Invented Labs", "Platform Engineer", null, null, DateOnly.Parse(appliedOn, System.Globalization.CultureInfo.InvariantCulture), "Build things."),
            "test", Ct)).Application.Id;

    private async Task<long> FileAsync(long applicationId, byte[] bytes, string fileName)
    {
        var added = await Apps.AddFileOnceAsync(applicationId, ApplicationFileKinds.Resume, fileName, new MemoryStream(bytes), "test", Ct);
        Assert.True(added.File is not null, added.Error);
        return added.File.Id;
    }

    private static MultipartFormDataContent Form(byte[] bytes, string fileName)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        return new MultipartFormDataContent { { new StringContent(ApplicationFileKinds.Resume), "kind" }, { file, "file", fileName } };
    }

    private async Task<int> FileRowsAsync()
    {
        await using var db = api.Sql.NewContext();
        return await db.ApplicationFiles.IgnoreQueryFilters().CountAsync(Ct);
    }

    [Fact]
    public async Task Pdf_downloads_as_attachment_with_nosniff()
    {
        using var client = await SignedInAsync();
        var id = await ApplicationAsync();
        var bytes = TestFiles.Pdf(100);
        var fileId = await FileAsync(id, bytes, "resume.pdf");

        var download = await client.GetAsync($"/api/applications/{id}/files/{fileId}", Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("resume.pdf", download.Content.Headers.ContentDisposition?.FileNameStar ?? download.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal("nosniff", Assert.Single(download.Headers.GetValues("X-Content-Type-Options")));

        // The file shows on the application.
        var files = (await GraphQLClient.DataAsync(client, $"{{ application(id: {id}) {{ files {{ id kind fileName sizeBytes }} }} }}", ct: Ct))
            .GetProperty("application").GetProperty("files");
        Assert.Equal(fileId, Assert.Single(files.EnumerateArray()).GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task Utf8_text_downloads_as_attachment()
    {
        using var client = await SignedInAsync();
        var id = await ApplicationAsync();
        var bytes = "Hello é"u8.ToArray();
        var fileId = await FileAsync(id, bytes, "notes.txt");

        var download = await client.GetAsync($"/api/applications/{id}/files/{fileId}", Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
    }

    [Fact]
    public async Task Upload_is_gone()
    {
        using var client = await SignedInAsync();
        var id = await ApplicationAsync();

        var response = await client.PostAsync($"/api/applications/{id}/files", Form(TestFiles.Pdf(), "resume.pdf"), Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(0, await FileRowsAsync());
    }

    [Fact]
    public async Task Delete_is_gone()
    {
        using var client = await SignedInAsync();
        var id = await ApplicationAsync();
        var fileId = await FileAsync(id, TestFiles.Pdf(), "resume.pdf");

        var response = await client.DeleteAsync($"/api/applications/{id}/files/{fileId}", Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(["GET"], response.Content.Headers.Allow);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/applications/{id}/files/{fileId}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Removed_file_or_file_of_a_removed_application_is_404()
    {
        using var client = await SignedInAsync();
        var id = await ApplicationAsync();
        var removed = await FileAsync(id, TestFiles.Pdf(1), "old.pdf");
        var kept = await FileAsync(id, TestFiles.Pdf(2), "resume.pdf");

        await Apps.RemoveFileAsync(id, removed, "test", Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/applications/{id}/files/{removed}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/applications/{id}/files/{kept}", Ct)).StatusCode);

        await Apps.DeleteApplicationAsync(id, "test", Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/applications/{id}/files/{kept}", Ct)).StatusCode);
        Assert.Equal(2, await FileRowsAsync());
    }

    [Fact]
    public async Task File_of_another_application_404()
    {
        using var client = await SignedInAsync();
        var mine = await ApplicationAsync();
        var other = await ApplicationAsync("2026-11-22");
        var fileId = await FileAsync(mine, TestFiles.Pdf(), "resume.pdf");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/applications/{other}/files/{fileId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/applications/-1/files/{fileId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/applications/{mine}/files/{fileId}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Files_need_a_session()
    {
        var id = await ApplicationAsync();
        var fileId = await FileAsync(id, TestFiles.Pdf(), "resume.pdf");

        using var anonymous = api.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/applications/{id}/files/{fileId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync($"/api/applications/{id}/files/{fileId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync($"/api/applications/{id}/files", Form(TestFiles.Pdf(), "resume.pdf"), Ct)).StatusCode);
        Assert.Equal(1, await FileRowsAsync());
    }
}
